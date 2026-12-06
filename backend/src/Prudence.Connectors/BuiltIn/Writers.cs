using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

// Write operations. They run only from an approved action plan (see Prudence.Api/Actions); connectors never decide to write.

public sealed partial class JiraConnector
{
    public string ContainerKind => "project";
    public IReadOnlyList<string> WriteLimitations { get; } =
    [
        "Issues are created as the connected account, with the issue type \"Task\" when the project has it (otherwise its first standard type).",
        "The account needs the Create issues permission in the target project; assigning needs Assign issues.",
    ];

    public string? AssigneeFor(string identityNamespace, string externalId, string? handle) => identityNamespace == "atlassian" ? externalId : null;

    private static readonly string[] CancelledResolutions = ["won't do", "won't fix", "duplicate", "cancelled", "canceled", "declined", "not a bug"];

    public async Task<ExternalTask> CreateTaskAsync(ConnectorContext context, TaskDraft draft, CancellationToken ct)
    {
        var type = await IssueTypeAsync(context, draft.Container, ct);
        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = draft.Container },
            ["summary"] = Clip(draft.Title, 250),
            ["issuetype"] = new JsonObject { ["id"] = type },
            ["description"] = Adf(draft.Description),
            ["labels"] = new JsonArray("prudence", draft.Marker),
        };
        if (draft.Due is { } due) fields["duedate"] = due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (draft.AssigneeId is not null) fields["assignee"] = new JsonObject { ["accountId"] = draft.AssigneeId };
        var created = await Send(context.WithoutRetries(), HttpMethod.Post, "/rest/api/3/issue", new JsonObject { ["fields"] = fields }, ct);
        var id = created.Json.Str("id") ?? throw new ProviderException(CheckStatus.ProviderError, "Jira did not return the new issue id.");
        return await GetTaskAsync(context, draft.Container, id, ct);
    }

    public async Task<ExternalTask?> FindByMarkerAsync(ConnectorContext context, string container, string marker, CancellationToken ct)
    {
        if (!Regex.IsMatch(marker, "^[A-Za-z0-9-]+$")) throw new ArgumentException("Invalid marker.", nameof(marker));
        var body = new JsonObject
        {
            ["jql"] = $"labels = \"{marker}\" ORDER BY created DESC",
            ["maxResults"] = 1,
            ["fields"] = new JsonArray("summary", "status", "assignee", "duedate", "updated", "resolution"),
        };
        var page = await Post(context, "/rest/api/3/search/jql", body, ct);
        var issue = page.Json.Objects("issues").FirstOrDefault();
        return issue is null ? null : ToTask(context, issue);
    }

    public async Task<ExternalTask> GetTaskAsync(ConnectorContext context, string container, string externalId, CancellationToken ct)
    {
        var issue = await Get(context, $"/rest/api/3/issue/{Uri.EscapeDataString(externalId)}?fields=summary,status,assignee,duedate,updated,resolution", ct);
        return ToTask(context, issue.Json as JsonObject ?? []);
    }

    public async Task<ExternalTask> UpdateTaskAsync(ConnectorContext context, string container, string externalId, TaskUpdate update, CancellationToken ct)
    {
        var fields = new JsonObject();
        if (update.Title is not null) fields["summary"] = Clip(update.Title, 250);
        if (update.Due is { } due) fields["duedate"] = due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        else if (update.ClearDue) fields["duedate"] = null;
        if (update.AssigneeId is not null) fields["assignee"] = new JsonObject { ["accountId"] = update.AssigneeId };
        if (fields.Count > 0) await Send(context, HttpMethod.Put, $"/rest/api/3/issue/{Uri.EscapeDataString(externalId)}", new JsonObject { ["fields"] = fields }, ct);
        if (update.AppendNote is { } note)
            await Send(context, HttpMethod.Post, $"/rest/api/3/issue/{Uri.EscapeDataString(externalId)}/comment", new JsonObject { ["body"] = Adf(note) }, ct);
        return await GetTaskAsync(context, container, externalId, ct);
    }

    private static async Task<string> IssueTypeAsync(ConnectorContext context, string projectKey, CancellationToken ct)
    {
        var types = await Get(context, $"/rest/api/3/issue/createmeta/{Uri.EscapeDataString(projectKey)}/issuetypes?maxResults=50", ct);
        var list = types.Json.Objects("issueTypes").Concat(types.Json.Objects("values")).Where(t => t.Bool("subtask") != true).ToList();
        var chosen = list.FirstOrDefault(t => string.Equals(t.Str("name"), "Task", StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault();
        return chosen?.Str("id") ?? throw new ProviderException(CheckStatus.Forbidden, $"The account cannot create issues in Jira project {projectKey}.");
    }

    private ExternalTask ToTask(ConnectorContext context, JsonObject issue)
    {
        var f = issue["fields"] as JsonObject;
        var status = f?["status"] as JsonObject;
        var category = (status?["statusCategory"] as JsonObject).Str("key");
        var resolution = (f?["resolution"] as JsonObject).Str("name")?.ToLowerInvariant();
        var cancelled = resolution is not null && CancelledResolutions.Contains(resolution);
        var key = issue.Str("key") ?? issue.Str("id")!;
        return new ExternalTask(issue.Str("id")!, key, $"{SiteUrl(context)}/browse/{key}", status.Str("name") ?? "Unknown",
            category == "done" && !cancelled, cancelled, (f?["assignee"] as JsonObject).Str("accountId"),
            DateOnly.TryParse(f.Str("duedate"), CultureInfo.InvariantCulture, out var d) ? d : null,
            DateTimeOffset.TryParse(f.Str("updated"), CultureInfo.InvariantCulture, out var u) ? u : null);
    }

    private static Task<ProviderResponse> Send(ConnectorContext context, HttpMethod method, string path, JsonObject body, CancellationToken ct) =>
        ProviderWrite.SendJsonAsync(context, method, SiteUrl(context) + path, body,
            ProviderHttp.Basic(context.RequireCredential("email"), context.RequireCredential("apiToken")), ct);

    /// <summary>Plain text as an Atlassian document: one paragraph per line, no markup interpreted.</summary>
    public static JsonObject Adf(string text) => new()
    {
        ["type"] = "doc",
        ["version"] = 1,
        ["content"] = new JsonArray(text.Replace("\r", "").Split('\n')
            .Select(line => (JsonNode)new JsonObject
            {
                ["type"] = "paragraph",
                ["content"] = line.Length == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["type"] = "text", ["text"] = line }),
            }).ToArray()),
    };

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

public sealed partial class GitHubConnector
{
    public string ContainerKind => "repository";
    public IReadOnlyList<string> WriteLimitations { get; } =
    [
        "GitHub issues have no due date: the deadline is written in the issue body and kept in PRUDENCE.",
        "The token needs Issues: write (fine-grained) or the repo scope (classic). Assignees must have access to the repository.",
    ];

    public string? AssigneeFor(string identityNamespace, string externalId, string? handle) => identityNamespace == "github" ? handle : null;

    private static string MarkerComment(string marker) => $"<!-- {marker} -->";

    public async Task<ExternalTask> CreateTaskAsync(ConnectorContext context, TaskDraft draft, CancellationToken ct)
    {
        var (owner, repo) = Split(draft.Container);
        var body = draft.Description
                   + (draft.Due is { } due ? $"\n\n**Due:** {due:yyyy-MM-dd}" : "")
                   + $"\n\n{MarkerComment(draft.Marker)}";
        var payload = new JsonObject { ["title"] = JiraConnector.Clip(draft.Title, 250), ["body"] = body };
        if (draft.AssigneeId is not null) payload["assignees"] = new JsonArray(draft.AssigneeId);
        var created = await Send(context.WithoutRetries(), HttpMethod.Post, $"{ApiBase}/repos/{owner}/{repo}/issues", payload, ct);
        return ToTask(created.Json as JsonObject ?? [], draft.Due);
    }

    public async Task<ExternalTask?> FindByMarkerAsync(ConnectorContext context, string container, string marker, CancellationToken ct)
    {
        var (owner, repo) = Split(container);
        // The search index lags; recent issues are listed directly instead and their bodies checked for the marker.
        var page = await Get(context, $"{ApiBase}/repos/{owner}/{repo}/issues?state=all&sort=created&direction=desc&per_page=100", ct);
        var hit = page.Json.Objects().FirstOrDefault(i => i.Str("body")?.Contains(MarkerComment(marker), StringComparison.Ordinal) == true);
        return hit is null ? null : ToTask(hit, DueFromBody(hit.Str("body")));
    }

    public async Task<ExternalTask> GetTaskAsync(ConnectorContext context, string container, string externalId, CancellationToken ct)
    {
        var (owner, repo) = Split(container);
        var issue = await Get(context, $"{ApiBase}/repos/{owner}/{repo}/issues/{Uri.EscapeDataString(externalId)}", ct);
        var o = issue.Json as JsonObject ?? [];
        return ToTask(o, DueFromBody(o.Str("body")));
    }

    public async Task<ExternalTask> UpdateTaskAsync(ConnectorContext context, string container, string externalId, TaskUpdate update, CancellationToken ct)
    {
        var (owner, repo) = Split(container);
        var url = $"{ApiBase}/repos/{owner}/{repo}/issues/{Uri.EscapeDataString(externalId)}";
        var payload = new JsonObject();
        if (update.Title is not null) payload["title"] = JiraConnector.Clip(update.Title, 250);
        if (update.AssigneeId is not null) payload["assignees"] = new JsonArray(update.AssigneeId);
        if (update.Due is not null || update.ClearDue)
        {
            var current = (await Get(context, url, ct)).Json.Str("body") ?? "";
            var without = Regex.Replace(current, @"\n*\*\*Due:\*\* \d{4}-\d{2}-\d{2}", "");
            var marker = Regex.Match(without, @"\n*<!-- prudence-task-[a-z0-9]+ -->");
            var text = marker.Success ? without.Remove(marker.Index, marker.Length) : without;
            payload["body"] = text + (update.Due is { } due ? $"\n\n**Due:** {due:yyyy-MM-dd}" : "") + (marker.Success ? "\n\n" + marker.Value.Trim() : "");
        }
        if (payload.Count > 0) await Send(context, HttpMethod.Patch, url, payload, ct);
        if (update.AppendNote is { } note) await Send(context, HttpMethod.Post, url + "/comments", new JsonObject { ["body"] = note }, ct);
        return await GetTaskAsync(context, container, externalId, ct);
    }

    private static ExternalTask ToTask(JsonObject issue, DateOnly? due)
    {
        var state = issue.Str("state") ?? "open";
        var reason = issue.Str("state_reason");
        var closed = state == "closed";
        return new ExternalTask(issue.Long("number")?.ToString(CultureInfo.InvariantCulture) ?? "", $"#{issue.Long("number")}", issue.Str("html_url") ?? "",
            closed ? (reason == "not_planned" ? "Closed (not planned)" : "Closed") : "Open",
            closed && reason != "not_planned", closed && reason == "not_planned",
            (issue["assignees"] as JsonArray)?.OfType<JsonObject>().Select(a => a.Str("login")).FirstOrDefault(),
            due, DateTimeOffset.TryParse(issue.Str("updated_at"), CultureInfo.InvariantCulture, out var u) ? u : null);
    }

    private static DateOnly? DueFromBody(string? body)
    {
        var m = Regex.Match(body ?? "", @"\*\*Due:\*\* (\d{4}-\d{2}-\d{2})");
        return m.Success && DateOnly.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static (string Owner, string Repo) Split(string container)
    {
        var m = Regex.Match(container, "^([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)$");
        if (!m.Success) throw new ConnectorConfigurationException($"\"{container}\" is not a repository name (owner/name).");
        return (m.Groups[1].Value, m.Groups[2].Value);
    }

    private static Task<ProviderResponse> Send(ConnectorContext context, HttpMethod method, string url, JsonObject body, CancellationToken ct)
    {
        var token = context.RequireCredential("token");
        return ProviderWrite.SendJsonAsync(context, method, url, body, r =>
        {
            ProviderHttp.Bearer(token)(r);
            r.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }, ct, "application/vnd.github+json");
    }
}

public sealed partial class GoogleCalendarConnector
{
    public const string EventsScope = "https://www.googleapis.com/auth/calendar.events";
    public string WriteScope => EventsScope;

    public bool CanWrite(ConnectorContext context) =>
        Google.GrantedScopes(context).Any(s => s is EventsScope or "https://www.googleapis.com/auth/calendar");

    private const string Api = "https://www.googleapis.com/calendar/v3";

    public async Task<BusyResult> FreeBusyAsync(ConnectorContext context, IReadOnlyList<string> calendarIds, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["timeMin"] = SyncHelpers.Iso(from),
            ["timeMax"] = SyncHelpers.Iso(to),
            ["items"] = new JsonArray(calendarIds.Distinct().Take(50).Select(id => (JsonNode)new JsonObject { ["id"] = id }).ToArray()),
        };
        var r = await Send(context, HttpMethod.Post, $"{Api}/freeBusy", body, ct);
        var busy = new Dictionary<string, IReadOnlyList<BusyInterval>>();
        var errors = new Dictionary<string, string>();
        if (r.Json?["calendars"] is JsonObject cals)
            foreach (var (id, node) in cals)
            {
                if (node is not JsonObject cal) continue;
                var errs = cal.Objects("errors").Select(e => e.Str("reason")).Where(x => x is not null).ToList();
                if (errs.Count > 0) { errors[id] = errs[0] == "notFound" ? "Not visible to the connected account." : $"Unavailable ({errs[0]})."; continue; }
                busy[id] = cal.Objects("busy")
                    .Select(b => (DateTimeOffset.TryParse(b.Str("start"), CultureInfo.InvariantCulture, out var s), s, DateTimeOffset.TryParse(b.Str("end"), CultureInfo.InvariantCulture, out var e), e))
                    .Where(x => x.Item1 && x.Item3).Select(x => new BusyInterval(x.s, x.e)).ToList();
            }
        return new BusyResult(busy, errors);
    }

    public async Task<CalendarEventResult> UpsertEventAsync(ConnectorContext context, string calendarId, CalendarEventDraft draft, CancellationToken ct)
    {
        if (!Regex.IsMatch(draft.Id, "^[a-v0-9]{5,1024}$")) throw new ArgumentException("Event ids use base32hex characters (a–v, 0–9).", nameof(draft));
        var body = new JsonObject
        {
            ["id"] = draft.Id,
            ["summary"] = JiraConnector.Clip(draft.Title, 250),
            ["description"] = draft.Description,
            ["start"] = new JsonObject { ["dateTime"] = SyncHelpers.Iso(draft.Start), ["timeZone"] = draft.TimeZone },
            ["end"] = new JsonObject { ["dateTime"] = SyncHelpers.Iso(draft.End), ["timeZone"] = draft.TimeZone },
            ["attendees"] = new JsonArray(draft.Attendees.Select(a => (JsonNode)new JsonObject { ["email"] = a }).ToArray()),
            ["reminders"] = draft.ReminderMinutes is { } m
                ? new JsonObject { ["useDefault"] = false, ["overrides"] = new JsonArray(new JsonObject { ["method"] = "popup", ["minutes"] = m }) }
                : new JsonObject { ["useDefault"] = true },
            ["extendedProperties"] = new JsonObject { ["private"] = new JsonObject(draft.Properties.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))) },
        };
        if (draft.RecurrenceRule is { } rule) body["recurrence"] = new JsonArray($"RRULE:{rule}");
        var send = draft.NotifyAttendees ? "all" : "none";
        var cal = Uri.EscapeDataString(calendarId);
        ProviderResponse r;
        try
        {
            r = await Send(context, HttpMethod.Post, $"{Api}/calendars/{cal}/events?sendUpdates={send}", body, ct);
        }
        catch (ProviderException ex) when (ex.HttpStatus == 409)
        {
            // Already created by an earlier attempt (same client id): update it to the approved values instead.
            r = await Send(context, HttpMethod.Put, $"{Api}/calendars/{cal}/events/{draft.Id}?sendUpdates={send}", body, ct);
        }
        return ToResult(r.Json as JsonObject ?? []);
    }

    public async Task<CalendarEventResult?> GetEventAsync(ConnectorContext context, string calendarId, string eventId, CancellationToken ct)
    {
        try
        {
            var r = await Google.Get(context, $"{Api}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}", ct);
            return ToResult(r.Json as JsonObject ?? []);
        }
        catch (ProviderException ex) when (ex.HttpStatus is 404 or 410) { return null; }
    }

    public async Task CancelEventAsync(ConnectorContext context, string calendarId, string eventId, bool notifyAttendees, CancellationToken ct)
    {
        try
        {
            await ProviderHttp.SendAsync(context, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Delete, $"{Api}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}?sendUpdates={(notifyAttendees ? "all" : "none")}");
                ProviderHttp.Bearer(context.RequireCredential("access_token"))(req);
                return req;
            }, ct);
        }
        catch (ProviderException ex) when (ex.HttpStatus is 404 or 410) { /* already gone */ }
    }

    private static CalendarEventResult ToResult(JsonObject ev) => new(
        ev.Str("id") ?? "", ev.Str("htmlLink") ?? "", ev.Str("status") ?? "confirmed",
        DateTimeOffset.TryParse((ev["start"] as JsonObject).Str("dateTime"), CultureInfo.InvariantCulture, out var s) ? s : null,
        DateTimeOffset.TryParse((ev["end"] as JsonObject).Str("dateTime"), CultureInfo.InvariantCulture, out var e) ? e : null);

    private static Task<ProviderResponse> Send(ConnectorContext context, HttpMethod method, string url, JsonObject body, CancellationToken ct) =>
        ProviderWrite.SendJsonAsync(context, method, url, body, ProviderHttp.Bearer(context.RequireCredential("access_token")), ct);
}
