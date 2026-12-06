using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Normalization;

/// <summary>Deterministic text utilities shared by normalizers. Nothing here calls a model.</summary>
public static partial class TextTools
{
    public const int MaxReferencesPerText = 20;

    /// <summary>
    /// Reference keys mentioned in free text: Jira issue keys ("jira:ABC-12"), GitHub issues and pull requests
    /// ("gh:owner/repo#12") from URLs, "owner/repo#12" and — when <paramref name="repository"/> is known — bare "#12".
    /// References only ever resolve to entities that exist, so a false match (e.g. "UTF-8") links nothing.
    /// </summary>
    public static IReadOnlyList<string> References(string? text, string? repository = null)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var refs = new List<string>();
        void Add(string r) { if (!refs.Contains(r) && refs.Count < MaxReferencesPerText) refs.Add(r); }

        foreach (Match m in GitHubUrl().Matches(text)) Add($"gh:{m.Groups[1].Value.ToLowerInvariant()}/{m.Groups[2].Value.ToLowerInvariant()}#{m.Groups[3].Value}");
        foreach (Match m in GitHubQualified().Matches(text)) Add($"gh:{m.Groups[1].Value.ToLowerInvariant()}/{m.Groups[2].Value.ToLowerInvariant()}#{m.Groups[3].Value}");
        if (repository is not null)
            foreach (Match m in GitHubBare().Matches(text)) Add($"gh:{repository.ToLowerInvariant()}#{m.Groups[1].Value}");
        foreach (Match m in JiraKey().Matches(text)) Add($"jira:{m.Groups[1].Value}");
        return refs;
    }

    /// <summary>GitHub closing keywords ("fixes #12") — these become <c>resolves</c> rather than <c>references</c>.</summary>
    public static IReadOnlySet<string> ClosingReferences(string? text, string? repository)
    {
        var set = new HashSet<string>();
        if (string.IsNullOrEmpty(text)) return set;
        foreach (Match m in Closing().Matches(text))
        {
            var target = m.Groups[1].Value;
            var q = GitHubQualified().Match(target);
            if (q.Success) set.Add($"gh:{q.Groups[1].Value.ToLowerInvariant()}/{q.Groups[2].Value.ToLowerInvariant()}#{q.Groups[3].Value}");
            else if (repository is not null && target.StartsWith('#')) set.Add($"gh:{repository.ToLowerInvariant()}#{target[1..]}");
        }
        return set;
    }

    /// <summary>Plain text from an Atlassian Document Format node (Jira descriptions and comments), or a plain string.</summary>
    public static string? AdfText(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v) return v.TryGetValue<string>(out var s) ? s : null;
        var sb = new StringBuilder();
        Walk(node, sb);
        var text = MultiNewline().Replace(sb.ToString(), "\n\n").Trim();
        return text.Length == 0 ? null : text;

        static void Walk(JsonNode? n, StringBuilder sb)
        {
            if (n is not JsonObject o) return;
            var type = o.Str("type");
            if (type == "text") { sb.Append(o.Str("text")); return; }
            if (type == "hardBreak") { sb.Append('\n'); return; }
            if (type is "mention" && o["attrs"] is JsonObject attrs) { sb.Append(attrs.Str("text")); return; }
            if (o["content"] is JsonArray children)
                foreach (var c in children) Walk(c, sb);
            if (type is "paragraph" or "heading" or "listItem" or "codeBlock" or "blockquote" or "tableRow") sb.Append('\n');
        }
    }

    /// <summary>Concatenated plain text of a Notion rich-text array.</summary>
    public static string? NotionText(JsonNode? rich)
    {
        if (rich is not JsonArray arr) return null;
        var text = string.Concat(arr.OfType<JsonObject>().Select(r => r.Str("plain_text"))).Trim();
        return text.Length == 0 ? null : text;
    }

    public static DateTimeOffset? Time(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    public static DateTimeOffset? Time(JsonNode? node, string property) => Time(node.Str(property));

    /// <summary>Slack-style "1712345678.000100" timestamps.</summary>
    public static DateTimeOffset? UnixSeconds(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000)) : null;

    /// <summary>Lower-cased, trimmed e-mail address, or null when the value is not an address.</summary>
    public static string? Email(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var e = value.Trim().ToLowerInvariant();
        return EmailShape().IsMatch(e) ? e : null;
    }

    /// <summary>Normalized personal name for comparison: lower case, letters and digits only, single spaces.</summary>
    public static string? NameKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var decomposed = name.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        var key = Spaces().Replace(sb.ToString(), " ").Trim();
        return key.Length == 0 ? null : key;
    }

    /// <summary>
    /// Splits long text into overlapping chunks on paragraph or sentence boundaries, so each memory item stays within
    /// a small embedding model's context and citations point at a precise passage.
    /// </summary>
    public static IReadOnlyList<string> Chunk(string text, int size = 1200, int overlap = 150)
    {
        text = text.Trim();
        if (text.Length <= size) return text.Length == 0 ? [] : [text];
        var chunks = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                var window = text[start..end];
                var cut = window.LastIndexOf("\n\n", StringComparison.Ordinal);
                if (cut < size / 2) cut = window.LastIndexOf(". ", StringComparison.Ordinal) + 1;
                if (cut < size / 2) cut = window.LastIndexOf(' ');
                if (cut > size / 3) end = start + cut;
            }
            chunks.Add(text[start..end].Trim());
            if (end >= text.Length) break;
            start = Math.Max(end - overlap, start + 1);
            // Start the next chunk on a word boundary.
            var space = text.IndexOf(' ', start);
            if (space > 0 && space < end) start = space + 1;
        }
        return chunks.Where(c => c.Length > 0).ToList();
    }

    /// <summary>
    /// Keyword signals on memory text. They are labelled as keyword matches in the product — not as understood
    /// decisions or blockers — until the agent runtime (Milestone 5) can verify them.
    /// </summary>
    public static IReadOnlyList<string> Signals(string text)
    {
        var tags = new List<string>();
        if (DecisionSignal().IsMatch(text)) tags.Add("decision");
        if (BlockerSignal().IsMatch(text)) tags.Add("blocker");
        if (RiskSignal().IsMatch(text)) tags.Add("risk");
        return tags;
    }

    public static string Clip(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max].TrimEnd() + "…";

    [GeneratedRegex(@"https?://github\.com/([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)/(?:issues|pull)/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubUrl();
    [GeneratedRegex(@"(?<![\w/.-])([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)#(\d+)\b")]
    private static partial Regex GitHubQualified();
    [GeneratedRegex(@"(?<![\w/#&])#(\d{1,7})\b")]
    private static partial Regex GitHubBare();
    [GeneratedRegex(@"(?<![A-Za-z0-9_-])([A-Z][A-Z0-9_]{1,9}-[1-9]\d{0,6})(?![A-Za-z0-9-])")]
    private static partial Regex JiraKey();
    [GeneratedRegex(@"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s*:?\s+((?:[A-Za-z0-9-]+/[A-Za-z0-9._-]+)?#\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Closing();
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiNewline();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailShape();
    [GeneratedRegex(@"\b(we(?:'ve| have)? decided|decision\s*:|decided to|agreed (?:to|that|on)|we will go with|we'll go with|final call)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DecisionSignal();
    [GeneratedRegex(@"\b(blocked (?:by|on)|blocker|blocking|can(?:no|')t proceed|waiting on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlockerSignal();
    [GeneratedRegex(@"\b(at risk|risk of|might slip|will slip|behind schedule|delayed|slipping)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskSignal();
}
