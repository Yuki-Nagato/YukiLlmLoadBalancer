using System.Diagnostics;

namespace YukiLlmLoadBalancer;

/// <summary>A step of a request. Each one has a timeout setting named (Name)Seconds and a log column named (Name)Ms.</summary>
public sealed record Phase(string Name, Func<TimeoutOptions, double?> Limit, Action<RequestLog, double> Save) {
    public static readonly Phase DownstreamRequestBody = new("DownstreamRequestBody", limits => limits.DownstreamRequestBodySeconds, (log, ms) => log.DownstreamRequestBodyMs = ms);
    public static readonly Phase ProxyConnect = new("ProxyConnect", limits => limits.ProxyConnectSeconds, (log, ms) => log.ProxyConnectMs = ms);
    public static readonly Phase ProxyTunnel = new("ProxyTunnel", limits => limits.ProxyTunnelSeconds, (log, ms) => log.ProxyTunnelMs = ms);
    public static readonly Phase UpstreamConnect = new("UpstreamConnect", limits => limits.UpstreamConnectSeconds, (log, ms) => log.UpstreamConnectMs = ms);
    public static readonly Phase UpstreamTls = new("UpstreamTls", limits => limits.UpstreamTlsSeconds, (log, ms) => log.UpstreamTlsMs = ms);
    public static readonly Phase UpstreamRequest = new("UpstreamRequest", limits => limits.UpstreamRequestSeconds, (log, ms) => log.UpstreamRequestMs = ms);
    public static readonly Phase UpstreamResponseHeaders = new("UpstreamResponseHeaders", limits => limits.UpstreamResponseHeadersSeconds, (log, ms) => log.UpstreamResponseHeadersMs = ms);
    public static readonly Phase UpstreamFirstContent = new("UpstreamFirstContent", limits => limits.UpstreamFirstContentSeconds, (log, ms) => log.UpstreamFirstContentMs = ms);
    public static readonly Phase UpstreamStreamIdle = new("UpstreamStreamIdle", limits => limits.UpstreamStreamIdleSeconds, (log, ms) => log.UpstreamStreamIdleMs = ms);
    public static readonly Phase DownstreamResponse = new("DownstreamResponse", limits => limits.DownstreamResponseSeconds, (log, ms) => log.DownstreamResponseMs = ms);
}

/// <summary>Measures the phases of one attempt and cancels <see cref="Token"/> when a phase exceeds its limit. Only one phase runs at a time, so a single timer is enough.</summary>
public sealed class PhaseClock : IDisposable {
    private static readonly AsyncLocal<PhaseClock?> Ambient = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<Phase, double> _elapsed = [];
    private readonly TimeoutOptions _limits;
    private readonly CancellationTokenSource _timer = new();
    private readonly CancellationTokenSource _timerOrClient;
    private long _start; // Zero while no phase is running

    public PhaseClock(TimeoutOptions limits, CancellationToken clientLeft) {
        _limits = limits;
        _timerOrClient = CancellationTokenSource.CreateLinkedTokenSource(_timer.Token, clientLeft);
    }

    /// <summary>The clock of the request that is opening a connection. HttpClient does not pass the request on while it sets up a proxy tunnel.</summary>
    public static PhaseClock? Current {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }

    public CancellationToken Token => _timerOrClient.Token;
    public bool TimedOut => _timer.IsCancellationRequested;

    /// <summary>The phase that is running, or the last one that did.</summary>
    public Phase? LastPhase { get; private set; }

    /// <summary>Until sending has started it is safe to try another upstream.</summary>
    public bool SendingStarted { get; private set; }

    public void Enter(Phase phase) {
        lock (_lock) {
            Stop();
            Token.ThrowIfCancellationRequested();
            LastPhase = phase;
            SendingStarted |= phase == Phase.UpstreamRequest;
            _start = Stopwatch.GetTimestamp();
            _timer.CancelAfter(GatewayOptions.Limit(phase.Limit(_limits)));
        }
    }

    /// <summary>Connections are opened in the background, so this is ignored once the request has been sent over another one.</summary>
    public void EnterWhileConnecting(Phase phase) {
        lock (_lock) {
            if (!SendingStarted) {
                Enter(phase);
            }
        }
    }

    /// <summary>Ends the running phase. A phase that runs repeatedly, such as waiting for the next event, keeps its longest time.</summary>
    public void Stop() {
        lock (_lock) {
            if (_start == 0) {
                return;
            }
            _timer.CancelAfter(Timeout.InfiniteTimeSpan);
            _elapsed[LastPhase!] = Math.Max(_elapsed.GetValueOrDefault(LastPhase!), Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
            _start = 0;
        }
    }

    public void SaveTo(RequestLog log) {
        foreach (var (phase, milliseconds) in _elapsed) {
            phase.Save(log, milliseconds);
        }
    }

    public override string ToString() => string.Join(", ", _elapsed.Select(entry => $"{entry.Key.Name}={entry.Value:F0}ms"));

    public void Dispose() {
        _timerOrClient.Dispose();
        _timer.Dispose();
    }
}
