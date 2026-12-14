using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Test;

public class GatewayTests {
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("yuki-test-");
    private string DatabasePath => Path.Combine(_root.FullName, "logs.db");
    private readonly string _password = Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource _finishStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication _gateway = null!;
    private WebApplication _mock = null!;
    private HttpClient _client = null!;
    private LogStore Logs => _gateway.Services.GetRequiredService<LogStore>();
    private int _calls;

    [OneTimeSetUp]
    public async Task Start() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _mock = builder.Build();
        _mock.MapGet("/v1/models", (HttpContext ctx) => {
            ctx.Response.Headers.Connection = "close";
            return Results.Json(new { data = new[] { new { id = "internal" } } });
        });
        _mock.MapPost("/v1/chat/completions", RespondAsync);
        await _mock.StartAsync();
        var url = _mock.Urls.Single() + "/v1";
        await using var temporary = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName }).Build();
        temporary.MapGet("/v1/models", (HttpContext context) => {
            context.Response.Headers.Connection = "close";
            return Results.Json(new { data = new[] { new { id = "internal" } } });
        });
        temporary.Urls.Add("http://127.0.0.1:0");
        await temporary.StartAsync();
        var transientUrl = temporary.Urls.Single() + "/v1";
        _gateway = Program.Build([
            "--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Error", $"--contentRoot={_root.FullName}",
            $"--LoadBalancer:AdminPassword={_password}",
            $"--LoadBalancer:RequestLog:DatabasePath={DatabasePath}",
            "--LoadBalancer:RequestLog:RecordResponseBody=true",
            "--LoadBalancer:HealthCheck:IntervalSeconds=0",
            "--LoadBalancer:HealthCheck:FailureThreshold=10",
            "--LoadBalancer:Timeouts:RequestBodySeconds=0.4",
            "--LoadBalancer:Timeouts:ResponseHeadersSeconds=0.4",
            "--LoadBalancer:Timeouts:FirstContentSeconds=0.4",
            "--LoadBalancer:Timeouts:StreamIdleSeconds=0.4",
            "--LoadBalancer:Timeouts:RequestTotalSeconds=1.5",
            "--LoadBalancer:Models:0:Name=public",
            "--LoadBalancer:Models:0:Upstreams:0:Id=a", $"--LoadBalancer:Models:0:Upstreams:0:BaseUrl={url}",
            "--LoadBalancer:Models:0:Upstreams:0:ModelId=internal", "--LoadBalancer:Models:0:Upstreams:0:ApiKey=upstream-test",
            "--LoadBalancer:Models:0:Upstreams:1:Id=b", $"--LoadBalancer:Models:0:Upstreams:1:BaseUrl={url}",
            "--LoadBalancer:Models:0:Upstreams:1:ModelId=internal", "--LoadBalancer:Models:0:Upstreams:1:ApiKey=upstream-test",
            "--LoadBalancer:Models:1:Name=offline", "--LoadBalancer:Models:1:Upstreams:0:Id=c",
            $"--LoadBalancer:Models:1:Upstreams:0:BaseUrl={url}", "--LoadBalancer:Models:1:Upstreams:0:ModelId=missing",
            "--LoadBalancer:Models:2:Name=fallback",
            "--LoadBalancer:Models:2:Upstreams:0:Id=dead", $"--LoadBalancer:Models:2:Upstreams:0:BaseUrl={transientUrl}",
            "--LoadBalancer:Models:2:Upstreams:0:ModelId=internal", "--LoadBalancer:Models:2:Upstreams:0:Timeouts:ConnectSeconds=0.2",
            "--LoadBalancer:Models:2:Upstreams:1:Id=live", $"--LoadBalancer:Models:2:Upstreams:1:BaseUrl={url}",
            "--LoadBalancer:Models:2:Upstreams:1:ModelId=internal", "--LoadBalancer:Models:2:Upstreams:1:ApiKey=upstream-test"
        ]);
        await _gateway.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) };
        var table = _gateway.Services.GetRequiredService<HealthService>().Current;
        await WaitForAsync(() => table.Models.Values.SelectMany(x => x).All(n => n.State.LastProbe != null));
        await temporary.StopAsync();
    }

    private async Task RespondAsync(HttpContext context) {
        Interlocked.Increment(ref _calls);
        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        var request = body.RootElement;
        var mode = request.GetProperty("mode").GetString();
        var response = context.Response;
        if (request.GetProperty("model").GetString() != "internal" || context.Request.Headers.Authorization != "Bearer upstream-test") {
            response.StatusCode = 401;
            return;
        }
        if (mode == "headers") {
            await Task.Delay(1500, context.RequestAborted);
        }
        if (mode == "failure") {
            response.StatusCode = 503;
            await response.WriteAsJsonAsync(new { error = "temporary" });
            return;
        }
        if (mode is "stream" or "first" or "idle" or "total") {
            response.ContentType = "text/event-stream";
            await response.StartAsync();
            await response.Body.FlushAsync();
            if (mode == "first") {
                await Task.Delay(1500, context.RequestAborted);
            }
            await response.WriteAsync("data: {\"model\":\"internal\",\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\r\n\r\n");
            await response.Body.FlushAsync();
            while (mode == "total") {
                await Task.Delay(50, context.RequestAborted);
                await response.WriteAsync(": keepalive\n\n", context.RequestAborted);
            }
            if (mode == "idle") {
                await Task.Delay(1500, context.RequestAborted);
            }
            await _finishStream.Task.WaitAsync(context.RequestAborted);
            await response.WriteAsync("data: {\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n");
            return;
        }
        await response.WriteAsJsonAsync(new { model = "internal", extension = request.GetProperty("extension").GetString() });
    }

    private static async Task WaitForAsync(Func<bool> ready) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) {
            await Task.Delay(10, timeout.Token);
        }
    }

    private async Task<RequestLog> ReadLogAsync(HttpResponseMessage response) {
        var id = response.Headers.GetValues("X-Request-Id").Single();
        await WaitForAsync(() => Logs.Get(id) != null);
        return Logs.Get(id)!;
    }

    private Task<HttpResponseMessage> SendAsync(string mode, string model = "public", string auth = "client-test") {
        var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") {
            Content = JsonContent.Create(new {
                model,
                mode,
                stream = mode is "stream" or "first" or "idle" or "total",
                extension = "custom",
                messages = new[] { new { role = "user", content = "test-message 你好" } }
            })
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        message.Headers.Add("X-Probe", "<i>probe</i>");
        return _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
    }

    [Test]
    public async Task UnsentConnectionFailureTriesTheNextRankedServerOnce() {
        var table = _gateway.Services.GetRequiredService<HealthService>().Current;
        var auth = Enumerable.Range(0, 100).Select(i => $"client-{i}").First(key =>
            table.Rank("fallback", "127.0.0.1", "Bearer " + key).First().Id == "dead");
        var before = _calls;
        using var response = await SendAsync("normal", "fallback", auth);
        var log = await ReadLogAsync(response);
        Assert.That(log.Attempts.Select(a => a.UpstreamId), Is.EqualTo(new[] { "dead", "live" }));
        Assert.That(log.Attempts[0].ConnectMs, Is.Positive);
        Assert.That(log.Attempts[0].ResponseHeadersMs, Is.Null);
        Assert.That(log.RetryCount, Is.EqualTo(1));
        Assert.That(log.Success, Is.True);
        Assert.That(_calls - before, Is.EqualTo(1));
    }

    [Test]
    public async Task ProxyPreservesFieldsAndAdminCanFindDetailedLog() {
        using var response = await SendAsync("normal");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(body.GetProperty("model").GetString(), Is.EqualTo("public"));
        Assert.That(body.GetProperty("extension").GetString(), Is.EqualTo("custom"));
        var entry = await ReadLogAsync(response);
        Assert.That(entry.ClientPort, Is.GreaterThan(0));
        Assert.That(entry.ClientIp, Is.EqualTo("127.0.0.1"));
        Assert.That(entry.RequestBody, Does.Contain("test-message"));
        Assert.That(entry.RequestHeaders, Does.Contain("Authorization: Bearer client-test").And.Contain("X-Probe: <i>probe</i>"));
        Assert.That(entry.RequestHeaders, Does.Not.Contain("upstream-test"));
        Assert.That(entry.RequestBodyMs, Is.Positive);
        Assert.That(entry.RequestTotalMs, Is.GreaterThan(entry.RequestBodyMs));
        var attempt = entry.Attempts.Single();
        Assert.That(attempt.ResponseHeadersMs, Is.Positive);
        Assert.That(attempt.FirstContentMs, Is.Positive);
        Assert.That(attempt.Limits.ResponseHeadersSeconds, Is.EqualTo(0.4));
        Assert.That(Logs.Search(new LogFilter { Keyword = "你好", Port = entry.ClientPort, Upstream = entry.UpstreamId })
            .Select(x => x.Id), Does.Contain(entry.Id));
        Assert.That(Logs.Search(new LogFilter { Keyword = "X-Probe: <i>probe</i>" }).Select(x => x.Id), Does.Contain(entry.Id));
        using var denied = await _client.GetAsync("/admin/logs");
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var admin = new HttpClient { BaseAddress = _client.BaseAddress };
        admin.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{_password}")));
        Assert.That(await admin.GetStringAsync("/admin"), Does.Contain("public"));
        Assert.That(await admin.GetStringAsync("/admin/upstreams"), Does.Contain("internal"));
        Assert.That(await admin.GetStringAsync("/admin/logs?Filter.Keyword=test-message"), Does.Contain(entry.Id));
        var html = await admin.GetStringAsync($"/admin/logs/{entry.Id}");
        Assert.That(html, Does.Contain("test-message").And.Contain(entry.ClientPort.ToString()).And.Contain("ConnectSeconds"));
        Assert.That(html, Does.Contain("Authorization: Bearer client-test").And.Contain("X-Probe: &lt;i&gt;probe&lt;/i&gt;"));
        Assert.That(html, Does.Not.Contain("<i>probe</i>").And.Not.Contain("upstream-test"));
    }

    [Test]
    public async Task StreamArrivesBeforeCompletionAndUsageIsLogged() {
        using var response = await SendAsync("stream");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var line = await reader.ReadLineAsync();
        _finishStream.TrySetResult();
        Assert.That(line, Does.Contain("\"model\":\"public\"").And.Contain("hello"));
        Assert.That(await reader.ReadToEndAsync(), Does.Contain("[DONE]"));
        var entry = await ReadLogAsync(response);
        Assert.That(entry.FirstTokenMs, Is.Positive);
        Assert.That(entry.PromptTokens, Is.EqualTo(9));
        Assert.That(entry.CompletionTokens, Is.EqualTo(2));
        Assert.That(entry.ResponseBody, Does.Contain("[DONE]"));
        Assert.That(entry.Attempts.Single().MaxStreamIdleMs, Is.Positive);
    }

    [TestCase("headers", "ResponseHeadersSeconds")]
    [TestCase("first", "FirstContentSeconds")]
    [TestCase("idle", "StreamIdleSeconds")]
    [TestCase("total", "RequestTotalSeconds")]
    public async Task TimeoutTracksTheStageWithoutReplayingSentRequests(string mode, string stage) {
        var before = _calls;
        using var response = await SendAsync(mode);
        if (mode is "idle" or "total") {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.ThrowsAsync<HttpRequestException>(async () => await response.Content.ReadAsStringAsync());
        }
        else {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.GatewayTimeout));
        }
        var log = await ReadLogAsync(response);
        Assert.That(log.Success, Is.False);
        Assert.That(log.TimeoutStage, Is.EqualTo(stage));
        Assert.That(_calls - before, Is.EqualTo(1));
        var attempt = log.Attempts.Single();
        if (mode == "total") {
            Assert.That(log.RequestTotalMs, Is.InRange(1400d, 2400d));
            Assert.That(attempt.MaxStreamIdleMs, Is.LessThan(400));
            return;
        }
        var elapsed = mode switch {
            "headers" => attempt.ResponseHeadersMs,
            "first" => attempt.FirstContentMs,
            _ => attempt.MaxStreamIdleMs
        };
        Assert.That(elapsed, Is.InRange(340d, 1300d));
    }

    [Test]
    public async Task SlowRequestBodyLogsExactSocketPortAndTimeout() {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _client.BaseAddress!.Port);
        var port = ((IPEndPoint)tcp.Client.LocalEndPoint!).Port;
        var stream = tcp.GetStream();
        await stream.WriteAsync("POST /v1/chat/completions HTTP/1.1\r\nHost: localhost\r\nContent-Length: 9\r\nConnection: close\r\n\r\n{"u8.ToArray());
        using var reader = new StreamReader(stream);
        Assert.That(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)), Does.Contain("408"));
        await WaitForAsync(() => Logs.Search(new LogFilter { Port = port, Status = 408 }).Count > 0);
        var log = Logs.Search(new LogFilter { Port = port, Status = 408 }).Single();
        Assert.That(log.TimeoutStage, Is.EqualTo("RequestBodySeconds"));
        Assert.That(log.RequestBodyMs, Is.InRange(340d, 1300d));
    }

    [Test]
    public async Task UnknownAndUnavailableModelsAreNeverSentToAnotherGroup() {
        var before = _calls;
        var models = await _client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.That(models.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetString()),
            Is.EquivalentTo(new[] { "public", "offline", "fallback" }));
        using var missing = await SendAsync("normal", "unknown");
        using var offline = await SendAsync("normal", "offline");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(offline.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(_calls, Is.EqualTo(before));
        using var failure = await SendAsync("failure");
        Assert.That(failure.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(_calls - before, Is.EqualTo(1));
    }

    [OneTimeTearDown]
    public async Task Stop() {
        _client?.Dispose();
        if (_gateway != null) {
            await _gateway.StopAsync();
            await _gateway.DisposeAsync();
        }
        if (_mock != null) {
            await _mock.StopAsync();
            await _mock.DisposeAsync();
        }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, ForeignKeys = true }.ToString());
        SqliteConnection.ClearPool(connection);
        File.Delete(DatabasePath);
        File.Delete(DatabasePath + "-shm");
        File.Delete(DatabasePath + "-wal");
        _root.Delete();
    }
}
