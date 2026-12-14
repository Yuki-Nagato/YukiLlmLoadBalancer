using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace YukiLlmLoadBalancer;

public sealed class AdminAccess(IConfiguration configuration) : IAuthorizationFilter {
    public void OnAuthorization(AuthorizationFilterContext context) {
        var response = context.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        var password = configuration["LoadBalancer:AdminPassword"];
        if (string.IsNullOrWhiteSpace(password)) {
            context.Result = new NotFoundResult();
            return;
        }
        var header = context.HttpContext.Request.Headers.Authorization;
        if (AuthenticationHeaderValue.TryParse(header, out var auth) &&
            auth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) && auth.Parameter != null) {
            var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{password}"));
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(auth.Parameter))) {
                return;
            }
        }
        response.Headers.WWWAuthenticate = "Basic realm=\"LLM gateway\", charset=\"UTF-8\"";
        context.Result = new UnauthorizedResult();
    }
}
