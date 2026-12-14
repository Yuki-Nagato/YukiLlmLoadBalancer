using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using YukiLlmLoadBalancer.Logging;
using YukiLlmLoadBalancer.Proxy;

namespace YukiLlmLoadBalancer;

public class Program {
    public static void Main(string[] args) => Build(args).Run();

    public static WebApplication Build(string[] args) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            Args = args,
            ApplicationName = typeof(Program).Assembly.GetName().Name
        });
        var settings = builder.Configuration.GetSection("LoadBalancer");
        builder.WebHost.ConfigureKestrel(server => server.Limits.MinRequestBodyDataRate = null);
        builder.Services.AddSingleton(settings.GetSection("RequestLog").Get<LogOptions>() ?? new());
        builder.Services.AddSingleton(_ => UpstreamTransport.CreateClient());
        builder.Services.AddSingleton<HealthService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HealthService>());
        builder.Services.AddSingleton<LogStore>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LogStore>());
        builder.Services.AddControllers();
        builder.Services.AddOpenApi();
        builder.Services.AddRazorPages(options => options.Conventions.ConfigureFilter(new AdminAccess(builder.Configuration)));

        var app = builder.Build();
        var proxies = settings.GetSection("KnownProxies").Get<string[]>() ?? [];
        if (proxies.Length > 0) {
            var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            foreach (var proxy in proxies) {
                forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
            }
            app.UseForwardedHeaders(forwarded);
        }
        if (app.Environment.IsDevelopment()) {
            app.MapOpenApi();
        }
        app.UseStaticFiles();
        app.MapRazorPages();
        app.MapControllers();
        return app;
    }
}
