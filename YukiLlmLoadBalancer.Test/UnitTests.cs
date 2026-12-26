using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace YukiLlmLoadBalancer.Test;

public class ConfigurationTests {
    private static GatewayOptions Load(string json) => GatewayOptions.Load(new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes($$"""{ "LoadBalancer": {{json}} }"""))).Build());

    [Test]
    public void ShippedConfigurationIsValid() {
        var options = GatewayOptions.Load(new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build());
        Assert.That(options.Models, Is.Empty);
        Assert.That(options.CooldownSeconds, Is.EqualTo(30));
        Assert.That(options.Admin.IsPublic, Is.True);
    }

    [Test]
    public void NullAndZeroMeanNoLimit() {
        Assert.That(GatewayOptions.Limit(Load("""{ "CooldownSeconds": null }""").CooldownSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
        Assert.That(GatewayOptions.Limit(Load("""{ "CooldownSeconds": 0 }""").CooldownSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
        Assert.That(GatewayOptions.Limit(Load("""{ "CooldownSeconds": 0.25 }""").CooldownSeconds), Is.EqualTo(TimeSpan.FromMilliseconds(250)));
    }

    [TestCase("""{ "Timeouts": { "UpstreamTlsSecond": 5 } }""", "UpstreamTlsSecond")]
    [TestCase("""{ "Admin": { "Username": "admin" } }""", "both Username and Password")]
    [TestCase("""{ "BearerTokens": ["a", ""] }""", "empty token")]
    [TestCase("""{ "Models": [{ "Name": "m" }] }""", "at least one upstream")]
    [TestCase("""{ "Models": [{ "Name": "m", "Upstreams": [{ "Id": "a", "ModelId": "x", "BaseUrl": "localhost:8000/v1" }] }] }""", "BaseUrl of m/a")]
    [TestCase("""{ "Models": [{ "Name": "m", "Upstreams": [{ "Id": "a", "ModelId": "x", "BaseUrl": "http://h/v1", "Proxy": "socks4://p" }] }] }""", "Proxy of m/a")]
    [TestCase("""{ "Models": [{ "Name": "m", "Upstreams": [{ "Id": "a", "ModelId": "x", "BaseUrl": "http://h/v1" }, { "Id": "a", "ModelId": "x", "BaseUrl": "http://i/v1" }] }] }""", "used twice")]
    public void MistakesAreReported(string json, string message) => Assert.That(() => Load(json), Throws.InvalidOperationException.With.Message.Contains(message));
}

public class RouterTests {
    [Test]
    public void ClientsKeepTheirUpstreamUntilItDropsOut() {
        var upstreams = new[] { "a", "b", "c" }.Select(id => new Upstream(new UpstreamOptions { Id = id, BaseUrl = new Uri("http://localhost/v1") }, 30)).ToArray();
        string[] Route() => [.. Enumerable.Range(0, 300).Select(client => Router.Rank(upstreams.Where(upstream => !upstream.IsCooling), $"client {client}").First().Options.Id)];

        var before = Route();
        Assert.That(before.GroupBy(id => id).Select(group => group.Count()), Has.Exactly(3).InRange(70, 130));
        Assert.That(Route(), Is.EqualTo(before));

        upstreams[1].CoolDown("test");
        var after = Route();
        Assert.That(after, Does.Not.Contain("b"));
        Assert.That(before.Zip(after).Where(pair => pair.First != "b"), Is.All.Matches<(string Before, string After)>(pair => pair.Before == pair.After));
    }
}

public class StreamedAnswerTests {
    [Test]
    public void ChunksBecomeOneAnswer() {
        var answer = new StreamedAnswer();
        foreach (var chunk in new[] {
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "role": "assistant", "content": "" }, "finish_reason": null }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "reasoning_content": "Hm" } }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "role": "assistant", "content": "ha" } }, { "index": 1, "delta": { "content": "other" } }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "content": "ha" } }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "tool_calls": [{ "index": 0, "id": "call", "type": "function", "function": { "name": "f", "arguments": "{\"a\"" } }] } }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [{ "index": 0, "delta": { "tool_calls": [{ "index": 0, "id": "", "function": { "arguments": ":1}" } }] }, "finish_reason": "tool_calls" }] }""",
            """{ "id": "1", "object": "chat.completion.chunk", "choices": [], "usage": { "prompt_tokens": 9, "completion_tokens": 2 } }"""
        }) {
            answer.Add(JsonNode.Parse(chunk)!.AsObject());
        }
        var expected = JsonNode.Parse("""
            {
                "id": "1", "object": "chat.completion",
                "choices": [
                    {
                        "index": 0, "finish_reason": "tool_calls",
                        "message": {
                            "role": "assistant", "content": "haha", "reasoning_content": "Hm",
                            "tool_calls": [{ "index": 0, "id": "call", "type": "function", "function": { "name": "f", "arguments": "{\"a\":1}" } }]
                        }
                    },
                    { "index": 1, "message": { "content": "other" } }
                ],
                "usage": { "prompt_tokens": 9, "completion_tokens": 2 }
            }
            """);
        Assert.That(JsonNode.DeepEquals(answer.ToJson(), expected), Is.True, answer.ToJson().ToJsonString());
    }
}
