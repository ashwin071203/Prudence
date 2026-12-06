using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Normalization;

/// <summary>
/// Slack channels, top-level messages and workspace members. Messages become searchable memory attached to their
/// channel; a message that mentions a work item links that item to the channel (<c>discussed_in</c>). People are not
/// linked to individual messages in the graph — PRUDENCE does not build per-person message histories.
/// </summary>
public sealed partial class SlackNormalizer : INormalizer
{
    public string Name => "Slack";
    public string Version => "slack-1";
    public bool Handles(string connectorKey) => connectorKey == "slack";

    public static string ChannelKey(Guid installation, string channelId) => $"slack:{installation}:channel:{channelId}";
    public static string Namespace(Guid installation) => $"slack:{installation}";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        var d = input.Data;
        if (input.Stream == "users")
        {
            if (d.Str("id") is { } id && d.Bool("is_bot") != true && d.Str("id") != "USLACKBOT")
            {
                var profile = d["profile"] as JsonObject;
                r.Person(new IdentityRef(Namespace(input.InstallationId), id, TextTools.Email(profile.Str("email")),
                    profile.Str("real_name") ?? d.Str("real_name") ?? profile.Str("display_name") ?? d.Str("name"), d.Str("name")));
            }
            return r;
        }
        if (input.Stream != "messages") return r;

        var channelId = input.ResourceKey.StartsWith("channel:", StringComparison.Ordinal) ? input.ResourceKey[8..] : input.ResourceKey;
        var channelName = input.ResourceName ?? channelId;
        var channel = EntityRef.Of(ChannelKey(input.InstallationId, channelId));
        r.Entities.Add(new EntityDraft(EntityKinds.Channel, ChannelKey(input.InstallationId, channelId), channelName, Primary: false,
            Attributes: new JsonObject { ["system"] = "Slack", ["private"] = input.ResourceType == "private_channel" }));

        var text = Clean(d.Str("text"));
        if (string.IsNullOrWhiteSpace(text)) return r;
        var at = TextTools.UnixSeconds(d.Str("ts"));
        EntityRef? author = null;
        if (d.Str("bot_id") is null && d.Str("user") is { } user)
        {
            var profile = d["user_profile"] as JsonObject;
            author = r.Person(new IdentityRef(Namespace(input.InstallationId), user, null, profile.Str("real_name") ?? profile.Str("display_name"), profile.Str("name")));
        }
        r.Remember(channel, "message", $"Message in {channelName}", text, at, author, input.SourceUrl);
        foreach (var refKey in TextTools.References(text))
            r.Relate(EntityRef.ByRef(refKey), RelationTypes.DiscussedIn, channel, method: RelationMethods.TextReference, confidence: 0.9);
        return r;
    }

    /// <summary>Slack markup → readable text: links keep their label and target, channel mentions their name.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = LinkWithLabel().Replace(text, m => m.Groups[1].Value.StartsWith('#') || m.Groups[1].Value.StartsWith('@')
            ? (m.Groups[1].Value.StartsWith("#C") ? "#" + m.Groups[2].Value : "@" + m.Groups[2].Value)
            : $"{m.Groups[2].Value} ({m.Groups[1].Value})");
        text = UserMention().Replace(text, "@member");
        text = BareLink().Replace(text, "$1");
        return text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&").Trim();
    }

    [GeneratedRegex(@"<([^<>|]+)\|([^<>]+)>")]
    private static partial Regex LinkWithLabel();
    [GeneratedRegex(@"<@[A-Z0-9]+>")]
    private static partial Regex UserMention();
    [GeneratedRegex(@"<((?:https?|mailto):[^<>]+)>")]
    private static partial Regex BareLink();
}

/// <summary>Notion pages (with top-level block text), databases and database rows.</summary>
public sealed class NotionNormalizer : INormalizer
{
    public string Name => "Notion";
    public string Version => "notion-1";
    public bool Handles(string connectorKey) => connectorKey == "notion";

    public static string PageKey(string id) => $"notion:page:{id.Replace("-", "").ToLowerInvariant()}";
    public static string DatabaseKey(string id) => $"notion:database:{id.Replace("-", "").ToLowerInvariant()}";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        var d = input.Data;
        switch (input.Stream)
        {
            case "pages":
            case "rows":
                Page(input, d, r);
                break;
            case "databases":
            {
                var id = d.Str("id") ?? input.ExternalId;
                var title = TextTools.NotionText(d["title"]) ?? input.Title ?? "Untitled database";
                r.Entities.Add(new EntityDraft(EntityKinds.Database, DatabaseKey(id), title,
                    Attributes: new JsonObject { ["system"] = "Notion", ["properties"] = d["properties"] is JsonObject p ? new JsonArray(p.Select(kv => (JsonNode?)JsonValue.Create(kv.Key)).ToArray()) : null },
                    SourceUrl: d.Str("url"), CreatedAt: TextTools.Time(d, "created_time"), UpdatedAt: TextTools.Time(d, "last_edited_time")));
                r.Remember(EntityRef.Of(DatabaseKey(id)), "database", title, TextTools.NotionText(d["description"]), TextTools.Time(d, "last_edited_time"), url: d.Str("url"));
                Parent(d, EntityRef.Of(DatabaseKey(id)), r);
                break;
            }
            case "blocks":
            {
                // Block text belongs to its page; the resource key names the page.
                var pageId = (d["parent"] as JsonObject).Str("page_id") ?? (input.ResourceKey.StartsWith("page:") ? input.ResourceKey[5..] : null);
                if (pageId is null) break;
                var type = d.Str("type");
                var text = type is not null && d[type] is JsonObject content ? TextTools.NotionText(content["rich_text"]) : null;
                if (text is null || text.Length < 3) break;
                var page = EntityRef.Of(PageKey(pageId));
                r.Entities.Add(new EntityDraft(EntityKinds.Document, PageKey(pageId), input.ResourceName ?? "Notion page", Primary: false));
                r.Remember(page, "document", input.ResourceName ?? "Notion page", text, TextTools.Time(d, "last_edited_time"), url: input.SourceUrl);
                foreach (var refKey in TextTools.References(text))
                    r.Relate(page, RelationTypes.References, EntityRef.ByRef(refKey), method: RelationMethods.TextReference, confidence: 0.9);
                break;
            }
        }
        return r;
    }

    private static void Page(NormalizationInput input, JsonObject d, NormalizationResult r)
    {
        var id = d.Str("id") ?? input.ExternalId;
        var props = d["properties"] as JsonObject ?? [];
        string? title = null, status = null;
        var attrs = new JsonObject { ["system"] = "Notion" };
        var people = new List<(string Property, IdentityRef Identity)>();
        var lines = new List<string>();
        foreach (var (name, prop) in props)
        {
            if (prop is not JsonObject p) continue;
            var type = p.Str("type");
            string? value = type switch
            {
                "title" => TextTools.NotionText(p["title"]),
                "rich_text" => TextTools.NotionText(p["rich_text"]),
                "status" => (p["status"] as JsonObject).Str("name"),
                "select" => (p["select"] as JsonObject).Str("name"),
                "multi_select" => p["multi_select"] is JsonArray ms ? string.Join(", ", ms.OfType<JsonObject>().Select(o => o.Str("name"))) : null,
                "date" => (p["date"] as JsonObject).Str("start"),
                "number" => p["number"]?.ToJsonString(),
                "checkbox" => p["checkbox"]?.ToJsonString(),
                "url" => p.Str("url"),
                "email" => p.Str("email"),
                _ => null,
            };
            if (type == "title") title = value;
            if (type == "people" && p["people"] is JsonArray ppl)
                foreach (var person in ppl.OfType<JsonObject>())
                    if (User(person) is { } identity) people.Add((name, identity));
            if (value is null) continue;
            if (type != "title") { attrs[Slug(name)] = value; lines.Add($"{name}: {value}"); }
            if ((type is "status" or "select") && name.Equals("status", StringComparison.OrdinalIgnoreCase)) status = value;
        }
        title ??= input.Title ?? "Untitled";

        var parentDb = (d["parent"] as JsonObject).Str("database_id");
        var isTask = parentDb is not null && status is not null;
        var self = EntityRef.Of(PageKey(id));
        r.Entities.Add(new EntityDraft(isTask ? EntityKinds.WorkItem : EntityKinds.Document, PageKey(id), title,
            Status: status ?? (d.Bool("archived") == true || d.Bool("in_trash") == true ? "archived" : null),
            StatusCategory: isTask ? Category(status) : null,
            Attributes: attrs, SourceUrl: d.Str("url"), CreatedAt: TextTools.Time(d, "created_time"), UpdatedAt: TextTools.Time(d, "last_edited_time")));
        Parent(d, self, r);

        foreach (var (property, identity) in people)
        {
            var type = property.Contains("assign", StringComparison.OrdinalIgnoreCase) || property.Contains("owner", StringComparison.OrdinalIgnoreCase)
                ? (isTask ? RelationTypes.AssignedTo : RelationTypes.OwnedBy) : RelationTypes.RelatesTo;
            r.Relate(self, type, r.Person(identity));
        }
        var creator = r.Person(User(d["created_by"]));
        if (!isTask) r.Relate(self, RelationTypes.OwnedBy, creator);
        r.Relate(self, RelationTypes.LastEditedBy, r.Person(User(d["last_edited_by"])));

        r.Event($"notion:{id}:created", self, "created", TextTools.Time(d, "created_time"), $"{(isTask ? "Item" : "Page")} created in Notion: {TextTools.Clip(title, 120)}", creator);
        r.Remember(self, isTask ? "work item" : "document", title, $"{title}\n{string.Join("\n", lines)}".Trim(), TextTools.Time(d, "last_edited_time"), creator, d.Str("url"));
    }

    private static void Parent(JsonObject d, EntityRef self, NormalizationResult r)
    {
        var parent = d["parent"] as JsonObject;
        if (parent.Str("database_id") is { } db)
        {
            r.Entities.Add(new EntityDraft(EntityKinds.Database, DatabaseKey(db), "Notion database", Primary: false));
            r.Relate(self, RelationTypes.PartOf, EntityRef.Of(DatabaseKey(db)));
        }
        else if (parent.Str("page_id") is { } page)
        {
            r.Entities.Add(new EntityDraft(EntityKinds.Document, PageKey(page), "Notion page", Primary: false));
            r.Relate(self, RelationTypes.PartOf, EntityRef.Of(PageKey(page)));
        }
    }

    /// <summary>Common status names mapped to a lifecycle; anything else stays "unknown" with its own name kept.</summary>
    public static string Category(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "done" or "complete" or "completed" or "shipped" or "closed" or "resolved" => StatusCategories.Done,
        "in progress" or "doing" or "in review" or "review" or "started" or "active" => StatusCategories.InProgress,
        "not started" or "todo" or "to do" or "backlog" or "open" or "new" or "planned" => StatusCategories.Open,
        "cancelled" or "canceled" or "won't do" or "abandoned" => StatusCategories.Cancelled,
        _ => StatusCategories.Unknown,
    };

    /// <summary>Notion returns names and e-mails for people properties, but only ids for page authors; ids alone are not linked.</summary>
    private static IdentityRef? User(JsonNode? node)
    {
        if (node is not JsonObject u || u.Str("id") is not { } id) return null;
        var email = TextTools.Email((u["person"] as JsonObject).Str("email"));
        var name = u.Str("name");
        if (name is null && email is null) return null;
        return new IdentityRef("notion", id, email, name, null, u.Str("type") == "bot");
    }

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
}

/// <summary>Google Drive file metadata and Google Calendar events.</summary>
public sealed class GoogleNormalizer : INormalizer
{
    public string Name => "Google Workspace";
    public string Version => "google-1";
    public bool Handles(string connectorKey) => connectorKey is "google-drive" or "google-calendar";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        if (input.ConnectorKey == "google-drive" && input.Stream == "files") File(input, input.Data, r);
        if (input.ConnectorKey == "google-calendar" && input.Stream == "events") Event(input, input.Data, r);
        return r;
    }

    public static IdentityRef? Google(JsonNode? node)
    {
        if (node is not JsonObject u) return null;
        var email = TextTools.Email(u.Str("emailAddress") ?? u.Str("email"));
        if (email is null || u.Bool("resource") == true || email.EndsWith("resource.calendar.google.com", StringComparison.Ordinal)) return null;
        return new IdentityRef("google", email, email, u.Str("displayName"));
    }

    private static void File(NormalizationInput input, JsonObject d, NormalizationResult r)
    {
        var id = d.Str("id") ?? input.ExternalId;
        var key = $"gdrive:file:{id}";
        var self = EntityRef.Of(key);
        var name = d.Str("name") ?? input.Title ?? "Untitled file";
        var mime = d.Str("mimeType");
        var isFolder = mime == "application/vnd.google-apps.folder";
        r.Entities.Add(new EntityDraft(EntityKinds.Document, key, name,
            Status: d.Bool("trashed") == true ? "trashed" : null,
            Attributes: new JsonObject
            {
                ["system"] = "Google Drive",
                ["mime_type"] = mime,
                ["folder"] = isFolder,
                ["shared"] = d.Bool("shared"),
                ["size"] = d.Str("size"),
            },
            SourceUrl: d.Str("webViewLink"), CreatedAt: TextTools.Time(d, "createdTime"), UpdatedAt: TextTools.Time(d, "modifiedTime")));
        if (d["parents"] is JsonArray parents && parents.FirstOrDefault()?.GetValue<string>() is { } parent)
        {
            r.Entities.Add(new EntityDraft(EntityKinds.Document, $"gdrive:file:{parent}", "Drive folder", Primary: false));
            r.Relate(self, RelationTypes.PartOf, EntityRef.Of($"gdrive:file:{parent}"));
        }
        if (d["owners"] is JsonArray owners)
            foreach (var o in owners) r.Relate(self, RelationTypes.OwnedBy, r.Person(Google(o)));
        var editor = r.Person(Google(d["lastModifyingUser"]));
        r.Relate(self, RelationTypes.LastEditedBy, editor);
        r.Event($"gdrive:{id}:created", self, "created", TextTools.Time(d, "createdTime"), $"{(isFolder ? "Folder" : "File")} created in Drive: {TextTools.Clip(name, 120)}");
        if (d.Str("modifiedTime") is { } modified && modified != d.Str("createdTime"))
            r.Event($"gdrive:{id}:modified:{modified}", self, "modified", TextTools.Time(modified), $"Drive file modified: {TextTools.Clip(name, 120)}", editor);
        // Drive is read with a metadata-only scope: the name and description are all the text there is.
        r.Remember(self, "document", name, $"{name}\n{d.Str("description")}".Trim(), TextTools.Time(d, "modifiedTime"), editor, d.Str("webViewLink"));
    }

    private static void Event(NormalizationInput input, JsonObject d, NormalizationResult r)
    {
        var id = d.Str("id") ?? input.ExternalId;
        var key = $"gcal:event:{id}";
        var self = EntityRef.Of(key);
        var title = d.Str("summary") ?? "(no title)";
        var start = Start(d["start"]);
        var end = Start(d["end"]);
        var cancelled = d.Str("status") == "cancelled";
        var attendees = d["attendees"] as JsonArray ?? [];
        r.Entities.Add(new EntityDraft(EntityKinds.Meeting, key, title,
            Status: d.Str("status"), StatusCategory: cancelled ? StatusCategories.Cancelled : StatusCategories.Scheduled,
            Attributes: new JsonObject
            {
                ["system"] = "Google Calendar",
                ["start"] = start?.ToString("O"),
                ["end"] = end?.ToString("O"),
                ["all_day"] = (d["start"] as JsonObject).Str("date") is not null,
                ["recurring"] = d.Str("recurringEventId") is not null || d["recurrence"] is JsonArray,
                ["attendees"] = attendees.Count,
                ["calendar"] = input.ResourceName,
            },
            SourceUrl: d.Str("htmlLink"), CreatedAt: TextTools.Time(d, "created"), UpdatedAt: TextTools.Time(d, "updated")));
        var organizer = r.Person(Google(d["organizer"]));
        r.Relate(self, RelationTypes.OrganizedBy, organizer);
        foreach (var a in attendees.OfType<JsonObject>())
            if (Google(a) is { } invitee && invitee.ExternalId != (d["organizer"] as JsonObject).Str("email")?.ToLowerInvariant())
                r.Relate(self, RelationTypes.Invites, r.Person(invitee));
        if (cancelled) r.Event($"gcal:{id}:cancelled", self, "meeting_cancelled", TextTools.Time(d, "updated"), $"Meeting cancelled: {TextTools.Clip(title, 120)}", organizer);
        else r.Event($"gcal:{id}:at:{start:O}", self, "meeting", start, $"Meeting: {TextTools.Clip(title, 120)} ({attendees.Count} invited)", organizer);
        var description = d.Str("description");
        r.Remember(self, "meeting", title, $"{title}\n{description}".Trim(), start, organizer, d.Str("htmlLink"));
        foreach (var refKey in TextTools.References(description))
            r.Relate(EntityRef.ByRef(refKey), RelationTypes.DiscussedIn, self, method: RelationMethods.TextReference, confidence: 0.9);
    }

    private static DateTimeOffset? Start(JsonNode? node) =>
        TextTools.Time(node, "dateTime") ?? TextTools.Time(node, "date");
}

/// <summary>
/// Custom REST/GraphQL connectors, Airbyte sources and anything without a dedicated normalizer: each record becomes a
/// generic entity with its scalar fields, and its text becomes searchable. No relationships are guessed.
/// </summary>
public sealed class GenericNormalizer : INormalizer
{
    public string Name => "Generic mapping";
    public string Version => "generic-2";

    /// <summary>Fields that conventionally name a record. Anything else is not guessed at: the title falls back to "{source} #{id}".</summary>
    private static readonly string[] TitleFields = ["name", "title", "summary", "subject", "display_name", "displayName", "label", "full_name"];
    public bool Handles(string connectorKey) => true;

    public static string Key(NormalizationInput input) => $"record:{input.InstallationId}:{input.ResourceKey}:{input.Stream}:{input.ExternalId}";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        var attrs = new JsonObject();
        var lines = new List<string>();
        foreach (var (name, value) in input.Data)
        {
            if (attrs.Count >= 30) break;
            if (value is JsonValue v && v.GetValueKind() is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number
                or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            {
                attrs[name] = v.DeepClone();
                var s = v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
                lines.Add($"{name}: {TextTools.Clip(s, 400)}");
            }
        }
        var self = EntityRef.Of(Key(input));
        var named = TitleFields.Select(f => input.Data[f]).OfType<JsonValue>()
            .Where(v => v.GetValueKind() == System.Text.Json.JsonValueKind.String).Select(v => v.GetValue<string>().Trim()).FirstOrDefault(t => t.Length > 0);
        var title = TextTools.Clip(named ?? (input.Title is { Length: > 0 } t0 && t0 != input.ExternalId ? t0 : $"{input.ResourceName ?? input.Stream} #{input.ExternalId}"), 200);
        attrs["stream"] = input.Stream;
        if (input.ResourceName is not null) attrs["source"] = input.ResourceName;
        r.Entities.Add(new EntityDraft(EntityKinds.Record, Key(input), title,
            Attributes: attrs,
            SourceUrl: input.SourceUrl, UpdatedAt: TextTools.Time(input.ProviderUpdatedAt)));
        r.Remember(self, "record", title, string.Join("\n", lines), TextTools.Time(input.ProviderUpdatedAt), url: input.SourceUrl);
        return r;
    }
}
