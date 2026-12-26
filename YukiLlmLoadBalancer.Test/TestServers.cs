using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace YukiLlmLoadBalancer.Test;

/// <summary>A gateway with its own folder, which is deleted afterwards.</summary>
internal sealed class TestGateway : IAsyncDisposable {
    private readonly WebApplication _app;
    private readonly string _folder;

    private TestGateway(WebApplication app, string folder) {
        _app = app;
        _folder = folder;
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };
    }

    public HttpClient Client { get; }
    public RequestLogStore Logs => _app.Services.GetRequiredService<RequestLogStore>();
    public RoutingTable Routes => _app.Services.GetRequiredService<Router>().Current;

    public static async Task<TestGateway> StartAsync(object options) {
        var folder = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"gateway-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "appsettings.json"), JsonSerializer.Serialize(new { LoadBalancer = options }));
        var app = Program.Build(["--urls=http://127.0.0.1:0", $"--contentRoot={folder}"]);
        await app.StartAsync();
        return new TestGateway(app, folder);
    }

    /// <summary>A model named "public" with the given upstreams.</summary>
    public static object[] Model(params object[] upstreams) => [new { Name = "public", Upstreams = upstreams }];

    public static object Upstream(string id, string url, string? proxy = null) => new { Id = id, BaseUrl = url + "/v1", ApiKey = "upstream-key", ModelId = "internal", Proxy = proxy };

    public static object ChatRequest(bool stream = false, string model = "public", string content = "Hello 你好") => new { model, stream, messages = new[] { new { role = "user", content } } };

    public Task<HttpResponseMessage> ChatAsync(object? request = null, string authorization = "Bearer client-key", CancellationToken token = default) {
        var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = JsonContent.Create(request ?? ChatRequest()) };
        message.Headers.TryAddWithoutValidation("Authorization", authorization);
        return Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
    }

    public Task WriteConfigurationAsync(string json) => File.WriteAllTextAsync(Path.Combine(_folder, "appsettings.json"), json);

    /// <summary>Logs are written after the response, so they have to be waited for.</summary>
    public async Task<RequestLog> LogOfAsync(HttpResponseMessage response) {
        var id = response.Headers.GetValues("X-Request-Id").Single();
        await WaitForAsync(() => Logs.Find(id) != null);
        return Logs.Find(id)!;
    }

    public static async Task WaitForAsync(Func<bool> condition) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) {
            await Task.Delay(20, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync() {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }
}

/// <summary>An inference server, or an HTTP proxy, that answers every request with the given handler.</summary>
internal sealed class MockServer : IAsyncDisposable {
    private readonly WebApplication _app;

    private MockServer(WebApplication app) => _app = app;

    public string Url => _app.Urls.Single();
    public ConcurrentQueue<(string Url, string Authorization, JsonObject Body)> Requests { get; } = [];

    public static async Task<MockServer> StartAsync(RequestDelegate answer) {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = TestContext.CurrentContext.WorkDirectory });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var server = new MockServer(builder.Build());
        server._app.Run(async http => {
            var body = await JsonNode.ParseAsync(http.Request.Body);
            server.Requests.Enqueue(($"{http.Request.Scheme}://{http.Request.Host}{http.Request.Path}", http.Request.Headers.Authorization.ToString(), body!.AsObject()));
            await answer(http);
        });
        await server._app.StartAsync();
        return server;
    }

    public static Task<MockServer> AnsweringAsync(int status, object body) => StartAsync(http => {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(body);
    });

    public async ValueTask DisposeAsync() {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Accepts connections but never reads or writes anything.</summary>
internal sealed class SilentServer : IDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public SilentServer() => _listener.Start();

    public string Address => _listener.LocalEndpoint.ToString()!;

    public void Dispose() => _listener.Dispose();
}

/// <summary>A SOCKS5 proxy with a login that leads every connection to the same target.</summary>
internal sealed class SocksProxy : IDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public SocksProxy(Uri target) {
        _listener.Start();
        _ = ServeAsync(target);
    }

    public string Address => _listener.LocalEndpoint.ToString()!;
    public string? Login { get; private set; }
    public string? RequestedHost { get; private set; }

    private async Task ServeAsync(Uri target) {
        using var client = await _listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        async Task<byte[]> ReadAsync(int count) {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes);
            return bytes;
        }
        async Task<string> ReadTextAsync() => Encoding.UTF8.GetString(await ReadAsync((await ReadAsync(1))[0]));

        await ReadAsync((await ReadAsync(2))[1]);
        await stream.WriteAsync(new byte[] { 5, 2 });
        await ReadAsync(1);
        Login = $"{await ReadTextAsync()}:{await ReadTextAsync()}";
        await stream.WriteAsync(new byte[] { 1, 0 });
        await ReadAsync(4);
        RequestedHost = await ReadTextAsync();
        await ReadAsync(2);
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });

        using var server = new TcpClient();
        await server.ConnectAsync(target.Host, target.Port);
        await Task.WhenAny(stream.CopyToAsync(server.GetStream()), server.GetStream().CopyToAsync(stream));
    }

    public void Dispose() => _listener.Dispose();
}
