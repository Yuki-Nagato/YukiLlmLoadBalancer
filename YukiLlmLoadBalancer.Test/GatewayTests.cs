using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace YukiLlmLoadBalancer.Test;

public class GatewayTests {
    private static readonly object Answer = new { id = "1", model = "internal", extra = 1.50m, choices = new[] { new { index = 0, message = new { role = "assistant", content = "Hi" }, finish_reason = "stop" } }, usage = new { prompt_tokens = 9, completion_tokens = 2 } };

    private static async Task SendEventAsync(HttpContext http, string content) {
        if (!http.Response.HasStarted) {
            http.Response.ContentType = "text/event-stream";
        }
        await http.Response.WriteAsync($"data: {{\"model\":\"internal\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{content}\"}}}}]}}\n\n", http.RequestAborted);
    }

    [Test]
    public async Task AnswerIsRelayedAndLogged() {
        await using var server = await MockServer.AnsweringAsync(200, Answer);
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)) });
        using var response = await gateway.ChatAsync(new { model = "public", messages = new[] { new { role = "user", content = "Hello 你好" } }, temperature = 0.70m, custom = new { nested = true } });

        var expected = JsonSerializer.SerializeToNode(Answer)!;
        expected["model"] = "public";
        Assert.That(JsonNode.DeepEquals(await response.Content.ReadFromJsonAsync<JsonNode>(), expected), Is.True);
        var (_, authorization, body) = server.Requests.Single();
        Assert.That(authorization, Is.EqualTo("Bearer upstream-key"));
        Assert.That(body.ToJsonString(), Does.Contain("\"model\":\"internal\"").And.Contain("0.70").And.Contain("\"nested\":true"));

        var log = await gateway.LogOfAsync(response);
        Assert.That((log.Status, log.Error, log.Model, log.Upstream, log.FinishReason, log.PromptTokens, log.CompletionTokens), Is.EqualTo((200, (string?)null, "public", "a", "stop", 9, 2)));
        Assert.That(log.ClientIp, Is.EqualTo("127.0.0.1"));
        Assert.That(log.ClientPort, Is.Positive);
        Assert.That(log.Headers, Does.Contain("Authorization: Bearer client-key"));
        Assert.That(log.Request, Does.Contain("Hello 你好").And.Contain("\"model\":\"public\""));
        Assert.That(log.Response, Does.Contain("\"content\":\"Hi\""));
        Assert.That(new[] { log.DownstreamRequestBodyMs, log.UpstreamConnectMs, log.UpstreamRequestMs, log.UpstreamResponseHeadersMs, log.UpstreamFirstContentMs, log.DownstreamResponseMs }, Has.None.Null);
        Assert.That(new[] { log.ProxyConnectMs, log.ProxyTunnelMs, log.UpstreamTlsMs, log.FirstTokenMs }, Is.All.Null);

        using var second = await gateway.ChatAsync();
        Assert.That((await gateway.LogOfAsync(second)).UpstreamConnectMs, Is.Null, "The connection should have been reused.");
    }

    [Test]
    public async Task StreamIsRelayedImmediatelyAndLoggedAsOneAnswer() {
        var clientHasFirstEvent = new TaskCompletionSource();
        await using var server = await MockServer.StartAsync(async http => {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync(": waiting\n\n");
            await SendEventAsync(http, "Hel");
            await clientHasFirstEvent.Task;
            await SendEventAsync(http, "lo");
            await http.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n");
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)) });
        using var response = await gateway.ChatAsync(TestGateway.ChatRequest(stream: true));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        Assert.That(await reader.ReadLineAsync(), Is.EqualTo(": waiting"));
        Assert.That(await reader.ReadLineAsync(), Is.Empty);
        Assert.That(await reader.ReadLineAsync(), Is.EqualTo("data: {\"model\":\"public\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hel\"}}]}"));
        clientHasFirstEvent.SetResult();
        Assert.That(await reader.ReadToEndAsync(), Does.EndWith("\n\ndata: [DONE]\n\n"));

        var log = await gateway.LogOfAsync(response);
        Assert.That((log.Error, log.IsStream, log.PromptTokens, log.CompletionTokens), Is.EqualTo(((string?)null, true, 9, 2)));
        Assert.That(log.Response, Does.Contain("\"content\":\"Hello\""));
        Assert.That(log.FirstTokenMs, Is.Positive);
        Assert.That(log.UpstreamStreamIdleMs, Is.Not.Null);
    }

    [Test]
    public async Task UnreachableUpstreamIsSkippedAndCoolsDown() {
        await using var server = await MockServer.AnsweringAsync(200, Answer);
        using var silent = new SilentServer();
        // The connection attempts end during the TLS handshake, before anything was sent
        var unreachable = TestGateway.Upstream("unreachable", $"https://{silent.Address}");
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(unreachable, TestGateway.Upstream("working", server.Url)), Timeouts = new { UpstreamTlsSeconds = 0.3 } });
        string FirstChoice(string authorization) => Router.Rank(gateway.Routes.Models["public"], $"127.0.0.1\n\n{authorization}\npublic").First().Options.Id;
        var client = Enumerable.Range(0, 100).Select(i => $"Bearer {i}").First(authorization => FirstChoice(authorization) == "unreachable");

        using var first = await gateway.ChatAsync(authorization: client);
        var log = await gateway.LogOfAsync(first);
        Assert.That((log.Status, log.Error, log.Upstream), Is.EqualTo((200, (string?)null, "working")));
        Assert.That(log.FailedAttempts, Does.Match(@"^unreachable: timeout in UpstreamTls; UpstreamConnect=\d+ms, UpstreamTls=\d+ms\n$"));
        Assert.That(log.UpstreamTlsMs, Is.Null, "The columns describe the upstream that answered.");

        using var second = await gateway.ChatAsync(authorization: client);
        Assert.That((await gateway.LogOfAsync(second)).FailedAttempts, Is.Null, "The upstream should have been cooling down.");
    }

    [TestCase(401, true)]
    [TestCase(429, true)]
    [TestCase(503, true)]
    [TestCase(400, false)]
    [TestCase(200, true)] // Some upstreams answer 200 and only report the failure in the body
    public async Task FailuresOfTheUpstreamLetItCoolDown(int status, bool coolsDown) {
        await using var server = await MockServer.StartAsync(http => {
            http.Response.StatusCode = status;
            http.Response.Headers.RetryAfter = "7";
            return http.Response.WriteAsJsonAsync(new { error = new { message = "not now", code = status == 200 ? 502 : status } });
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)) });
        using var first = await gateway.ChatAsync();
        Assert.That((int)first.StatusCode, Is.EqualTo(status), "The answer of the upstream should be passed on.");
        Assert.That(first.Headers.RetryAfter!.ToString(), Is.EqualTo("7"));
        Assert.That(await first.Content.ReadAsStringAsync(), Does.Contain("not now"));
        Assert.That((await gateway.LogOfAsync(first)).Error, Does.StartWith("upstream error").And.EndWith("not now"));

        using var second = await gateway.ChatAsync();
        Assert.That((int)second.StatusCode, Is.EqualTo(coolsDown ? 503 : status));
        Assert.That(server.Requests, Has.Count.EqualTo(coolsDown ? 1 : 2));
    }

    private static async Task<RequestLog> TimeOutAsync(string phase, object upstream, object? request = null) {
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(upstream), Timeouts = new Dictionary<string, double> { [$"{phase}Seconds"] = 0.4 } });
        using var response = await gateway.ChatAsync(request);
        var log = await gateway.LogOfAsync(response);
        if (log.Upstream != null) {
            Assert.That(log.Error, Is.EqualTo($"timeout in {phase}"));
            Assert.That(typeof(RequestLog).GetProperty($"{phase}Ms")!.GetValue(log), Is.InRange(350d, 2000d));
            Assert.That(gateway.Routes.Models["public"].Single().IsCooling, Is.True);
        }
        return log;
    }

    [Test]
    public async Task ProxyTunnelCanTimeOut() {
        using var silent = new SilentServer();
        var log = await TimeOutAsync("ProxyTunnel", TestGateway.Upstream("a", "https://upstream.invalid", $"http://{silent.Address}"));
        Assert.That(log.Status, Is.EqualTo(503));
        Assert.That(log.FailedAttempts, Does.StartWith("a: timeout in ProxyTunnel; ProxyConnect="));
    }

    [Test]
    public async Task UpstreamRequestCanTimeOut() {
        using var silent = new SilentServer();
        var log = await TimeOutAsync("UpstreamRequest", TestGateway.Upstream("a", $"http://{silent.Address}"), TestGateway.ChatRequest(content: new string('x', 40_000_000)));
        Assert.That(log.Status, Is.EqualTo(504));
        Assert.That(log.Request, Has.Length.GreaterThan(40_000_000));
    }

    [Test]
    public async Task UpstreamResponseHeadersCanTimeOut() {
        await using var server = await MockServer.StartAsync(http => Task.Delay(-1, http.RequestAborted));
        var log = await TimeOutAsync("UpstreamResponseHeaders", TestGateway.Upstream("a", server.Url));
        Assert.That(log.Status, Is.EqualTo(504));
    }

    [Test]
    public async Task UpstreamFirstContentCanTimeOutDespiteComments() {
        await using var server = await MockServer.StartAsync(async http => {
            http.Response.ContentType = "text/event-stream";
            while (true) {
                await http.Response.WriteAsync(": waiting\n\n", http.RequestAborted);
                await Task.Delay(50, http.RequestAborted);
            }
        });
        await TimeOutAsync("UpstreamFirstContent", TestGateway.Upstream("a", server.Url));
    }

    [Test]
    public async Task UpstreamStreamIdleCanTimeOut() {
        await using var server = await MockServer.StartAsync(async http => {
            await SendEventAsync(http, "partial");
            await Task.Delay(-1, http.RequestAborted);
        });
        var log = await TimeOutAsync("UpstreamStreamIdle", TestGateway.Upstream("a", server.Url));
        Assert.That(log.Response, Does.Contain("partial"));
    }

    private static async Task<TcpClient> SendRawAsync(TestGateway gateway, string request) {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, gateway.Client.BaseAddress!.Port);
        await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request));
        return client;
    }

    [Test]
    public async Task DownstreamRequestBodyCanTimeOut() {
        await using var gateway = await TestGateway.StartAsync(new { Timeouts = new { DownstreamRequestBodySeconds = 0.4 } });
        using var client = await SendRawAsync(gateway, "POST /v1/chat/completions HTTP/1.1\r\nHost: x\r\nContent-Length: 9\r\n\r\n{");
        Assert.That(await new StreamReader(client.GetStream()).ReadLineAsync(), Does.Contain("408"));
        await TestGateway.WaitForAsync(() => gateway.Logs.Search(new LogFilter()).Count == 1);
        Assert.That(gateway.Logs.Search(new LogFilter()).Single().Error, Is.EqualTo("timeout in DownstreamRequestBody"));
    }

    [Test]
    public async Task DownstreamResponseCanTimeOutWithoutBlamingTheUpstream() {
        await using var server = await MockServer.StartAsync(async http => {
            while (true) {
                await SendEventAsync(http, new string('x', 100_000));
            }
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)), Timeouts = new { DownstreamResponseSeconds = 0.4 } });
        using var client = await SendRawAsync(gateway, "POST /v1/chat/completions HTTP/1.1\r\nHost: x\r\nContent-Length: 18\r\n\r\n{\"model\":\"public\"}");
        await TestGateway.WaitForAsync(() => gateway.Logs.Search(new LogFilter()).Count == 1);
        Assert.That(gateway.Logs.Search(new LogFilter()).Single().Error, Is.EqualTo("timeout in DownstreamResponse"));
        Assert.That(gateway.Routes.Models["public"].Single().IsCooling, Is.False);
    }

    [Test]
    public async Task DisconnectedClientStopsTheUpstreamWithoutBlamingIt() {
        var upstreamStopped = new TaskCompletionSource();
        await using var server = await MockServer.StartAsync(async http => {
            http.RequestAborted.Register(upstreamStopped.SetResult);
            await SendEventAsync(http, "partial");
            await Task.Delay(-1, http.RequestAborted);
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)) });
        var response = await gateway.ChatAsync(TestGateway.ChatRequest(stream: true));
        Assert.That(gateway.Routes.Models["public"].Single().Active, Is.EqualTo(1));
        response.Dispose();
        await upstreamStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var log = await gateway.LogOfAsync(response);
        Assert.That((log.Status, log.Error), Is.EqualTo((499, "client disconnected")));
        Assert.That(log.Response, Does.Contain("partial"));
        Assert.That(gateway.Routes.Models["public"].Single().IsCooling, Is.False);
        Assert.That(gateway.Routes.Models["public"].Single().Active, Is.Zero);
    }

    [Test]
    public async Task BrokenStreamIsNotPresentedAsComplete() {
        var clientHasHeaders = new TaskCompletionSource();
        await using var server = await MockServer.StartAsync(async http => {
            await SendEventAsync(http, "partial");
            await clientHasHeaders.Task;
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url)) });
        using var response = await gateway.ChatAsync(TestGateway.ChatRequest(stream: true));
        clientHasHeaders.SetResult();
        Assert.That(async () => await response.Content.ReadAsStringAsync(), Throws.InstanceOf<HttpRequestException>());
        Assert.That((await gateway.LogOfAsync(response)).Error, Is.EqualTo("UpstreamStreamIdle: the stream ended early"));
    }

    [Test]
    public async Task HttpProxyWithLoginIsUsed() {
        await using var proxy = await MockServer.StartAsync(http => {
            if (http.Request.Headers.ProxyAuthorization == "Basic " + Convert.ToBase64String("user:p@ss"u8)) {
                return http.Response.WriteAsJsonAsync(Answer);
            }
            http.Response.StatusCode = 407;
            http.Response.Headers.ProxyAuthenticate = "Basic";
            return Task.CompletedTask;
        });
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", "http://upstream.invalid", proxy.Url.Replace("http://", "http://user:p%40ss@"))) });
        using var response = await gateway.ChatAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(proxy.Requests.Last().Url, Is.EqualTo("http://upstream.invalid/v1/chat/completions"));
        var log = await gateway.LogOfAsync(response);
        Assert.That(log.ProxyConnectMs, Is.Not.Null);
        Assert.That((log.UpstreamConnectMs, log.ProxyTunnelMs), Is.EqualTo(((double?)null, (double?)null)));
    }

    [Test]
    public async Task SocksProxyWithLoginIsUsed() {
        await using var server = await MockServer.AnsweringAsync(200, Answer);
        using var proxy = new SocksProxy(new Uri(server.Url));
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", "http://upstream.invalid", $"socks5://user:p%40ss@{proxy.Address}")) });
        using var response = await gateway.ChatAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((proxy.Login, proxy.RequestedHost), Is.EqualTo(("user:p@ss", "upstream.invalid")));
        var log = await gateway.LogOfAsync(response);
        Assert.That(new[] { log.ProxyConnectMs, log.ProxyTunnelMs }, Has.None.Null);
    }

    [Test]
    public async Task InvalidRequestsAreAnsweredInTheOpenAiFormat() {
        await using var gateway = await TestGateway.StartAsync(new { });
        async Task<(int, string)> SendAsync(HttpMethod method, string path, string? body) {
            using var request = new HttpRequestMessage(method, path) { Content = body == null ? null : new StringContent(body) };
            using var response = await gateway.Client.SendAsync(request);
            return ((int)response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonNode>())!["error"]!["code"]!.ToString());
        }
        Assert.That(await SendAsync(HttpMethod.Post, "/v1/chat/completions", "{ broken"), Is.EqualTo((400, "invalid_json")));
        Assert.That(await SendAsync(HttpMethod.Post, "/v1/chat/completions", """{ "model": 1 }"""), Is.EqualTo((400, "invalid_json")));
        Assert.That(await SendAsync(HttpMethod.Post, "/v1/chat/completions", """{ "model": "unknown" }"""), Is.EqualTo((404, "model_not_found")));
        Assert.That(await SendAsync(HttpMethod.Get, "/v1/chat/completions", null), Is.EqualTo((404, "not_found")));
        Assert.That(await SendAsync(HttpMethod.Post, "/v1/embeddings", "{}"), Is.EqualTo((404, "not_found")));
        Assert.That(await SendAsync(HttpMethod.Get, "/v1/models/file.txt", null), Is.EqualTo((404, "not_found")));
        Assert.That(await SendAsync(HttpMethod.Get, "/", null), Is.EqualTo((404, "not_found")));
        await TestGateway.WaitForAsync(() => gateway.Logs.Search(new LogFilter()).Count == 3);
        Assert.That(gateway.Logs.Search(new LogFilter { Keyword = "{ broken" }), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TokensAndLoginAreOnlyRequiredWhenConfigured() {
        async Task<int[]> StatusesAsync(TestGateway gateway, AuthenticationHeaderValue? authorization) {
            var statuses = new List<int>();
            foreach (var path in new[] { "/v1/models", "/admin", "/admin/logs", "/swagger/index.html", "/openapi/v1.json" }) {
                using var request = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { Authorization = authorization } };
                using var response = await gateway.Client.SendAsync(request);
                statuses.Add((int)response.StatusCode);
            }
            return [.. statuses];
        }
        static AuthenticationHeaderValue Basic(string login) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(login)));

        await using (var open = await TestGateway.StartAsync(new { BearerTokens = (string[]?)null })) {
            Assert.That(await StatusesAsync(open, null), Is.EqualTo(new[] { 200, 200, 200, 200, 200 }));
            Assert.That(await open.Client.GetStringAsync("/openapi/v1.json"), Does.Not.Contain("bearer"));
        }
        await using var closed = await TestGateway.StartAsync(new { BearerTokens = new[] { "token-1", "token-2" }, Admin = new { Username = "管理员", Password = "secret" } });
        Assert.That(await StatusesAsync(closed, null), Is.EqualTo(new[] { 401, 401, 401, 200, 200 }));
        Assert.That(await StatusesAsync(closed, new("Bearer", "token-2")), Is.EqualTo(new[] { 200, 401, 401, 200, 200 }));
        Assert.That(await StatusesAsync(closed, Basic("管理员:secret")), Is.EqualTo(new[] { 401, 200, 200, 200, 200 }));
        Assert.That(await StatusesAsync(closed, Basic("管理员:wrong")), Is.EqualTo(new[] { 401, 401, 401, 200, 200 }));
        Assert.That(await closed.Client.GetStringAsync("/openapi/v1.json"), Does.Contain("bearer"));
        using var chat = await closed.ChatAsync(authorization: "Bearer wrong");
        Assert.That(chat.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(closed.Logs.Search(new LogFilter()), Is.Empty, "Rejected requests must not fill the database.");
    }

    [Test]
    public async Task OnlyValidChangesOfTheConfigurationAreApplied() {
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", "http://localhost")) });
        var valid = JsonSerializer.Serialize(new { LoadBalancer = new { Models = TestGateway.Model(TestGateway.Upstream("b", "http://localhost")), CooldownSeconds = 5 } });
        await gateway.WriteConfigurationAsync(valid);
        await TestGateway.WaitForAsync(() => gateway.Routes.Options.CooldownSeconds == 5);
        var routes = gateway.Routes;
        foreach (var ignored in new[] { valid.Replace("CooldownSeconds", "Cooldown"), valid[..^5], valid.Replace("{\"LoadBalancer\"", "{\"Logging\":{\"LogLevel\":{}},\"LoadBalancer\"") }) {
            await gateway.WriteConfigurationAsync(ignored);
            await Task.Delay(1000);
            Assert.That(gateway.Routes, Is.SameAs(routes));
        }
        await gateway.WriteConfigurationAsync(valid.Replace("\"b\"", "\"c\""));
        await TestGateway.WaitForAsync(() => gateway.Routes.Models["public"].Single().Options.Id == "c");
    }

    [Test]
    public async Task AdminPagesShowAndFilterRequests() {
        await using var server = await MockServer.AnsweringAsync(200, Answer);
        await using var gateway = await TestGateway.StartAsync(new { Models = TestGateway.Model(TestGateway.Upstream("a", server.Url, null)) });
        using var good = await gateway.ChatAsync(TestGateway.ChatRequest(content: "<b>needle</b>"));
        using var bad = await gateway.ChatAsync(TestGateway.ChatRequest(model: "unknown"));
        var (goodId, badId) = ((await gateway.LogOfAsync(good)).Id, (await gateway.LogOfAsync(bad)).Id);

        Assert.That(await gateway.Client.GetStringAsync("/admin"), Does.Contain("public").And.Contain(server.Url).And.Contain("/admin.css?v=").And.Not.Contain("upstream-key"));
        Assert.That(await gateway.Client.GetStringAsync("/admin.css"), Does.Contain(".card"));
        Assert.That(await gateway.Client.GetStringAsync("/admin/logs"), Does.Contain(goodId).And.Contain(badId));
        Assert.That(await gateway.Client.GetStringAsync("/admin/logs?Filter.Keyword=needle&Filter.Model=public"), Does.Contain(goodId).And.Not.Contain(badId));
        Assert.That(await gateway.Client.GetStringAsync("/admin/logs?Filter.OnlyFailed=true"), Does.Contain(badId).And.Not.Contain(goodId));
        Assert.That(await gateway.Client.GetStringAsync($"/admin/logs?Filter.From={DateTime.Now.AddMinutes(1):s}"), Does.Not.Contain(goodId));
        Assert.That(await gateway.Client.GetStringAsync($"/admin/logs?Filter.From={DateTime.Now.AddMinutes(-1):s}&Filter.To={DateTime.Now.AddMinutes(1):s}"), Does.Contain(goodId));
        Assert.That(await gateway.Client.GetStringAsync($"/admin/logs/{goodId}"), Does.Contain("&lt;b&gt;needle&lt;/b&gt;").And.Contain("Bearer client-key").And.Not.Contain("<b>needle").And.Match(@"<td>\d+\.\d ms</td>"));
        using var missing = await gateway.Client.GetAsync("/admin/logs/missing");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase("not JSON")]
    [TestCase("""{ "model": "public", "model": "public" }""")]
    [TestCase("""{ "model": "unknown", "messages": "text" }""")]
    [TestCase("""{ "model": "public", "messages": [{ "role": "user", "content": "\ud83d" }] }""")]
    public async Task BrokenRequestsAreRejectedAndCanBeInspected(string body) {
        await using var gateway = await TestGateway.StartAsync(new { });
        using var response = await gateway.Client.PostAsync("/v1/chat/completions", new StringContent(body));
        Assert.That((int)response.StatusCode, Is.InRange(400, 404));
        var log = await gateway.LogOfAsync(response);
        using var page = await gateway.Client.GetAsync($"/admin/logs/{log.Id}");
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task ExpiredLogsAreRemoved() {
        await using var gateway = await TestGateway.StartAsync(new { RequestLog = new { RetentionSeconds = 3600 } });
        gateway.Logs.Add(new RequestLog { Id = "recent", StartedAt = RequestLog.FormatTime(DateTime.UtcNow.AddMinutes(-59)) });
        gateway.Logs.Add(new RequestLog { Id = "expired", StartedAt = RequestLog.FormatTime(DateTime.UtcNow.AddMinutes(-61)) });
        Assert.That(gateway.Logs.Search(new LogFilter()).Select(log => log.Id), Is.EqualTo(new[] { "recent" }));
    }
}
