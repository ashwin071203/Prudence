using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Prudence.Connectors.Sdk;

/// <summary>
/// A custom connector defined as data, not code. Organizations author these in the Developer area; PRUDENCE executes
/// them with the same HTTP layer, retry policy, outbound network guard and provenance rules as built-in connectors.
/// </summary>
public sealed record DeclarativeSpec
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string? Category { get; init; }
    public string Summary { get; init; } = "";
    public string? Description { get; init; }
    public string Protocol { get; init; } = "rest";
    public string BaseUrl { get; init; } = "";
    public DeclarativeAuth Auth { get; init; } = new();
    public DeclarativeCheck Check { get; init; } = new();
    public List<DeclarativeResource> Resources { get; init; } = [];
    public List<string> Limitations { get; init; } = [];
    public string? DocumentationUrl { get; init; }
}

public sealed record DeclarativeAuth
{
    /// <summary>none | bearer | api_key | basic</summary>
    public string Kind { get; init; } = "none";
    /// <summary>Header for api_key auth, e.g. X-Api-Key.</summary>
    public string? HeaderName { get; init; }
}

public sealed record DeclarativeCheck
{
    /// <summary>REST: path called to verify credentials.</summary>
    public string? Path { get; init; }
    /// <summary>GraphQL: query used to verify credentials.</summary>
    public string? Query { get; init; }
    /// <summary>Dot path to a human-readable identity in the response, e.g. "data.viewer.login".</summary>
    public string? IdentityField { get; init; }
}

public sealed record DeclarativeResource
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    /// <summary>REST path, relative to the base URL.</summary>
    public string? Path { get; init; }
    /// <summary>GraphQL query. May declare an <c>$after: String</c> variable for cursor pagination.</summary>
    public string? Query { get; init; }
    /// <summary>Dot path to the array of records; empty when the response itself is the array.</summary>
    public string? ItemsPath { get; init; }
    public string? TotalPath { get; init; }
    public List<string> PrimaryKey { get; init; } = ["id"];
    public string? CursorField { get; init; }
    public DeclarativePagination Pagination { get; init; } = new();
}

public sealed record DeclarativePagination
{
    /// <summary>none | link | cursor | page</summary>
    public string Type { get; init; } = "none";
    public string? CursorParam { get; init; }
    public string? NextCursorPath { get; init; }
    public string? PageParam { get; init; }
    public string? SizeParam { get; init; }
    public int? PageSize { get; init; }
}

public sealed record SpecIssue(string Path, string Message);

public static partial class DeclarativeSpecs
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    [GeneratedRegex("^[a-z][a-z0-9-]{2,39}$")] private static partial Regex KeyPattern();
    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")] private static partial Regex ResourceKeyPattern();
    [GeneratedRegex(@"^\d+\.\d+\.\d+$")] private static partial Regex SemVer();
    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")] private static partial Regex HeaderToken();

    private static readonly string[] ReservedHeaders = ["host", "content-length", "transfer-encoding", "connection", "cookie", "authorization"];

    public static string Template => JsonSerializer.Serialize(new DeclarativeSpec
    {
        Key = "acme-orders",
        Name = "Acme Orders",
        Version = "1.0.0",
        Category = "Commerce",
        Summary = "Orders and customers from the Acme commerce API.",
        Description = "Reads orders and customers. Read-only.",
        Protocol = "rest",
        BaseUrl = "https://api.acme.example",
        Auth = new DeclarativeAuth { Kind = "bearer" },
        Check = new DeclarativeCheck { Path = "/v1/me", IdentityField = "name" },
        Resources =
        [
            new DeclarativeResource
            {
                Key = "orders", Name = "Orders", Path = "/v1/orders", ItemsPath = "data", TotalPath = "meta.total",
                CursorField = "updated_at",
                Pagination = new DeclarativePagination { Type = "cursor", CursorParam = "cursor", NextCursorPath = "meta.next_cursor", SizeParam = "limit", PageSize = 100 },
            },
        ],
        Limitations = ["Only orders visible to the API key's store are included."],
    }, JsonOptions);

    /// <summary>Parses and validates a definition. Returns the spec only when there are no issues.</summary>
    public static (DeclarativeSpec? Spec, IReadOnlyList<SpecIssue> Issues) Parse(string json, OutboundPolicy policy)
    {
        DeclarativeSpec? spec;
        try
        {
            spec = JsonSerializer.Deserialize<DeclarativeSpec>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            var where = ex.Path is { Length: > 0 } p ? p : "$";
            return (null, [new SpecIssue(where, $"Invalid JSON{(ex.LineNumber is { } l ? $" at line {l + 1}" : "")}: {FirstSentence(ex.Message)}")]);
        }
        if (spec is null) return (null, [new SpecIssue("$", "The definition is empty.")]);
        var issues = Validate(spec, policy);
        return (issues.Count == 0 ? spec : null, issues);
    }

    public static IReadOnlyList<SpecIssue> Validate(DeclarativeSpec spec, OutboundPolicy policy)
    {
        var issues = new List<SpecIssue>();
        void Add(string path, string message) => issues.Add(new SpecIssue(path, message));

        if (!KeyPattern().IsMatch(spec.Key)) Add("$.key", "Use 3–40 lowercase letters, digits or hyphens, starting with a letter.");
        if (string.IsNullOrWhiteSpace(spec.Name) || spec.Name.Length > 80) Add("$.name", "A name of up to 80 characters is required.");
        if (!SemVer().IsMatch(spec.Version)) Add("$.version", "Use semantic versioning, e.g. 1.0.0.");
        if (string.IsNullOrWhiteSpace(spec.Summary) || spec.Summary.Length > 200) Add("$.summary", "A summary of up to 200 characters is required.");
        if (spec.Description?.Length > 2000) Add("$.description", "Keep the description under 2,000 characters.");
        if (spec.Category?.Length > 40) Add("$.category", "Keep the category under 40 characters.");
        if (spec.Protocol is not ("rest" or "graphql")) Add("$.protocol", "Protocol must be \"rest\" or \"graphql\".");

        var (_, urlError) = policy.ValidateUserUrl(spec.BaseUrl);
        if (urlError is not null) Add("$.baseUrl", urlError);
        else if (!string.IsNullOrEmpty(new Uri(spec.BaseUrl).Query)) Add("$.baseUrl", "The base URL must not contain a query string.");

        if (spec.Auth.Kind is not ("none" or "bearer" or "api_key" or "basic")) Add("$.auth.kind", "Auth kind must be none, bearer, api_key or basic.");
        if (spec.Auth.Kind == "api_key")
        {
            if (spec.Auth.HeaderName is null || !HeaderToken().IsMatch(spec.Auth.HeaderName)) Add("$.auth.headerName", "api_key auth needs a header name such as X-Api-Key.");
            else if (ReservedHeaders.Contains(spec.Auth.HeaderName.ToLowerInvariant())) Add("$.auth.headerName", $"{spec.Auth.HeaderName} cannot be used for an API key.");
        }

        if (spec.Protocol == "rest")
        {
            if (spec.Check.Path is null) Add("$.check.path", "A REST connector needs a check path that succeeds with valid credentials.");
            else ValidatePath("$.check.path", spec.Check.Path, Add);
        }
        else if (spec.Protocol == "graphql" && string.IsNullOrWhiteSpace(spec.Check.Query))
        {
            Add("$.check.query", "A GraphQL connector needs a check query, e.g. { __typename }.");
        }

        if (spec.Resources.Count > 50) Add("$.resources", "Define at most 50 resources.");
        var seen = new HashSet<string>();
        for (var i = 0; i < spec.Resources.Count; i++)
        {
            var r = spec.Resources[i];
            var at = $"$.resources[{i}]";
            if (!ResourceKeyPattern().IsMatch(r.Key)) Add($"{at}.key", "Use lowercase letters, digits or underscores, starting with a letter.");
            else if (!seen.Add(r.Key)) Add($"{at}.key", $"Duplicate resource key \"{r.Key}\".");
            if (string.IsNullOrWhiteSpace(r.Name)) Add($"{at}.name", "A resource name is required.");
            if (r.PrimaryKey.Count == 0) Add($"{at}.primaryKey", "At least one primary key field is required.");

            if (spec.Protocol == "rest")
            {
                if (r.Path is null) Add($"{at}.path", "A REST resource needs a path.");
                else ValidatePath($"{at}.path", r.Path, Add);
                switch (r.Pagination.Type)
                {
                    case "none" or "link": break;
                    case "cursor":
                        if (string.IsNullOrWhiteSpace(r.Pagination.CursorParam)) Add($"{at}.pagination.cursorParam", "Cursor pagination needs the query parameter name.");
                        if (string.IsNullOrWhiteSpace(r.Pagination.NextCursorPath)) Add($"{at}.pagination.nextCursorPath", "Cursor pagination needs the response path of the next cursor.");
                        break;
                    case "page":
                        if (string.IsNullOrWhiteSpace(r.Pagination.PageParam)) Add($"{at}.pagination.pageParam", "Page pagination needs the page parameter name.");
                        break;
                    default: Add($"{at}.pagination.type", "Pagination must be none, link, cursor or page."); break;
                }
            }
            else if (string.IsNullOrWhiteSpace(r.Query)) Add($"{at}.query", "A GraphQL resource needs a query.");
            else if (r.Query.Contains("mutation", StringComparison.OrdinalIgnoreCase)) Add($"{at}.query", "Resources are read-only; mutations are not allowed.");

            if (r.Pagination.PageSize is < 1 or > 1000) Add($"{at}.pagination.pageSize", "Page size must be between 1 and 1000.");
        }
        if (spec.Protocol == "graphql" && spec.Check.Query?.Contains("mutation", StringComparison.OrdinalIgnoreCase) == true)
            Add("$.check.query", "The check query must not be a mutation.");

        return issues;
    }

    private static void ValidatePath(string at, string path, Action<string, string> add)
    {
        if (!path.StartsWith('/') || path.StartsWith("//") || path.Contains("://") || path.Contains('\\') || path.Contains("..") || path.Contains('#'))
            add(at, "Use a path relative to the base URL that starts with a single \"/\".");
    }

    private static string FirstSentence(string message) => message.Split(". ")[0].TrimEnd('.') + ".";

    /// <summary>Resolves a dot path such as "data.items" against a JSON node. Empty or "$" returns the node itself.</summary>
    public static JsonNode? Select(JsonNode? node, string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "$") return node;
        foreach (var segment in path.TrimStart('$', '.').Split('.'))
        {
            node = node switch
            {
                JsonObject o => o[segment],
                JsonArray a when int.TryParse(segment, out var i) && i >= 0 && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }
}
