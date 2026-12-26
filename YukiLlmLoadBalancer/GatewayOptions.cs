namespace YukiLlmLoadBalancer;

/// <summary>The "LoadBalancer" section of appsettings.json.</summary>
public sealed class GatewayOptions {
    public ModelOptions[] Models { get; init; } = [];
    public double? CooldownSeconds { get; init; } = 30;
    public TimeoutOptions Timeouts { get; init; } = new();
    public string[]? BearerTokens { get; init; }
    public AdminOptions Admin { get; init; } = new();
    public RequestLogOptions RequestLog { get; init; } = new();

    public static GatewayOptions Load(IConfiguration configuration) {
        // Unknown keys are errors: a misspelled timeout would otherwise silently mean "no limit"
        var options = configuration.GetSection("LoadBalancer").Get<GatewayOptions>(binder => binder.ErrorOnUnknownConfiguration = true) ?? new();
        options.Validate();
        return options;
    }

    /// <summary>null, zero and negative settings mean "no limit", as does anything beyond the 49 days a timer can handle.</summary>
    public static TimeSpan Limit(double? seconds) => seconds is > 0 and < 4_000_000 ? TimeSpan.FromSeconds(seconds.Value) : Timeout.InfiniteTimeSpan;

    private void Validate() {
        Require(string.IsNullOrEmpty(Admin.Username) == string.IsNullOrEmpty(Admin.Password), "Admin needs both Username and Password, or neither.");
        Require(BearerTokens?.Any(string.IsNullOrWhiteSpace) != true, "BearerTokens must not contain an empty token.");
        Require(!string.IsNullOrWhiteSpace(RequestLog.DatabasePath), "RequestLog needs a DatabasePath.");
        foreach (var model in Models) {
            Require(!string.IsNullOrWhiteSpace(model.Name), "Every model needs a Name.");
            Require(Models.Count(other => other.Name == model.Name) == 1, $"Model {model.Name} is defined twice.");
            Require(model.Upstreams.Length > 0, $"Model {model.Name} needs at least one upstream.");
            foreach (var upstream in model.Upstreams) {
                var name = $"{model.Name}/{upstream.Id}";
                Require(!string.IsNullOrWhiteSpace(upstream.Id), $"Every upstream of model {model.Name} needs an Id.");
                Require(model.Upstreams.Count(other => other.Id == upstream.Id) == 1, $"The Id of {name} is used twice.");
                Require(!string.IsNullOrWhiteSpace(upstream.ModelId), $"{name} needs a ModelId.");
                Require(IsUrl(upstream.BaseUrl, "http", "https") && upstream.BaseUrl!.UserInfo == "", $"The BaseUrl of {name} must be an http or https URL without credentials or query.");
                Require(upstream.Proxy == null || IsUrl(upstream.Proxy, "http", "socks5"), $"The Proxy of {name} must be an http or socks5 URL.");
            }
        }
    }

    private static bool IsUrl(Uri? url, params string[] schemes) => url is { IsAbsoluteUri: true } && schemes.Contains(url.Scheme) && url.Query == "" && url.Fragment == "";

    private static void Require(bool condition, string message) {
        if (!condition) {
            throw new InvalidOperationException($"Invalid configuration: {message}");
        }
    }
}

public sealed class ModelOptions {
    public string Name { get; init; } = "";
    public UpstreamOptions[] Upstreams { get; init; } = [];
}

public sealed class UpstreamOptions {
    public string Id { get; init; } = "";
    public Uri? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public string ModelId { get; init; } = "";
    public Uri? Proxy { get; init; }
}

/// <summary>One limit for each <see cref="Phase"/>.</summary>
public sealed class TimeoutOptions {
    public double? DownstreamRequestBodySeconds { get; init; }
    public double? ProxyConnectSeconds { get; init; }
    public double? ProxyTunnelSeconds { get; init; }
    public double? UpstreamConnectSeconds { get; init; }
    public double? UpstreamTlsSeconds { get; init; }
    public double? UpstreamRequestSeconds { get; init; }
    public double? UpstreamResponseHeadersSeconds { get; init; }
    public double? UpstreamFirstContentSeconds { get; init; }
    public double? UpstreamStreamIdleSeconds { get; init; }
    public double? DownstreamResponseSeconds { get; init; }
}

public sealed class AdminOptions {
    public string? Username { get; init; }
    public string? Password { get; init; }
    public bool IsPublic => string.IsNullOrEmpty(Username);
}

public sealed class RequestLogOptions {
    public string DatabasePath { get; init; } = "data/request-log.db";
    public double? RetentionSeconds { get; init; } = 2592000;
}
