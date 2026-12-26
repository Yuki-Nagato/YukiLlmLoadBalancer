using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace YukiLlmLoadBalancer.Pages;

public class DetailModel(RequestLogStore store) : PageModel {
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public RequestLog Log { get; private set; } = new();
    public List<(string Title, string Text)> Conversation { get; } = [];

    public IActionResult OnGet(string id) {
        if (store.Find(id) is not { } log) {
            return NotFound();
        }
        Log = log;
        try {
            AddMessages(JsonNode.Parse(log.Request ?? "null")?["messages"]);
            foreach (var choice in JsonNode.Parse(log.Response ?? "null")?["choices"] as JsonArray ?? []) {
                AddMessages(new JsonArray(choice?["message"]?.DeepClone()));
            }
        }
        catch (Exception ex) when (Json.IsError(ex)) {
            // Rejected requests can have any shape. Whatever cannot be shown as a conversation is still part of the raw data.
        }
        return Page();
    }

    private void AddMessages(JsonNode? messages) {
        foreach (var message in (messages as JsonArray ?? []).OfType<JsonObject>()) {
            var role = message["role"]?.ToString() ?? "assistant";
            Add($"{role}（推理）", message["reasoning_content"] ?? message["reasoning"]);
            if (message["content"] is JsonArray parts) {
                foreach (var part in parts) {
                    Add(role, part?["text"] ?? $"[{part?["type"]}]");
                }
            }
            else {
                Add(role, message["content"]);
            }
            Add($"{role}（工具调用）", message["tool_calls"]?.ToJsonString(Indented));
        }
    }

    private void Add(string title, JsonNode? text) {
        if (text?.ToString() is { Length: > 0 } value) {
            Conversation.Add((title, value));
        }
    }

    public static string? Format(string? text) {
        try {
            return JsonNode.Parse(text ?? "null")?.ToJsonString(Indented);
        }
        catch (Exception ex) when (Json.IsError(ex)) {
            return text;
        }
    }
}
