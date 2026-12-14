using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Pages;

public class DetailModel(LogStore store) : PageModel {
    public RequestLog Entry { get; private set; } = new();
    public List<(string Role, string Text)> Messages { get; } = [];
    public string? Notice { get; private set; }

    public IActionResult OnGet(string id) {
        var log = store.Get(id);
        if (log == null) {
            return NotFound();
        }
        Entry = log;
        if (log.RequestBody != null) {
            try {
                using var json = JsonDocument.Parse(log.RequestBody);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array) {
                    foreach (var message in messages.EnumerateArray()) {
                        if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("role", out var role)) {
                            Messages.Add((role.ToString(), message.TryGetProperty("content", out var text) &&
                                text.ValueKind == JsonValueKind.String ? text.ToString() : message.ToString()));
                        }
                    }
                }
            }
            catch (JsonException) {
                Notice = "正文被截断或不是有效 JSON，请查看原始请求。";
            }
        }
        return Page();
    }
}
