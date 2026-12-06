using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Normalization;

/// <summary>
/// Jira Cloud projects and issues. The changelog is read so assignment and status history are dated by Jira itself:
/// the graph knows who was assigned when, not only who is assigned now.
/// </summary>
public sealed class JiraNormalizer : INormalizer
{
    public string Name => "Jira Cloud";
    public string Version => "jira-1";
    public bool Handles(string connectorKey) => connectorKey == "jira";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        var host = Host(input);
        var d = input.Data;
        if (input.Stream == "project") Project(host, d, input, r);
        else if (input.Stream == "issues") Issue(host, d, input, r);
        return r;
    }

    private static string Host(NormalizationInput input)
    {
        var site = input.Config.TryGetValue("siteUrl", out var s) ? s : null;
        return Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : input.InstallationId.ToString();
    }

    public static string ProjectKey(string host, string id) => $"jira:{host}:project:{id}";
    public static string IssueKey(string host, string id) => $"jira:{host}:issue:{id}";

    private static void Project(string host, JsonObject d, NormalizationInput input, NormalizationResult r)
    {
        var id = d.Str("id") ?? input.ExternalId;
        var key = d.Str("key");
        var self = EntityRef.Of(ProjectKey(host, id));
        r.Entities.Add(new EntityDraft(EntityKinds.Project, ProjectKey(host, id), $"{d.Str("name")}{(key is null ? "" : $" ({key})")}",
            RefKey: key is null ? null : $"jira-project:{key}",
            Status: d.Bool("archived") == true ? "archived" : "active",
            Attributes: new JsonObject
            {
                ["key"] = key,
                ["type"] = d.Str("projectTypeKey"),
                ["category"] = (d["projectCategory"] as JsonObject).Str("name"),
                ["system"] = "Jira",
            },
            SourceUrl: input.SourceUrl));
        r.Relate(self, RelationTypes.LedBy, r.Person(User(d["lead"])));
        r.Remember(self, "project", d.Str("name") ?? key ?? id, TextTools.AdfText(d["description"]), null, url: input.SourceUrl);
    }

    private static void Issue(string host, JsonObject d, NormalizationInput input, NormalizationResult r)
    {
        var id = d.Str("id") ?? input.ExternalId;
        var issueKey = d.Str("key") ?? id;
        var f = d["fields"] as JsonObject ?? [];
        var summary = f.Str("summary") ?? input.Title ?? issueKey;
        var status = f["status"] as JsonObject;
        var category = (status?["statusCategory"] as JsonObject).Str("key") switch
        {
            "new" => StatusCategories.Open,
            "indeterminate" => StatusCategories.InProgress,
            "done" => StatusCategories.Done,
            _ => StatusCategories.Unknown,
        };
        var self = EntityRef.Of(IssueKey(host, id));
        var created = TextTools.Time(f, "created");
        var updated = TextTools.Time(f, "updated");

        r.Entities.Add(new EntityDraft(EntityKinds.WorkItem, IssueKey(host, id), $"{issueKey} {summary}", RefKey: $"jira:{issueKey}",
            Status: status.Str("name"), StatusCategory: category,
            Attributes: new JsonObject
            {
                ["key"] = issueKey,
                ["type"] = (f["issuetype"] as JsonObject).Str("name"),
                ["priority"] = (f["priority"] as JsonObject).Str("name"),
                ["labels"] = f["labels"]?.DeepClone(),
                ["due"] = f.Str("duedate"),
                ["resolved_at"] = f.Str("resolutiondate"),
                ["resolution"] = (f["resolution"] as JsonObject).Str("name"),
                ["story_points"] = f["customfield_10016"] is JsonValue sp ? sp.DeepClone() : null,
                ["system"] = "Jira",
            },
            SourceUrl: input.SourceUrl, CreatedAt: created, UpdatedAt: updated));

        if (f["project"] is JsonObject project && project.Str("id") is { } projectId)
        {
            r.Entities.Add(new EntityDraft(EntityKinds.Project, ProjectKey(host, projectId), $"{project.Str("name")} ({project.Str("key")})", Primary: false,
                RefKey: $"jira-project:{project.Str("key")}"));
            r.Relate(self, RelationTypes.PartOf, EntityRef.Of(ProjectKey(host, projectId)));
        }
        if (f["parent"] is JsonObject parent && parent.Str("id") is { } parentId)
        {
            r.Entities.Add(new EntityDraft(EntityKinds.WorkItem, IssueKey(host, parentId), $"{parent.Str("key")} {(parent["fields"] as JsonObject).Str("summary")}".Trim(),
                Primary: false, RefKey: $"jira:{parent.Str("key")}"));
            r.Relate(self, RelationTypes.ChildOf, EntityRef.Of(IssueKey(host, parentId)));
        }

        var reporter = r.Person(User(f["reporter"]));
        r.Relate(self, RelationTypes.ReportedBy, reporter);
        Links(host, self, f, r);

        // Assignment over time, from the changelog. The current assignee closes the last open interval.
        var histories = (d["changelog"] as JsonObject)?["histories"] as JsonArray;
        var changes = (histories ?? []).OfType<JsonObject>()
            .Select(h => (At: TextTools.Time(h, "created"), Author: h["author"], Id: h.Str("id"), Items: (h["items"] as JsonArray ?? []).OfType<JsonObject>().ToList()))
            .Where(h => h.At is not null)
            .OrderBy(h => h.At)
            .ToList();
        var assigneeChanges = changes.SelectMany(h => h.Items.Where(i => i.Str("field") == "assignee" || i.Str("fieldId") == "assignee").Select(i => (h.At, h.Author, Item: i))).ToList();
        var currentAssignee = User(f["assignee"]);
        if (assigneeChanges.Count == 0)
        {
            r.Relate(self, RelationTypes.AssignedTo, r.Person(currentAssignee));
        }
        else
        {
            // Before the first change, the "from" account held the issue since creation.
            var first = assigneeChanges[0].Item;
            if (first.Str("from") is { } initial)
                r.Relate(self, RelationTypes.AssignedTo, r.Person(Account(initial, first.Str("fromString"))), created ?? assigneeChanges[0].At, assigneeChanges[0].At, RelationMethods.History);
            for (var i = 0; i < assigneeChanges.Count; i++)
            {
                var (at, _, item) = assigneeChanges[i];
                if (item.Str("to") is not { } to) continue;
                DateTimeOffset? until = i + 1 < assigneeChanges.Count ? assigneeChanges[i + 1].At : null;
                var who = currentAssignee?.ExternalId == to && until is null ? currentAssignee : Account(to, item.Str("toString"));
                r.Relate(self, RelationTypes.AssignedTo, r.Person(who), at, until, RelationMethods.History);
            }
        }

        r.Event($"jira:{id}:created", self, "created", created, $"{issueKey} created: {TextTools.Clip(summary, 120)}", reporter);
        foreach (var (at, author, historyId, items) in changes)
        {
            var actor = r.Person(User(author));
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var field = item.Str("field");
                if (field == "status")
                    r.Event($"jira:{id}:history:{historyId}:{i}", self, "status_changed", at,
                        $"{issueKey} moved from {item.Str("fromString") ?? "—"} to {item.Str("toString") ?? "—"}", actor,
                        new JsonObject { ["from"] = item.Str("fromString"), ["to"] = item.Str("toString") });
                else if (field == "assignee")
                    r.Event($"jira:{id}:history:{historyId}:{i}", self, item.Str("to") is null ? "unassigned" : "assigned", at,
                        item.Str("to") is null ? $"{issueKey} unassigned (was {item.Str("fromString") ?? "unassigned"})"
                                               : $"{issueKey} assigned to {item.Str("toString") ?? "someone"}", actor,
                        new JsonObject { ["from"] = item.Str("fromString"), ["to"] = item.Str("toString") });
                else if (field is "priority" or "duedate" or "Sprint" or "Fix Version" or "resolution")
                    r.Event($"jira:{id}:history:{historyId}:{i}", self, "changed", at,
                        $"{issueKey} {field}: {item.Str("fromString") ?? "—"} → {item.Str("toString") ?? "—"}", actor,
                        new JsonObject { ["field"] = field, ["from"] = item.Str("fromString"), ["to"] = item.Str("toString") });
            }
        }

        var description = TextTools.AdfText(f["description"]);
        r.Remember(self, "work item", $"{issueKey} {summary}", $"{issueKey} {summary}\n\n{description}".Trim(), updated ?? created, reporter, input.SourceUrl);
        foreach (var refKey in TextTools.References(description))
            if (refKey != $"jira:{issueKey}")
                r.Relate(self, RelationTypes.References, EntityRef.ByRef(refKey), method: RelationMethods.TextReference, confidence: 0.9);

        if ((f["comment"] as JsonObject)?["comments"] is JsonArray comments)
            foreach (var c in comments.OfType<JsonObject>())
            {
                var text = TextTools.AdfText(c["body"]);
                var author = r.Person(User(c["author"]));
                r.Remember(self, "comment", $"Comment on {issueKey}", text, TextTools.Time(c, "created"), author, input.SourceUrl);
                foreach (var refKey in TextTools.References(text))
                    if (refKey != $"jira:{issueKey}")
                        r.Relate(self, RelationTypes.References, EntityRef.ByRef(refKey), method: RelationMethods.TextReference, confidence: 0.9);
            }
    }

    /// <summary>Issue links. Jira names both directions; outward links read "this {outward} that".</summary>
    private static void Links(string host, EntityRef self, JsonObject f, NormalizationResult r)
    {
        if (f["issuelinks"] is not JsonArray links) return;
        foreach (var link in links.OfType<JsonObject>())
        {
            var typeName = ((link["type"] as JsonObject).Str("name") ?? "").ToLowerInvariant();
            var type = typeName switch
            {
                "blocks" => RelationTypes.Blocks,
                "duplicate" => RelationTypes.Duplicates,
                _ => RelationTypes.RelatesTo,
            };
            if (link["outwardIssue"] is JsonObject outward && outward.Str("id") is { } oid)
            {
                r.Entities.Add(new EntityDraft(EntityKinds.WorkItem, IssueKey(host, oid), $"{outward.Str("key")} {(outward["fields"] as JsonObject).Str("summary")}".Trim(), Primary: false, RefKey: $"jira:{outward.Str("key")}"));
                r.Relate(self, type, EntityRef.Of(IssueKey(host, oid)));
            }
            else if (link["inwardIssue"] is JsonObject inward && inward.Str("id") is { } iid)
            {
                // Recorded in the outward direction, so both issues' copies of a link describe the same edge.
                r.Entities.Add(new EntityDraft(EntityKinds.WorkItem, IssueKey(host, iid), $"{inward.Str("key")} {(inward["fields"] as JsonObject).Str("summary")}".Trim(), Primary: false, RefKey: $"jira:{inward.Str("key")}"));
                r.Relate(EntityRef.Of(IssueKey(host, iid)), type, self);
            }
        }
    }

    public static IdentityRef? User(JsonNode? user)
    {
        if (user is not JsonObject u || u.Str("accountId") is not { } id) return null;
        return new IdentityRef("atlassian", id, TextTools.Email(u.Str("emailAddress")), u.Str("displayName"), null, u.Str("accountType") == "app");
    }

    private static IdentityRef Account(string accountId, string? name) => new("atlassian", accountId, null, name);
}
