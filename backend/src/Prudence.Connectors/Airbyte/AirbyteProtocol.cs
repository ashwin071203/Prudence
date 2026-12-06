using System.Text.Json;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Airbyte;

/// <summary>One line of Airbyte protocol output. Anything that is not a protocol message is ignored.</summary>
public sealed record AirbyteMessage(string Type, JsonObject Body);

/// <summary>
/// Minimal reader for the Airbyte protocol (v0): newline-delimited JSON messages on a source's standard output.
/// See https://docs.airbyte.com/understanding-airbyte/airbyte-protocol.
/// </summary>
public static class AirbyteProtocol
{
    public static AirbyteMessage? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject obj || obj.Str("type") is not { } type) return null;
            return new AirbyteMessage(type, obj);
        }
        catch (JsonException)
        {
            return null; // sources sometimes print plain text; it is not protocol output
        }
    }

    /// <summary>Stream descriptor key, e.g. <c>public.users</c> or <c>users</c>.</summary>
    public static string StreamKey(string name, string? ns) => string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

    public static string? ErrorMessage(AirbyteMessage message)
    {
        if (message.Type != "TRACE") return null;
        var trace = message.Body["trace"] as JsonObject;
        if (trace.Str("type") != "ERROR") return null;
        var error = trace?["error"] as JsonObject;
        return error.Str("message") ?? error.Str("internal_message") ?? "The source reported an error.";
    }

    /// <summary>Field list derived from a stream's JSON schema (top level only).</summary>
    public static IReadOnlyList<FieldSchema> Fields(JsonObject? schema)
    {
        if (schema?["properties"] is not JsonObject props) return [];
        var list = new List<FieldSchema>();
        foreach (var (name, def) in props)
        {
            var (type, nullable) = def?["type"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var t) => (t, false),
                JsonArray a => (a.Select(x => x?.GetValue<string>()).FirstOrDefault(x => x != "null") ?? "null", a.Any(x => x?.GetValue<string>() == "null")),
                _ => ("unknown", true),
            };
            if (def.Str("format") is { } format && type == "string") type = format switch { "date-time" => "datetime", "date" => "date", _ => type };
            list.Add(new FieldSchema(name, type, nullable));
            if (list.Count >= 200) break;
        }
        return list;
    }
}
