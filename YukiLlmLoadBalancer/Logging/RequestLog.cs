using System.Text;
using System.Text.Json.Serialization;

namespace YukiLlmLoadBalancer.Logging;

public sealed class RequestLog {
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string Path { get; init; } = "";
    public string ClientIp { get; init; } = "";
    public int ClientPort { get; init; }
    public string? Model { get; set; }
    public string? UpstreamId { get; set; }
    public bool IsStream { get; set; }
    public int Status { get; set; }
    public string? Error { get; set; }
    public string? TimeoutStage { get; set; }
    public bool Success => Status is >= 200 and < 300 && Error == null;
    public double? RequestBodySeconds { get; init; }
    public double? RequestTotalSeconds { get; init; }
    public double? RequestBodyMs { get; set; }
    public double RequestTotalMs { get; set; }
    public double? FirstTokenMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int RetryCount { get; set; }
    [JsonIgnore] public List<AttemptLog> Attempts { get; } = [];
    [JsonIgnore] public string? RequestHeaders { get; set; }
    [JsonIgnore] public string? RequestBody { get; set; }
    [JsonIgnore] public string? ResponseBody { get; set; }

    public static RequestLog Create(HttpContext context, RequestTimeouts limits) {
        var ip = context.Connection.RemoteIpAddress;
        return new RequestLog {
            Path = context.Request.Path.Value ?? "",
            ClientIp = (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString() ?? "",
            ClientPort = context.Connection.RemotePort,
            RequestBodySeconds = limits.RequestBodySeconds,
            RequestTotalSeconds = limits.RequestTotalSeconds
        };
    }
}

public sealed class AttemptLog(string upstreamId, string modelId, UpstreamTimeouts limits) {
    public string UpstreamId { get; } = upstreamId;
    public string ModelId { get; } = modelId;
    public UpstreamTimeouts Limits { get; } = limits;
    public int? Status { get; set; }
    public string? Error { get; set; }
    public string? TimeoutStage { get; set; }
    public double? ConnectMs { get; set; }
    public double? ResponseHeadersMs { get; set; }
    public double? FirstContentMs { get; set; }
    public double? MaxStreamIdleMs { get; set; }
    public double? ResponseBodyMs { get; set; }
    public double TotalMs { get; set; }
}

public sealed class LogCapture(LogOptions options) {
    private readonly StringBuilder _response = new();

    // Kestrel rejects CR/LF in header values, so one "Name: Value" line per value is lossless.
    public string? Headers(IHeaderDictionary headers) => options is { Enabled: true, RecordRequestHeaders: true }
        ? string.Join('\n', headers.SelectMany(header => header.Value, (header, value) => $"{header.Key}: {value}"))
        : null;

    public string? Request(string body) => options is { Enabled: true, RecordRequestBody: true }
        ? Truncate(body, options.MaxBodyChars) : null;

    public void Append(string text) {
        if (options is { Enabled: true, RecordResponseBody: true } && _response.Length <= options.MaxBodyChars) {
            _response.Append(text, 0, Math.Min(text.Length, options.MaxBodyChars - _response.Length + 1));
        }
    }

    public string? Response => _response.Length == 0 ? null : Truncate(_response.ToString(), options.MaxBodyChars);

    private static string Truncate(string text, int limit) =>
        text.Length <= limit ? text : text[..limit] + "\n[truncated]";
}
