using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Predictions;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Decisions;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Organizations;
using Prudence.Domain.Predictions;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Analytics;

/// <summary>How a KPI's per-week contributors become one number.</summary>
public static class Aggregations
{
    /// <summary>Sum of contributor values (a count when every value is 1).</summary>
    public const string Sum = "sum";
    /// <summary>Share of contributors whose value is 1.</summary>
    public const string Rate = "rate";
    public const string Median = "median";
    public const string Mean = "mean";
    /// <summary>A snapshot at the end of each week; the period value is the latest week's.</summary>
    public const string Level = "level";
}

/// <summary>
/// The definition of a KPI: what it means, how it is calculated, where the data comes from and who may see it. Every
/// value PRUDENCE shows for it can be traced back to the contributing records through the drill-down.
/// </summary>
public sealed record KpiDefinition(
    string Key, string Name, string Group, string Unit, string Aggregation, string Basis, bool HigherIsBetter, bool ProjectFilter,
    string Definition, string Calculation, string[] Sources, string Permission, string Freshness);

/// <summary>One record behind a KPI value. Never describes a person: work items, events, plans and jobs only.</summary>
public sealed record DrillRow(string Id, string Title, string? Detail, double Value, DateTimeOffset At, string? Link);

public sealed record WeekPoint(DateOnly Week, double? Value, int N, bool Partial);

public sealed record PeriodSummary(double? Current, double? Previous, double? Change, string Direction, int CurrentN, int PreviousN);

public sealed record KpiSeries(KpiDefinition Kpi, List<WeekPoint> Points, PeriodSummary Summary, DateTimeOffset? DataAsOf, string? Note);

/// <summary>
/// Computes organization-level KPIs as weekly time series (weeks start Monday, UTC). Aggregate only: there is no KPI
/// per person, and drill-down rows list records (work items, events, plans, sync jobs), never people.
/// </summary>
public sealed class AnalyticsService(PrudenceDbContext db, PredictionData data, ICurrentActor actor)
{
    public const int MaxWeeks = 52;
    public const int MaxDrillRows = 200;

    private static KpiDefinition K(string key, string name, string group, string unit, string agg, string basis, bool higher, bool project,
        string definition, string calculation, string[] sources, string permission, string freshness) =>
        new(key, name, group, unit, agg, basis, higher, project, definition, calculation, sources, permission, freshness);

    public static readonly KpiDefinition[] Catalog =
    [
        K("throughput", "Throughput", "Delivery", "items", Aggregations.Sum, "measured", true, true,
            "Work items finished.", "Count of Jira issues and GitHub issues whose status category became Done in the week, dated by resolved/closed time or, failing that, the status history.",
            ["Jira issues", "GitHub issues"], Permissions.DataRead, "work"),
        K("intake", "Intake", "Delivery", "items", Aggregations.Sum, "measured", false, true,
            "New work items created.", "Count of work items by their creation date in the source system.",
            ["Jira issues", "GitHub issues"], Permissions.DataRead, "work"),
        K("open_items", "Open work", "Delivery", "items", Aggregations.Level, "estimated", false, true,
            "Work items open at the end of each week.", "Items created before the week ended and not yet finished or cancelled by then. Reconstructed from creation and completion dates; items closed without a known date are left out, and items deleted at the source are excluded.",
            ["Jira issues", "GitHub issues"], Permissions.DataRead, "work"),
        K("cycle_time", "Median completion time", "Delivery", "days", Aggregations.Median, "measured", false, true,
            "Typical time from creation to completion.", "Median days from creation to completion for the items finished in the week.",
            ["Jira issues", "GitHub issues"], Permissions.DataRead, "work"),
        K("on_time_rate", "On-time completion", "Delivery", "%", Aggregations.Rate, "measured", true, true,
            "Share of items with a due date finished by it.", "Of the items with a due date finished in the week, the share finished no later than the end of their due day (UTC).",
            ["Jira issues (due date)", "GitHub issues (milestone due date)"], Permissions.DataRead, "work"),
        K("overdue_open", "Overdue open items", "Delivery", "items", Aggregations.Level, "estimated", false, true,
            "Open items past their due date at the end of each week.", "Items open at the week's end (as for Open work) whose due day had passed.",
            ["Jira issues", "GitHub issues"], Permissions.DataRead, "work"),
        K("pr_merge_time", "Median pull request merge time", "Engineering", "hours", Aggregations.Median, "measured", false, true,
            "Typical time from opening a pull request to merging it.", "Median hours from creation to merged_at for pull requests merged in the week.",
            ["GitHub pull requests"], Permissions.DataRead, "work"),
        K("events_detected", "Business events detected", "Intelligence", "events", Aggregations.Sum, "measured", false, false,
            "Notable changes PRUDENCE detected.", "Count of business events by the time they were first detected (all rules and severities).",
            ["PRUDENCE event rules over synced data"], Permissions.DataRead, "intelligence"),
        K("investigations_completed", "Investigations completed", "Intelligence", "investigations", Aggregations.Sum, "measured", true, false,
            "Investigations that reached a conclusion.", "Count of investigations completed (including those completed but flagged for review) by completion time.",
            ["PRUDENCE investigations"], Permissions.DataRead, "intelligence"),
        K("forecast_error", "Completion forecast error", "Forecasting", "days", Aggregations.Mean, "measured", false, false,
            "How far completion-time forecasts were from what happened.", "Mean absolute error, in days, of completion-time predictions resolved in the week (prediction made before the item finished, compared with its actual completion time).",
            ["PRUDENCE predictions", "Jira issues", "GitHub issues"], Permissions.DataRead, "predictions"),
        K("deadline_brier", "Deadline risk calibration (Brier)", "Forecasting", "score", Aggregations.Mean, "measured", false, false,
            "How well deadline-risk probabilities matched outcomes (0 is perfect, 0.25 is a coin toss).", "Mean of (predicted probability of missing the due date − actual outcome)², over deadline-risk predictions resolved in the week.",
            ["PRUDENCE predictions"], Permissions.DataRead, "predictions"),
        K("recommendations_decided", "Recommendations decided", "Decisions", "recommendations", Aggregations.Sum, "measured", true, false,
            "Recommendations accepted or rejected.", "Count of recommendations accepted or rejected in the week (deferrals are not decisions).",
            ["PRUDENCE recommendations"], Permissions.DataRead, "decisions"),
        K("acceptance_rate", "Recommendation acceptance", "Decisions", "%", Aggregations.Rate, "measured", true, false,
            "Share of decided recommendations that were accepted.", "Accepted ÷ (accepted + rejected) among recommendations decided in the week. A low rate is a signal to review the rules that produced them.",
            ["PRUDENCE recommendations"], Permissions.DataRead, "decisions"),
        K("outcome_met_rate", "Expected outcomes met", "Decisions", "%", Aggregations.Rate, "measured", true, false,
            "Share of evaluated recommendations whose expected outcome happened.", "Met ÷ (met + missed) among recommendation outcomes evaluated in the week; outcomes that could not be measured are left out.",
            ["PRUDENCE recommendations", "synced data used for the outcome check"], Permissions.DataRead, "decisions"),
        K("action_tasks_done", "Action tasks done", "Actions", "tasks", Aggregations.Sum, "measured", true, false,
            "Tasks from approved action plans verified done.", "Count of action-plan tasks verified done in the week (Jira status category Done, GitHub issue closed as completed, or marked done by a person for PRUDENCE-only tasks).",
            ["PRUDENCE action plans", "Jira", "GitHub"], Permissions.DataRead, "decisions"),
        K("action_on_time_rate", "Action tasks on time", "Actions", "%", Aggregations.Rate, "measured", true, false,
            "Share of action tasks with a due date done by it.", "Of the action tasks with a due date verified done in the week, the share done no later than the end of their due day (UTC).",
            ["PRUDENCE action plans"], Permissions.DataRead, "decisions"),
        K("sync_failures", "Failed syncs", "Operations", "syncs", Aggregations.Sum, "measured", false, false,
            "Sync runs that failed.", "Count of sync jobs that finished with status failed in the week.",
            ["PRUDENCE sync jobs"], Permissions.IntegrationsRead, "operations"),
        K("records_ingested", "Records ingested", "Operations", "records", Aggregations.Sum, "measured", true, false,
            "Records created or changed by syncs.", "Sum of records created plus records updated across sync jobs finished in the week.",
            ["PRUDENCE sync jobs"], Permissions.IntegrationsRead, "operations"),
    ];

    public static KpiDefinition? Find(string key) => Catalog.FirstOrDefault(k => k.Key == key);

    public IEnumerable<KpiDefinition> Visible() => Catalog.Where(k => actor.Has(k.Permission));

    public static DateOnly WeekStart(DateTimeOffset t)
    {
        var d = DateOnly.FromDateTime(t.UtcDateTime);
        return d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
    }

    private static DateTimeOffset Start(DateOnly week) => new(week.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    // ── Computation ─────────────────────────────────────────────────────────────────────────────

    private sealed class Ctx
    {
        public required List<DateOnly> Weeks { get; init; }
        public required DateTimeOffset From { get; init; }
        public required DateTimeOffset To { get; init; }
        public Guid? ContainerId { get; init; }
        public List<WorkItemFact>? Facts;
        public Dictionary<string, DateTimeOffset?> Freshness { get; } = [];
    }

    /// <summary>Contributors per week for one KPI, over 2×weeks so the period can be compared with the one before.</summary>
    private async Task<(Dictionary<DateOnly, List<DrillRow>> Buckets, string? Note)> ContributorsAsync(KpiDefinition k, Ctx c, CancellationToken ct)
    {
        var buckets = c.Weeks.ToDictionary(w => w, _ => new List<DrillRow>());
        void Add(DateTimeOffset at, DrillRow row)
        {
            if (at < c.From || at >= c.To) return;
            if (buckets.TryGetValue(WeekStart(at), out var list)) list.Add(row);
        }
        string? note = null;

        switch (k.Key)
        {
            case "throughput" or "intake" or "cycle_time" or "on_time_rate":
            {
                foreach (var f in await FactsAsync(c, ct))
                {
                    var link = $"/app/organization-map/entities/{f.Id}";
                    var detail = f.ContainerTitle;
                    if (k.Key == "intake") { Add(f.Created, new(f.Id.ToString(), f.Title, detail, 1, f.Created, link)); continue; }
                    if (!f.Finished || f.Completed is not { } done) continue;
                    switch (k.Key)
                    {
                        case "throughput": Add(done, new(f.Id.ToString(), f.Title, detail, 1, done, link)); break;
                        case "cycle_time" when f.DurationDays is { } days: Add(done, new(f.Id.ToString(), f.Title, detail, Math.Round(days, 2), done, link)); break;
                        case "on_time_rate" when f.DueEnd is { } dueEnd:
                            var onTime = done <= dueEnd;
                            Add(done, new(f.Id.ToString(), f.Title, $"{(onTime ? "on time" : "late")} · due {f.Due:yyyy-MM-dd}", onTime ? 1 : 0, done, link));
                            break;
                    }
                }
                break;
            }
            case "open_items" or "overdue_open":
            {
                var facts = await FactsAsync(c, ct);
                var undated = facts.Count(f => !f.Deleted && (f.Finished || f.Cancelled) && f.Completed is null);
                if (undated > 0) note = $"{undated:N0} item(s) are closed without a known closing date and are not counted as open in any week.";
                foreach (var week in c.Weeks)
                {
                    var end = Start(week).AddDays(7);
                    if (end > DateTimeOffset.UtcNow) end = DateTimeOffset.UtcNow;
                    foreach (var f in facts)
                    {
                        if (f.Deleted || f.Created >= end) continue;
                        var closed = (f.Finished || f.Cancelled) && (f.Completed is null || f.Completed <= end);
                        if (closed) continue;
                        if (k.Key == "overdue_open" && !(f.DueEnd is { } dueEnd && dueEnd <= end)) continue;
                        buckets[week].Add(new(f.Id.ToString(), f.Title, k.Key == "overdue_open" ? $"due {f.Due:yyyy-MM-dd}" : f.ContainerTitle, 1, end, $"/app/organization-map/entities/{f.Id}"));
                    }
                }
                break;
            }
            case "pr_merge_time":
            {
                var prs = await db.Entities.AsNoTracking()
                    .Where(e => e.Kind == EntityKinds.PullRequest && !e.IsStub && e.MergedIntoId == null && e.SourceCreatedAt != null && e.SourceUpdatedAt >= c.From)
                    .OrderByDescending(e => e.SourceUpdatedAt).Take(PredictionData.MaxItems)
                    .Select(e => new { e.Id, e.Title, e.Attributes, Created = e.SourceCreatedAt!.Value }).ToListAsync(ct);
                HashSet<Guid>? inContainer = null;
                if (c.ContainerId is { } cid)
                {
                    var ids = prs.Select(p => p.Id).ToList();
                    inContainer = (await db.Relationships.AsNoTracking()
                        .Where(r => ids.Contains(r.FromId) && r.ToId == cid && r.Type == RelationTypes.PartOf && r.ValidTo == null && r.RejectedAt == null)
                        .Select(r => r.FromId).ToListAsync(ct)).ToHashSet();
                }
                foreach (var p in prs)
                {
                    if (inContainer is not null && !inContainer.Contains(p.Id)) continue;
                    var a = JsonNode.Parse(p.Attributes) as JsonObject;
                    if (a?["merged_at"] is not JsonValue mv || !mv.TryGetValue<string>(out var ms)
                        || !DateTimeOffset.TryParse(ms, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var merged) || merged < p.Created) continue;
                    Add(merged, new(p.Id.ToString(), p.Title, null, Math.Round((merged - p.Created).TotalHours, 1), merged, $"/app/organization-map/entities/{p.Id}"));
                }
                c.Freshness["work"] ??= await LastSyncAsync(ct);
                break;
            }
            case "events_detected":
            {
                var rows = await db.BusinessEvents.AsNoTracking().Where(e => e.FirstDetectedAt >= c.From && e.FirstDetectedAt < c.To)
                    .Select(e => new { e.Id, e.Title, e.Severity, e.RuleKey, e.FirstDetectedAt }).ToListAsync(ct);
                foreach (var e in rows) Add(e.FirstDetectedAt, new(e.Id.ToString(), e.Title, $"{e.Severity} · {e.RuleKey}", 1, e.FirstDetectedAt, $"/app/intelligence?event={e.Id}&status=all"));
                break;
            }
            case "investigations_completed":
            {
                var rows = await db.Investigations.AsNoTracking()
                    .Where(i => (i.Status == InvestigationStatuses.Completed || i.Status == InvestigationStatuses.NeedsReview) && i.CompletedAt >= c.From && i.CompletedAt < c.To)
                    .Select(i => new { i.Id, i.Title, i.Trigger, i.Status, CompletedAt = i.CompletedAt!.Value }).ToListAsync(ct);
                foreach (var i in rows) Add(i.CompletedAt, new(i.Id.ToString(), i.Title, $"{i.Trigger} · {i.Status.Replace('_', ' ')}", 1, i.CompletedAt, $"/app/investigations/{i.Id}"));
                break;
            }
            case "forecast_error" or "deadline_brier":
            {
                var kind = k.Key == "forecast_error" ? PredictionKinds.CompletionTime : PredictionKinds.DeadlineRisk;
                var rows = await db.Predictions.AsNoTracking()
                    .Where(p => p.Kind == kind && p.Status == PredictionStatuses.Resolved && p.ResolvedAt >= c.From && p.ResolvedAt < c.To)
                    .Select(p => new { p.Id, p.SubjectId, p.AbsoluteError, p.Probability, p.Actual, p.Value, ResolvedAt = p.ResolvedAt!.Value })
                    .Take(5000).ToListAsync(ct);
                var subjectIds = rows.Select(r => r.SubjectId).Distinct().ToList();
                var titles = await db.Entities.AsNoTracking().Where(e => subjectIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, ct);
                foreach (var p in rows)
                {
                    var title = titles.GetValueOrDefault(p.SubjectId, "Work item");
                    var link = $"/app/organization-map/entities/{p.SubjectId}";
                    if (k.Key == "forecast_error" && p.AbsoluteError is { } err)
                        Add(p.ResolvedAt, new(p.Id.ToString(), title, $"forecast {p.Value:0.#} d · actual {p.Actual:0.#} d", Math.Round(err, 2), p.ResolvedAt, link));
                    else if (k.Key == "deadline_brier" && p.Probability is { } prob && p.Actual is { } actual)
                        Add(p.ResolvedAt, new(p.Id.ToString(), title, $"risk {prob:P0} · {(actual >= 0.5 ? "missed" : "met")} due date", Math.Round(Math.Pow(prob - actual, 2), 4), p.ResolvedAt, link));
                }
                break;
            }
            case "recommendations_decided" or "acceptance_rate":
            {
                var rows = await db.Recommendations.AsNoTracking()
                    .Where(r => r.DecidedAt >= c.From && r.DecidedAt < c.To
                        && (r.Status == RecommendationStatuses.Accepted || r.Status == RecommendationStatuses.Rejected || r.Status == RecommendationStatuses.Completed))
                    .Select(r => new { r.Id, r.Title, r.Status, r.Source, DecidedAt = r.DecidedAt!.Value }).ToListAsync(ct);
                foreach (var r in rows)
                {
                    var accepted = r.Status != RecommendationStatuses.Rejected;
                    Add(r.DecidedAt, new(r.Id.ToString(), r.Title, $"{(accepted ? "accepted" : "rejected")} · {r.Source}", k.Key == "acceptance_rate" ? (accepted ? 1 : 0) : 1, r.DecidedAt, $"/app/decisions/{r.Id}"));
                }
                break;
            }
            case "outcome_met_rate":
            {
                var rows = await db.Recommendations.AsNoTracking()
                    .Where(r => r.OutcomeAt >= c.From && r.OutcomeAt < c.To && (r.OutcomeStatus == OutcomeStatuses.Met || r.OutcomeStatus == OutcomeStatuses.Missed))
                    .Select(r => new { r.Id, r.Title, r.OutcomeStatus, OutcomeAt = r.OutcomeAt!.Value }).ToListAsync(ct);
                foreach (var r in rows) Add(r.OutcomeAt, new(r.Id.ToString(), r.Title, r.OutcomeStatus, r.OutcomeStatus == OutcomeStatuses.Met ? 1 : 0, r.OutcomeAt, $"/app/decisions/{r.Id}"));
                break;
            }
            case "action_tasks_done" or "action_on_time_rate":
            {
                var rows = await db.ActionTasks.AsNoTracking()
                    .Where(t => t.State == TaskStates.Done && t.DoneAt >= c.From && t.DoneAt < c.To)
                    .Select(t => new { t.Id, t.PlanId, t.Title, t.Due, t.ExternalKey, DoneAt = t.DoneAt!.Value }).ToListAsync(ct);
                foreach (var t in rows)
                {
                    var link = $"/app/action-center/{t.PlanId}";
                    if (k.Key == "action_tasks_done") { Add(t.DoneAt, new(t.Id.ToString(), t.Title, t.ExternalKey, 1, t.DoneAt, link)); continue; }
                    if (t.Due is not { } due) continue;
                    var onTime = t.DoneAt < new DateTimeOffset(due.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    Add(t.DoneAt, new(t.Id.ToString(), t.Title, $"{(onTime ? "on time" : "late")} · due {due:yyyy-MM-dd}", onTime ? 1 : 0, t.DoneAt, link));
                }
                break;
            }
            case "sync_failures" or "records_ingested":
            {
                var q = db.SyncJobs.AsNoTracking().Where(j => j.FinishedAt >= c.From && j.FinishedAt < c.To);
                if (k.Key == "sync_failures") q = q.Where(j => j.Status == SyncJobStatus.Failed);
                var rows = await q.Select(j => new { j.Id, j.InstallationId, j.Status, j.Message, j.RecordsCreated, j.RecordsUpdated, FinishedAt = j.FinishedAt!.Value }).Take(10_000).ToListAsync(ct);
                var instIds = rows.Select(r => r.InstallationId).Distinct().ToList();
                var names = await db.IntegrationInstallations.AsNoTracking().Where(i => instIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.DisplayName, ct);
                foreach (var j in rows)
                {
                    var name = names.GetValueOrDefault(j.InstallationId, "Integration");
                    var link = $"/app/integrations/{j.InstallationId}?tab=sync";
                    if (k.Key == "sync_failures") Add(j.FinishedAt, new(j.Id.ToString(), $"Sync of {name}", j.Message, 1, j.FinishedAt, link));
                    else if (j.RecordsCreated + j.RecordsUpdated > 0)
                        Add(j.FinishedAt, new(j.Id.ToString(), $"Sync of {name}", $"{j.RecordsCreated:N0} created · {j.RecordsUpdated:N0} updated", j.RecordsCreated + j.RecordsUpdated, j.FinishedAt, link));
                }
                break;
            }
        }
        return (buckets, note);
    }

    private async Task<List<WorkItemFact>> FactsAsync(Ctx c, CancellationToken ct)
    {
        if (c.Facts is null)
        {
            var all = await data.LoadAsync(ct);
            c.Facts = c.ContainerId is { } cid ? all.Where(f => f.ContainerId == cid).ToList() : all;
            c.Freshness["work"] = await LastSyncAsync(ct);
        }
        return c.Facts;
    }

    /// <summary>When work data was last refreshed: the latest successful sync, or else the latest time a work record was seen.</summary>
    private async Task<DateTimeOffset?> LastSyncAsync(CancellationToken ct) =>
        await db.SyncJobs.AsNoTracking().Where(j => j.Status == SyncJobStatus.Succeeded || j.Status == SyncJobStatus.Partial).MaxAsync(j => j.FinishedAt, ct)
        ?? await db.Entities.AsNoTracking().Where(e => e.Kind == EntityKinds.WorkItem || e.Kind == EntityKinds.PullRequest).MaxAsync(e => (DateTimeOffset?)e.LastSeenAt, ct);

    private async Task<DateTimeOffset?> FreshnessAsync(string source, Ctx c, CancellationToken ct)
    {
        if (c.Freshness.TryGetValue(source, out var v)) return v;
        v = source switch
        {
            "work" => await LastSyncAsync(ct),
            "intelligence" => await db.BusinessEvents.AsNoTracking().MaxAsync(e => (DateTimeOffset?)e.LastDetectedAt, ct),
            "predictions" => await db.Predictions.AsNoTracking().MaxAsync(p => p.ResolvedAt, ct),
            "decisions" => await db.Recommendations.AsNoTracking().MaxAsync(r => (DateTimeOffset?)r.UpdatedAt, ct),
            _ => DateTimeOffset.UtcNow,
        };
        c.Freshness[source] = v;
        return v;
    }

    public static double? Aggregate(string aggregation, IReadOnlyCollection<DrillRow> rows)
    {
        if (aggregation == Aggregations.Sum || aggregation == Aggregations.Level) return rows.Sum(r => r.Value);
        if (rows.Count == 0) return null;
        return aggregation switch
        {
            Aggregations.Rate or Aggregations.Mean => rows.Average(r => r.Value),
            Aggregations.Median => Median(rows.Select(r => r.Value).ToList()),
            _ => null,
        };
    }

    private static double Median(List<double> v)
    {
        v.Sort();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    private Ctx Context(int weeks, Guid? containerId)
    {
        var current = WeekStart(DateTimeOffset.UtcNow);
        var list = Enumerable.Range(0, weeks * 2).Select(i => current.AddDays(-7 * (weeks * 2 - 1 - i))).ToList();
        return new Ctx { Weeks = list, From = Start(list[0]), To = DateTimeOffset.UtcNow.AddSeconds(1), ContainerId = containerId };
    }

    public static int ClampWeeks(int? weeks) => Math.Clamp(weeks ?? 12, 4, MaxWeeks);

    public async Task<List<KpiSeries>> SeriesAsync(IEnumerable<KpiDefinition> kpis, int weeks, Guid? containerId, CancellationToken ct)
    {
        var c = Context(weeks, containerId);
        var current = WeekStart(DateTimeOffset.UtcNow);
        var result = new List<KpiSeries>();
        foreach (var k in kpis)
        {
            var (buckets, note) = await ContributorsAsync(k, c, ct);
            var shown = c.Weeks.Skip(weeks).ToList();
            var previous = c.Weeks.Take(weeks).ToList();
            var points = shown.Select(w => new WeekPoint(w, Round(Aggregate(k.Aggregation, buckets[w])), buckets[w].Count, w == current)).ToList();
            double? Period(List<DateOnly> ws) => k.Aggregation == Aggregations.Level
                ? Aggregate(k.Aggregation, buckets[ws[^1]])
                : Aggregate(k.Aggregation, ws.SelectMany(w => buckets[w]).ToList());
            int PeriodN(List<DateOnly> ws) => k.Aggregation == Aggregations.Level ? buckets[ws[^1]].Count : ws.Sum(w => buckets[w].Count);
            var cur = Round(Period(shown));
            var prev = Round(Period(previous));
            double? change = cur is { } a && prev is { } b ? (k.Unit == "%" ? Math.Round((a - b) * 100, 1) : b != 0 ? Math.Round((a - b) / Math.Abs(b) * 100, 1) : null) : null;
            var direction = cur is null || prev is null ? "unknown"
                : Math.Abs(cur.Value - prev.Value) < 1e-9 || change is { } ch && Math.Abs(ch) < 2 ? "flat"
                : (cur > prev) == k.HigherIsBetter ? "improved" : "worsened";
            if (k.Key == "intake" && direction != "unknown" && direction != "flat") direction = cur > prev ? "up" : "down";
            if (k.ProjectFilter == false && containerId is not null)
                note = (note is null ? "" : note + " ") + "This KPI is organization-wide; the project filter does not apply to it.";
            result.Add(new(k, points, new(cur, prev, change, direction, PeriodN(shown), PeriodN(previous)), await FreshnessAsync(k.Freshness, c, ct), note));
        }
        return result;
    }

    public async Task<(List<DrillRow> Rows, int Total, double? Value)?> DrillAsync(KpiDefinition k, DateOnly week, Guid? containerId, CancellationToken ct)
    {
        var current = WeekStart(DateTimeOffset.UtcNow);
        var weeksBack = (current.DayNumber - week.DayNumber) / 7;
        if (week.DayOfWeek != DayOfWeek.Monday || weeksBack < 0 || weeksBack >= MaxWeeks * 2) return null;
        var c = new Ctx { Weeks = [week], From = Start(week), To = Start(week).AddDays(7), ContainerId = containerId };
        var (buckets, _) = await ContributorsAsync(k, c, ct);
        var rows = buckets[week];
        var ordered = (k.Aggregation is Aggregations.Median or Aggregations.Mean ? rows.OrderByDescending(r => r.Value) : rows.OrderByDescending(r => r.At)).Take(MaxDrillRows).ToList();
        return (ordered, rows.Count, Round(Aggregate(k.Aggregation, rows)));
    }

    private static double? Round(double? v) => v is { } x ? Math.Round(x, 4) : null;

    // ── Presentation helpers ────────────────────────────────────────────────────────────────────

    public static string Format(KpiDefinition k, double? v) => v is not { } x ? "no data" : k.Unit switch
    {
        "%" => $"{x * 100:0.#}%",
        "days" => $"{x:0.#} days",
        "hours" => $"{x:0.#} hours",
        "score" => $"{x:0.###}",
        _ => $"{x:N0} {k.Unit}",
    };

    public static string Sentence(KpiSeries s, int weeks)
    {
        var k = s.Kpi;
        var sum = s.Summary;
        var period = k.Aggregation == Aggregations.Level ? "at the end of this week" : $"over the last {weeks} weeks";
        var head = $"**{k.Name}:** {Format(k, sum.Current)} {period}";
        if (sum.Current is null) return $"**{k.Name}:** no data in the last {weeks} weeks.";
        if (sum.Previous is null) return head + " (no data for the previous period to compare with).";
        var change = sum.Change is { } ch ? (k.Unit == "%" ? $"{(ch >= 0 ? "+" : "")}{ch:0.#} points" : $"{(ch >= 0 ? "+" : "")}{ch:0.#}%") : "changed";
        var verdict = sum.Direction switch
        {
            "improved" => "an improvement",
            "worsened" => "a deterioration",
            "flat" => "about the same",
            "up" => "more incoming work",
            "down" => "less incoming work",
            _ => "",
        };
        return $"{head}, compared with {Format(k, sum.Previous)} in the previous {weeks} weeks ({change}; {verdict}).";
    }

    public static string Markdown(string orgName, string? containerTitle, int weeks, List<KpiSeries> series, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Executive summary — {orgName}");
        sb.AppendLine();
        sb.AppendLine($"Generated by PRUDENCE on {now:yyyy-MM-dd HH:mm} UTC. Period: the last {weeks} weeks compared with the {weeks} weeks before{(containerTitle is null ? "" : $"; project: {containerTitle}")}.");
        sb.AppendLine("Figures are organization-level aggregates computed from synced records and PRUDENCE's own history; none describe an individual.");
        sb.AppendLine();
        var improved = series.Where(s => s.Summary.Direction == "improved").Select(s => s.Kpi.Name).ToList();
        var worsened = series.Where(s => s.Summary.Direction == "worsened").Select(s => s.Kpi.Name).ToList();
        sb.AppendLine("## Headlines");
        sb.AppendLine();
        sb.AppendLine(improved.Count > 0 ? $"- Improved: {string.Join(", ", improved)}." : "- No KPI improved by more than 2%.");
        sb.AppendLine(worsened.Count > 0 ? $"- Worsened: {string.Join(", ", worsened)}." : "- No KPI worsened by more than 2%.");
        var noData = series.Where(s => s.Summary.Current is null).Select(s => s.Kpi.Name).ToList();
        if (noData.Count > 0) sb.AppendLine($"- No data yet: {string.Join(", ", noData)}.");
        sb.AppendLine();
        foreach (var group in series.GroupBy(s => s.Kpi.Group))
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();
            foreach (var s in group)
            {
                sb.AppendLine($"- {Sentence(s, weeks)}");
                sb.AppendLine($"  - {s.Kpi.Basis switch { "estimated" => "Estimated", _ => "Measured" }}: {s.Kpi.Calculation} Sources: {string.Join(", ", s.Kpi.Sources)}. Data as of {(s.DataAsOf is { } d ? d.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : "never synced")}.");
                if (s.Note is not null) sb.AppendLine($"  - Note: {s.Note}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>A CSV cell that spreadsheet programs will not evaluate as a formula.</summary>
    public static string Csv(string? v)
    {
        v ??= "";
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}
