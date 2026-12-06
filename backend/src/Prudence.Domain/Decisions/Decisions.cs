using Prudence.Domain.Common;

namespace Prudence.Domain.Decisions;

public static class RecommendationStatuses
{
    public const string Proposed = "proposed";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Deferred = "deferred";
    /// <summary>A manager asked for more evidence; an investigation runs and the recommendation returns to proposed.</summary>
    public const string Investigating = "investigating";
    /// <summary>Its source cleared before anyone decided (e.g. the blocker was resolved).</summary>
    public const string Obsolete = "obsolete";
    public const string Completed = "completed";

    public static readonly string[] Open = [Proposed, Deferred, Investigating];
    public static readonly string[] All = [Proposed, Accepted, Rejected, Deferred, Investigating, Obsolete, Completed];
}

public static class RecommendationSources
{
    public const string Event = "event";
    public const string Investigation = "investigation";
    public const string Prediction = "prediction";
    public const string Simulation = "simulation";
    public const string Manual = "manual";
    /// <summary>Plan monitoring: an executed plan deviates (overdue, reopened, stalled or failed tasks).</summary>
    public const string Monitoring = "monitoring";
}

public static class OutcomeStatuses
{
    public const string Pending = "pending";
    public const string Met = "met";
    public const string Missed = "missed";
    /// <summary>The expected outcome could not be checked (subject removed, no data).</summary>
    public const string Unknown = "unknown";
    public const string NotApplicable = "not_applicable";
}

/// <summary>
/// A prioritized, evidence-backed proposal derived deterministically from events, investigations, predictions or
/// simulations. Nothing happens until a person accepts it and approves an action plan.
/// </summary>
public sealed class Recommendation : Entity, ITenantScoped
{
    private Recommendation() { }
    public Recommendation(Guid organizationId, string source, string dedupKey, DateTimeOffset now)
    { OrganizationId = organizationId; Source = source; DedupKey = dedupKey; CreatedAt = now; UpdatedAt = now; LastDetectedAt = now; }

    public Guid OrganizationId { get; private set; }
    public string Source { get; private set; } = RecommendationSources.Manual;
    public Guid? SourceId { get; set; }
    /// <summary>Kind of rule or template that produced it (e.g. <c>work_blocked</c>, <c>follow_up</c>).</summary>
    public string Template { get; set; } = "";
    public string DedupKey { get; private set; } = "";
    public Guid? SubjectId { get; set; }
    /// <summary>Project or repository the recommendation belongs to, for grouping related recommendations.</summary>
    public Guid? GroupId { get; set; }
    public string? GroupTitle { get; set; }

    public string Title { get; set; } = "";
    public string Problem { get; set; } = "";
    public string? RootCause { get; set; }
    /// <summary>low, medium, high, critical.</summary>
    public string Urgency { get; set; } = "medium";
    public int Priority { get; set; }
    /// <summary>JSON array of {factor, points}: how the priority was computed.</summary>
    public string PriorityFactors { get; set; } = "[]";
    public double Confidence { get; set; }
    public string ConfidenceBasis { get; set; } = "";

    /// <summary>JSON array of {kind, id, label, url?, detail?}.</summary>
    public string Evidence { get; set; } = "[]";
    /// <summary>JSON array of {id, kind, title}: affected entities (work, projects, repositories, systems).</summary>
    public string Affected { get; set; } = "[]";
    public string[] Benefits { get; set; } = [];
    public string[] Consequences { get; set; } = [];
    /// <summary>JSON array of {title, detail}.</summary>
    public string Alternatives { get; set; } = "[]";
    /// <summary>JSON array of {id?, title, status?}: work this depends on.</summary>
    public string Dependencies { get; set; } = "[]";
    /// <summary>JSON array of task templates {title, description, criteria, effortHours, containerId?}.</summary>
    public string ProposedTasks { get; set; } = "[]";
    public double? EffortHours { get; set; }
    public string EffortBasis { get; set; } = "";
    /// <summary>JSON {personId?, name, basis} — from source data (current assignee, project lead), never from activity rankings.</summary>
    public string? SuggestedOwner { get; set; }
    public DateOnly? ProposedDeadline { get; set; }
    public string? DeadlineBasis { get; set; }
    /// <summary>Lowest role allowed to decide.</summary>
    public string ApprovalRole { get; set; } = "Manager";

    public string Status { get; set; } = RecommendationStatuses.Proposed;
    public string? DecisionReason { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateOnly? DeferredUntil { get; set; }
    public Guid? InvestigationId { get; set; }
    public Guid? PlanId { get; set; }

    /// <summary>JSON {kind, subjectId?, date?, metric?, value?, statement}: what accepting it is expected to achieve.</summary>
    public string ExpectedOutcome { get; set; } = "{}";
    public string OutcomeStatus { get; set; } = OutcomeStatuses.Pending;
    public string? OutcomeNote { get; set; }
    public DateTimeOffset? OutcomeAt { get; set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset LastDetectedAt { get; set; }
    public int Detections { get; set; } = 1;
    public Guid? CreatedByUserId { get; set; }
}

/// <summary>Decision history and comments of a recommendation. Append-only.</summary>
public sealed class RecommendationActivity : Entity, ITenantScoped
{
    private RecommendationActivity() { }
    public RecommendationActivity(Guid organizationId, Guid recommendationId, string kind, string? note, Guid? userId, DateTimeOffset at, string changes = "{}")
    { OrganizationId = organizationId; RecommendationId = recommendationId; Kind = kind; Note = note; UserId = userId; At = at; Changes = changes; }

    public Guid OrganizationId { get; private set; }
    public Guid RecommendationId { get; private set; }
    /// <summary>created, updated, accepted, modified, rejected, deferred, investigation_requested, reopened, obsolete, comment, feedback, plan_created, completed, outcome.</summary>
    public string Kind { get; private set; } = "";
    public string? Note { get; private set; }
    public string Changes { get; private set; } = "{}";
    public Guid? UserId { get; private set; }
    public DateTimeOffset At { get; private set; }
}

public static class PlanStatuses
{
    public const string Draft = "draft";
    public const string PendingApproval = "pending_approval";
    public const string Approved = "approved";
    /// <summary>The executor is creating tasks and events.</summary>
    public const string Executing = "executing";
    /// <summary>Everything was created; progress is monitored in the external systems.</summary>
    public const string Active = "active";
    /// <summary>Some steps failed; the rest stayed. Failed steps can be retried.</summary>
    public const string Attention = "attention";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// A plan of tasks and calendar bookings derived from an accepted recommendation. It can only be executed after a person
/// with the approval permission approved this exact version; any later edit withdraws the approval.
/// </summary>
public sealed class ActionPlan : Entity, ITenantScoped
{
    private ActionPlan() { }
    public ActionPlan(Guid organizationId, string title, Guid? recommendationId, Guid? createdBy, DateTimeOffset now)
    { OrganizationId = organizationId; Title = title; RecommendationId = recommendationId; CreatedByUserId = createdBy; CreatedAt = now; UpdatedAt = now; }

    public Guid OrganizationId { get; private set; }
    public Guid? RecommendationId { get; private set; }
    public string Title { get; set; } = "";
    public string? Goal { get; set; }
    public string Status { get; set; } = PlanStatuses.Draft;
    public DateOnly StartDate { get; set; }
    public DateOnly? Deadline { get; set; }
    /// <summary>IANA time zone used for working hours and calendar events.</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>Focus hours per working day assumed for one owner.</summary>
    public double HoursPerDay { get; set; } = 6;
    /// <summary>ISO day numbers (1 = Monday … 7 = Sunday).</summary>
    public int[] WorkingDays { get; set; } = [1, 2, 3, 4, 5];
    public int WorkdayStartHour { get; set; } = 9;
    public int WorkdayEndHour { get; set; } = 17;
    public int Version { get; set; } = 1;

    public Guid? CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public Guid? SubmittedByUserId { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public int? ApprovedVersion { get; set; }
    public string? ApprovalNote { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
    public Guid? ExecutedByUserId { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
}

public static class TaskStates
{
    public const string Planned = "planned";
    /// <summary>A create call is in flight; if the process stops here, the outcome is checked by marker before any retry.</summary>
    public const string Creating = "creating";
    public const string Created = "created";
    public const string Failed = "failed";
    public const string Done = "done";
    public const string Cancelled = "cancelled";
}

public sealed class ActionTask : Entity, ITenantScoped
{
    private ActionTask() { }
    public ActionTask(Guid organizationId, Guid planId, string title, int order)
    { OrganizationId = organizationId; PlanId = planId; Title = title; Order = order; Marker = "prudence-task-" + Id.ToString("N"); }

    public Guid OrganizationId { get; private set; }
    public Guid PlanId { get; private set; }
    public int Order { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string CompletionCriteria { get; set; } = "";
    public string Priority { get; set; } = "medium";
    public double EffortHours { get; set; } = 4;
    public Guid[] DependsOn { get; set; } = [];

    public Guid? OwnerPersonId { get; set; }
    public string? OwnerName { get; set; }
    public string? OwnerBasis { get; set; }

    public DateOnly? Due { get; set; }
    /// <summary>suggested (computed), manual (set by a person) or provider (changed in the external system).</summary>
    public string DueBasis { get; set; } = "suggested";
    public string? DueExplanation { get; set; }

    /// <summary>Installation the task is created in; null keeps the task in PRUDENCE only.</summary>
    public Guid? TargetInstallationId { get; set; }
    /// <summary>Knowledge-graph project or repository.</summary>
    public Guid? TargetContainerId { get; set; }
    /// <summary>Provider container key: a Jira project key or a GitHub owner/repo.</summary>
    public string? TargetContainer { get; set; }
    public string? TargetConnector { get; set; }
    public string Marker { get; private set; } = "";

    public string State { get; set; } = TaskStates.Planned;
    public string? ExternalId { get; set; }
    public string? ExternalKey { get; set; }
    public string? ExternalUrl { get; set; }
    public string? ExternalStatus { get; set; }
    public string? ExternalAssignee { get; set; }
    public DateOnly? ExternalDue { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    /// <summary>provider (the external system reports it done) or manual (a person marked a PRUDENCE-only task done).</summary>
    public string? VerifiedBy { get; set; }
    public Guid? VerifiedByUserId { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? LastError { get; set; }
    /// <summary>When the owners were told the task is overdue; cleared when it is no longer overdue.</summary>
    public DateTimeOffset? OverdueNotifiedAt { get; set; }
    /// <summary>Last time the task went from done back to open in its system, and how often that happened.</summary>
    public DateTimeOffset? ReopenedAt { get; set; }
    public int ReopenCount { get; set; }
    /// <summary>When the task last changed in its system (as reported by the provider).</summary>
    public DateTimeOffset? ExternalUpdatedAt { get; set; }
}

public static class BookingStates
{
    public const string Proposed = "proposed";
    public const string Scheduled = "scheduled";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>A calendar event proposed by a plan: a focus block for a task or a follow-up checkpoint.</summary>
public sealed class CalendarBooking : Entity, ITenantScoped
{
    private CalendarBooking() { }
    public CalendarBooking(Guid organizationId, Guid planId, string kind, string title)
    {
        OrganizationId = organizationId; PlanId = planId; Kind = kind; Title = title;
        // Google event ids use base32hex (a–v, 0–9); hex digits are a subset, so the booking id doubles as idempotency key.
        ExternalId = "prd" + Id.ToString("N");
    }

    public Guid OrganizationId { get; private set; }
    public Guid PlanId { get; private set; }
    public Guid? TaskId { get; set; }
    /// <summary>focus (time to work on a task) or checkpoint (a follow-up review).</summary>
    public string Kind { get; private set; } = "focus";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public string TimeZone { get; set; } = "UTC";
    public Guid? InstallationId { get; set; }
    public string? CalendarId { get; set; }
    public string[] Attendees { get; set; } = [];
    public int? ReminderMinutes { get; set; } = 10;
    /// <summary>Weekly occurrences (1 = a single event).</summary>
    public int Occurrences { get; set; } = 1;
    public bool NotifyAttendees { get; set; }
    /// <summary>measured (checked against free/busy) or unknown (no calendar availability could be read).</summary>
    public string Availability { get; set; } = "unknown";
    /// <summary>JSON array of {calendar, start, end} busy intervals overlapping the slot.</summary>
    public string Conflicts { get; set; } = "[]";
    /// <summary>JSON array of {start, end} free alternatives.</summary>
    public string Alternatives { get; set; } = "[]";
    public DateTimeOffset? CheckedAt { get; set; }
    public string State { get; set; } = BookingStates.Proposed;
    public string ExternalId { get; private set; } = "";
    public string? ExternalUrl { get; set; }
    public string? LastError { get; set; }
    /// <summary>Set when the linked task's deadline moved before the booking, so it should be rescheduled.</summary>
    public string? RescheduleReason { get; set; }
}

public static class ExecutionStatuses
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    /// <summary>Skipped because an earlier attempt already did it (found by marker or id).</summary>
    public const string Reused = "reused";
}

/// <summary>One external call made on behalf of an approved plan: who approved it, who ran it, what was sent and what came back.</summary>
public sealed class ActionExecution : Entity, ITenantScoped
{
    private ActionExecution() { }
    public ActionExecution(Guid organizationId, Guid planId, string operation, string idempotencyKey, DateTimeOffset now)
    { OrganizationId = organizationId; PlanId = planId; Operation = operation; IdempotencyKey = idempotencyKey; StartedAt = now; }

    public Guid OrganizationId { get; private set; }
    public Guid PlanId { get; private set; }
    public Guid? TaskId { get; set; }
    public Guid? BookingId { get; set; }
    /// <summary>task.create, task.update, task.complete, event.upsert, event.cancel.</summary>
    public string Operation { get; private set; } = "";
    public string? Connector { get; set; }
    public string? Target { get; set; }
    public string IdempotencyKey { get; private set; } = "";
    public string Status { get; set; } = ExecutionStatuses.Running;
    public string Request { get; set; } = "{}";
    public string Result { get; set; } = "{}";
    public string? Error { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public Guid? ExecutedByUserId { get; set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; set; }
}
