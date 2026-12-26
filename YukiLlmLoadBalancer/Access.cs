using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace YukiLlmLoadBalancer;

/// <summary>A login for the admin pages and tokens for the API. Each of them is public until it is configured.</summary>
public static class Access {
    public static async Task RequireLogin(HttpContext http, RequestDelegate next) {
        // The pages show conversations and credentials
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        var admin = http.RequestServices.GetRequiredService<Router>().Current.Options.Admin;
        if (admin.IsPublic || HasCredentials(http, "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{admin.Username}:{admin.Password}")))) {
            await next(http);
            return;
        }
        LogRejection(http);
        http.Response.StatusCode = 401;
        http.Response.Headers.WWWAuthenticate = "Basic realm=\"YukiLlmLoadBalancer\", charset=\"UTF-8\"";
    }

    public static async ValueTask<object?> RequireToken(EndpointFilterInvocationContext context, EndpointFilterDelegate next) {
        var http = context.HttpContext;
        var tokens = http.RequestServices.GetRequiredService<Router>().Current.Options.BearerTokens;
        if (tokens is null or [] || tokens.Any(token => HasCredentials(http, "Bearer", token))) {
            return await next(context);
        }
        LogRejection(http);
        http.Response.Headers.WWWAuthenticate = "Bearer";
        return ApiError.Result(401, "invalid_api_key", "The Authorization header does not contain a valid token.");
    }

    private static bool HasCredentials(HttpContext http, string scheme, string expected) {
        if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var actual) || !actual.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual.Parameter ?? ""), Encoding.UTF8.GetBytes(expected));
    }

    private static void LogRejection(HttpContext http) {
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Access));
        logger.LogWarning("Rejected {Method} {Path} from {Ip}: missing or wrong credentials", http.Request.Method, http.Request.Path, http.Connection.RemoteIpAddress);
    }
}
