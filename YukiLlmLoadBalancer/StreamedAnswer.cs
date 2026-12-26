using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YukiLlmLoadBalancer;

/// <summary>Puts the chunks of a stream together, in the format of an answer that was not streamed.</summary>
public sealed class StreamedAnswer {
    private readonly JsonObject _answer = [];
    private readonly Dictionary<(JsonObject Parent, string Name), StringBuilder> _texts = [];

    public bool HasText => _texts.Values.Any(text => text.Length > 0);

    public void Add(JsonObject chunk) => Merge(_answer, chunk, inDelta: false);

    public JsonObject ToJson() {
        foreach (var ((parent, name), text) in _texts) {
            parent[name] = text.ToString();
        }
        if (_answer.ContainsKey("object")) {
            _answer["object"] = "chat.completion";
        }
        return _answer;
    }

    /// <summary>Text inside a "delta" is appended. Everything else, such as the ID or the token usage, is replaced by its latest value.</summary>
    private void Merge(JsonObject target, JsonObject source, bool inDelta) {
        foreach (var (name, value) in source) {
            switch (value) {
                case JsonObject part:
                    var isDelta = name == "delta";
                    var key = isDelta ? "message" : name;
                    if (target[key] is not JsonObject whole) {
                        target[key] = whole = [];
                    }
                    Merge(whole, part, inDelta || isDelta);
                    break;
                case JsonArray items:
                    if (target[name] is not JsonArray list) {
                        target[name] = list = [];
                    }
                    foreach (var item in items) {
                        MergeItem(list, item, inDelta);
                    }
                    break;
                case JsonValue scalar:
                    var text = scalar.GetValueKind() == JsonValueKind.String ? scalar.GetValue<string>() : null;
                    if (text != null && inDelta && name is not ("id" or "type" or "role" or "format")) {
                        if (!_texts.TryGetValue((target, name), out var builder)) {
                            _texts[(target, name)] = builder = new StringBuilder();
                        }
                        builder.Append(text);
                    }
                    else if (text != "") {
                        target[name] = scalar.DeepClone();
                    }
                    break;
            }
        }
    }

    /// <summary>Choices and tool calls carry an "index" that tells which item a chunk continues.</summary>
    private void MergeItem(JsonArray list, JsonNode? item, bool inDelta) {
        if (item is not JsonObject part) {
            list.Add(item?.DeepClone());
            return;
        }
        var whole = part["index"] is { } index ? list.OfType<JsonObject>().FirstOrDefault(other => JsonNode.DeepEquals(other["index"], index)) : null;
        if (whole == null) {
            list.Add(whole = []);
        }
        Merge(whole, part, inDelta);
    }
}
