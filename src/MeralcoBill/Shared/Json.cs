using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeralcoBill.Shared;

/// <summary>Tolerant reading: Meralco's API is undocumented, so numbers may be strings and wrappers may change.</summary>
public static class Json
{
    /// <summary>Every object in the tree, outermost first.</summary>
    public static IEnumerable<JsonObject> Objects(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                yield return o;
                foreach (var child in o.SelectMany(p => Objects(p.Value)))
                {
                    yield return child;
                }
                break;
            case JsonArray a:
                foreach (var child in a.SelectMany(Objects))
                {
                    yield return child;
                }
                break;
        }
    }

    public static string? Text(JsonNode? node) => node is not JsonValue v
        ? null
        : v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToJsonString(),
            _ => null,
        };

    public static decimal? Number(JsonNode? node) =>
        Text(node) is { } s && decimal.TryParse(s.Replace("₱", "").Trim(), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static bool Flag(JsonNode? node) => Text(node)?.ToLowerInvariant() is "true" or "1" or "yes";

    /// <summary>Names and types only, never values: safe to log when the API changes.</summary>
    public static string Shape(JsonNode? node, int depth = 0) => node switch
    {
        null => "null",
        _ when depth > 6 => "...",
        JsonObject o => "{" + string.Join(", ", o.Select(p => $"{p.Key}: {Shape(p.Value, depth + 1)}")) + "}",
        JsonArray a => a.Count == 0 ? "[]" : $"[{a.Count} x {Shape(a[0], depth + 1)}]",
        _ => node.GetValueKind().ToString().ToLowerInvariant() + (Number(node) switch { 0 => " (zero)", < 0 => " (negative)", _ => "" }),
    };
}
