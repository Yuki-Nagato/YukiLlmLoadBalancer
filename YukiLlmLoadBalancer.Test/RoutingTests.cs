using System.Text;
using Microsoft.Extensions.Configuration;

namespace YukiLlmLoadBalancer.Test;

public class RoutingTests {
    private static RoutingTable CreateTable() {
        const string json = """
            { "LoadBalancer": {
              "Timeouts": { "ConnectSeconds": 0.125, "RequestTotalSeconds": null, "StreamIdleSeconds": -1 },
              "HealthCheck": { "TimeoutSeconds": null, "IntervalSeconds": 0, "FailureThreshold": 1 },
              "Models": [{ "Name": "one", "Upstreams": [
                { "Id": "a", "BaseUrl": "http://localhost/v1", "ModelId": "a", "Timeouts": { "ConnectSeconds": null } },
                { "Id": "b", "BaseUrl": "http://localhost/v1", "ModelId": "b" },
                { "Id": "c", "BaseUrl": "http://localhost/v1", "ModelId": "c" }
              ]}]
            }}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var table = new RoutingTable(new ConfigurationBuilder().AddJsonStream(stream).Build());
        foreach (var node in table.Models["one"]) {
            node.State.Probe(table.Health, new(DateTimeOffset.UtcNow, 1, null));
        }
        return table;
    }

    [Test]
    public void ExplicitNullOverridesDefaultAndInheritedLimits() {
        var table = CreateTable();
        Assert.Multiple(() => {
            Assert.That(Duration.Delay(table.Timeouts.RequestTotalSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(Duration.Delay(table.Timeouts.StreamIdleSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(Duration.Delay(table.Health.IntervalSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(Duration.Delay(table.Health.TimeoutSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(Duration.Delay(table.Models["one"][0].Timeouts.ConnectSeconds), Is.EqualTo(Timeout.InfiniteTimeSpan));
            Assert.That(Duration.Delay(table.Models["one"][1].Timeouts.ConnectSeconds), Is.EqualTo(TimeSpan.FromMilliseconds(125)));
        });
    }

    [Test]
    public void FailureOnlyMovesAffectedKeysAndRecoveryRestoresThem() {
        var table = CreateTable();
        string[] Routes() => Enumerable.Range(0, 100).Select(i =>
            table.Rank("one", "127.0.0.1", i == 0 ? "" : $"Bearer {i}").First().Id).ToArray();
        var before = Routes();
        Assert.That(before.Distinct().Count(), Is.EqualTo(3));
        Assert.That(Enumerable.Range(1, 100).Select(i => table.Rank("one", $"192.0.2.{i}", "").First().Id)
            .Distinct().Count(), Is.EqualTo(3));
        table.Models["one"].Reverse();
        Assert.That(Routes(), Is.EqualTo(before));
        var failed = table.Models["one"][0];
        failed.State.Report(table.Health, "failed");
        var after = Routes();
        Assert.That(after, Does.Not.Contain(failed.Id));
        Assert.That(before.Zip(after).All(pair => pair.First == failed.Id || pair.First == pair.Second), Is.True);
        failed.State.Probe(table.Health, new(DateTimeOffset.UtcNow, 1, null));
        Assert.That(failed.State.Available, Is.False);
        failed.State.Probe(table.Health, new(DateTimeOffset.UtcNow, 1, null));
        Assert.That(Routes(), Is.EqualTo(before));
    }
}
