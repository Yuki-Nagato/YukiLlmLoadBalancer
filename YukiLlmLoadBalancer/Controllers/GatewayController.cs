using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using YukiLlmLoadBalancer.Logging;
using YukiLlmLoadBalancer.Proxy;

namespace YukiLlmLoadBalancer.Controllers;

[ApiController]
[Route("v1")]
public sealed class GatewayController(HealthService health, HttpClient client, LogStore logs, LogOptions options) : ControllerBase {
    [HttpGet("models")]
    public Task Models() => HandleAsync(async (table, _, _, _, token) => {
        var data = table.Models.Keys.Select(id => new { id, @object = "model", owned_by = "local" });
        await Response.WriteAsJsonAsync(new { @object = "list", data }, token);
    });

    [HttpPost("chat/completions")]
    public Task Chat() => HandleAsync(ChatAsync);

    private async Task HandleAsync(Func<RoutingTable, RequestLog, LogCapture, long, CancellationToken, Task> action) {
        var start = Stopwatch.GetTimestamp();
        var table = health.Current;
        var log = RequestLog.Create(HttpContext, table.Timeouts);
        var capture = new LogCapture(options);
        log.RequestHeaders = capture.Headers(Request.Headers);
        Response.Headers["X-Request-Id"] = log.Id;
        using var total = Duration.Start(table.Timeouts.RequestTotalSeconds, HttpContext.RequestAborted);
        try {
            await action(table, log, capture, start, total.Token);
        }
        catch (Exception ex) when (HttpContext.RequestAborted.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or HttpRequestException) {
            log.Error = "client_disconnected";
            log.Status = 499;
        }
        catch (OperationCanceledException) when (total.IsCancellationRequested) {
            log.TimeoutStage = nameof(RequestTimeouts.RequestTotalSeconds);
            await FailAsync(log, 504, "request_timeout", log.TimeoutStage);
        }
        catch (StageTimeout ex) {
            log.TimeoutStage = ex.Message;
            var reading = ex.Message == nameof(RequestTimeouts.RequestBodySeconds);
            await FailAsync(log, reading ? 408 : 504, "request_timeout", ex.Message);
        }
        catch (BadHttpRequestException ex) {
            await FailAsync(log, ex.StatusCode, "invalid_request", "Invalid request body.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) {
            await FailAsync(log, 502, "upstream_error", "Upstream response failed.");
        }
        finally {
            if (log.Status == 0) {
                log.Status = Response.StatusCode;
            }
            log.RequestTotalMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            log.ResponseBody = capture.Response;
            logs.Enqueue(log);
        }
    }

    private async Task FailAsync(RequestLog log, int status, string code, string message) {
        log.Error = code;
        if (Response.HasStarted) {
            HttpContext.Abort();
            return;
        }
        Response.Headers.Remove("Retry-After");
        Response.StatusCode = status;
        var type = status < 500 ? "invalid_request_error" : "service_unavailable_error";
        await Response.WriteAsJsonAsync(new { error = new { message, type, param = (string?)null, code } }, HttpContext.RequestAborted);
    }

    private async Task ChatAsync(RoutingTable table, RequestLog log, LogCapture capture, long start, CancellationToken token) {
        string body;
        var readStart = Stopwatch.GetTimestamp();
        using (var read = Duration.Start(table.Timeouts.RequestBodySeconds, token)) {
            try {
                using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
                body = await reader.ReadToEndAsync(read.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                throw new StageTimeout(nameof(RequestTimeouts.RequestBodySeconds));
            }
            finally {
                log.RequestBodyMs = Stopwatch.GetElapsedTime(readStart).TotalMilliseconds;
            }
        }
        log.RequestBody = capture.Request(body);
        JsonObject request;
        try {
            if (JsonNode.Parse(body) is not JsonObject json || json["model"] is not JsonValue name ||
                !name.TryGetValue<string>(out var model) || string.IsNullOrWhiteSpace(model)) {
                await FailAsync(log, 400, "invalid_model", "Expected a non-empty model name.");
                return;
            }
            request = json;
            log.Model = model;
            log.IsStream = json["stream"]?.GetValueKind() == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) {
            await FailAsync(log, 400, "invalid_json", "Invalid JSON request.");
            return;
        }
        if (!table.Models.ContainsKey(log.Model)) {
            await FailAsync(log, 404, "model_not_found", "Unknown model.");
            return;
        }

        foreach (var node in table.Rank(log.Model, log.ClientIp, Request.Headers.Authorization.ToString())) {
            token.ThrowIfCancellationRequested();
            var attempt = new AttemptLog(node.Id, node.ModelId, node.Timeouts);
            log.UpstreamId = node.Id;
            log.RetryCount = log.Attempts.Count;
            log.Attempts.Add(attempt);
            var attemptStart = Stopwatch.GetTimestamp();
            node.State.Begin();
            try {
                request["model"] = node.ModelId;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
                using var upstream = await UpstreamTransport.SendAsync(client, node, bytes, attempt, token);
                attempt.Status = (int)upstream.StatusCode;
                if (!upstream.IsSuccessStatusCode) {
                    attempt.Error = $"HTTP {attempt.Status}";
                }
                var relay = new ResponseRelay(log, attempt, capture, start);
                await relay.CopyAsync(upstream, Response, token);
                log.Error = attempt.Error;
                if (attempt.Status >= 500 || upstream.StatusCode is HttpStatusCode.Unauthorized or
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests || attempt.Error == "upstream_error") {
                    var retry = upstream.Headers.RetryAfter;
                    node.State.Report(table.Health, attempt.Error, upstream.StatusCode, retry?.Date ?? DateTimeOffset.UtcNow + retry?.Delta);
                }
                else if (upstream.IsSuccessStatusCode) {
                    node.State.Report(table.Health, null);
                }
                return;
            }
            catch (ConnectionFailure ex) when (!token.IsCancellationRequested) {
                // Only failures from the TCP connect callback prove that no request was sent.
                attempt.Error = "connect_failed";
                attempt.TimeoutStage = (ex.InnerException as StageTimeout)?.Message;
                node.State.Report(table.Health, attempt.Error);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
                if (HttpContext.RequestAborted.IsCancellationRequested) {
                    attempt.Error = "client_disconnected";
                }
                else {
                    attempt.Error = "request_timeout";
                    attempt.TimeoutStage = nameof(RequestTimeouts.RequestTotalSeconds);
                }
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or StageTimeout) {
                attempt.TimeoutStage = (ex as StageTimeout)?.Message;
                attempt.Error = attempt.TimeoutStage ?? ex.GetType().Name;
                if (!token.IsCancellationRequested) {
                    node.State.Report(table.Health, attempt.Error);
                }
                throw;
            }
            finally {
                attempt.TotalMs = Stopwatch.GetElapsedTime(attemptStart).TotalMilliseconds;
                node.State.End();
            }
        }
        log.TimeoutStage = log.Attempts.LastOrDefault()?.TimeoutStage;
        await FailAsync(log, 503, "no_healthy_upstream", "No healthy upstream available for this model.");
    }
}
