using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Integrations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Demo;

/// <summary>
/// Stands in for the provider APIs of a demo integration. The real connector code (Jira, GitHub and Google Calendar
/// writers) runs unchanged and sends real HTTP requests; this handler answers them from the database instead of the
/// network, so an approved demo plan exercises the same code path as a real one while nothing leaves PRUDENCE.
/// Only the endpoints the writers use are emulated; anything else answers 404.
/// </summary>
public sealed partial class DemoSandboxHandler(IServiceScopeFactory scopes, Guid organizationId, Guid installationId, string connectorKey) : HttpMessageHandler
{
    public const string SandboxIdentity = "PRUDENCE demo sandbox";
    /// <summary>Jira issues created in the sandbox are numbered from here, above the scenario's own issues.</summary>
    public const int FirstCreatedIssueNumber = 301;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = organizationId;
        actor.OverrideKind = "system";
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();

        JsonObject? body = null;
        if (request.Content is not null)
        {
            var text = await request.Content.ReadAsStringAsync(ct);
            if (text.Length > 0) body = JsonNode.Parse(text) as JsonObject;
        }
        var uri = request.RequestUri!;
        var segments = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var sandbox = new Sandbox(db, organizationId, installationId);

        var response = connectorKey switch
        {
            "jira" => await JiraAsync(sandbox, request.Method, segments, body, uri, ct),
            "github" => await GitHubAsync(sandbox, request.Method, segments, body, ct),
            "google-calendar" => await CalendarAsync(sandbox, request.Method, segments, body, ct),
            _ => null,
        };
        return response ?? Reply(HttpStatusCode.NotFound, new JsonObject { ["message"] = $"The demo sandbox does not emulate {request.Method} {uri.AbsolutePath}." });
    }

    // ---------- Jira Cloud ----------

    private static async Task<HttpResponseMessage?> JiraAsync(Sandbox s, HttpMethod method, string[] p, JsonObject? body, Uri uri, CancellationToken ct)
    {
        var site = $"{uri.Scheme}://{uri.Host}";
        if (p is not ["rest", "api", "3", ..]) return null;
        var rest = p[3..];
        switch (rest)
        {
            case ["myself"] when method == HttpMethod.Get:
                return Ok(new JsonObject { ["displayName"] = SandboxIdentity, ["emailAddress"] = "sandbox@demo.invalid", ["active"] = true });

            case ["issue", "createmeta", var project, "issuetypes"] when method == HttpMethod.Get:
                if (!await s.HasResourceAsync($"project:{project}", ct)) return JiraError(HttpStatusCode.NotFound, $"No project could be found with key '{project}'.");
                return Ok(new JsonObject { ["issueTypes"] = new JsonArray(
                    new JsonObject { ["id"] = "10001", ["name"] = "Task", ["subtask"] = false },
                    new JsonObject { ["id"] = "10002", ["name"] = "Bug", ["subtask"] = false },
                    new JsonObject { ["id"] = "10003", ["name"] = "Sub-task", ["subtask"] = true }) });

            case ["issue"] when method == HttpMethod.Post:
            {
                var fields = body?["fields"] as JsonObject ?? [];
                var project = (fields["project"] as JsonObject).Str("key") ?? "";
                if (!await s.HasResourceAsync($"project:{project}", ct)) return JiraError(HttpStatusCode.BadRequest, $"Project '{project}' does not exist in the demo.");
                if (string.IsNullOrWhiteSpace(fields.Str("summary"))) return JiraError(HttpStatusCode.BadRequest, "Summary is required.");
                var number = FirstCreatedIssueNumber + await s.CountAsync(DemoSandboxKinds.JiraIssue, ct);
                var id = (90000 + number).ToString(CultureInfo.InvariantCulture);
                var key = $"{project}-{number}";
                var now = Iso(DateTimeOffset.UtcNow);
                var issue = new JsonObject
                {
                    ["id"] = id,
                    ["key"] = key,
                    ["self"] = $"{site}/rest/api/3/issue/{id}",
                    ["fields"] = new JsonObject
                    {
                        ["summary"] = fields.Str("summary"),
                        ["description"] = fields["description"]?.DeepClone(),
                        ["labels"] = fields["labels"]?.DeepClone() ?? new JsonArray(),
                        ["duedate"] = fields.Str("duedate"),
                        ["assignee"] = fields["assignee"]?.DeepClone(),
                        ["issuetype"] = new JsonObject { ["id"] = (fields["issuetype"] as JsonObject).Str("id") ?? "10001", ["name"] = "Task" },
                        ["project"] = new JsonObject { ["key"] = project },
                        ["status"] = JiraStatus("To Do"),
                        ["resolution"] = null,
                        ["created"] = now,
                        ["updated"] = now,
                        ["comment"] = new JsonObject { ["comments"] = new JsonArray() },
                    },
                };
                await s.AddAsync(DemoSandboxKinds.JiraIssue, project, id, key, issue, ct);
                return Reply(HttpStatusCode.Created, new JsonObject { ["id"] = id, ["key"] = key, ["self"] = issue.Str("self") });
            }

            case ["search", "jql"] when method == HttpMethod.Post:
            {
                var jql = body.Str("jql") ?? "";
                var label = JqlLabel().Match(jql);
                var issues = (await s.ListAsync(DemoSandboxKinds.JiraIssue, null, ct))
                    .Where(i => !label.Success || (i["fields"]?["labels"] as JsonArray)?.Any(l => l?.GetValue<string>() == label.Groups[1].Value) == true)
                    .OrderByDescending(i => i["fields"].Str("created"))
                    .Take((int)(body.Long("maxResults") ?? 50))
                    .Select(i => (JsonNode)i).ToArray();
                return Ok(new JsonObject { ["issues"] = new JsonArray(issues), ["isLast"] = true });
            }

            case ["issue", var idOrKey] when method == HttpMethod.Get:
                return await s.FindJiraAsync(idOrKey, ct) is { } hit ? Ok(hit.Node) : JiraError(HttpStatusCode.NotFound, "Issue does not exist or you do not have permission to see it.");

            case ["issue", var idOrKey] when method == HttpMethod.Put:
            {
                if (await s.FindJiraAsync(idOrKey, ct) is not { } found) return JiraError(HttpStatusCode.NotFound, "Issue does not exist or you do not have permission to see it.");
                var f = (JsonObject)found.Node["fields"]!;
                foreach (var (k, v) in body?["fields"] as JsonObject ?? [])
                    if (k is "summary" or "duedate" or "assignee") f[k] = v?.DeepClone();
                f["updated"] = Iso(DateTimeOffset.UtcNow);
                await s.SaveAsync(found, ct);
                return Reply(HttpStatusCode.NoContent, null);
            }

            case ["issue", var idOrKey, "comment"] when method == HttpMethod.Post:
            {
                if (await s.FindJiraAsync(idOrKey, ct) is not { } found) return JiraError(HttpStatusCode.NotFound, "Issue does not exist or you do not have permission to see it.");
                var f = (JsonObject)found.Node["fields"]!;
                var comments = (JsonArray)((f["comment"] as JsonObject ?? (JsonObject)(f["comment"] = new JsonObject()))["comments"] ??= new JsonArray());
                var comment = new JsonObject { ["id"] = (comments.Count + 1).ToString(CultureInfo.InvariantCulture), ["body"] = body?["body"]?.DeepClone(), ["created"] = Iso(DateTimeOffset.UtcNow), ["author"] = new JsonObject { ["displayName"] = SandboxIdentity } };
                comments.Add(comment);
                f["updated"] = Iso(DateTimeOffset.UtcNow);
                await s.SaveAsync(found, ct);
                return Reply(HttpStatusCode.Created, comment.DeepClone());
            }
        }
        return null;
    }

    internal static JsonObject JiraStatus(string name) => new()
    {
        ["name"] = name,
        ["statusCategory"] = new JsonObject { ["key"] = name switch { "Done" => "done", "To Do" => "new", _ => "indeterminate" } },
    };

    private static HttpResponseMessage JiraError(HttpStatusCode status, string message) =>
        Reply(status, new JsonObject { ["errorMessages"] = new JsonArray(message), ["errors"] = new JsonObject() });

    [GeneratedRegex("labels\\s*=\\s*\"([A-Za-z0-9-]+)\"")]
    private static partial Regex JqlLabel();

    // ---------- GitHub ----------

    private static async Task<HttpResponseMessage?> GitHubAsync(Sandbox s, HttpMethod method, string[] p, JsonObject? body, CancellationToken ct)
    {
        if (p is not ["repos", var owner, var repo, "issues", ..]) return null;
        var container = $"{owner}/{repo}";
        if (!await s.HasResourceAsync($"repo:{container}", ct)) return Reply(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
        var rest = p[4..];
        switch (rest)
        {
            case [] when method == HttpMethod.Post:
            {
                if (string.IsNullOrWhiteSpace(body.Str("title"))) return Reply(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "Validation Failed" });
                var number = 201 + await s.CountAsync(DemoSandboxKinds.GitHubIssue, ct);
                var now = Iso(DateTimeOffset.UtcNow);
                var issue = new JsonObject
                {
                    ["id"] = 7_000_000 + number,
                    ["number"] = number,
                    ["title"] = body.Str("title"),
                    ["body"] = body.Str("body"),
                    ["state"] = "open",
                    ["state_reason"] = null,
                    ["html_url"] = $"https://github.demo.invalid/{container}/issues/{number}",
                    ["user"] = new JsonObject { ["login"] = "prudence-demo-sandbox" },
                    ["assignees"] = new JsonArray(((body?["assignees"] as JsonArray) ?? []).Select(a => (JsonNode)new JsonObject { ["login"] = a?.GetValue<string>() }).ToArray()),
                    ["labels"] = new JsonArray(),
                    ["comments"] = 0,
                    ["created_at"] = now,
                    ["updated_at"] = now,
                    ["closed_at"] = null,
                };
                await s.AddAsync(DemoSandboxKinds.GitHubIssue, container, number.ToString(CultureInfo.InvariantCulture), $"#{number}", issue, ct);
                return Reply(HttpStatusCode.Created, issue.DeepClone());
            }
            case [] when method == HttpMethod.Get:
            {
                var list = (await s.ListAsync(DemoSandboxKinds.GitHubIssue, container, ct)).OrderByDescending(i => i.Long("number")).Select(i => (JsonNode)i).ToArray();
                return Ok(new JsonArray(list));
            }
            case [var number] when method == HttpMethod.Get:
                return await s.FindAsync(DemoSandboxKinds.GitHubIssue, number, ct) is { } hit ? Ok(hit.Node) : Reply(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
            case [var number] when method == HttpMethod.Patch:
            {
                if (await s.FindAsync(DemoSandboxKinds.GitHubIssue, number, ct) is not { } found) return Reply(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
                var issue = found.Node;
                if (body.Str("title") is { } title) issue["title"] = title;
                if (body.Str("body") is { } text) issue["body"] = text;
                if (body?["assignees"] is JsonArray a) issue["assignees"] = new JsonArray(a.Select(x => (JsonNode)new JsonObject { ["login"] = x?.GetValue<string>() }).ToArray());
                issue["updated_at"] = Iso(DateTimeOffset.UtcNow);
                await s.SaveAsync(found, ct);
                return Ok(issue);
            }
            case [var number, "comments"] when method == HttpMethod.Post:
            {
                if (await s.FindAsync(DemoSandboxKinds.GitHubIssue, number, ct) is not { } found) return Reply(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
                found.Node["comments"] = (found.Node.Long("comments") ?? 0) + 1;
                found.Node["updated_at"] = Iso(DateTimeOffset.UtcNow);
                await s.SaveAsync(found, ct);
                return Reply(HttpStatusCode.Created, new JsonObject { ["body"] = body.Str("body") });
            }
        }
        return null;
    }

    // ---------- Google Calendar ----------

    private static async Task<HttpResponseMessage?> CalendarAsync(Sandbox s, HttpMethod method, string[] p, JsonObject? body, CancellationToken ct)
    {
        if (p is not ["calendar", "v3", ..]) return null;
        var rest = p[2..];
        switch (rest)
        {
            case ["freeBusy"] when method == HttpMethod.Post:
            {
                if (!DateTimeOffset.TryParse(body.Str("timeMin"), CultureInfo.InvariantCulture, out var from) ||
                    !DateTimeOffset.TryParse(body.Str("timeMax"), CultureInfo.InvariantCulture, out var to))
                    return Reply(HttpStatusCode.BadRequest, new JsonObject { ["error"] = new JsonObject { ["message"] = "timeMin and timeMax are required." } });
                var events = await s.CalendarEventsAsync(from, to, ct);
                var calendars = new JsonObject();
                foreach (var id in body.Objects("items").Select(i => i.Str("id")).OfType<string>().Distinct())
                {
                    var busy = events.Where(e => e.Participants.Contains(id))
                        .Select(e => (JsonNode)new JsonObject { ["start"] = Iso(e.Start), ["end"] = Iso(e.End) }).ToArray();
                    calendars[id] = new JsonObject { ["busy"] = new JsonArray(busy) };
                }
                return Ok(new JsonObject { ["kind"] = "calendar#freeBusy", ["calendars"] = calendars });
            }
            case ["calendars", var cal, "events"] when method == HttpMethod.Post:
            {
                var id = body.Str("id") ?? Guid.NewGuid().ToString("N");
                if (await s.FindAsync(DemoSandboxKinds.CalendarEvent, id, ct) is not null)
                    return Reply(HttpStatusCode.Conflict, new JsonObject { ["error"] = new JsonObject { ["code"] = 409, ["message"] = "The requested identifier already exists." } });
                var ev = CalendarEvent(body!, id, cal);
                await s.AddAsync(DemoSandboxKinds.CalendarEvent, cal, id, null, ev, ct);
                return Ok(ev.DeepClone());
            }
            case ["calendars", var cal, "events", var id] when method == HttpMethod.Put:
            {
                var ev = CalendarEvent(body!, id, cal);
                if (await s.FindAsync(DemoSandboxKinds.CalendarEvent, id, ct) is { } found)
                {
                    ev["created"] = found.Node.Str("created");
                    found.Node.Clear();
                    foreach (var (k, v) in ev) found.Node[k] = v?.DeepClone();
                    await s.SaveAsync(found, ct);
                }
                else await s.AddAsync(DemoSandboxKinds.CalendarEvent, cal, id, null, ev, ct);
                return Ok(ev.DeepClone());
            }
            case ["calendars", _, "events", var id] when method == HttpMethod.Get:
                return await s.FindAsync(DemoSandboxKinds.CalendarEvent, id, ct) is { } e ? Ok(e.Node) : Reply(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["code"] = 404, ["message"] = "Not Found" } });
            case ["calendars", _, "events", var id] when method == HttpMethod.Delete:
            {
                if (await s.FindAsync(DemoSandboxKinds.CalendarEvent, id, ct) is not { } found || found.Node.Str("status") == "cancelled")
                    return Reply(HttpStatusCode.Gone, new JsonObject { ["error"] = new JsonObject { ["code"] = 410, ["message"] = "Resource has been deleted" } });
                found.Node["status"] = "cancelled";
                found.Node["updated"] = Iso(DateTimeOffset.UtcNow);
                await s.SaveAsync(found, ct);
                return Reply(HttpStatusCode.NoContent, null);
            }
        }
        return null;
    }

    private static JsonObject CalendarEvent(JsonObject body, string id, string calendarId)
    {
        var now = Iso(DateTimeOffset.UtcNow);
        return new JsonObject
        {
            ["id"] = id,
            ["status"] = "confirmed",
            ["htmlLink"] = $"https://calendar.demo.invalid/event?eid={id}",
            ["summary"] = body.Str("summary"),
            ["description"] = body.Str("description"),
            ["start"] = body["start"]?.DeepClone(),
            ["end"] = body["end"]?.DeepClone(),
            ["attendees"] = body["attendees"]?.DeepClone() ?? new JsonArray(),
            ["recurrence"] = body["recurrence"]?.DeepClone(),
            ["organizer"] = new JsonObject { ["email"] = calendarId },
            ["created"] = now,
            ["updated"] = now,
        };
    }

    // ---------- Helpers ----------

    internal static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static HttpResponseMessage Ok(JsonNode node) => Reply(HttpStatusCode.OK, node);

    private static HttpResponseMessage Reply(HttpStatusCode status, JsonNode? node) => new(status)
    {
        Content = node is null ? null : new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    internal sealed record Item(DemoSandboxItem Row, JsonObject Node);

    internal sealed record BusyEvent(DateTimeOffset Start, DateTimeOffset End, HashSet<string> Participants);

    /// <summary>Data access for one demo installation's sandbox.</summary>
    internal sealed class Sandbox(PrudenceDbContext db, Guid organizationId, Guid installationId)
    {
        public Task<bool> HasResourceAsync(string key, CancellationToken ct) =>
            db.DiscoveredResources.AnyAsync(r => r.InstallationId == installationId && r.Key == key, ct);

        public Task<int> CountAsync(string kind, CancellationToken ct) =>
            db.DemoSandboxItems.CountAsync(i => i.InstallationId == installationId && i.Kind == kind, ct);

        public async Task AddAsync(string kind, string container, string externalId, string? key, JsonObject json, CancellationToken ct)
        {
            db.DemoSandboxItems.Add(new DemoSandboxItem(organizationId, installationId, kind, container, externalId, key, json.ToJsonString()));
            await db.SaveChangesAsync(ct);
        }

        public async Task<List<JsonObject>> ListAsync(string kind, string? container, CancellationToken ct)
        {
            var rows = await db.DemoSandboxItems.AsNoTracking()
                .Where(i => i.InstallationId == installationId && i.Kind == kind && (container == null || i.Container == container))
                .Select(i => i.Json).ToListAsync(ct);
            return rows.Select(j => (JsonObject)JsonNode.Parse(j)!).ToList();
        }

        public async Task<Item?> FindAsync(string kind, string externalId, CancellationToken ct)
        {
            var row = await db.DemoSandboxItems.SingleOrDefaultAsync(i => i.InstallationId == installationId && i.Kind == kind && i.ExternalId == externalId, ct);
            return row is null ? null : new Item(row, (JsonObject)JsonNode.Parse(row.Json)!);
        }

        public async Task<Item?> FindJiraAsync(string idOrKey, CancellationToken ct)
        {
            var row = await db.DemoSandboxItems.FirstOrDefaultAsync(i => i.InstallationId == installationId && i.Kind == DemoSandboxKinds.JiraIssue
                && (i.ExternalId == idOrKey || i.Key == idOrKey), ct);
            return row is null ? null : new Item(row, (JsonObject)JsonNode.Parse(row.Json)!);
        }

        public async Task SaveAsync(Item item, CancellationToken ct)
        {
            item.Row.Replace(item.Node.ToJsonString());
            await db.SaveChangesAsync(ct);
        }

        /// <summary>
        /// Busy time from the scenario's calendar records (synced into the demo Calendar integration) and from events
        /// created in this sandbox. Each event is busy time for its organizer, its calendar and its attendees.
        /// </summary>
        public async Task<List<BusyEvent>> CalendarEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            var seeded = await db.RawRecords.AsNoTracking()
                .Where(r => r.InstallationId == installationId && r.Stream == "events" && !r.Deleted)
                .Select(r => new { r.ResourceKey, r.Data }).ToListAsync(ct);
            var created = await db.DemoSandboxItems.AsNoTracking()
                .Where(i => i.InstallationId == installationId && i.Kind == DemoSandboxKinds.CalendarEvent)
                .Select(i => new { ResourceKey = "calendar:" + i.Container, Data = i.Json }).ToListAsync(ct);
            var result = new List<BusyEvent>();
            foreach (var r in seeded.Concat(created))
            {
                if (JsonNode.Parse(r.Data) is not JsonObject ev || ev.Str("status") == "cancelled") continue;
                if (!DateTimeOffset.TryParse((ev["start"] as JsonObject).Str("dateTime"), CultureInfo.InvariantCulture, out var start) ||
                    !DateTimeOffset.TryParse((ev["end"] as JsonObject).Str("dateTime"), CultureInfo.InvariantCulture, out var end)) continue;
                if (end <= from || start >= to) continue;
                var who = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { r.ResourceKey["calendar:".Length..] };
                if ((ev["organizer"] as JsonObject).Str("email") is { } organizer) who.Add(organizer);
                foreach (var a in ev.Objects("attendees")) if (a.Str("email") is { } email && a.Str("responseStatus") != "declined") who.Add(email);
                result.Add(new BusyEvent(start, end, who));
            }
            return result;
        }
    }
}
