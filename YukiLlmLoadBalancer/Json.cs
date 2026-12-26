using System.Text.Encodings.Web;
using System.Text.Json;

namespace YukiLlmLoadBalancer;

public static class Json {
    /// <summary>Writes Chinese and other text as it is instead of as \uXXXX, which keeps the logs readable and searchable.</summary>
    public static readonly JsonSerializerOptions PlainText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Duplicate properties, broken Unicode characters and strings above 166 million characters are not reported as a JsonException.</summary>
    public static bool IsError(Exception ex) => ex is JsonException or ArgumentException or InvalidOperationException;
}
