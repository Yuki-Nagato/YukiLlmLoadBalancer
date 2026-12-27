using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Primitives;

namespace YukiLlmLoadBalancer;

/// <summary>One version of the configuration, with the upstreams created from it.</summary>
public sealed class RoutingTable(GatewayOptions options) {
    public GatewayOptions Options { get; } = options;
    public IReadOnlyDictionary<string, Upstream[]> Models { get; } = options.Models.ToDictionary(model => model.Name, model => model.Upstreams.Select(upstream => new Upstream(upstream, options.CooldownSeconds)).ToArray());
}

/// <summary>Holds the active configuration and replaces it as a whole when appsettings.json changes. Running requests keep the old one.</summary>
public sealed class Router {
    private readonly IConfiguration _configuration;
    private readonly ILogger<Router> _logger;
    private volatile RoutingTable _current;

    public Router(IConfiguration configuration, ILogger<Router> logger) {
        _configuration = configuration;
        _logger = logger;
        _current = CreateTable(GatewayOptions.Load(configuration));
        // A file with a syntax error never triggers a reload, so it has to be reported separately
        foreach (var file in ((IConfigurationRoot)configuration).Providers.OfType<JsonConfigurationProvider>()) {
            file.Source.OnLoadException = context => logger.LogError(context.Exception, "{File} cannot be read, keeping the previous configuration", file.Source.Path);
        }
        ChangeToken.OnChange(configuration.GetReloadToken, Reload);
    }

    public RoutingTable Current => _current;

    /// <summary>Orders upstreams by rendezvous hashing: a client always gets the same order, and when an upstream drops out only its own clients move to another one.</summary>
    public static IEnumerable<Upstream> Rank(IEnumerable<Upstream> upstreams, string client) => upstreams.OrderBy(upstream => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{client}\n{upstream.Options.Id}"))), StringComparer.Ordinal);

    private RoutingTable CreateTable(GatewayOptions options) {
        var table = new RoutingTable(options);
        _logger.LogInformation("Configuration loaded: {Models} models, {Upstreams} upstreams", table.Models.Count, table.Models.Values.Sum(upstreams => upstreams.Length));
        if (options.Admin.IsPublic) {
            _logger.LogWarning("The admin pages are public and show all conversations and credentials. Set LoadBalancer:Admin to require a login.");
        }
        return table;
    }

    private void Reload() {
        try {
            var options = GatewayOptions.Load(_configuration);
            // This also runs when other settings change, and on macOS sometimes without any change. The upstreams keep their state then.
            if (JsonSerializer.Serialize(options) != JsonSerializer.Serialize(_current.Options)) {
                _current = CreateTable(options);
            }
        }
        catch (Exception ex) {
            _logger.LogError(ex, "The new configuration is invalid, keeping the previous one");
        }
    }
}
