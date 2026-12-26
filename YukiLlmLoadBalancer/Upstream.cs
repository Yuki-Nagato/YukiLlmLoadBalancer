using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace YukiLlmLoadBalancer;

public sealed record UpstreamFailure(string Reason, DateTime Time, DateTime CooldownEnd);

/// <summary>One server that can answer requests for a model, with its connections and current state.</summary>
public sealed class Upstream {
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly bool _usesTunnel;
    private readonly TimeSpan _cooldown;
    private int _active;

    // The runtime keeps every listener alive, so one instance created here is enough
    static Upstream() => _ = new TlsStartListener();

    public Upstream(UpstreamOptions options, double? cooldownSeconds) {
        Options = options;
        _cooldown = GatewayOptions.Limit(cooldownSeconds);
        _endpoint = new Uri(options.BaseUrl!.AbsoluteUri.TrimEnd('/') + "/chat/completions");
        // An HTTP proxy forwards plain HTTP requests itself. In all other cases the proxy only opens a tunnel.
        _usesTunnel = options.Proxy != null && (_endpoint.Scheme == "https" || options.Proxy.Scheme == "socks5");
        _client = new HttpClient(new SocketsHttpHandler {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = options.Proxy != null,
            Proxy = CreateProxy(options.Proxy),
            // A request fails if it is sent at the moment the server closes an idle connection, so the gateway has to be the first to close it.
            // Inference servers based on uvicorn wait for 5 seconds. HTTPS usually ends at a reverse proxy, which waits for at least a minute.
            // HttpClient cleans up periodically and can be late by a quarter of this time, or by one second if that is more.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(_endpoint.Scheme == "https" ? 45 : 3),
            ConnectCallback = ConnectAsync
        }) { Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrEmpty(options.ApiKey)) {
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    public UpstreamOptions Options { get; }
    public int Active => _active;
    public UpstreamFailure? LastFailure { get; private set; }
    public bool IsCooling => DateTime.UtcNow < LastFailure?.CooldownEnd;

    public void Begin() => Interlocked.Increment(ref _active);
    public void End() => Interlocked.Decrement(ref _active);

    public void CoolDown(string reason) {
        var now = DateTime.UtcNow;
        LastFailure = new UpstreamFailure(reason, now, _cooldown == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : now + _cooldown);
    }

    /// <summary>Sends a request and returns as soon as the response headers have arrived.</summary>
    public async Task<HttpResponseMessage> SendAsync(byte[] body, PhaseClock clock) {
        PhaseClock.Current = clock;
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = new TimedContent(body, clock) };
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, clock.Token);
    }

    private static WebProxy? CreateProxy(Uri? url) {
        if (url == null) {
            return null;
        }
        var proxy = new WebProxy(url);
        if (url.UserInfo.Split(':', 2) is [var user, var password]) {
            proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(user), Uri.UnescapeDataString(password));
        }
        return proxy;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token) {
        var clock = PhaseClock.Current;
        clock?.EnterWhileConnecting(Options.Proxy == null ? Phase.UpstreamConnect : Phase.ProxyConnect);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try {
            await socket.ConnectAsync(context.DnsEndPoint, token);
            if (_usesTunnel) {
                clock?.EnterWhileConnecting(Phase.ProxyTunnel);
            }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>HttpClient has no callback for the start of a TLS handshake, but the runtime reports it as an event.</summary>
    private sealed class TlsStartListener : EventListener {
        protected override void OnEventSourceCreated(EventSource source) {
            if (source.Name == "System.Net.Security") {
                EnableEvents(source, EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs data) {
            if (data.EventName == "HandshakeStart") {
                PhaseClock.Current?.EnterWhileConnecting(Phase.UpstreamTls);
            }
        }
    }

    /// <summary>A request body that tells the clock when sending starts and ends.</summary>
    private sealed class TimedContent : HttpContent {
        private readonly byte[] _body;
        private readonly PhaseClock _clock;

        public TimedContent(byte[] body, PhaseClock clock) {
            _body = body;
            _clock = clock;
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override bool TryComputeLength(out long length) {
            length = _body.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) {
            _clock.Enter(Phase.UpstreamRequest);
            // The operating system can accept one huge write at once, which would hide that the upstream has stopped reading
            foreach (var part in _body.Chunk(65536)) {
                await stream.WriteAsync(part, token);
            }
            await stream.FlushAsync(token);
            _clock.Enter(Phase.UpstreamResponseHeaders);
        }
    }
}
