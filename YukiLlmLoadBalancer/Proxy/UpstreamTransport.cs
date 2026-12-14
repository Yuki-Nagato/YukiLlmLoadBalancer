using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Proxy;

public sealed class StageTimeout(string stage) : TimeoutException(stage);

public sealed class ConnectionFailure(Exception cause) : IOException("Unable to connect to upstream.", cause);

public static class UpstreamTransport {
    private static readonly HttpRequestOptionsKey<AttemptLog> Attempt = new("LlmAttempt");

    public static HttpClient CreateClient() => new(new SocketsHttpHandler {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = ConnectAsync
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token) {
        context.InitialRequestMessage.Options.TryGetValue(Attempt, out var attempt);
        using var timer = Duration.Start(attempt?.Limits.ConnectSeconds, token);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        NetworkStream? stream = null;
        var start = Stopwatch.GetTimestamp();
        try {
            await socket.ConnectAsync(context.DnsEndPoint, timer.Token);
            stream = new NetworkStream(socket, ownsSocket: true);
            return stream;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            throw new ConnectionFailure(new StageTimeout(nameof(UpstreamTimeouts.ConnectSeconds)));
        }
        catch (SocketException ex) {
            throw new ConnectionFailure(ex);
        }
        finally {
            if (stream == null) {
                socket.Dispose();
            }
            if (attempt != null) {
                attempt.ConnectMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Upstream node, byte[] body,
        AttemptLog attempt, CancellationToken token) {
        using var request = node.CreateRequest(HttpMethod.Post, "chat/completions");
        request.Options.Set(Attempt, attempt);
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
        long sent = 0;
        request.Content = new TimedContent(body, () => {
            sent = Stopwatch.GetTimestamp();
            headers.CancelAfter(Duration.Delay(node.Timeouts.ResponseHeadersSeconds));
        });
        request.Content.Headers.ContentType = new("application/json");
        try {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && headers.IsCancellationRequested) {
            throw new StageTimeout(nameof(UpstreamTimeouts.ResponseHeadersSeconds));
        }
        catch (HttpRequestException ex) when (sent == 0 && ex.InnerException is ConnectionFailure failure) {
            throw new ConnectionFailure(failure.InnerException ?? failure);
        }
        finally {
            if (sent != 0) {
                attempt.ResponseHeadersMs = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
            }
        }
    }

    // Start the header deadline only after the request has been flushed, not during connection setup.
    private sealed class TimedContent(byte[] bytes, Action onSent) : HttpContent {
        protected override bool TryComputeLength(out long length) {
            length = bytes.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) {
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);
            onSent();
        }
    }
}
