using Microsoft.Extensions.FileProviders;
using NLog.Web;

namespace YukiLlmLoadBalancer;

public static class Program {
    public static void Main(string[] args) {
        // Lets a released executable find its settings no matter which folder it is started from
        if (!File.Exists("appsettings.json")) {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        }
        Build(args).Run();
    }

    public static WebApplication Build(string[] args) {
        // The name is needed to find the admin pages when the tests start the gateway
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ApplicationName = typeof(Program).Assembly.GetName().Name });
        builder.Logging.ClearProviders();
        // NLog only writes the log. Which messages are written is decided by the "Logging" section.
        builder.Host.UseNLog(new NLogAspNetCoreOptions { RemoveLoggerFactoryFilter = false });
        builder.WebHost.ConfigureKestrel(server => {
            // The gateway has its own timeouts, and requests may have any size
            server.Limits.MaxRequestBodySize = null;
            server.Limits.MinRequestBodyDataRate = null;
            server.Limits.MinResponseDataRate = null;
        });
        builder.Environment.WebRootFileProvider = new EmbeddedFileProvider(typeof(Program).Assembly, "YukiLlmLoadBalancer.wwwroot");
        builder.Services.AddSingleton<Router>();
        builder.Services.AddSingleton<RequestLogStore>();
        builder.Services.AddSingleton<ChatEndpoint>();
        builder.Services.AddRazorPages();
        builder.Services.AddOpenApi(options => options.AddDocumentTransformer(ApiDocument.AddTokenLogin));

        var app = builder.Build();
        // Created now, so that an invalid configuration or an unusable database stops the startup
        app.Services.GetRequiredService<RequestLogStore>();

        app.UseStaticFiles();
        app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "v1"));
        app.UseRouting();
        app.UseWhen(http => http.Request.Path.StartsWithSegments("/admin"), admin => admin.Use(Access.RequireLogin));
        app.MapOpenApi();
        app.MapRazorPages();

        var api = app.MapGroup("/v1").AddEndpointFilter(Access.RequireToken);
        api.MapGet("/models", (Router router) => Results.Json(new {
            @object = "list",
            data = router.Current.Models.Keys.Select(id => new { id, @object = "model", created = 0, owned_by = "YukiLlmLoadBalancer" })
        })).WithSummary("List the configured models");
        api.MapPost("/chat/completions", (HttpContext http, ChatEndpoint chat) => chat.HandleAsync(http))
            .WithSummary("Forward a chat request to an upstream")
            .AddOpenApiOperationTransformer(ApiDocument.AddChatExample);

        // Also catches known paths with a wrong method, which would otherwise be answered with 405
        app.MapFallback("{*path}", () => ApiError.Result(404, "not_found", "Unknown endpoint.")).ExcludeFromDescription();
        return app;
    }
}
