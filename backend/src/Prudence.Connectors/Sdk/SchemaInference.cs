using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prudence.Connectors.Sdk;

/// <summary>
/// Infers a flat field schema from sample records. Types: string, datetime, integer, number, boolean, object,
/// array. A field is nullable when it is null or absent in any sample. Conflicting types widen
/// (integer + number → number; anything else → string).
/// </summary>
public static class SchemaInference
{
    public static IReadOnlyList<FieldSchema> Infer(IEnumerable<JsonObject> samples, int maxFields = 200)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var nullable = new HashSet<string>(StringComparer.Ordinal);
        var seenIn = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        var count = 0;

        foreach (var record in samples)
        {
            count++;
            foreach (var (name, value) in record)
            {
                if (!types.ContainsKey(name) && !nullable.Contains(name))
                {
                    if (order.Count >= maxFields) continue;
                    order.Add(name);
                }
                seenIn[name] = seenIn.GetValueOrDefault(name) + 1;
                var t = TypeOf(value);
                if (t is null) { nullable.Add(name); continue; }
                types[name] = types.TryGetValue(name, out var existing) ? Widen(existing, t) : t;
            }
        }

        return order.Select(name => new FieldSchema(
            name,
            types.GetValueOrDefault(name, "string"),
            nullable.Contains(name) || seenIn.GetValueOrDefault(name) < count)).ToList();
    }

    private static string? TypeOf(JsonNode? node) => node switch
    {
        null => null,
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => v.TryGetValue<long>(out _) ? "integer" : "number",
            JsonValueKind.String => v.TryGetValue<string>(out var s) && LooksLikeDate(s) ? "datetime" : "string",
            JsonValueKind.Null => null,
            _ => "string",
        },
        _ => "string",
    };

    private static bool LooksLikeDate(string s) =>
        s.Length is >= 10 and <= 40 && char.IsDigit(s[0]) && s[4] == '-' && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _);

    private static string Widen(string a, string b) => (a, b) switch
    {
        _ when a == b => a,
        ("integer", "number") or ("number", "integer") => "number",
        ("datetime", "string") or ("string", "datetime") => "string",
        _ => "string",
    };
}
