using System.Text.Json;
using System.Text.Json.Nodes;

namespace YukiLlmLoadBalancer;

/// <summary>Handles POST /v1/chat/completions: chooses an upstream, forwards the request and logs what happened.</summary>
public sealed class ChatEndpoint(Router router, RequestLogStore store, ILogger<ChatEndpoint> logger) {
    public async Task HandleAsync(HttpContext http) {
        var ip = http.Connection.RemoteIpAddress;
        var log = new RequestLog {
            ClientIp = (ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip)?.ToString() ?? "",
            ClientPort = http.Connection.RemotePort,
            Headers = string.Join('\n', http.Request.Headers.SelectMany(header => header.Value, (header, value) => $"{header.Key}: {value}"))
        };
        http.Response.Headers["X-Request-Id"] = log.Id;
        // Runs after the client has received everything, so storing the log never delays a response
        http.Response.OnCompleted(() => {
            store.Add(log);
            return Task.CompletedTask;
        });
        try {
            await ForwardAsync(http, log, router.Current);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) {
            log.Status = 499;
            log.Error = "client disconnected";
        }
        catch (Exception ex) {
            if (ex is not ApiException error) {
                logger.LogError(ex, "{Id} failed unexpectedly", log.Id);
                error = new ApiException(500, "internal_error", "The gateway failed to process the request.");
            }
            log.Error ??= error.Message;
            if (http.Response.HasStarted) {
                // Breaking the connection is the only way left to tell the client that the answer is incomplete
                http.Abort();
            }
            else {
                log.Status = error.Status;
                await error.Result.ExecuteAsync(http);
            }
        }
        log.TotalMs = log.ElapsedMs();
        logger.LogInformation("{Id} {ClientIp}:{ClientPort} {Model} -> {Upstream}: {Status} in {TotalMs:F0}ms, {Result}", log.Id, log.ClientIp, log.ClientPort, log.Model, log.Upstream ?? "none", log.Status, log.TotalMs, log.Error ?? "ok");
    }

    private async Task ForwardAsync(HttpContext http, RequestLog log, RoutingTable table) {
        var request = await ReadRequestAsync(http, log, table.Options.Timeouts);
        if (!table.Models.TryGetValue(log.Model!, out var upstreams)) {
            throw new ApiException(404, "model_not_found", $"The model '{log.Model}' does not exist.");
        }
        var client = $"{log.ClientIp}\n{http.Request.Headers["X-Forwarded-For"]}\n{http.Request.Headers.Authorization}\n{log.Model}";
        foreach (var upstream in Router.Rank(upstreams.Where(upstream => !upstream.IsCooling), client)) {
            if (await TryUpstreamAsync(http, log, request, upstream, table.Options.Timeouts)) {
                return;
            }
        }
        throw new ApiException(503, "no_upstream_available", $"No upstream is available for the model '{log.Model}'.");
    }

    private static async Task<JsonObject> ReadRequestAsync(HttpContext http, RequestLog log, TimeoutOptions timeouts) {
        using var clock = new PhaseClock(timeouts, http.RequestAborted);
        try {
            clock.Enter(Phase.DownstreamRequestBody);
            using var reader = new StreamReader(http.Request.Body);
            log.Request = await reader.ReadToEndAsync(clock.Token);
        }
        catch (OperationCanceledException) when (clock.TimedOut) {
            throw new ApiException(408, "timeout", $"timeout in {clock.LastPhase!.Name}");
        }
        catch (BadHttpRequestException ex) {
            throw new ApiException(ex.StatusCode, "invalid_request", ex.Message);
        }
        finally {
            clock.Stop();
            clock.SaveTo(log);
        }
        try {
            if (JsonNode.Parse(log.Request) is JsonObject request && (string?)request["model"] is { } model) {
                log.Request = request.ToJsonString(Json.PlainText);
                log.Model = model;
                log.IsStream = request["stream"]?.GetValueKind() == JsonValueKind.True;
                return request;
            }
        }
        catch (Exception ex) when (Json.IsError(ex)) {
            throw new ApiException(400, "invalid_json", $"The request body cannot be processed: {ex.Message}");
        }
        throw new ApiException(400, "invalid_json", "The request body must be a JSON object that contains a model name.");
    }

    /// <summary>Returns false if the upstream could not be reached. Nothing has been sent then, so the next one can be tried.</summary>
    private async Task<bool> TryUpstreamAsync(HttpContext http, RequestLog log, JsonObject request, Upstream upstream, TimeoutOptions timeouts) {
        logger.LogDebug("{Id} is sent to {Upstream}", log.Id, upstream.Options.Id);
        using var clock = new PhaseClock(timeouts, http.RequestAborted);
        request["model"] = upstream.Options.ModelId;
        upstream.Begin();
        try {
            using var response = await upstream.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request, Json.PlainText), clock);
            var status = await AnswerRelay.CopyAsync(response, http.Response, log, clock);
            // The remaining 4xx errors are caused by the request itself
            if (status is 401 or 403 or 429 or >= 500) {
                CoolDown(upstream, log, log.Error!);
            }
            logger.LogDebug("{Id} was answered by {Upstream}: {Phases}", log.Id, upstream.Options.Id, clock);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException) {
            clock.Stop();
            if (!clock.TimedOut && http.RequestAborted.IsCancellationRequested) {
                throw new OperationCanceledException(http.RequestAborted);
            }
            var phase = clock.LastPhase?.Name;
            var reason = clock.TimedOut ? $"timeout in {phase}" : $"{phase}: {ex.GetBaseException().Message}";
            if (clock.LastPhase != Phase.DownstreamResponse) {
                CoolDown(upstream, log, reason);
            }
            if (!clock.SendingStarted) {
                log.FailedAttempts += $"{upstream.Options.Id}: {reason}; {clock}\n";
                return false;
            }
            log.Error = reason;
            throw clock.TimedOut ? new ApiException(504, "timeout", reason) : new ApiException(502, "upstream_error", "The upstream did not answer completely.");
        }
        finally {
            clock.Stop();
            upstream.End();
            if (clock.SendingStarted) {
                log.Upstream = upstream.Options.Id;
                clock.SaveTo(log);
            }
        }
    }

    private void CoolDown(Upstream upstream, RequestLog log, string reason) {
        upstream.CoolDown(reason);
        logger.LogWarning("{Id} {Upstream} is cooling down for the model {Model}: {Reason}", log.Id, upstream.Options.Id, log.Model, reason);
    }
}
