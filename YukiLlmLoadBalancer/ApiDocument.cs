using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace YukiLlmLoadBalancer;

/// <summary>Completes the generated API description, so that both endpoints can be called from the Swagger page.</summary>
public static class ApiDocument {
    public static Task AddTokenLogin(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken token) {
        // Without a server list the page calls the address it was opened with, which also works behind a reverse proxy
        document.Servers?.Clear();
        if (context.ApplicationServices.GetRequiredService<Router>().Current.Options.BearerTokens is { Length: > 0 }) {
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme> {
                ["Bearer"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" }
            };
            document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] }];
        }
        return Task.CompletedTask;
    }

    public static Task AddChatExample(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken token) {
        var example = new JsonObject {
            ["model"] = context.ApplicationServices.GetRequiredService<Router>().Current.Models.Keys.FirstOrDefault(),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hello" }),
            ["stream"] = false
        };
        operation.RequestBody = new OpenApiRequestBody {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Example = example } }
        };
        return Task.CompletedTask;
    }
}
