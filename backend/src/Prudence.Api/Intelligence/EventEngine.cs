using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Notifications;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Knowledge;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Intelligence;

public sealed record RuleParameter(string Key, string Label, double Default, double Min, double Max, string Unit);

/// <summary>A built-in, deterministic detection rule. Rules read the graph and memory; they never call a model.</summary>
public sealed record RuleDefinition(string Key, string Name, string Category, string Description, string Basis, IReadOnlyList<RuleParameter> Parameters,
    bool DefaultAutoInvestigate = false);

public sealed record EvidenceRef(string Kind, Guid Id, string Label);

public sealed record Detection(string RuleKey, string CorrelationKey, string Category, string Kind, string Certainty, List<(string Factor, int Points)> Factors,
    string Title, string Summary, Guid? SubjectId, DateTimeOffset? OccurredAt, List<EvidenceRef> Evidence, JsonObject Data)
{
    public int Score => Math.Clamp(Factors.Sum(f => f.Points), 0, 100);
}

public static class EventRules
{
    public const string WorkBlocked = "work_blocked";
    public const string PullRequestStale = "pull_request_stale";
    public const string DeadlineRisk = "deadline_risk";
    public const string MissingOwner = "missing_owner";
    public const string WorkReopened = "work_reopened";
    public const string IntakeSpike = "intake_spike";
    public const string SyncFailing = "sync_failing";

    public static readonly IReadOnlyList<RuleDefinition> All =
    [
        new(WorkBlocked, "Blocked work", "delivery",
            "An open work item is blocked: its status says so (reported), another unfinished item blocks it (structured link), or a recent comment or message about it mentions a blocker (keyword match — a potential risk only).",
            "Status names, \"blocks\" links and keyword signals in memory.",
            [new("keywordWindowDays", "Consider blocker mentions from the last", 14, 1, 90, "days"), new("useKeywordSignals", "Use keyword mentions (1 = yes, 0 = no)", 1, 0, 1, "")],
            DefaultAutoInvestigate: true),
        new(PullRequestStale, "Stale pull request", "engineering",
            "An open pull request has not changed for longer than the threshold.",
            "Pull request update time reported by the provider.",
            [new("staleDays", "No change for more than", 7, 1, 90, "days")]),
        new(DeadlineRisk, "Deadline at risk", "delivery",
            "An unfinished work item is due soon or overdue. Risk rises when it is also high priority, unassigned or blocked.",
            "Due dates from the source (Jira due date).",
            [new("dueSoonDays", "Due within", 3, 1, 30, "days")]),
        new(MissingOwner, "High-priority work without an owner", "delivery",
            "An open high-priority work item has no current assignee.",
            "Priority field and current \"assigned to\" relationships.",
            [new("graceHours", "Ignore items younger than", 24, 0, 336, "hours")]),
        new(WorkReopened, "Work reopened", "quality",
            "A work item moved from a finished status back to an open one.",
            "Status history reported by the source (Jira changelog). Finished statuses are recognised by name (Done, Closed, Resolved…).",
            [new("windowDays", "Reopened within the last", 7, 1, 60, "days")]),
        new(IntakeSpike, "Unusual increase in new work", "demand",
            "More work items were created in a project or repository this week than its recent weekly average — for example a surge in bug reports. A potential signal: it compares counts, not causes.",
            "Creation times of work items, per project or repository, compared with the previous four weeks.",
            [new("ratio", "At least this many times the weekly average", 2, 1.2, 10, "×"), new("minCount", "And at least", 5, 2, 500, "new items")]),
        new(SyncFailing, "Data sync failing", "operations",
            "An integration's last sync failed or its connection checks keep failing, so PRUDENCE's picture of that application is going stale.",
            "Sync runs and connection health checks.",
            [new("failures", "Consecutive failed checks", 2, 1, 20, "")]),
    ];

    public static RuleDefinition? Find(string key) => All.FirstOrDefault(r => r.Key == key);

    public static readonly HashSet<string> HighPriorities = new(StringComparer.OrdinalIgnoreCase) { "highest", "high", "critical", "blocker", "urgent", "p0", "p1" };
    public static readonly HashSet<string> FinishedNames = new(StringComparer.OrdinalIgnoreCase) { "done", "closed", "resolved", "complete", "completed", "fixed", "released", "shipped" };
}

/// <summary>Effective settings of one rule for one organization (defaults merged with the stored overrides).</summary>
public sealed record EffectiveRule(RuleDefinition Definition, bool Enabled, Dictionary<string, double> Values, string NotifySeverity, Role NotifyRole,
    bool AutoInvestigate, string AutoInvestigateSeverity, int? EscalateAfterHours, bool Customized)
{
    public double this[string key] => Values.TryGetValue(key, out var v) ? v : Definition.Parameters.First(p => p.Key == key).Default;
}

/// <summary>
/// Runs every enabled rule for the current organization, then reconciles the results with stored events: new events are
/// created, existing ones updated (deduplicated by correlation key), and events whose condition no longer holds are cleared.
/// Routing and escalation happen here, deterministically.
/// </summary>
public sealed class EventEngine(PrudenceDbContext db, NotificationPublisher notifications, AuditWriter audit, ILogger<EventEngine> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<EffectiveRule>> RulesAsync(CancellationToken ct)
    {
        var stored = await db.EventRuleSettings.AsNoTracking().ToDictionaryAsync(s => s.RuleKey, ct);
        return EventRules.All.Select(d => Effective(d, stored.GetValueOrDefault(d.Key))).ToList();
    }

    public static EffectiveRule Effective(RuleDefinition d, EventRuleSetting? s)
    {
        var values = d.Parameters.ToDictionary(p => p.Key, p => p.Default);
        if (s is not null && JsonNode.Parse(s.Thresholds) is JsonObject o)
            foreach (var p in d.Parameters)
                if (o[p.Key] is JsonValue v && v.TryGetValue<double>(out var x)) values[p.Key] = Math.Clamp(x, p.Min, p.Max);
        return new EffectiveRule(d, s?.Enabled ?? true, values, s?.NotifySeverity ?? EventSeverities.High,
            Enum.TryParse<Role>(s?.NotifyRole, out var role) ? role : Role.Manager,
            s?.AutoInvestigate ?? d.DefaultAutoInvestigate, s?.AutoInvestigateSeverity ?? EventSeverities.High, s is null ? 24 : s.EscalateAfterHours, s is not null);
    }

    public sealed record PassResult(int Detected, int Created, int Cleared, int Notified, int Escalated, List<BusinessEvent> NewOrRaised);

    public async Task<PassResult> RunAsync(Guid orgId, DateTimeOffset now, CancellationToken ct)
    {
        var rules = (await RulesAsync(ct)).Where(r => r.Enabled).ToList();
        var detections = new List<Detection>();
        foreach (var rule in rules)
        {
            // A savepoint keeps one failing rule from aborting the whole pass inside the caller's transaction.
            var tx = db.Database.CurrentTransaction;
            var savepoint = $"rule_{rule.Definition.Key}";
            if (tx is not null) await tx.CreateSavepointAsync(savepoint, ct);
            try { detections.AddRange(await DetectAsync(rule, now, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Event rule {Rule} failed", rule.Definition.Key);
                if (tx is not null) await tx.RollbackToSavepointAsync(savepoint, ct);
            }
        }

        var active = await db.BusinessEvents.Where(e => e.ClearedAt == null).ToListAsync(ct);
        var byKey = active.ToDictionary(e => e.CorrelationKey);
        var seen = new HashSet<string>();
        var raised = new List<BusinessEvent>();
        var created = 0;
        foreach (var d in detections.GroupBy(d => d.CorrelationKey).Select(g => g.OrderByDescending(x => x.Score).First()))
        {
            seen.Add(d.CorrelationKey);
            var isNew = !byKey.TryGetValue(d.CorrelationKey, out var ev);
            if (isNew)
            {
                ev = new BusinessEvent(orgId, d.RuleKey, d.CorrelationKey, now);
                db.BusinessEvents.Add(ev);
                created++;
            }
            var rises = ev!.Detect(d.Category, d.Kind, d.Certainty, d.Score, JsonSerializer.Serialize(d.Factors.Select(f => new { factor = f.Factor, points = f.Points }), Json),
                d.Title, d.Summary, d.SubjectId, d.OccurredAt, JsonSerializer.Serialize(d.Evidence, Json), d.Data.ToJsonString(), now, isNew);
            if (rises && ev.Status is EventStatuses.Open or EventStatuses.Acknowledged) raised.Add(ev);
        }
        var cleared = 0;
        foreach (var ev in active.Where(e => !seen.Contains(e.CorrelationKey) && rules.Any(r => r.Definition.Key == e.RuleKey)))
        {
            ev.Clear(now);
            cleared++;
        }
        // Rules switched off: their active events are cleared too, so nothing keeps alerting from a disabled rule.
        var enabled = rules.Select(r => r.Definition.Key).ToHashSet();
        foreach (var ev in active.Where(e => !enabled.Contains(e.RuleKey) && e.ClearedAt is null)) { ev.Clear(now); cleared++; }

        var all = await RulesAsync(ct);
        var notified = await RouteAsync(raised, all, now, ct);
        var escalated = await EscalateAsync(all, now, ct);
        await db.SaveChangesAsync(ct);
        await notifications.FlushAsync(ct);
        return new PassResult(detections.Count, created, cleared, notified, escalated, raised);
    }

    /// <summary>Notifies members whose role meets the rule's routing, plus personal "all" subscribers; muted members are skipped.</summary>
    private async Task<int> RouteAsync(List<BusinessEvent> raised, List<EffectiveRule> rules, DateTimeOffset now, CancellationToken ct)
    {
        if (raised.Count == 0) return 0;
        var members = await db.Memberships.AsNoTracking().Select(m => new { m.UserId, m.Role }).ToListAsync(ct);
        var subs = await db.EventSubscriptions.AsNoTracking().ToListAsync(ct);
        var sent = 0;
        foreach (var ev in raised)
        {
            var rule = rules.First(r => r.Definition.Key == ev.RuleKey);
            var bySeverity = EventSeverities.Rank(ev.Severity) >= EventSeverities.Rank(rule.NotifySeverity);
            var recipients = new HashSet<Guid>();
            if (bySeverity) foreach (var m in members.Where(m => m.Role <= rule.NotifyRole)) recipients.Add(m.UserId);
            foreach (var s in subs.Where(s => s.RuleKey == ev.RuleKey))
            {
                if (s.Mode == "muted") recipients.Remove(s.UserId);
                else if (s.Mode == "all" && members.Any(m => m.UserId == s.UserId)) recipients.Add(s.UserId);
            }
            foreach (var user in recipients)
                notifications.Stage(user, ToSeverity(ev.Severity), "event", $"{Label(ev.Severity)}: {ev.Title}", ev.Summary, $"/app/intelligence?event={ev.Id}");
            ev.MarkNotified(now);
            sent += recipients.Count;
        }
        return sent;
    }

    /// <summary>High and critical events nobody acknowledged within the rule's window go to admins and owners, once.</summary>
    private async Task<int> EscalateAsync(List<EffectiveRule> rules, DateTimeOffset now, CancellationToken ct)
    {
        var open = await db.BusinessEvents.Where(e => e.ClearedAt == null && e.Status == EventStatuses.Open && e.EscalatedAt == null
            && (e.Severity == EventSeverities.High || e.Severity == EventSeverities.Critical)).ToListAsync(ct);
        if (open.Count == 0) return 0;
        var admins = await db.Memberships.AsNoTracking().Where(m => m.Role == Role.Owner || m.Role == Role.Admin).Select(m => m.UserId).ToListAsync(ct);
        var n = 0;
        foreach (var ev in open)
        {
            var hours = rules.FirstOrDefault(r => r.Definition.Key == ev.RuleKey)?.EscalateAfterHours;
            if (hours is null || now - ev.FirstDetectedAt < TimeSpan.FromHours(hours.Value)) continue;
            foreach (var u in admins)
                notifications.Stage(u, Severity.Critical, "event", $"Escalated: {ev.Title}", $"Unacknowledged for more than {hours} hours. {ev.Summary}", $"/app/intelligence?event={ev.Id}");
            ev.MarkEscalated(now);
            audit.Record("event.escalated", "business_event", ev.Id.ToString(), $"Escalated after {hours} h without acknowledgement: {ev.Title}");
            n++;
        }
        return n;
    }

    private static Severity ToSeverity(string s) => s switch
    {
        EventSeverities.Critical => Severity.Critical,
        EventSeverities.High => Severity.Warning,
        EventSeverities.Medium => Severity.Notice,
        _ => Severity.Info,
    };

    private static string Label(string s) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);

    // ------------------------------------------------------------------ detectors

    private Task<List<Detection>> DetectAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct) => rule.Definition.Key switch
    {
        EventRules.WorkBlocked => BlockedAsync(rule, now, ct),
        EventRules.PullRequestStale => StalePullRequestsAsync(rule, now, ct),
        EventRules.DeadlineRisk => DeadlinesAsync(rule, now, ct),
        EventRules.MissingOwner => MissingOwnerAsync(rule, now, ct),
        EventRules.WorkReopened => ReopenedAsync(rule, now, ct),
        EventRules.IntakeSpike => SpikeAsync(rule, now, ct),
        EventRules.SyncFailing => SyncFailingAsync(rule, now, ct),
        _ => Task.FromResult(new List<Detection>()),
    };

    private static readonly string[] Unfinished = [StatusCategories.Open, StatusCategories.InProgress, StatusCategories.Unknown];

    private IQueryable<KnowledgeEntity> OpenWork() => db.Entities.AsNoTracking()
        .Where(e => e.Kind == EntityKinds.WorkItem && !e.IsStub && e.MergedIntoId == null && e.DeletedAtSource == null && e.OutdatedAt == null
            && e.StatusCategory != null && Unfinished.Contains(e.StatusCategory));

    private static string? Attr(KnowledgeEntity e, string key)
    {
        try { return JsonNode.Parse(e.Attributes)?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
        catch (JsonException) { return null; }
    }

    private static bool IsHighPriority(KnowledgeEntity e) => Attr(e, "priority") is { } p && EventRules.HighPriorities.Contains(p);

    private async Task<Dictionary<Guid, List<Relationship>>> CurrentRelationsToAsync(IEnumerable<Guid> ids, string type, CancellationToken ct)
    {
        var list = ids.ToList();
        var rows = await db.Relationships.AsNoTracking().Where(r => r.Type == type && r.ValidTo == null && r.RejectedAt == null && list.Contains(r.ToId)).ToListAsync(ct);
        return rows.GroupBy(r => r.ToId).ToDictionary(g => g.Key, g => g.ToList());
    }

    private async Task<List<Detection>> BlockedAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var work = await OpenWork().Take(5000).ToListAsync(ct);
        if (work.Count == 0) return [];
        var ids = work.Select(w => w.Id).ToList();
        var blockedBy = await CurrentRelationsToAsync(ids, RelationTypes.Blocks, ct);
        var blockerIds = blockedBy.Values.SelectMany(v => v).Select(r => r.FromId).Distinct().ToList();
        var blockers = await db.Entities.AsNoTracking().Where(e => blockerIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var dependents = await db.Relationships.AsNoTracking().Where(r => r.Type == RelationTypes.Blocks && r.ValidTo == null && r.RejectedAt == null && ids.Contains(r.FromId))
            .GroupBy(r => r.FromId).Select(g => new { g.Key, Count = g.Select(x => x.ToId).Distinct().Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var since = now.AddDays(-rule["keywordWindowDays"]);
        var mentions = rule["useKeywordSignals"] >= 1
            ? (await db.MemoryItems.AsNoTracking().Where(m => m.EntityId != null && ids.Contains(m.EntityId.Value) && m.SupersededAt == null && m.OutdatedAt == null
                    && m.Tags.Contains("blocker") && m.OccurredAt >= since)
                .Select(m => new { m.Id, EntityId = m.EntityId!.Value, m.Title, m.OccurredAt }).ToListAsync(ct)).GroupBy(m => m.EntityId).ToDictionary(g => g.Key, g => g.ToList())
            : [];

        var result = new List<Detection>();
        foreach (var w in work)
        {
            var factors = new List<(string, int)>();
            var evidence = new List<EvidenceRef> { new("entity", w.Id, w.Title) };
            string kind, certainty, summary;
            var statusSaysBlocked = w.Status is { } s && s.Contains("block", StringComparison.OrdinalIgnoreCase);
            var activeBlockers = blockedBy.GetValueOrDefault(w.Id, []).Where(r => blockers.TryGetValue(r.FromId, out var b) && b.StatusCategory is not (StatusCategories.Done or StatusCategories.Cancelled)).ToList();
            var keyword = mentions.GetValueOrDefault(w.Id);
            if (statusSaysBlocked)
            {
                (kind, certainty) = ("raw", "confirmed");
                factors.Add(("Status reported as blocked by the source", 50));
                summary = $"{w.Title} is in status \"{w.Status}\".";
            }
            else if (activeBlockers.Count > 0)
            {
                (kind, certainty) = ("inferred", "confirmed");
                factors.Add(("Blocked by an unfinished item (structured link)", 45));
                summary = $"{w.Title} is blocked by {string.Join(", ", activeBlockers.Select(r => blockers[r.FromId].Title).Distinct().Take(3))}, which {(activeBlockers.Count == 1 ? "is" : "are")} not finished.";
            }
            else if (keyword is { Count: > 0 })
            {
                (kind, certainty) = ("inferred", "potential");
                factors.Add(("A recent comment or message mentions a blocker (keyword match)", 30));
                summary = $"{keyword.Count} recent passage{(keyword.Count == 1 ? "" : "s")} about {w.Title} mention{(keyword.Count == 1 ? "s" : "")} being blocked. This is a keyword match, not a confirmed status.";
            }
            else continue;

            foreach (var r in activeBlockers) evidence.Add(new("relationship", r.Id, $"blocked by {blockers[r.FromId].Title}"));
            foreach (var m in keyword ?? []) evidence.Add(new("memory", m.Id, m.Title ?? "passage"));
            if (activeBlockers.Count > 1) factors.Add(($"{activeBlockers.Count} unfinished blockers", Math.Min(15, 5 * (activeBlockers.Count - 1))));
            if (IsHighPriority(w)) factors.Add(($"Priority {Attr(w, "priority")}", 15));
            if (dependents.GetValueOrDefault(w.Id) is > 0 and var dep) factors.Add(($"It blocks {dep} other item{(dep == 1 ? "" : "s")}", Math.Min(20, 5 * dep)));
            result.Add(new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{w.Id}", "delivery", kind, certainty, factors, $"Blocked: {w.Title}", summary, w.Id,
                w.SourceUpdatedAt, evidence, new JsonObject { ["status"] = w.Status, ["blockers"] = activeBlockers.Count, ["keywordMentions"] = keyword?.Count ?? 0 }));
        }
        return result;
    }

    private async Task<List<Detection>> StalePullRequestsAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var days = rule["staleDays"];
        var cutoff = now.AddDays(-days);
        var prs = await db.Entities.AsNoTracking().Where(e => e.Kind == EntityKinds.PullRequest && !e.IsStub && e.MergedIntoId == null && e.DeletedAtSource == null
            && e.OutdatedAt == null && (e.StatusCategory == StatusCategories.Open || e.StatusCategory == StatusCategories.InProgress)
            && e.SourceUpdatedAt != null && e.SourceUpdatedAt < cutoff).Take(2000).ToListAsync(ct);
        if (prs.Count == 0) return [];
        var ids = prs.Select(p => p.Id).ToList();
        var resolves = await db.Relationships.AsNoTracking().Where(r => ids.Contains(r.FromId) && r.Type == RelationTypes.Resolves && r.ValidTo == null && r.RejectedAt == null)
            .Select(r => new { r.FromId, r.ToId }).ToListAsync(ct);
        var result = new List<Detection>();
        foreach (var pr in prs)
        {
            var age = (now - pr.SourceUpdatedAt!.Value).TotalDays;
            var factors = new List<(string, int)> { ($"No change for {age:0} days (threshold {days:0})", 35) };
            if (age > days * 2) factors.Add(("More than twice the threshold", 10));
            if (age > days * 4) factors.Add(("More than four times the threshold", 10));
            var linked = resolves.Count(r => r.FromId == pr.Id);
            if (linked > 0) factors.Add(($"Would resolve {linked} work item{(linked == 1 ? "" : "s")}", 10));
            result.Add(new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{pr.Id}", "engineering", "inferred", "confirmed", factors, $"Stale pull request: {pr.Title}",
                $"{pr.Title} has been open without changes since {pr.SourceUpdatedAt:yyyy-MM-dd} ({age:0} days).", pr.Id, pr.SourceUpdatedAt,
                [new("entity", pr.Id, pr.Title)], new JsonObject { ["daysWithoutChange"] = Math.Round(age, 1), ["thresholdDays"] = days }));
        }
        return result;
    }

    private async Task<List<Detection>> DeadlinesAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var work = await OpenWork().Where(e => EF.Functions.JsonExists(e.Attributes, "due")).Take(5000).ToListAsync(ct);
        var withDue = work.Select(w => (w, due: DateTimeOffset.TryParse(Attr(w, "due"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTimeOffset?)null))
            .Where(x => x.due is not null).ToList();
        if (withDue.Count == 0) return [];
        var soon = rule["dueSoonDays"];
        var ids = withDue.Select(x => x.w.Id).ToList();
        var assigned = (await db.Relationships.AsNoTracking().Where(r => ids.Contains(r.FromId) && r.Type == RelationTypes.AssignedTo && r.ValidTo == null && r.RejectedAt == null)
            .Select(r => r.FromId).Distinct().ToListAsync(ct)).ToHashSet();
        var blocked = (await db.Relationships.AsNoTracking().Where(r => ids.Contains(r.ToId) && r.Type == RelationTypes.Blocks && r.ValidTo == null && r.RejectedAt == null)
            .Select(r => r.ToId).Distinct().ToListAsync(ct)).ToHashSet();
        var result = new List<Detection>();
        foreach (var (w, due) in withDue)
        {
            // A due date is a calendar day: the item is overdue once that day has fully passed.
            var endOfDue = due!.Value.Date.AddDays(1);
            var daysLeft = (new DateTimeOffset(endOfDue, TimeSpan.Zero) - now).TotalDays;
            if (daysLeft > soon) continue;
            var overdue = daysLeft < 0;
            var factors = new List<(string, int)> { overdue ? ($"Overdue by {Math.Ceiling(-daysLeft):0} day(s)", 55 + (int)Math.Min(20, Math.Ceiling(-daysLeft) * 2)) : ($"Due in {Math.Max(0, daysLeft):0.#} day(s)", 40) };
            if (IsHighPriority(w)) factors.Add(($"Priority {Attr(w, "priority")}", 15));
            if (!assigned.Contains(w.Id)) factors.Add(("No current assignee", 10));
            if (blocked.Contains(w.Id)) factors.Add(("Blocked by another item", 10));
            result.Add(new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{w.Id}", "delivery", "inferred", "confirmed", factors,
                overdue ? $"Overdue: {w.Title}" : $"Due soon: {w.Title}",
                $"{w.Title} is due {due:yyyy-MM-dd} and is still {w.Status ?? "open"}.", w.Id, due, [new("entity", w.Id, w.Title)],
                new JsonObject { ["due"] = due.Value.ToString("yyyy-MM-dd"), ["overdue"] = overdue, ["assigned"] = assigned.Contains(w.Id), ["blocked"] = blocked.Contains(w.Id) }));
        }
        return result;
    }

    private async Task<List<Detection>> MissingOwnerAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var grace = now.AddHours(-rule["graceHours"]);
        var work = (await OpenWork().Where(e => EF.Functions.JsonExists(e.Attributes, "priority")).Take(5000).ToListAsync(ct)).Where(IsHighPriority)
            .Where(w => (w.SourceCreatedAt ?? w.FirstSeenAt) <= grace).ToList();
        if (work.Count == 0) return [];
        var ids = work.Select(w => w.Id).ToList();
        var assigned = (await db.Relationships.AsNoTracking().Where(r => ids.Contains(r.FromId) && r.Type == RelationTypes.AssignedTo && r.ValidTo == null && r.RejectedAt == null)
            .Select(r => r.FromId).Distinct().ToListAsync(ct)).ToHashSet();
        return work.Where(w => !assigned.Contains(w.Id)).Select(w => new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{w.Id}", "delivery", "inferred", "confirmed",
            [($"Priority {Attr(w, "priority")} with no assignee", 45), ((w.SourceCreatedAt ?? w.FirstSeenAt) < now.AddDays(-7) ? ("Unowned for more than a week", 10) : ("Recently created", 0))],
            $"No owner: {w.Title}", $"{w.Title} is {Attr(w, "priority")} priority and has no current assignee.", w.Id, w.SourceCreatedAt,
            [new("entity", w.Id, w.Title)], new JsonObject { ["priority"] = Attr(w, "priority") })).ToList();
    }

    private async Task<List<Detection>> ReopenedAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-rule["windowDays"]);
        var events = await db.TimelineEvents.AsNoTracking().Where(t => t.Kind == "status_changed" && t.OccurredAt >= since && t.Data != null)
            .OrderByDescending(t => t.OccurredAt).Take(2000).ToListAsync(ct);
        var reopened = events.Select(t =>
        {
            var d = JsonNode.Parse(t.Data!) as JsonObject;
            return (t, from: d?["from"]?.GetValue<string>(), to: d?["to"]?.GetValue<string>());
        }).Where(x => x.from is not null && EventRules.FinishedNames.Contains(x.from) && x.to is not null && !EventRules.FinishedNames.Contains(x.to))
          .GroupBy(x => x.t.EntityId).Select(g => g.First()).ToList();
        if (reopened.Count == 0) return [];
        var ids = reopened.Select(x => x.t.EntityId).ToList();
        var entities = await OpenWork().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        return reopened.Where(x => entities.ContainsKey(x.t.EntityId)).Select(x =>
        {
            var w = entities[x.t.EntityId];
            var factors = new List<(string, int)> { ($"Moved from {x.from} back to {x.to}", 40) };
            if (IsHighPriority(w)) factors.Add(($"Priority {Attr(w, "priority")}", 15));
            return new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{w.Id}", "quality", "raw", "confirmed", factors, $"Reopened: {w.Title}",
                $"{w.Title} moved from {x.from} back to {x.to} on {x.t.OccurredAt:yyyy-MM-dd}.", w.Id, x.t.OccurredAt,
                [new("entity", w.Id, w.Title), new("timeline", x.t.Id, x.t.Summary)], new JsonObject { ["from"] = x.from, ["to"] = x.to });
        }).ToList();
    }

    private async Task<List<Detection>> SpikeAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var start = now.AddDays(-35);
        var created = await db.Entities.AsNoTracking().Where(e => e.Kind == EntityKinds.WorkItem && !e.IsStub && e.MergedIntoId == null && e.SourceCreatedAt >= start)
            .Select(e => new { e.Id, e.SourceCreatedAt }).Take(20000).ToListAsync(ct);
        if (created.Count == 0) return [];
        var ids = created.Select(c => c.Id).ToList();
        var containers = await db.Relationships.AsNoTracking().Where(r => ids.Contains(r.FromId) && r.Type == RelationTypes.PartOf && r.ValidTo == null && r.RejectedAt == null)
            .Select(r => new { r.FromId, r.ToId }).ToListAsync(ct);
        var containerIds = containers.Select(c => c.ToId).Distinct().ToList();
        var containerEntities = await db.Entities.AsNoTracking().Where(e => containerIds.Contains(e.Id) && (e.Kind == EntityKinds.Project || e.Kind == EntityKinds.Repository))
            .ToDictionaryAsync(e => e.Id, ct);
        var result = new List<Detection>();
        foreach (var group in containers.Where(c => containerEntities.ContainsKey(c.ToId)).GroupBy(c => c.ToId))
        {
            var dates = group.Select(g => created.First(c => c.Id == g.FromId).SourceCreatedAt!.Value).ToList();
            var weeks = Enumerable.Range(0, 5).Select(w => dates.Count(d => d >= now.AddDays(-7 * (w + 1)) && d < now.AddDays(-7 * w))).ToArray();
            var current = weeks[0];
            var baseline = weeks.Skip(1).Average();
            if (current < rule["minCount"] || current < rule["ratio"] * Math.Max(1, baseline)) continue;
            var ratio = current / Math.Max(1, baseline);
            var c = containerEntities[group.Key];
            result.Add(new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{c.Id}", "demand", "inferred", "potential",
                [($"{current} new items this week vs. {baseline:0.#} per week before", 35), ($"{ratio:0.#}× the recent average", (int)Math.Min(25, (ratio - 1) * 8))],
                $"More new work in {c.Title}", $"{current} work items were created in {c.Title} in the last 7 days; the previous four weeks averaged {baseline:0.#}.",
                c.Id, now, [new("entity", c.Id, c.Title)],
                new JsonObject { ["weeklyCounts"] = new JsonArray(weeks.Reverse().Select(w => (JsonNode)w).ToArray()), ["baseline"] = Math.Round(baseline, 2), ["current"] = current }));
        }
        return result;
    }

    private async Task<List<Detection>> SyncFailingAsync(EffectiveRule rule, DateTimeOffset now, CancellationToken ct)
    {
        var failures = (int)rule["failures"];
        var installs = await db.IntegrationInstallations.AsNoTracking().Where(i => i.DisabledAt == null
            && (i.LastSyncStatus == "failed" || i.ConsecutiveFailures >= failures)).ToListAsync(ct);
        return installs.Select(i =>
        {
            var syncFailed = i.LastSyncStatus == "failed";
            var factors = new List<(string, int)>();
            if (syncFailed) factors.Add(("Last sync failed", 45));
            if (i.ConsecutiveFailures >= failures) factors.Add(($"{i.ConsecutiveFailures} consecutive failed connection checks", 40));
            if (i.LastSyncSucceededAt is { } ok && now - ok > TimeSpan.FromDays(2)) factors.Add(($"No successful sync since {ok:yyyy-MM-dd}", 15));
            return new Detection(rule.Definition.Key, $"{rule.Definition.Key}:{i.Id}", "operations", "raw", "confirmed", factors, $"Sync failing: {i.DisplayName}",
                syncFailed ? $"The last sync of {i.DisplayName} failed. Data from it may be out of date." : $"Connection checks for {i.DisplayName} keep failing: {i.LastCheckMessage}",
                null, i.LastSyncAt ?? i.LastCheckedAt, [], new JsonObject { ["installationId"] = i.Id.ToString(), ["integration"] = i.DisplayName, ["message"] = i.LastCheckMessage });
        }).ToList();
    }
}
