using Prudence.Domain.Common;

namespace Prudence.Domain.Intelligence;

public static class EventSeverities
{
    public const string Info = "info";
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
    public const string Critical = "critical";
    public static readonly string[] All = [Info, Low, Medium, High, Critical];
    public static int Rank(string s) => Array.IndexOf(All, s);
    public static string FromScore(int score) => score >= 80 ? Critical : score >= 60 ? High : score >= 40 ? Medium : score >= 20 ? Low : Info;
}

public static class EventStatuses
{
    public const string Open = "open";
    public const string Acknowledged = "acknowledged";
    public const string Resolved = "resolved";
    public const string Dismissed = "dismissed";
}

/// <summary>
/// A significant organizational event detected by a rule. <see cref="Kind"/> separates what a source reported ("raw")
/// from what PRUDENCE derived ("inferred"); <see cref="Certainty"/> separates confirmed facts from potential risks.
/// One active row per correlation key: repeated detections update it instead of creating duplicates.
/// </summary>
public sealed class BusinessEvent : Entity, ITenantScoped
{
    private BusinessEvent() { }

    public BusinessEvent(Guid organizationId, string ruleKey, string correlationKey, DateTimeOffset now)
    {
        OrganizationId = organizationId;
        RuleKey = ruleKey;
        CorrelationKey = correlationKey;
        FirstDetectedAt = now;
        LastDetectedAt = now;
        Status = EventStatuses.Open;
    }

    public Guid OrganizationId { get; private set; }
    public string RuleKey { get; private set; } = "";
    public string Category { get; private set; } = "";
    public string Kind { get; private set; } = "inferred";
    public string Certainty { get; private set; } = "confirmed";
    public string Severity { get; private set; } = EventSeverities.Info;
    public int Score { get; private set; }
    /// <summary>JSON array of { factor, points } explaining the score.</summary>
    public string ScoreFactors { get; private set; } = "[]";
    public string Title { get; private set; } = "";
    public string Summary { get; private set; } = "";
    public Guid? SubjectId { get; private set; }
    public string CorrelationKey { get; private set; } = "";
    /// <summary>When it happened according to the source (may be earlier than detection).</summary>
    public DateTimeOffset? OccurredAt { get; private set; }
    public DateTimeOffset FirstDetectedAt { get; private set; }
    public DateTimeOffset LastDetectedAt { get; private set; }
    public int Detections { get; private set; } = 1;
    /// <summary>JSON array of evidence references { kind, id, label }.</summary>
    public string Evidence { get; private set; } = "[]";
    public string Data { get; private set; } = "{}";
    public string Status { get; private set; } = EventStatuses.Open;
    /// <summary>Set when the detecting condition no longer holds. Only events with no clearance are "active".</summary>
    public DateTimeOffset? ClearedAt { get; private set; }
    public DateTimeOffset? AcknowledgedAt { get; private set; }
    public Guid? AcknowledgedByUserId { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }
    public Guid? ResolvedByUserId { get; private set; }
    public string? ResolutionNote { get; private set; }
    public DateTimeOffset? NotifiedAt { get; private set; }
    public string? NotifiedSeverity { get; private set; }
    public DateTimeOffset? EscalatedAt { get; private set; }
    public Guid? InvestigationId { get; private set; }

    /// <summary>Applies a (re)detection. Returns true when severity rose above what was last notified.</summary>
    public bool Detect(string category, string kind, string certainty, int score, string factors, string title, string summary, Guid? subjectId,
        DateTimeOffset? occurredAt, string evidence, string data, DateTimeOffset now, bool isNew)
    {
        Category = category;
        Kind = kind;
        Certainty = certainty;
        Score = Math.Clamp(score, 0, 100);
        Severity = EventSeverities.FromScore(Score);
        ScoreFactors = factors;
        Title = Clip(title, 300);
        Summary = Clip(summary, 2000);
        SubjectId = subjectId;
        OccurredAt = occurredAt;
        Evidence = evidence;
        Data = data;
        LastDetectedAt = now;
        if (!isNew) Detections++;
        return NotifiedSeverity is null || EventSeverities.Rank(Severity) > EventSeverities.Rank(NotifiedSeverity);
    }

    public void MarkNotified(DateTimeOffset now) { NotifiedAt = now; NotifiedSeverity = Severity; }
    public void MarkEscalated(DateTimeOffset now) => EscalatedAt = now;
    public void LinkInvestigation(Guid id) => InvestigationId = id;

    /// <summary>The condition no longer holds. Open events resolve themselves; human decisions are kept.</summary>
    public void Clear(DateTimeOffset now)
    {
        ClearedAt = now;
        if (Status is EventStatuses.Open or EventStatuses.Acknowledged)
        {
            Status = EventStatuses.Resolved;
            ResolvedAt = now;
            ResolutionNote ??= "The condition no longer holds in the latest data.";
        }
    }

    public void Acknowledge(Guid userId, DateTimeOffset now)
    {
        if (Status != EventStatuses.Open) return;
        Status = EventStatuses.Acknowledged;
        AcknowledgedAt = now;
        AcknowledgedByUserId = userId;
    }

    public void Resolve(Guid userId, string? note, DateTimeOffset now, bool dismiss)
    {
        Status = dismiss ? EventStatuses.Dismissed : EventStatuses.Resolved;
        ResolvedAt = now;
        ResolvedByUserId = userId;
        ResolutionNote = note is null ? null : Clip(note, 1000);
    }

    public void Reopen()
    {
        Status = EventStatuses.Open;
        ResolvedAt = null;
        ResolvedByUserId = null;
        ResolutionNote = null;
    }

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>An organization's settings for one built-in event rule. Absent row = the rule's defaults.</summary>
public sealed class EventRuleSetting : Entity, ITenantScoped
{
    private EventRuleSetting() { }
    public EventRuleSetting(Guid organizationId, string ruleKey) { OrganizationId = organizationId; RuleKey = ruleKey; }

    public Guid OrganizationId { get; private set; }
    public string RuleKey { get; private set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>JSON object of threshold overrides, validated against the rule's declared parameters.</summary>
    public string Thresholds { get; set; } = "{}";
    /// <summary>Lowest severity that notifies members with <see cref="NotifyRole"/> or above.</summary>
    public string NotifySeverity { get; set; } = EventSeverities.High;
    public string NotifyRole { get; set; } = "Manager";
    public bool AutoInvestigate { get; set; }
    public string AutoInvestigateSeverity { get; set; } = EventSeverities.High;
    /// <summary>Unacknowledged high/critical events escalate to admins and owners after this many hours (null = never).</summary>
    public int? EscalateAfterHours { get; set; } = 24;
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>A member's own alert preference for a rule: "all" (every severity) or "muted".</summary>
public sealed class EventSubscription : Entity, ITenantScoped
{
    private EventSubscription() { }
    public EventSubscription(Guid organizationId, Guid userId, string ruleKey, string mode)
    { OrganizationId = organizationId; UserId = userId; RuleKey = ruleKey; Mode = mode; }

    public Guid OrganizationId { get; private set; }
    public Guid UserId { get; private set; }
    public string RuleKey { get; private set; } = "";
    public string Mode { get; set; } = "all";
}

/// <summary>A persistent agent identity with its responsibility, instructions, permitted tools and execution limits.</summary>
public sealed class AgentProfile : Entity, ITenantScoped
{
    private AgentProfile() { }
    public AgentProfile(Guid organizationId, string key, DateTimeOffset now) { OrganizationId = organizationId; Key = key; CreatedAt = now; UpdatedAt = now; }

    public Guid OrganizationId { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; set; } = "";
    public string Responsibility { get; set; } = "";
    public string Objectives { get; set; } = "";
    /// <summary>Organization-specific guidance added to the agent's fixed system instructions. Never widens its tools.</summary>
    public string Instructions { get; set; } = "";
    public string[] Tools { get; set; } = [];
    public string? Model { get; set; }
    public bool Enabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 240;
    public int MaxToolCalls { get; set; } = 12;
    public int MaxLlmCalls { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class RunStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string TimedOut = "timed_out";
    public const string Cancelled = "cancelled";
    public const string Escalated = "escalated";
}

/// <summary>One bounded unit of work by one agent, with its steps, cost and outcome.</summary>
public sealed class AgentRun : Entity, ITenantScoped
{
    private AgentRun() { }
    public AgentRun(Guid organizationId, Guid agentId, Guid? investigationId, Guid? parentRunId, string task, DateTimeOffset now)
    {
        OrganizationId = organizationId; AgentId = agentId; InvestigationId = investigationId; ParentRunId = parentRunId;
        Task = BusinessEvent.Clip(task, 1000); CreatedAt = now; Status = RunStatuses.Queued;
    }

    public Guid OrganizationId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid? InvestigationId { get; private set; }
    /// <summary>The run that delegated this one.</summary>
    public Guid? ParentRunId { get; private set; }
    public string Task { get; private set; } = "";
    public string Status { get; set; } = RunStatuses.Queued;
    public int Attempts { get; set; }
    public string? Model { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public long? DurationMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int LlmCalls { get; set; }
    public long LlmMs { get; set; }
    public int ToolCalls { get; set; }
    public double? Confidence { get; set; }
    public string Output { get; set; } = "{}";
    public string? Error { get; set; }
}

public sealed class AgentStep : Entity, ITenantScoped
{
    private AgentStep() { }
    public AgentStep(Guid organizationId, Guid runId, int index, string kind, string title, string detail, DateTimeOffset at, long durationMs)
    {
        OrganizationId = organizationId; RunId = runId; Index = index; Kind = kind; Title = BusinessEvent.Clip(title, 400); Detail = detail; At = at; DurationMs = durationMs;
    }

    public Guid OrganizationId { get; private set; }
    public Guid RunId { get; private set; }
    public int Index { get; private set; }
    /// <summary>plan, tool, llm, delegate, finding, error.</summary>
    public string Kind { get; private set; } = "";
    public string Title { get; private set; } = "";
    public string Detail { get; private set; } = "{}";
    public DateTimeOffset At { get; private set; }
    public long DurationMs { get; private set; }
}

public static class InvestigationStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string NeedsReview = "needs_review";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public sealed class Investigation : Entity, ITenantScoped
{
    private Investigation() { }
    public Investigation(Guid organizationId, string title, string trigger, DateTimeOffset now)
    {
        OrganizationId = organizationId; Title = BusinessEvent.Clip(title, 300); Trigger = trigger; CreatedAt = now; Status = InvestigationStatuses.Queued;
    }

    public Guid OrganizationId { get; private set; }
    public string Title { get; private set; } = "";
    public string? Question { get; set; }
    /// <summary>manual, event, scheduled, recurring.</summary>
    public string Trigger { get; private set; } = "manual";
    public Guid? EventId { get; set; }
    public Guid? SubjectId { get; set; }
    public Guid? ScheduleId { get; set; }
    public string DedupKey { get; set; } = "";
    public string Status { get; set; } = InvestigationStatuses.Queued;
    public string? Phase { get; set; }
    /// <summary>JSON array of plan steps { agent, purpose, status }.</summary>
    public string Plan { get; set; } = "[]";
    public string? Conclusion { get; set; }
    public double? Confidence { get; set; }
    public bool AiUsed { get; set; }
    public string? AiNote { get; set; }
    public string Impact { get; set; } = "{}";
    public Guid? RequestedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public bool CancelRequested { get; set; }
}

public sealed class EvidenceItem : Entity, ITenantScoped
{
    private EvidenceItem() { }
    public EvidenceItem(Guid organizationId, Guid investigationId, string reference, string kind, string title)
    { OrganizationId = organizationId; InvestigationId = investigationId; Ref = reference; Kind = kind; Title = BusinessEvent.Clip(title, 400); }

    public Guid OrganizationId { get; private set; }
    public Guid InvestigationId { get; private set; }
    /// <summary>Short citation label within the investigation: E1, E2, …</summary>
    public string Ref { get; private set; } = "";
    /// <summary>entity, relationship, memory, event, timeline, metric.</summary>
    public string Kind { get; private set; } = "";
    public Guid? TargetId { get; set; }
    public Guid? RecordId { get; set; }
    public string Title { get; private set; } = "";
    public string? Excerpt { get; set; }
    public string? System { get; set; }
    public string? SourceUrl { get; set; }
    public DateTimeOffset? SourceTimestamp { get; set; }
    public Guid? CollectedByRunId { get; set; }
    public string? Note { get; set; }
}

public sealed class Finding : Entity, ITenantScoped
{
    private Finding() { }
    public Finding(Guid organizationId, Guid investigationId, string kind, string statement, double confidence, string basis)
    {
        OrganizationId = organizationId; InvestigationId = investigationId; Kind = kind; Statement = BusinessEvent.Clip(statement, 2000);
        Confidence = Math.Clamp(confidence, 0, 1); Basis = basis;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InvestigationId { get; private set; }
    /// <summary>finding, root_cause, alternative, contradiction, impact, question, follow_up, conclusion.</summary>
    public string Kind { get; private set; } = "";
    public string Statement { get; private set; } = "";
    public double Confidence { get; private set; }
    /// <summary>measured, inferred or ai_interpreted.</summary>
    public string Basis { get; private set; } = "measured";
    public string[] EvidenceRefs { get; set; } = [];
    public string[] Assumptions { get; set; } = [];
    public string[] MissingEvidence { get; set; } = [];
    public Guid? RunId { get; set; }
    public int Order { get; set; }
    public string? Feedback { get; set; }
    public Guid? FeedbackByUserId { get; set; }
    public string? FeedbackNote { get; set; }
    public DateTimeOffset? FeedbackAt { get; set; }
}

public sealed class InvestigationSchedule : Entity, ITenantScoped
{
    private InvestigationSchedule() { }
    public InvestigationSchedule(Guid organizationId, string name, string interval, DateTimeOffset nextRunAt, Guid? createdBy)
    { OrganizationId = organizationId; Name = name; Interval = interval; NextRunAt = nextRunAt; CreatedByUserId = createdBy; }

    public Guid OrganizationId { get; private set; }
    public string Name { get; set; } = "";
    /// <summary>daily or weekly.</summary>
    public string Interval { get; set; } = "weekly";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public Guid? LastInvestigationId { get; set; }
    public Guid? CreatedByUserId { get; private set; }
}
