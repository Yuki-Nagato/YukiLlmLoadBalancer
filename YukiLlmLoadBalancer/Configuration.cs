namespace YukiLlmLoadBalancer;

public static class Duration {
    public static TimeSpan Delay(double? seconds) {
        if (seconds is null or <= 0) {
            return Timeout.InfiniteTimeSpan;
        }
        if (!double.IsFinite(seconds.Value) || seconds > (uint.MaxValue - 1) / 1000d) {
            throw new InvalidOperationException($"Invalid timer duration: {seconds} seconds.");
        }
        return TimeSpan.FromMilliseconds(Math.Ceiling(seconds.Value * 1000));
    }

    public static CancellationTokenSource Start(double? seconds, CancellationToken parent) {
        var timer = CancellationTokenSource.CreateLinkedTokenSource(parent);
        timer.CancelAfter(Delay(seconds));
        return timer;
    }
}

public record UpstreamTimeouts {
    public double? ConnectSeconds { get; set; } = 5;
    public double? ResponseHeadersSeconds { get; set; } = 120;
    public double? FirstContentSeconds { get; set; } = 120;
    public double? StreamIdleSeconds { get; set; } = 60;

    public void Validate() {
        Duration.Delay(ConnectSeconds);
        Duration.Delay(ResponseHeadersSeconds);
        Duration.Delay(FirstContentSeconds);
        Duration.Delay(StreamIdleSeconds);
    }
}

public sealed record RequestTimeouts : UpstreamTimeouts {
    public double? RequestBodySeconds { get; set; } = 60;
    public double? RequestTotalSeconds { get; set; } = 1800;
}

public sealed record HealthOptions {
    public double? IntervalSeconds { get; set; } = 10;
    public double? TimeoutSeconds { get; set; } = 5;
    public int FailureThreshold { get; set; } = 3;
    public int RecoveryThreshold { get; set; } = 2;
    public bool VerifyModelId { get; set; } = true;
}

public sealed class LogOptions {
    public bool Enabled { get; set; } = true;
    public string DatabasePath { get; set; } = "data/requests.db";
    public double? RetentionSeconds { get; set; } = 2592000;
    public double? CleanupIntervalSeconds { get; set; } = 3600;
    public int QueueCapacity { get; set; } = 256;
    public int MaxBodyChars { get; set; } = 262144;
    public bool RecordRequestHeaders { get; set; } = true;
    public bool RecordRequestBody { get; set; } = true;
    public bool RecordResponseBody { get; set; }
}
