using System.Text;
using System.Text.Json.Nodes;

namespace YukiLlmLoadBalancer;

/// <summary>Passes the answer of an upstream on to the client and records it in the log.</summary>
public static class AnswerRelay {
    /// <summary>Returns the status of the answer. Some upstreams send 200 and only report a failure in the body, so it can differ from the status the client gets.</summary>
    public static async Task<int> CopyAsync(HttpResponseMessage upstream, HttpResponse response, RequestLog log, PhaseClock clock) {
        clock.Enter(Phase.UpstreamFirstContent);
        var contentType = upstream.Content.Headers.ContentType;
        response.StatusCode = log.Status = (int)upstream.StatusCode;
        response.ContentType = contentType?.ToString();
        response.Headers.RetryAfter = upstream.Headers.RetryAfter?.ToString();
        await using var input = await upstream.Content.ReadAsStreamAsync(clock.Token);
        var isStream = contentType?.MediaType == "text/event-stream";
        var answer = isStream ? await CopyStreamAsync(input, response, log, clock) : await CopyWholeAsync(input, response, log, clock);
        clock.Stop();

        var usage = answer?["usage"] as JsonObject;
        log.PromptTokens = ToNumber(usage?["prompt_tokens"]);
        log.CompletionTokens = ToNumber(usage?["completion_tokens"]);
        log.FinishReason = FinishReason(answer);
        var error = answer?["error"];
        if (upstream.IsSuccessStatusCode && error == null) {
            return log.Status;
        }
        var details = error as JsonObject;
        var status = upstream.IsSuccessStatusCode ? ToNumber(details?["code"]) ?? 500 : log.Status;
        var message = details == null ? error : details["message"];
        log.Error = $"upstream error {status}" + (message == null ? "" : $": {message}");
        return status;
    }

    private static async Task<JsonObject?> CopyWholeAsync(Stream input, HttpResponse response, RequestLog log, PhaseClock clock) {
        using var body = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, clock.Token)) > 0) {
            body.Write(buffer, 0, count);
            clock.Enter(Phase.UpstreamStreamIdle);
        }
        var (text, answer) = ReplaceModel(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length), log.Model);
        log.Response = text;
        clock.Enter(Phase.DownstreamResponse);
        await response.WriteAsync(text, clock.Token);
        return answer;
    }

    private static async Task<JsonObject?> CopyStreamAsync(Stream input, HttpResponse response, RequestLog log, PhaseClock clock) {
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no"; // Makes nginx pass events on immediately
        using var reader = new StreamReader(input);
        var collected = new StreamedAnswer();
        var lines = new StringBuilder();
        var hasContent = false;
        var isDone = false;
        try {
            string? line;
            do {
                line = await reader.ReadLineAsync(clock.Token);
                if (line?.StartsWith("data:", StringComparison.Ordinal) == true) {
                    hasContent = true;
                    var (data, chunk) = ReplaceModel(line[5..].Trim(), log.Model);
                    line = $"data: {data}";
                    isDone = data == "[DONE]";
                    if (chunk != null) {
                        collected.Add(chunk);
                        log.FirstTokenMs ??= collected.HasText ? log.ElapsedMs() : null;
                    }
                }
                if (!string.IsNullOrEmpty(line)) {
                    lines.Append(line).Append('\n');
                }
                // An empty line ends an event
                if (lines.Length > 0 && (string.IsNullOrEmpty(line) || isDone)) {
                    // Comments that only keep the connection alive are not content, so the timer for the first content keeps running
                    if (hasContent) {
                        clock.Enter(Phase.DownstreamResponse);
                    }
                    await response.WriteAsync(lines.Append('\n').ToString(), clock.Token);
                    lines.Clear();
                    if (hasContent) {
                        clock.Enter(Phase.UpstreamStreamIdle);
                    }
                }
            } while (line != null && !isDone);
        }
        finally {
            // A broken stream is logged as far as it came
            log.Response = collected.ToJson().ToJsonString(Json.PlainText);
        }
        var answer = collected.ToJson();
        if (!isDone && FinishReason(answer) == null && answer["error"] == null) {
            throw new IOException("the stream ended early");
        }
        return answer;
    }

    /// <summary>Restores the model name the client asked for. Anything that is not a JSON object is returned unchanged.</summary>
    private static (string Text, JsonObject? Json) ReplaceModel(string text, string? model) {
        try {
            if (JsonNode.Parse(text) is JsonObject json) {
                if (json.ContainsKey("model")) {
                    json["model"] = model;
                }
                return (json.ToJsonString(Json.PlainText), json);
            }
        }
        catch (Exception ex) when (Json.IsError(ex)) {
            // Not JSON, for example the error page of a reverse proxy
        }
        return (text, null);
    }

    private static string? FinishReason(JsonObject? answer) => ((answer?["choices"] as JsonArray)?.FirstOrDefault() as JsonObject)?["finish_reason"]?.ToString();

    private static int? ToNumber(JsonNode? node) => node is JsonValue value && value.TryGetValue(out int number) ? number : null;
}
