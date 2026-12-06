using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Prudence.Connectors.Sdk;

/// <summary>
/// Creates and reads tasks in an external work-management system (Jira, GitHub…). PRUDENCE calls these only to carry
/// out an action plan a person approved; the external system stays the source of truth for task status.
/// </summary>
public interface ITaskWriter
{
    /// <summary>Knowledge-graph entity kinds a task can be created in (e.g. <c>project</c> for Jira, <c>repository</c> for GitHub).</summary>
    string ContainerKind { get; }

    /// <summary>The provider assignee id for a person identity (e.g. a Jira account id, a GitHub login), or null if the identity is from another system.</summary>
    string? AssigneeFor(string identityNamespace, string externalId, string? handle);

    /// <summary>What the provider cannot represent (e.g. GitHub issues have no due date field).</summary>
    IReadOnlyList<string> WriteLimitations { get; }

    Task<ExternalTask> CreateTaskAsync(ConnectorContext context, TaskDraft draft, CancellationToken ct);

    /// <summary>
    /// Finds a task created earlier by its idempotency marker. Used before retrying a creation whose outcome is unknown
    /// (e.g. the process stopped after the provider answered), so a retry never creates a duplicate.
    /// </summary>
    Task<ExternalTask?> FindByMarkerAsync(ConnectorContext context, string container, string marker, CancellationToken ct);

    Task<ExternalTask> GetTaskAsync(ConnectorContext context, string container, string externalId, CancellationToken ct);

    Task<ExternalTask> UpdateTaskAsync(ConnectorContext context, string container, string externalId, TaskUpdate update, CancellationToken ct);
}

/// <param name="Container">Provider container: a Jira project key or a GitHub <c>owner/repo</c>.</param>
/// <param name="Marker">Idempotency marker stored with the task (a Jira label, a hidden comment in a GitHub body).</param>
public sealed record TaskDraft(
    string Container,
    string Title,
    string Description,
    string Marker,
    DateOnly? Due = null,
    string? AssigneeId = null,
    string? Priority = null);

public sealed record TaskUpdate(string? Title = null, DateOnly? Due = null, bool ClearDue = false, string? AssigneeId = null, string? AppendNote = null);

/// <param name="Done">The provider reports the task as finished (Jira status category done; GitHub closed as completed).</param>
/// <param name="Cancelled">Closed without being done (Jira "Won't do", GitHub "not planned").</param>
public sealed record ExternalTask(
    string Id,
    string Key,
    string Url,
    string Status,
    bool Done,
    bool Cancelled,
    string? AssigneeId,
    DateOnly? Due,
    DateTimeOffset? UpdatedAt);

/// <summary>Reads availability and writes events in a calendar system (Google Calendar).</summary>
public interface ICalendarWriter
{
    /// <summary>Scope that must be granted, in addition to the read scopes, before events can be written.</summary>
    string WriteScope { get; }

    /// <summary>True when the installation's granted scopes allow writing events.</summary>
    bool CanWrite(ConnectorContext context);

    /// <summary>Busy intervals per calendar id. Calendars the account cannot see are reported in <see cref="BusyResult.Errors"/>.</summary>
    Task<BusyResult> FreeBusyAsync(ConnectorContext context, IReadOnlyList<string> calendarIds, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>Creates the event with a client-chosen id, or updates it if it already exists — so retries never duplicate.</summary>
    Task<CalendarEventResult> UpsertEventAsync(ConnectorContext context, string calendarId, CalendarEventDraft draft, CancellationToken ct);

    Task<CalendarEventResult?> GetEventAsync(ConnectorContext context, string calendarId, string eventId, CancellationToken ct);

    Task CancelEventAsync(ConnectorContext context, string calendarId, string eventId, bool notifyAttendees, CancellationToken ct);
}

public sealed record BusyInterval(DateTimeOffset Start, DateTimeOffset End);

public sealed record BusyResult(IReadOnlyDictionary<string, IReadOnlyList<BusyInterval>> Busy, IReadOnlyDictionary<string, string> Errors);

/// <param name="Id">Client-chosen event id (lowercase base32hex, 5–1024 chars) used as the idempotency key.</param>
/// <param name="RecurrenceRule">An RFC 5545 RRULE without the prefix, e.g. <c>FREQ=WEEKLY;COUNT=4</c>.</param>
public sealed record CalendarEventDraft(
    string Id,
    string Title,
    string Description,
    DateTimeOffset Start,
    DateTimeOffset End,
    string TimeZone,
    IReadOnlyList<string> Attendees,
    int? ReminderMinutes,
    string? RecurrenceRule,
    bool NotifyAttendees,
    IReadOnlyDictionary<string, string> Properties);

public sealed record CalendarEventResult(string Id, string Url, string Status, DateTimeOffset? Start, DateTimeOffset? End);

public static class ProviderWrite
{
    /// <summary>Sends a JSON body with the given method; same retry and error mapping as reads.</summary>
    public static Task<ProviderResponse> SendJsonAsync(ConnectorContext context, HttpMethod method, string url, JsonNode? body,
        Action<HttpRequestMessage> authorize, CancellationToken ct, string accept = "application/json")
        => ProviderHttp.SendAsync(context, () =>
        {
            var req = new HttpRequestMessage(method, url);
            if (body is not null) req.Content = JsonContent.Create(body);
            req.Headers.Accept.ParseAdd(accept);
            authorize(req);
            return req;
        }, ct);
}

public static class ConnectorContextExtensions
{
    /// <summary>
    /// The same context without automatic retries. Used for non-idempotent creations: a retried POST after a lost
    /// response could create a duplicate, so the caller looks the task up by its marker instead.
    /// </summary>
    public static ConnectorContext WithoutRetries(this ConnectorContext c) => new()
    {
        Credentials = c.Credentials, Config = c.Config, Http = c.Http, Logger = c.Logger,
        Retry = c.Retry with { MaxAttempts = 1 },
    };
}
