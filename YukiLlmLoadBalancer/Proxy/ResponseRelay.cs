using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Proxy;

public sealed class ResponseRelay(RequestLog log, AttemptLog attempt, LogCapture capture, long requestStart) {
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly long _start = Stopwatch.GetTimestamp();

    public async Task CopyAsync(HttpResponseMessage upstream, HttpResponse response, CancellationToken token) {
        response.StatusCode = (int)upstream.StatusCode;
        if (upstream.Headers.RetryAfter != null) {
            response.Headers.RetryAfter = upstream.Headers.RetryAfter.ToString();
        }
        using var first = Duration.Start(attempt.Limits.FirstContentSeconds, token);
        try {
            await using var input = await upstream.Content.ReadAsStreamAsync(token);
            if (string.Equals(upstream.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) {
                response.ContentType = "text/event-stream; charset=utf-8";
                response.Headers.CacheControl = "no-cache";
                response.Headers["X-Accel-Buffering"] = "no";
                using var timed = new EventStream(this, input, first.Token);
                await CopyEventsAsync(timed, response, token);
            }
            else {
                response.ContentType = "application/json; charset=utf-8";
                await CopyJsonAsync(input, response, upstream.IsSuccessStatusCode, first.Token, token);
            }
        }
        finally {
            if (token.IsCancellationRequested && attempt.FirstContentMs == null) {
                attempt.FirstContentMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            }
            attempt.ResponseBodyMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        }
    }

    private async ValueTask<int> ReadAsync(Stream input, Memory<byte> buffer, CancellationToken first, CancellationToken token) {
        var waiting = attempt.FirstContentMs == null;
        var start = Stopwatch.GetTimestamp();
        using var idle = waiting ? null : Duration.Start(attempt.Limits.StreamIdleSeconds, token);
        try {
            return await input.ReadAsync(buffer, idle?.Token ?? first);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            if (waiting) {
                attempt.FirstContentMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            }
            throw new StageTimeout(waiting ? nameof(UpstreamTimeouts.FirstContentSeconds) : nameof(UpstreamTimeouts.StreamIdleSeconds));
        }
        finally {
            if (!waiting) {
                attempt.MaxStreamIdleMs = Math.Max(attempt.MaxStreamIdleMs ?? 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }
    }

    private async Task CopyJsonAsync(Stream input, HttpResponse response, bool success, CancellationToken first, CancellationToken token) {
        using var buffer = new MemoryStream();
        var bytes = new byte[16384];
        int count;
        while ((count = await ReadAsync(input, bytes, first, token)) != 0) {
            attempt.FirstContentMs ??= Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            buffer.Write(bytes, 0, count);
        }
        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        if (success) {
            text = Rewrite(text);
        }
        capture.Append(text);
        await response.WriteAsync(text, token);
    }

    // Measure network reads, not ReadLineAsync: one SSE line can span many packets or be buffered already.
    private sealed class EventStream(ResponseRelay relay, Stream input, CancellationToken first) : Stream {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            relay.ReadAsync(input, buffer, first, token);
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task CopyEventsAsync(Stream input, HttpResponse response, CancellationToken token) {
        using var reader = new StreamReader(input, Encoding.UTF8);
        var fields = new StringBuilder();
        var data = new List<string>();
        while (true) {
            var line = await reader.ReadLineAsync(token);
            if (line is { Length: > 0 }) {
                if (line.StartsWith("data:", StringComparison.Ordinal)) {
                    data.Add(line[5..].TrimStart(' '));
                }
                else {
                    fields.Append(line).Append('\n');
                }
                continue;
            }
            var done = false;
            if (data.Count > 0) {
                var value = string.Join('\n', data);
                data.Clear();
                if (!string.IsNullOrWhiteSpace(value)) {
                    attempt.FirstContentMs ??= Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
                    done = value.Trim() == "[DONE]";
                    fields.Append("data: ").Append(done ? "[DONE]" : Rewrite(value)).Append('\n');
                }
            }
            if (fields.Length > 0) {
                var frame = fields.Append('\n').ToString();
                fields.Clear();
                capture.Append(frame);
                await response.WriteAsync(frame, token);
                await response.Body.FlushAsync(token);
            }
            if (done) {
                return;
            }
            if (line == null) {
                throw new EndOfStreamException("Upstream closed before [DONE].");
            }
        }
    }

    private string Rewrite(string json) {
        if (JsonNode.Parse(json) is not JsonObject root) {
            throw new JsonException("Expected an OpenAI response object.");
        }
        if (root.ContainsKey("model")) {
            root["model"] = log.Model;
        }
        if (root["usage"] is JsonObject usage) {
            if (usage["prompt_tokens"] is JsonValue prompt && prompt.TryGetValue<int>(out var p)) {
                log.PromptTokens = p;
            }
            if (usage["completion_tokens"] is JsonValue completion && completion.TryGetValue<int>(out var c)) {
                log.CompletionTokens = c;
            }
        }
        if (log.FirstTokenMs == null && root["choices"] is JsonArray choices &&
            choices.OfType<JsonObject>().Any(choice => choice["delta"] is JsonObject delta &&
                (HasText(delta["content"]) || HasText(delta["reasoning_content"]) || HasText(delta["reasoning"]) ||
                 delta["tool_calls"] is JsonArray { Count: > 0 }))) {
            log.FirstTokenMs = Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
        }
        if (root["error"] != null) {
            attempt.Error = "upstream_error";
        }
        return root.ToJsonString(WireJson);
    }

    private static bool HasText(JsonNode? value) => value is JsonValue text && text.ToString().Length > 0;
}
