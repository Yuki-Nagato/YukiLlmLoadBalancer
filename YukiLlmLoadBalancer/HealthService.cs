using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace YukiLlmLoadBalancer;

public enum HealthStatus { Unknown, Healthy, Unhealthy, Recovering }

public sealed class UpstreamState {
    private readonly Lock _lock = new();
    private int _failures, _probeFailures, _recoveries, _active;
    private DateTimeOffset _backoffUntil;
    private volatile HealthStatus _status;
    public HealthStatus Status => _status;
    public bool Available => Status == HealthStatus.Healthy;
    public int Active => Volatile.Read(ref _active);
    public int Failures => Math.Max(_failures, _probeFailures);
    public string? LastError { get; private set; }
    public ProbeResult? LastProbe { get; private set; }

    public void Begin() => Interlocked.Increment(ref _active);
    public void End() => Interlocked.Decrement(ref _active);

    public void Probe(HealthOptions options, ProbeResult probe) {
        lock (_lock) {
            LastProbe = probe;
            if (probe.Error != null) {
                LastError = probe.Error;
                _recoveries = 0;
                if (++_probeFailures >= options.FailureThreshold || !Available) {
                    _status = HealthStatus.Unhealthy;
                }
                return;
            }
            _probeFailures = 0;
            if (Available || DateTimeOffset.UtcNow < _backoffUntil) {
                return;
            }
            if (_status == HealthStatus.Unknown || ++_recoveries >= options.RecoveryThreshold) {
                _failures = _recoveries = 0;
                _status = HealthStatus.Healthy;
            }
            else {
                _status = HealthStatus.Recovering;
            }
        }
    }

    public void Report(HealthOptions options, string? failure, HttpStatusCode? status = null, DateTimeOffset? retryAt = null) {
        lock (_lock) {
            if (failure == null) {
                _failures = 0;
                return;
            }
            LastError = failure;
            _recoveries = 0;
            if (retryAt > _backoffUntil) {
                _backoffUntil = retryAt.Value;
            }
            if (++_failures >= options.FailureThreshold ||
                status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) {
                _status = HealthStatus.Unhealthy;
            }
        }
    }
}

public sealed record ProbeResult(DateTimeOffset At, double ElapsedMs, string? Error);

public sealed class HealthService(IConfiguration config, HttpClient client, ILogger<HealthService> logger) : BackgroundService {
    private volatile RoutingTable _current = new(config);
    public RoutingTable Current => _current;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        while (!stoppingToken.IsCancellationRequested) {
            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var registration = config.GetReloadToken().RegisterChangeCallback(_ => cycle.Cancel(), null);
            try {
                _current = new RoutingTable(config, Current);
            }
            catch (InvalidOperationException ex) {
                logger.LogError(ex, "Invalid gateway configuration. Keeping the last valid routing table.");
            }
            var table = Current;
            try {
                var probes = table.Models.Values.SelectMany(nodes => nodes)
                    .Select(node => WatchAsync(node, table.Health, cycle.Token));
                await Task.WhenAll(probes.Append(Task.Delay(Timeout.Infinite, cycle.Token)));
            }
            catch (OperationCanceledException) when (cycle.IsCancellationRequested) {
                // Reload or shutdown cancels all outstanding probes, including infinite waits.
            }
        }
    }

    private async Task WatchAsync(Upstream node, HealthOptions options, CancellationToken token) {
        while (!token.IsCancellationRequested) {
            var start = Stopwatch.GetTimestamp();
            string? error = null;
            using (var timeout = Duration.Start(options.TimeoutSeconds, token)) {
                try {
                    using var request = node.CreateRequest(HttpMethod.Get, "models");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (!response.IsSuccessStatusCode) {
                        error = $"HTTP {(int)response.StatusCode}";
                    }
                    else if (options.VerifyModelId) {
                        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(timeout.Token);
                        if (json == null || json.RootElement.ValueKind != JsonValueKind.Object ||
                            !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                            !data.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == node.ModelId)) {
                            error = "Model not advertised";
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                    error = "HealthCheck.TimeoutSeconds";
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException) {
                    error = ex.GetType().Name;
                }
            }
            token.ThrowIfCancellationRequested();
            node.State.Probe(options, new(DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(start).TotalMilliseconds, error));
            await Task.Delay(Duration.Delay(options.IntervalSeconds), token);
        }
    }
}
