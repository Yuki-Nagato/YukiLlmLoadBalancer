using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace YukiLlmLoadBalancer;

public sealed record Upstream(string Id, Uri BaseUrl, string ModelId, string? ApiKey, UpstreamTimeouts Timeouts) {
    public UpstreamState State { get; } = new();

    public HttpRequestMessage CreateRequest(HttpMethod method, string path) {
        var request = new HttpRequestMessage(method, new Uri(BaseUrl, path));
        if (!string.IsNullOrWhiteSpace(ApiKey)) {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        }
        return request;
    }
}

public sealed class RoutingTable {
    public Dictionary<string, List<Upstream>> Models { get; } = new(StringComparer.Ordinal);
    public RequestTimeouts Timeouts { get; }
    public HealthOptions Health { get; }

    public RoutingTable(IConfiguration config, RoutingTable? previous = null) {
        var settings = config.GetSection("LoadBalancer");
        Timeouts = settings.GetSection("Timeouts").Get<RequestTimeouts>() ?? new();
        Health = settings.GetSection("HealthCheck").Get<HealthOptions>() ?? new();
        Timeouts.Validate();
        Duration.Delay(Timeouts.RequestBodySeconds);
        Duration.Delay(Timeouts.RequestTotalSeconds);
        Duration.Delay(Health.TimeoutSeconds);
        Duration.Delay(Health.IntervalSeconds);
        if (Health.FailureThreshold < 1 || Health.RecoveryThreshold < 1) {
            throw new InvalidOperationException("Health thresholds must be positive.");
        }

        foreach (var model in settings.GetSection("Models").GetChildren()) {
            var name = Required(model, "Name");
            var nodes = new List<Upstream>();
            if (!Models.TryAdd(name, nodes)) {
                throw new InvalidOperationException($"Duplicate model: {name}.");
            }
            foreach (var section in model.GetSection("Upstreams").GetChildren()) {
                var id = Required(section, "Id");
                var modelId = Required(section, "ModelId");
                var key = section["ApiKey"];
                if (nodes.Any(n => n.Id == id) || key?.IndexOfAny(['\r', '\n']) >= 0 ||
                    !Uri.TryCreate(Required(section, "BaseUrl").TrimEnd('/') + "/", UriKind.Absolute, out var url) ||
                    url.Scheme is not ("http" or "https") || url.UserInfo != "" || url.Query != "" || url.Fragment != "") {
                    throw new InvalidOperationException($"Invalid upstream or duplicate ID: {name}/{id}.");
                }
                var limits = new UpstreamTimeouts {
                    ConnectSeconds = Timeouts.ConnectSeconds,
                    ResponseHeadersSeconds = Timeouts.ResponseHeadersSeconds,
                    FirstContentSeconds = Timeouts.FirstContentSeconds,
                    StreamIdleSeconds = Timeouts.StreamIdleSeconds
                };
                section.GetSection("Timeouts").Bind(limits, options => options.ErrorOnUnknownConfiguration = true);
                limits.Validate();
                var existing = previous?.Models.GetValueOrDefault(name)?.Find(n =>
                    n.Id == id && n.BaseUrl == url && n.ApiKey == key && n.ModelId == modelId && n.Timeouts == limits);
                nodes.Add(existing ?? new Upstream(id, url, modelId, key, limits));
            }
            if (nodes.Count == 0) {
                throw new InvalidOperationException($"No upstreams configured for {name}.");
            }
        }
    }

    private static string Required(IConfigurationSection section, string key) =>
        !string.IsNullOrWhiteSpace(section[key]) ? section[key]! :
            throw new InvalidOperationException($"Missing {section.Path}:{key}.");

    public IEnumerable<Upstream> Rank(string model, string ip, string authorization) {
        var affinity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ip}\0{authorization}")));
        return Models[model].Where(n => n.State.Available)
            .OrderByDescending(n => BinaryPrimitives.ReadUInt64BigEndian(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{affinity}\0{model}\0{n.Id}"))))
            .ThenBy(n => n.Id, StringComparer.Ordinal);
    }
}
