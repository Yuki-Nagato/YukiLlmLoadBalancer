using System.Diagnostics;
using System.Globalization;

namespace YukiLlmLoadBalancer;

/// <summary>One row of the RequestLog table. The property names are the column names.</summary>
public sealed class RequestLog {
    private readonly long _start = Stopwatch.GetTimestamp();

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string StartedAt { get; init; } = FormatTime(DateTime.UtcNow);
    public string ClientIp { get; init; } = "";
    public int ClientPort { get; init; }
    public string? Model { get; set; }
    public string? Upstream { get; set; }
    public bool IsStream { get; set; }
    public int Status { get; set; }
    public string? Error { get; set; }
    public string? FinishReason { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public double? DownstreamRequestBodyMs { get; set; }
    public double? ProxyConnectMs { get; set; }
    public double? ProxyTunnelMs { get; set; }
    public double? UpstreamConnectMs { get; set; }
    public double? UpstreamTlsMs { get; set; }
    public double? UpstreamRequestMs { get; set; }
    public double? UpstreamResponseHeadersMs { get; set; }
    public double? UpstreamFirstContentMs { get; set; }
    public double? UpstreamStreamIdleMs { get; set; }
    public double? DownstreamResponseMs { get; set; }
    public double? FirstTokenMs { get; set; }
    public double TotalMs { get; set; }
    public string? FailedAttempts { get; set; }
    public string? Headers { get; init; }
    public string? Request { get; set; }
    public string? Response { get; set; }

    public double ElapsedMs() => Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

    /// <summary>Times are stored as UTC text, for example 2026-12-26T15:32:59.917Z, which sorts correctly.</summary>
    public static string FormatTime(DateTime time) => time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
