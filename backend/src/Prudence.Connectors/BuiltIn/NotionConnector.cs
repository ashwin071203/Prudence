using System.Runtime.CompilerServices;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

public sealed class NotionConnector : IConnector, ISyncSource
{
    public const string ApiBase = "https://api.notion.com/v1";
    public const string ApiVersion = "2022-06-28";
    private const int MaxObjects = 2000;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "notion",
        Name = "Notion",
        Version = "1.0.0",
        Category = "Knowledge",
        Publisher = "PRUDENCE",
        Summary = "Pages and databases explicitly shared with the PRUDENCE integration.",
        Description = "Reads pages, databases and their properties. Notion only exposes content that a workspace member has " +
                      "shared with the integration, so PRUDENCE sees exactly what you choose and nothing else.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.Bearer,
            Fields = [new CredentialField("token", "Internal integration secret", Placeholder: "ntn_… or secret_…",
                Help: "From notion.so/profile/integrations → your integration → Internal Integration Secret.",
                Pattern: "^(ntn_|secret_)[A-Za-z0-9]{20,}$")],
            Scopes = ["Read content"],
        },
        Resources =
        [
            new ResourceSpec { Key = "pages", Name = "Pages", Description = "Page titles, properties and block content.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "last_edited_time" },
            new ResourceSpec { Key = "databases", Name = "Databases", Description = "Database schemas and rows.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "last_edited_time" },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true },
        Permissions = ["Read pages and databases shared with the integration"],
        SetupSteps =
        [
            "Open notion.so/profile/integrations → New integration (type: Internal) for your workspace.",
            "Capabilities: Read content only. Leave Update and Insert unchecked.",
            "Copy the Internal Integration Secret and paste it below.",
            "In Notion, open each page or database to include → ••• → Connections → add your integration.",
        ],
        Limitations =
        [
            "Content not shared with the integration is invisible to PRUDENCE.",
            "Notion allows about 3 requests per second per integration; large workspaces sync gradually.",
            "Page content is read one level deep (top-level blocks, up to 1,000 per page); nested blocks are not expanded in this version.",
        ],
        DocumentationUrl = "https://developers.notion.com/docs/create-a-notion-integration",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var me = await Send(context, HttpMethod.Get, "/users/me", null, ct);
        var name = me.Json.Str("name") ?? "Notion integration";
        var workspace = (me.Json?["bot"] as JsonObject).Str("workspace_name");
        return ConnectionCheck.Success(workspace is null ? name : $"{name} in {workspace}", ["read_content"]);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var samples = new Dictionary<string, List<JsonObject>> { ["page"] = [], ["database"] = [] };
        var limitations = new List<string>();
        string? cursor = null;
        var truncated = false;

        do
        {
            var body = new JsonObject { ["page_size"] = 100 };
            if (cursor is not null) body["start_cursor"] = cursor;
            var page = await Send(context, HttpMethod.Post, "/search", body, ct);
            foreach (var item in page.Json.Objects("results"))
            {
                if (resources.Count >= MaxObjects) { truncated = true; break; }
                var type = item.Str("object") ?? "page";
                if (samples.TryGetValue(type, out var list) && list.Count < 25) list.Add(item);
                var parent = item["parent"] as JsonObject;
                var parentId = parent.Str("page_id") ?? parent.Str("database_id");
                resources.Add(new DiscoveredResource(
                    $"{type}:{item.Str("id")}", Title(item), type,
                    item.Bool("archived") == true || item.Bool("in_trash") == true ? ResourceAccess.Limited : ResourceAccess.Available,
                    ParentKey: parentId is null ? null : (parent.Str("type") == "database_id" ? "database:" : "page:") + parentId,
                    ProviderId: item.Str("id"),
                    Url: item.Str("url"),
                    LimitationReason: item.Bool("archived") == true || item.Bool("in_trash") == true ? "In Notion's trash." : null));
            }
            cursor = page.Json.Bool("has_more") == true ? page.Json.Str("next_cursor") : null;
        } while (cursor is not null && !truncated);

        if (resources.Count == 0)
            limitations.Add("Nothing is shared with the integration yet. In Notion, add it under ••• → Connections on the pages you want included.");
        if (truncated) limitations.Add($"Discovery stopped at {MaxObjects} pages and databases.");

        // Keep parent links only when the parent itself is visible; otherwise the page appears at top level.
        var keys = resources.Select(r => r.Key).ToHashSet();
        resources = resources.Select(r => r.ParentKey is not null && !keys.Contains(r.ParentKey) ? r with { ParentKey = null } : r).ToList();

        return new DiscoveryResult(resources, limitations, truncated, samples
            .Where(s => s.Value.Count > 0)
            .ToDictionary(s => s.Key, s => SchemaInference.Infer(s.Value)));
    }


    // ---------- Sync ----------

    private const int MaxBlocksPerPage = 1000;

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType switch
    {
        "page" => ["pages", "blocks"],
        "database" => ["databases", "rows"],
        _ => [],
    };

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var id = request.ProviderId ?? request.ResourceKey[(request.ResourceKey.IndexOf(':') + 1)..];
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-fA-F-]{32,36}$"))
            throw new ConnectorConfigurationException($"'{request.ResourceKey}' is not a Notion page or database.");

        if (request.ResourceType == "page")
        {
            var page = (await Send(context, HttpMethod.Get, $"/pages/{id}", null, ct)).Object;
            var edited = page.Str("last_edited_time");
            yield return new RecordMessage(new SourceRecord("pages", id, page, Title(page), page.Str("url"), edited));

            // Block content is re-read only when the page changed since the last checkpoint.
            var cursor = request.Cursor("page");
            if (cursor is null || SyncHelpers.Later(cursor, edited) != cursor)
            {
                string? next = null;
                var count = 0;
                do
                {
                    var blocks = await Send(context, HttpMethod.Get, $"/blocks/{id}/children?page_size=100" + (next is null ? "" : $"&start_cursor={Uri.EscapeDataString(next)}"), null, ct);
                    foreach (var block in blocks.Json.Objects("results"))
                    {
                        count++;
                        yield return new RecordMessage(new SourceRecord("blocks", block.Str("id")!, block, BlockText(block), page.Str("url"), block.Str("last_edited_time")));
                    }
                    next = blocks.Json.Bool("has_more") == true ? blocks.Json.Str("next_cursor") : null;
                } while (next is not null && count < MaxBlocksPerPage);
                if (next is not null) yield return new LogMessage("warn", $"{Title(page)}: only the first {MaxBlocksPerPage} blocks were read.");
                else yield return new CompleteMessage("blocks");
                if (edited is not null) yield return new StateMessage("page", edited);
            }
            yield break;
        }

        var database = (await Send(context, HttpMethod.Get, $"/databases/{id}", null, ct)).Object;
        yield return new RecordMessage(new SourceRecord("databases", id, database, Title(database), database.Str("url"), database.Str("last_edited_time")));

        var since = request.Cursor("rows");
        string? start = null;
        var newest = since;
        do
        {
            var body = new JsonObject
            {
                ["page_size"] = 100,
                ["sorts"] = new JsonArray(new JsonObject { ["timestamp"] = "last_edited_time", ["direction"] = "ascending" }),
            };
            if (since is not null)
                body["filter"] = new JsonObject { ["timestamp"] = "last_edited_time", ["last_edited_time"] = new JsonObject { ["on_or_after"] = since } };
            if (start is not null) body["start_cursor"] = start;
            var rows = await Send(context, HttpMethod.Post, $"/databases/{id}/query", body, ct);
            foreach (var row in rows.Json.Objects("results"))
            {
                newest = SyncHelpers.Later(newest, row.Str("last_edited_time"));
                yield return new RecordMessage(new SourceRecord("rows", row.Str("id")!, row, Title(row), row.Str("url"), row.Str("last_edited_time"),
                    Deleted: row.Bool("archived") == true || row.Bool("in_trash") == true));
            }
            if (newest is not null) yield return new StateMessage("rows", newest);
            start = rows.Json.Bool("has_more") == true ? rows.Json.Str("next_cursor") : null;
        } while (start is not null);
        if (!request.Incremental) yield return new CompleteMessage("rows");
    }

    private static string? BlockText(JsonObject block)
    {
        var type = block.Str("type");
        if (type is null || block[type] is not JsonObject content || content["rich_text"] is not JsonArray rich) return type;
        var text = PlainText(rich);
        return text is null ? type : text.Length > 120 ? text[..120] + "…" : text;
    }

    private static string Title(JsonObject item)
    {
        // Databases: title is a rich-text array. Pages: the property whose type is "title".
        if (item["title"] is JsonArray dbTitle) return PlainText(dbTitle) ?? "Untitled database";
        if (item["properties"] is JsonObject props)
            foreach (var (_, prop) in props)
                if (prop.Str("type") == "title" && prop?["title"] is JsonArray t)
                    return PlainText(t) ?? "Untitled";
        return "Untitled";
    }

    private static string? PlainText(JsonArray rich)
    {
        var text = string.Concat(rich.OfType<JsonObject>().Select(r => r.Str("plain_text")));
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static Task<ProviderResponse> Send(ConnectorContext context, HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        var token = context.RequireCredential("token");
        return ProviderHttp.SendAsync(context, () =>
        {
            var req = new HttpRequestMessage(method, ApiBase + path);
            ProviderHttp.Bearer(token)(req);
            req.Headers.TryAddWithoutValidation("Notion-Version", ApiVersion);
            if (body is not null) req.Content = JsonContent.Create(body);
            return req;
        }, ct);
    }
}
