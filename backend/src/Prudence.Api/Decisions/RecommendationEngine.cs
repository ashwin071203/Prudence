using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Intelligence;
using Prudence.Api.Predictions;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Decisions;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Knowledge;
using Prudence.Domain.Predictions;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Decisions;

/// <summary>Facts about entities that recommendations are built from: containers, owners, blockers. Read-only.</summary>
public sealed class GraphFacts
{
    public required Dictionary<Guid, KnowledgeEntity> Entities { get; init; }
    public required Dictionary<Guid, Guid> ContainerOf { get; init; }
    public required ILookup<Guid, Guid> AssigneesOf { get; init; }
    public required ILookup<Guid, Guid> LeadsOf { get; init; }
    public required ILookup<Guid, Guid> AuthorsOf { get; init; }
    /// <summary>Item → items that block it.</summary>
    public required ILookup<Guid, Guid> BlockersOf { get; init; }
    /// <summary>Item → items it blocks.</summary>
    public required ILookup<Guid, Guid> Blocking { get; init; }

    public KnowledgeEntity? Get(Guid? id) => id is { } g && Entities.TryGetValue(g, out var e) ? e : null;
    public string TitleOf(Guid? id) => Get(id)?.Title ?? "an item";
    public bool IsOpen(Guid id) => Get(id) is { } e && e.DeletedAtSource is null && e.StatusCategory is not (StatusCategories.Done or StatusCategories.Cancelled);
    public KnowledgeEntity? Container(Guid? id) => id is { } g && ContainerOf.TryGetValue(g, out var c) ? Get(c) : null;

    public static async Task<GraphFacts> LoadAsync(PrudenceDbContext db, IEnumerable<Guid> seeds, CancellationToken ct)
    {
        var ids = seeds.Distinct().ToList();
        var rels = await db.Relationships.AsNoTracking()
            .Where(r => r.ValidTo == null && r.RejectedAt == null && (ids.Contains(r.FromId) || (r.Type == RelationTypes.Blocks && ids.Contains(r.ToId))))
            .Where(r => r.Type == RelationTypes.PartOf || r.Type == RelationTypes.AssignedTo || r.Type == RelationTypes.LedBy || r.Type == RelationTypes.AuthoredBy || r.Type == RelationTypes.Blocks)
            .Select(r => new { r.FromId, r.Type, r.ToId }).ToListAsync(ct);
        var all = ids.Concat(rels.Select(r => r.FromId)).Concat(rels.Select(r => r.ToId)).Distinct().ToList();
        // Leads of containers are one hop further.
        var containerIds = rels.Where(r => r.Type == RelationTypes.PartOf).Select(r => r.ToId).Distinct().ToList();
        var leads = await db.Relationships.AsNoTracking()
            .Where(r => r.ValidTo == null && r.RejectedAt == null && r.Type == RelationTypes.LedBy && containerIds.Contains(r.FromId))
            .Select(r => new { r.FromId, r.Type, r.ToId }).ToListAsync(ct);
        all.AddRange(leads.Select(l => l.ToId));
        var entities = await db.Entities.AsNoTracking().Where(e => all.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var containers = rels.Where(r => r.Type == RelationTypes.PartOf && entities.TryGetValue(r.ToId, out var c) && c.Kind is EntityKinds.Project or EntityKinds.Repository)
            .GroupBy(r => r.FromId).ToDictionary(g => g.Key, g => g.First().ToId);
        foreach (var e in entities.Values.Where(e => e.Kind is EntityKinds.Project or EntityKinds.Repository)) containers.TryAdd(e.Id, e.Id);
        return new GraphFacts
        {
            Entities = entities,
            ContainerOf = containers,
            AssigneesOf = rels.Where(r => r.Type == RelationTypes.AssignedTo).ToLookup(r => r.FromId, r => r.ToId),
            LeadsOf = rels.Concat(leads).Where(r => r.Type == RelationTypes.LedBy).ToLookup(r => r.FromId, r => r.ToId),
            AuthorsOf = rels.Where(r => r.Type == RelationTypes.AuthoredBy).ToLookup(r => r.FromId, r => r.ToId),
            BlockersOf = rels.Where(r => r.Type == RelationTypes.Blocks).ToLookup(r => r.ToId, r => r.FromId),
            Blocking = rels.Where(r => r.Type == RelationTypes.Blocks).ToLookup(r => r.FromId, r => r.ToId),
        };
    }

    /// <summary>
    /// Suggested owner from source data only: the current assignee, else the pull request author, else the project lead.
    /// Never derived from activity volume or rankings.
    /// </summary>
    public JsonObject? OwnerFor(Guid? subject)
    {
        if (subject is not { } s) return null;
        var system = Get(s)?.ConnectorKey switch { "jira" => "Jira", "github" => "GitHub", { } k => k, _ => "the source" };
        foreach (var (people, basis) in new[]
                 {
                     (AssigneesOf[s], $"Current assignee in {system}"),
                     (AuthorsOf[s], $"Author in {system}"),
                     (Container(s) is { } c ? LeadsOf[c.Id] : [], $"Lead of {Container(s)?.Title}"),
                 })
        {
            var p = people.Select(x => Get(x)).FirstOrDefault(x => x is not null && x.MergedIntoId is null);
            if (p is not null) return new JsonObject { ["personId"] = p.Id.ToString(), ["name"] = p.Title, ["basis"] = basis };
        }
        return null;
    }
}

/// <summary>
/// Turns events, investigations, predictions and simulations into prioritized recommendations, deterministically.
/// One recommendation per problem (dedup key); decided ones keep their decision when the problem is detected again.
/// </summary>
public sealed class RecommendationEngine(PrudenceDbContext db, PredictionData predictionData, ILogger<RecommendationEngine> log)
{
    public sealed record RunResult(int Created, int Updated, int Obsolete, int Reopened, int Outcomes);

    internal sealed class Candidate
    {
        public required string Source { get; init; }
        public Guid? SourceId { get; init; }
        public required string Template { get; init; }
        public required string DedupKey { get; init; }
        public Guid? SubjectId { get; init; }
        public Guid? GroupId { get; set; }
        public string? GroupTitle { get; set; }
        public required string Title { get; init; }
        public required string Problem { get; set; }
        public string? RootCause { get; set; }
        public required string Urgency { get; set; }
        public List<(string Factor, int Points)> Factors { get; } = [];
        public double Confidence { get; set; }
        public required string ConfidenceBasis { get; set; }
        public JsonArray Evidence { get; } = [];
        public JsonArray Affected { get; } = [];
        public List<string> Benefits { get; } = [];
        public List<string> Consequences { get; } = [];
        public JsonArray Alternatives { get; } = [];
        public JsonArray Dependencies { get; } = [];
        public JsonArray Tasks { get; } = [];
        public string EffortBasis { get; set; } = "Assumed hours per task; the source has no size estimates.";
        public JsonObject? Owner { get; set; }
        public DateOnly? Deadline { get; set; }
        public string? DeadlineBasis { get; set; }
        public JsonObject Expected { get; set; } = [];
    }

    private static readonly Dictionary<string, int> UrgencyPoints = new() { ["critical"] = 40, ["high"] = 30, ["medium"] = 20, ["low"] = 10 };

    public async Task<RunResult> RunAsync(Guid orgId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var candidates = await CandidatesAsync(today, ct);
        var existing = await db.Recommendations.ToDictionaryAsync(r => r.DedupKey, ct);
        int created = 0, updated = 0, obsolete = 0, reopened = 0;

        foreach (var c in candidates.Values)
        {
            if (!existing.TryGetValue(c.DedupKey, out var r))
            {
                r = new Recommendation(orgId, c.Source, c.DedupKey, now);
                Apply(r, c);
                db.Recommendations.Add(r);
                db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "created", $"Generated from {Describe(c.Source)}.", null, now));
                created++;
                continue;
            }
            r.LastDetectedAt = now;
            if (r.SourceId != c.SourceId) r.Detections++;
            if (r.Status == RecommendationStatuses.Obsolete)
            {
                Apply(r, c);
                r.Status = RecommendationStatuses.Proposed;
                r.DecisionReason = null; r.DecidedAt = null; r.DecidedByUserId = null;
                db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "reopened", "The problem was detected again.", null, now));
                reopened++;
            }
            else if (r.Status is RecommendationStatuses.Proposed or RecommendationStatuses.Deferred or RecommendationStatuses.Investigating)
            {
                if (Apply(r, c)) updated++;
            }
            // Accepted, rejected and completed recommendations keep what the person decided.
        }

        // Undecided recommendations whose problem is gone.
        foreach (var r in existing.Values.Where(r => r.Source != RecommendationSources.Manual && !candidates.ContainsKey(r.DedupKey)
                     && r.Status is RecommendationStatuses.Proposed or RecommendationStatuses.Deferred))
        {
            r.Status = RecommendationStatuses.Obsolete;
            r.UpdatedAt = now;
            r.DecisionReason = "The underlying problem is no longer detected.";
            db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "obsolete", r.DecisionReason, null, now));
            obsolete++;
        }

        // Deferrals that ended, and investigations that finished.
        foreach (var r in existing.Values.Where(r => r.Status == RecommendationStatuses.Deferred && r.DeferredUntil <= today))
        {
            r.Status = RecommendationStatuses.Proposed; r.UpdatedAt = now;
            db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "reopened", $"Deferral until {r.DeferredUntil:yyyy-MM-dd} ended.", null, now));
            reopened++;
        }
        var waiting = existing.Values.Where(r => r.Status == RecommendationStatuses.Investigating && r.InvestigationId is not null).ToList();
        if (waiting.Count > 0)
        {
            var invIds = waiting.Select(r => r.InvestigationId!.Value).ToList();
            var invs = await db.Investigations.AsNoTracking().Where(i => invIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
            foreach (var r in waiting)
            {
                if (!invs.TryGetValue(r.InvestigationId!.Value, out var inv) ||
                    inv.Status is InvestigationStatuses.Queued or InvestigationStatuses.Running) continue;
                r.Status = RecommendationStatuses.Proposed; r.UpdatedAt = now;
                var ev = JsonNode.Parse(r.Evidence) as JsonArray ?? [];
                if (!ev.OfType<JsonObject>().Any(e => e.Str("id") == inv.Id.ToString()))
                    ev.Add(Ref("investigation", inv.Id, inv.Title, $"/app/investigations/{inv.Id}", inv.Conclusion));
                r.Evidence = ev.ToJsonString();
                db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "investigation_completed",
                    inv.Status == InvestigationStatuses.Failed ? "The requested investigation failed; decide with the evidence available." : $"Investigation finished: {Clip(inv.Conclusion ?? "no conclusion", 600)}", null, now));
                reopened++;
            }
        }

        var outcomes = await EvaluateOutcomesAsync(orgId, existing.Values.ToList(), now, ct);
        await db.SaveChangesAsync(ct);
        if (created + obsolete + reopened + outcomes > 0)
            log.LogInformation("Recommendations for {Org}: {Created} new, {Updated} updated, {Obsolete} obsolete, {Reopened} reopened, {Outcomes} outcomes", orgId, created, updated, obsolete, reopened, outcomes);
        return new RunResult(created, updated, obsolete, reopened, outcomes);
    }

    private static string Describe(string source) => source switch
    {
        RecommendationSources.Event => "a detected event",
        RecommendationSources.Investigation => "an investigation",
        RecommendationSources.Prediction => "a prediction",
        RecommendationSources.Simulation => "a simulation",
        RecommendationSources.Monitoring => "plan monitoring",
        _ => "a manual entry",
    };

    /// <summary>Copies generated content; returns whether anything a person would notice changed.</summary>
    private static bool Apply(Recommendation r, Candidate c)
    {
        var before = (r.Title, r.Problem, r.Priority, r.Urgency, r.Evidence);
        r.SourceId = c.SourceId;
        r.Template = c.Template;
        r.SubjectId = c.SubjectId;
        r.GroupId = c.GroupId;
        r.GroupTitle = c.GroupTitle;
        r.Title = Clip(c.Title, 300);
        r.Problem = Clip(c.Problem, 4000);
        r.RootCause = c.RootCause is null ? null : Clip(c.RootCause, 2000);
        r.Urgency = c.Urgency;
        r.Confidence = Math.Round(Math.Clamp(c.Confidence, 0, 1), 2);
        r.ConfidenceBasis = Clip(c.ConfidenceBasis, 300);
        var factors = new List<(string Factor, int Points)> { ($"Urgency: {c.Urgency}", UrgencyPoints.GetValueOrDefault(c.Urgency, 20)) };
        factors.Add(($"Confidence {r.Confidence:0.00}", (int)Math.Round(r.Confidence * 20)));
        factors.AddRange(c.Factors);
        r.Priority = Math.Clamp(factors.Sum(f => f.Points), 0, 100);
        r.PriorityFactors = new JsonArray([.. factors.Select(f => (JsonNode)new JsonObject { ["factor"] = f.Factor, ["points"] = f.Points })]).ToJsonString();
        r.Evidence = c.Evidence.ToJsonString();
        r.Affected = c.Affected.ToJsonString();
        r.Benefits = [.. c.Benefits.Take(8)];
        r.Consequences = [.. c.Consequences.Take(8)];
        r.Alternatives = c.Alternatives.ToJsonString();
        r.Dependencies = c.Dependencies.ToJsonString();
        r.ProposedTasks = c.Tasks.ToJsonString();
        r.EffortHours = c.Tasks.OfType<JsonObject>().Sum(t => t["effortHours"]?.GetValue<double>() ?? 0);
        r.EffortBasis = c.EffortBasis;
        r.SuggestedOwner = c.Owner?.ToJsonString();
        r.ProposedDeadline = c.Deadline;
        r.DeadlineBasis = c.DeadlineBasis;
        r.ExpectedOutcome = c.Expected.ToJsonString();
        var changed = before != (r.Title, r.Problem, r.Priority, r.Urgency, r.Evidence);
        if (changed) r.UpdatedAt = DateTimeOffset.UtcNow;
        return changed;
    }

    // ---------- Candidates ----------

    private async Task<Dictionary<string, Candidate>> CandidatesAsync(DateOnly today, CancellationToken ct)
    {
        var events = await db.BusinessEvents.AsNoTracking()
            .Where(e => e.ClearedAt == null && (e.Status == EventStatuses.Open || e.Status == EventStatuses.Acknowledged))
            .OrderByDescending(e => e.Score).Take(300).ToListAsync(ct);
        var since = DateTimeOffset.UtcNow.AddDays(-30);
        var investigations = await db.Investigations.AsNoTracking()
            .Where(i => (i.Status == InvestigationStatuses.Completed || i.Status == InvestigationStatuses.NeedsReview) && i.CompletedAt > since)
            .OrderByDescending(i => i.CompletedAt).Take(50).ToListAsync(ct);
        var invIds = investigations.Select(i => i.Id).ToList();
        var findings = await db.Findings.AsNoTracking().Where(f => invIds.Contains(f.InvestigationId) && f.Feedback != "incorrect").ToListAsync(ct);
        var evidence = await db.EvidenceItems.AsNoTracking().Where(e => invIds.Contains(e.InvestigationId)).ToListAsync(ct);

        // Latest open deadline-risk estimate per item.
        var risky = await db.Predictions.AsNoTracking()
            .Where(p => p.Kind == PredictionKinds.DeadlineRisk && p.Status == PredictionStatuses.Open && p.Probability >= 0.6)
            .GroupBy(p => p.SubjectId).Select(g => g.OrderByDescending(p => p.MadeAt).First()).Take(200).ToListAsync(ct);

        var sims = await db.Simulations.AsNoTracking().OrderByDescending(s => s.UpdatedAt).Take(50).ToListAsync(ct);
        var simIds = sims.Select(s => s.Id).ToList();
        var scenarios = await db.SimulationScenarios.AsNoTracking().Where(s => simIds.Contains(s.SimulationId)).ToListAsync(ct);

        // Executed plans, to detect deviations (overdue, reopened, stalled or failed tasks).
        var running = await db.ActionPlans.AsNoTracking().Where(p => p.Status == PlanStatuses.Active || p.Status == PlanStatuses.Attention).Take(200).ToListAsync(ct);
        var runningIds = running.Select(p => p.Id).ToList();
        var planTasks = await db.ActionTasks.AsNoTracking().Where(t => runningIds.Contains(t.PlanId)).ToListAsync(ct);
        var planRecIds = running.Select(p => p.RecommendationId).OfType<Guid>().ToList();
        var planRecs = await db.Recommendations.AsNoTracking().Where(r => planRecIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

        var seeds = events.Select(e => e.SubjectId).Concat(investigations.Select(i => i.SubjectId)).Concat(risky.Select(p => (Guid?)p.SubjectId))
            .Concat(sims.Select(s => (Guid?)s.ContainerId)).OfType<Guid>().ToList();
        var g = await GraphFacts.LoadAsync(db, seeds, ct);
        var facts = (await predictionData.LoadAsync(ct)).ToDictionary(f => f.Id);

        var result = new Dictionary<string, Candidate>();
        void Add(Candidate c)
        {
            if (c.GroupId is null && g.Container(c.SubjectId) is { } container) { c.GroupId = container.Id; c.GroupTitle = container.Title; }
            if (result.TryGetValue(c.DedupKey, out var prior))
            {
                // Same problem from several sources: keep the first, add the other's evidence and signal.
                foreach (var e in c.Evidence.OfType<JsonObject>().Where(e => !prior.Evidence.OfType<JsonObject>().Any(p => p.Str("id") == e.Str("id"))))
                    prior.Evidence.Add(e.DeepClone());
                foreach (var f in c.Factors.Where(f => !prior.Factors.Any(p => p.Factor == f.Factor))) prior.Factors.Add(f);
                if (UrgencyPoints.GetValueOrDefault(c.Urgency) > UrgencyPoints.GetValueOrDefault(prior.Urgency)) prior.Urgency = c.Urgency;
                prior.Problem += " " + c.Problem;
                return;
            }
            result[c.DedupKey] = c;
        }

        foreach (var e in events) if (FromEvent(e, g, facts, today) is { } c) Add(c);
        foreach (var p in risky) if (FromPrediction(p, g, facts, today) is { } c) Add(c);
        foreach (var i in investigations)
            if (FromInvestigation(i, findings.Where(f => f.InvestigationId == i.Id).ToList(), evidence.Where(e => e.InvestigationId == i.Id).ToList(), g, today) is { } c) Add(c);
        foreach (var s in sims)
            if (FromSimulation(s, scenarios.Where(x => x.SimulationId == s.Id).ToList(), g, today) is { } c) Add(c);
        foreach (var p in running)
            if (FromPlan(p, planTasks.Where(t => t.PlanId == p.Id).ToList(), p.RecommendationId is { } prid ? planRecs.GetValueOrDefault(prid) : null, today) is { } c) Add(c);
        return result;
    }

    private static Candidate? FromEvent(BusinessEvent e, GraphFacts g, Dictionary<Guid, WorkItemFact> facts, DateOnly today)
    {
        var subject = g.Get(e.SubjectId);
        var name = subject?.Title ?? e.Title;
        var urgency = e.Severity switch { EventSeverities.Critical => "critical", EventSeverities.High => "high", EventSeverities.Medium => "medium", _ => "low" };
        var fact = e.SubjectId is { } sid ? facts.GetValueOrDefault(sid) : null;
        var due = fact?.Due is { } d ? DateOnly.FromDateTime(d.UtcDateTime) : (DateOnly?)null;

        Candidate Make(string template, string key, string title) => new()
        {
            Source = RecommendationSources.Event, SourceId = e.Id, Template = template, DedupKey = key, SubjectId = e.SubjectId,
            Title = title, Problem = e.Summary, Urgency = urgency,
            Confidence = e.Certainty == "confirmed" ? 0.8 : 0.5,
            ConfidenceBasis = e.Certainty == "confirmed" ? "Detected from structured source data" : "Potential signal (e.g. keyword match); verify before acting",
        };

        Candidate c;
        switch (e.RuleKey)
        {
            case EventRules.WorkBlocked:
            {
                c = Make("work_blocked", $"item:{e.SubjectId}:blocked", $"Unblock {name}");
                var blockers = e.SubjectId is { } s ? g.BlockersOf[s].Where(g.IsOpen).ToList() : [];
                c.RootCause = blockers.Count > 0
                    ? $"Blocked by {string.Join(", ", blockers.Select(x => g.TitleOf(x)))} (structured \"blocks\" link in the source)."
                    : "The status or recent discussion says it is blocked; the blocker is not linked in the source.";
                foreach (var b in blockers)
                {
                    c.Dependencies.Add(new JsonObject { ["id"] = b.ToString(), ["title"] = g.TitleOf(b), ["status"] = g.Get(b)?.Status });
                    c.Tasks.Add(Task($"Resolve blocker: {g.TitleOf(b)}", $"{g.TitleOf(b)} blocks {name}. Resolve it or agree a workaround.", $"{g.TitleOf(b)} no longer blocks {name}.", 4, g.Container(b)?.Id ?? g.Container(e.SubjectId)?.Id, b));
                }
                if (blockers.Count == 0) c.Tasks.Add(Task($"Identify and resolve the blocker of {name}", "Find what blocks this item, link it in the source system and resolve it.", "The blocker is identified, linked and resolved.", 4, g.Container(e.SubjectId)?.Id, e.SubjectId));
                c.Tasks.Add(Task($"Confirm {name} can continue", "Check the item is moving again after the blocker is cleared.", $"{name} has progressed after the blocker cleared.", 1, g.Container(e.SubjectId)?.Id, e.SubjectId));
                var downstream = e.SubjectId is { } s2 ? g.Blocking[s2].Count(g.IsOpen) : 0;
                c.Benefits.Add($"{name} can move again.");
                if (downstream > 0) { c.Benefits.Add($"{downstream} item(s) waiting on it can follow."); c.Factors.Add(($"{downstream} item(s) wait on it", Math.Min(15, downstream * 3))); }
                c.Consequences.Add("Time spent on the blocker is taken from other planned work in its project.");
                c.Alternatives.Add(Alt("Re-scope to proceed without the blocker", "Change the item so it no longer depends on the blocked work."));
                c.Alternatives.Add(Alt("Accept the delay", "Keep the dependency and move the due date; dependents move with it."));
                c.Deadline = Earliest(due?.AddDays(-1), AddWorkingDays(today, 3), today);
                c.DeadlineBasis = due is null ? "Assumed: three working days to clear a blocker." : $"One day before the item's due date ({due:yyyy-MM-dd}), at most three working days.";
                c.Owner = g.OwnerFor(blockers.FirstOrDefault() is var fb && fb != Guid.Empty ? fb : e.SubjectId) ?? g.OwnerFor(e.SubjectId);
                c.Expected = Expected("event_cleared_by", e.Id, c.Deadline, $"The blocker on {name} is cleared by {c.Deadline:yyyy-MM-dd}.");
                break;
            }
            case EventRules.PullRequestStale:
                c = Make("pull_request_stale", $"item:{e.SubjectId}:review", $"Get {name} reviewed or closed");
                c.RootCause = "No change for longer than the stale threshold: it is waiting for review, for the author, or is no longer needed.";
                c.Tasks.Add(Task($"Review {name}", "Review the pull request or ask the author whether it is still needed.", "The pull request is approved, changed or closed.", 2, g.Container(e.SubjectId)?.Id, e.SubjectId));
                c.Benefits.Add("Finished work reaches the main branch instead of ageing; merge conflicts stay small.");
                c.Consequences.Add("Reviewer time is taken from other work.");
                c.Alternatives.Add(Alt("Close it", "If the change is no longer needed, close it to reduce open work."));
                c.Alternatives.Add(Alt("Split it", "Large pull requests wait longer; split into smaller reviews."));
                c.Deadline = AddWorkingDays(today, 2); c.DeadlineBasis = "Assumed: two working days for a review.";
                c.Owner = g.OwnerFor(e.SubjectId);
                c.Expected = Expected("event_cleared_by", e.Id, c.Deadline, $"{name} is reviewed, merged or closed by {c.Deadline:yyyy-MM-dd}.");
                break;
            case EventRules.DeadlineRisk:
                c = Make("deadline_risk", $"item:{e.SubjectId}:deadline", $"Protect the deadline of {name}");
                AddDeadlineContent(c, name, e.SubjectId, g, due, today);
                break;
            case EventRules.MissingOwner:
                c = Make("missing_owner", $"item:{e.SubjectId}:owner", $"Assign an owner to {name}");
                c.RootCause = "High-priority work has no current assignee in the source.";
                c.Tasks.Add(Task($"Assign an owner to {name}", "Choose a person with capacity and assign the item in the source system.", $"{name} has an assignee.", 0.5, g.Container(e.SubjectId)?.Id, e.SubjectId));
                c.Benefits.Add("Someone is accountable for high-priority work.");
                c.Consequences.Add("The new owner's other work may slip.");
                c.Alternatives.Add(Alt("Lower its priority", "If nobody can take it now, make the priority reflect that."));
                c.Deadline = AddWorkingDays(today, 1); c.DeadlineBasis = "Assumed: one working day to assign.";
                c.Owner = g.Container(e.SubjectId) is { } pc && g.LeadsOf[pc.Id].Select(x => g.Get(x)).FirstOrDefault() is { } lead
                    ? new JsonObject { ["personId"] = lead.Id.ToString(), ["name"] = lead.Title, ["basis"] = $"Lead of {pc.Title} (to choose the assignee)" } : null;
                c.Expected = Expected("event_cleared_by", e.Id, c.Deadline, $"{name} has an owner by {c.Deadline:yyyy-MM-dd}.");
                break;
            case EventRules.WorkReopened:
                c = Make("work_reopened", $"item:{e.SubjectId}:reopened", $"Find out why {name} was reopened");
                c.RootCause = "Finished work moved back to an open status: incomplete acceptance, a regression or a changed requirement.";
                c.Tasks.Add(Task($"Find the cause of the reopening of {name}", "Read the history and talk to the reporter; record the cause.", "The cause is recorded on the item.", 2, g.Container(e.SubjectId)?.Id, e.SubjectId));
                c.Tasks.Add(Task($"Prevent repeats like {name}", "Add a test, checklist item or acceptance criterion that would have caught it.", "A preventive check exists.", 3, g.Container(e.SubjectId)?.Id, e.SubjectId));
                c.Benefits.Add("Fewer items come back after being declared done.");
                c.Consequences.Add("Adds work to a team that thought the item was finished.");
                c.Alternatives.Add(Alt("Fix it and move on", "Treat it as a one-off without looking for a cause."));
                c.Deadline = AddWorkingDays(today, 5); c.DeadlineBasis = "Assumed: five working days.";
                c.Owner = g.OwnerFor(e.SubjectId);
                c.Expected = Expected("item_done_by", e.SubjectId, c.Deadline, $"{name} is done again by {c.Deadline:yyyy-MM-dd}.");
                break;
            case EventRules.IntakeSpike:
                c = Make("intake_spike", $"container:{e.SubjectId}:intake", $"Triage the surge of new work in {name}");
                c.GroupId = e.SubjectId; c.GroupTitle = name;
                c.RootCause = "More new items than usual; the cause (a release, an incident, a new customer) is not known from counts alone.";
                c.Tasks.Add(Task($"Triage new items in {name}", "Review this week's new items: duplicates, priorities, owners.", "Every new item has a priority and an owner or is closed as a duplicate.", 4, e.SubjectId, null));
                c.Tasks.Add(Task($"Look for a common cause of new work in {name}", "Check releases, incidents and customer reports from the same days.", "A cause is recorded, or none was found.", 2, e.SubjectId, null));
                c.Benefits.Add("Urgent new work is found early; duplicates do not consume capacity.");
                c.Consequences.Add("Triage time comes from planned work this week.");
                c.Alternatives.Add(Alt("Wait a week", "If it is a one-off, the count returns to normal on its own."));
                c.Deadline = AddWorkingDays(today, 3); c.DeadlineBasis = "Assumed: three working days for triage.";
                c.Owner = g.OwnerFor(e.SubjectId);
                c.Expected = Expected("event_cleared_by", e.Id, today.AddDays(14), $"Weekly intake in {name} returns to its usual level within two weeks.");
                break;
            case EventRules.SyncFailing:
                c = Make("sync_failing", $"integration:{e.SubjectId?.ToString() ?? e.CorrelationKey}:sync", $"Restore the data connection: {e.Title}");
                c.RootCause = "Connection checks or syncs fail, usually because of revoked or expired credentials or changed permissions.";
                c.Tasks.Add(Task("Reconnect or repair the integration", "Open Integrations, run a check and reconnect with valid credentials.", "The next sync succeeds.", 0.5, null, null));
                c.Benefits.Add("PRUDENCE's picture of that application stops going stale.");
                c.Consequences.Add("None beyond the administrator's time.");
                c.Deadline = AddWorkingDays(today, 1); c.DeadlineBasis = "Assumed: one working day.";
                c.Expected = Expected("event_cleared_by", e.Id, AddWorkingDays(today, 2), "The integration syncs again within two working days.");
                break;
            default:
                return null;
        }
        c.Evidence.Add(Ref("event", e.Id, e.Title, $"/app/intelligence?event={e.Id}&status=all", $"Severity {e.Severity}, score {e.Score}"));
        foreach (var r in ParseArray(e.Evidence).OfType<JsonObject>().Take(10))
            if (Guid.TryParse(r.Str("id"), out var rid)) c.Evidence.Add(Ref(r.Str("kind") ?? "entity", rid, r.Str("label") ?? "", EvidenceLink(r.Str("kind"), rid)));
        c.Factors.Add(($"Event score {e.Score}", Math.Min(20, e.Score / 5)));
        if (subject is not null) c.Affected.Add(Affected(subject));
        if (g.Container(e.SubjectId) is { } container && container.Id != subject?.Id) c.Affected.Add(Affected(container));
        foreach (var dep in c.Dependencies.OfType<JsonObject>()) if (Guid.TryParse(dep.Str("id"), out var did) && g.Get(did) is { } de) c.Affected.Add(Affected(de));
        AddDueFactor(c, due, today);
        return c;
    }

    private static void AddDeadlineContent(Candidate c, string name, Guid? subjectId, GraphFacts g, DateOnly? due, DateOnly today)
    {
        c.RootCause ??= g.BlockersOf[subjectId ?? Guid.Empty].Any(g.IsOpen) ? "It is blocked by unfinished work." :
            g.AssigneesOf[subjectId ?? Guid.Empty].Any() ? null : "It has no assignee.";
        c.Tasks.Add(Task($"Re-plan {name}", "Confirm the remaining work, the owner and whether the due date still holds.", "Remaining work, owner and a realistic date are recorded.", 1, g.Container(subjectId)?.Id, subjectId));
        c.Tasks.Add(Task($"Decide: move the due date or reduce the scope of {name}", "Agree with stakeholders on a new date or a smaller scope.", "Either the due date or the scope is changed in the source system.", 1, g.Container(subjectId)?.Id, subjectId));
        c.Benefits.Add("The deadline is either protected or changed deliberately, with stakeholders informed early.");
        c.Consequences.Add("Moving the date delays dependent work; reducing scope removes functionality.");
        c.Alternatives.Add(Alt("Accept the risk and monitor", "Do nothing now; PRUDENCE keeps tracking the estimate."));
        c.Alternatives.Add(Alt("Add capacity", "Compare the effect in the Simulation Lab before deciding."));
        c.Deadline = due is { } d ? Earliest(d.AddDays(-2), AddWorkingDays(today, 2), today) : AddWorkingDays(today, 2);
        c.DeadlineBasis = "Re-plan within two working days, before the item's due date.";
        c.Owner = g.OwnerFor(subjectId);
        c.Expected = due is { } dd ? Expected("item_done_by", subjectId, dd, $"{name} finishes by its due date {dd:yyyy-MM-dd}.") : Expected("plan_completed_by", null, c.Deadline, "The re-plan is done.");
    }

    private static Candidate? FromPrediction(Prediction p, GraphFacts g, Dictionary<Guid, WorkItemFact> facts, DateOnly today)
    {
        if (!g.IsOpen(p.SubjectId) || !facts.TryGetValue(p.SubjectId, out var f) || f.Due is not { } dueAt) return null;
        var due = DateOnly.FromDateTime(dueAt.UtcDateTime);
        if (due < today) return null;
        var name = g.TitleOf(p.SubjectId);
        var prob = p.Probability ?? 0;
        var c = new Candidate
        {
            Source = RecommendationSources.Prediction, SourceId = p.Id, Template = "deadline_risk_estimate", DedupKey = $"item:{p.SubjectId}:deadline",
            SubjectId = p.SubjectId, Title = $"Protect the deadline of {name}",
            Problem = $"Estimated {prob:P0} chance of finishing after its due date {due:yyyy-MM-dd} ({(p.Basis == "model" ? $"model v{p.ModelVersion}" : "measured history")}).",
            Urgency = prob >= 0.8 ? "high" : "medium",
            Confidence = p.Basis == "model" ? 0.6 : 0.5,
            ConfidenceBasis = p.Basis == "model" ? "Statistical estimate; see the model's measured accuracy" : "Measured history of comparable items, not a model",
        };
        AddDeadlineContent(c, name, p.SubjectId, g, due, today);
        c.Evidence.Add(Ref("prediction", p.Id, $"{prob:P0} chance of missing {due:yyyy-MM-dd}", $"/app/organization-map/entities/{p.SubjectId}?tab=predictions", "Estimate"));
        c.Factors.Add(($"Estimated {prob:P0} risk", (int)Math.Round(prob * 20)));
        if (g.Get(p.SubjectId) is { } s) c.Affected.Add(Affected(s));
        AddDueFactor(c, due, today);
        return c;
    }

    private static Candidate? FromInvestigation(Investigation i, List<Finding> findings, List<EvidenceItem> evidence, GraphFacts g, DateOnly today)
    {
        var followUps = findings.Where(f => f.Kind == "follow_up").OrderBy(f => f.Order).ToList();
        var roots = findings.Where(f => f.Kind == "root_cause").OrderByDescending(f => f.Confidence).ToList();
        if (followUps.Count == 0 && roots.Count == 0) return null;
        var subject = g.Get(i.SubjectId);
        var c = new Candidate
        {
            Source = RecommendationSources.Investigation, SourceId = i.Id, Template = "investigation_follow_up", DedupKey = $"investigation:{i.Id}",
            SubjectId = i.SubjectId, Title = $"Act on the investigation: {Clip(i.Title, 200)}",
            Problem = i.Conclusion ?? i.Question ?? i.Title,
            RootCause = roots.FirstOrDefault() is { } rc ? $"{rc.Statement} ({Basis(rc.Basis)}, confidence {rc.Confidence:0.00})" : null,
            Urgency = i.Impact.Contains("\"high\"") || i.Impact.Contains("\"critical\"") ? "high" : "medium",
            Confidence = i.Confidence ?? 0.4,
            ConfidenceBasis = "Investigation confidence; AI-interpreted findings are capped and must cite evidence",
        };
        foreach (var f in followUps.Take(6))
            c.Tasks.Add(Task(Clip(f.Statement, 200), $"{f.Statement}\n\nFrom investigation \"{i.Title}\" ({Basis(f.Basis)}).", "The follow-up is done and recorded.", 3, g.Container(i.SubjectId)?.Id, i.SubjectId));
        if (followUps.Count == 0)
            c.Tasks.Add(Task($"Address the root cause: {Clip(roots[0].Statement, 160)}", roots[0].Statement, "The cause is removed or mitigated.", 4, g.Container(i.SubjectId)?.Id, i.SubjectId));
        foreach (var a in findings.Where(f => f.Kind == "alternative").Take(3)) c.Alternatives.Add(Alt("Alternative explanation", a.Statement));
        c.Alternatives.Add(Alt("Take no action", "Accept the situation; the investigation stays on record."));
        c.Benefits.Add("Addresses the cause the investigation identified, with its evidence on record.");
        foreach (var f in findings.Where(f => f.Kind == "impact").Take(2)) c.Benefits.Add($"Reduces: {Clip(f.Statement, 200)}");
        c.Consequences.Add("Work on the follow-ups competes with planned work.");
        if (findings.Any(f => f.Basis == "ai_interpreted")) c.Consequences.Add("Some findings are AI interpretations of the evidence; verify them before committing significant effort.");
        c.Evidence.Add(Ref("investigation", i.Id, i.Title, $"/app/investigations/{i.Id}", i.Conclusion));
        var cited = findings.SelectMany(f => f.EvidenceRefs).ToHashSet();
        foreach (var e in evidence.Where(e => cited.Contains(e.Ref)).Take(10))
            c.Evidence.Add(Ref("evidence", e.Id, $"{e.Ref} {e.Title}", e.SourceUrl ?? $"/app/investigations/{i.Id}", e.Excerpt is null ? null : Clip(e.Excerpt, 200)));
        if (subject is not null) c.Affected.Add(Affected(subject));
        c.Deadline = AddWorkingDays(today, 5); c.DeadlineBasis = "Assumed: five working days for follow-ups.";
        c.Owner = g.OwnerFor(i.SubjectId);
        c.Expected = i.EventId is { } ev
            ? Expected("event_cleared_by", ev, today.AddDays(14), "The event that triggered the investigation clears within two weeks.")
            : Expected("plan_completed_by", null, c.Deadline, "The follow-ups are done.");
        c.Factors.Add(($"{followUps.Count} follow-up(s), {roots.Count} root cause(s)", Math.Min(10, followUps.Count * 2 + roots.Count * 2)));
        return c;
    }

    private static Candidate? FromSimulation(Simulation s, List<SimulationScenario> scenarios, GraphFacts g, DateOnly today)
    {
        var baseline = scenarios.FirstOrDefault(x => x.IsBaseline);
        if (baseline is null || JsonNode.Parse(baseline.Result) is not JsonObject b || b.Str("status") != "ok") return null;
        var baseP85 = Date(b.Str("p85Date"));
        var baseOnTime = b["onTimeProbability"]?.GetValue<double?>();
        if (baseP85 is null) return null;
        (SimulationScenario Scenario, JsonObject Result, int DaysEarlier, double Gain)? best = null;
        foreach (var sc in scenarios.Where(x => !x.IsBaseline))
        {
            if (JsonNode.Parse(sc.Result) is not JsonObject r || r.Str("status") != "ok" || Date(r.Str("p85Date")) is not { } p85) continue;
            var days = baseP85.Value.DayNumber - p85.DayNumber;
            var gain = (r["onTimeProbability"]?.GetValue<double?>() ?? 0) - (baseOnTime ?? 0);
            if (days < 7 && gain < 0.15) continue;
            if (best is null || days + gain * 30 > best.Value.DaysEarlier + best.Value.Gain * 30) best = (sc, r, days, gain);
        }
        if (best is not { } w) return null;
        var p = JsonSerializer.Deserialize<ScenarioParameters>(w.Scenario.Parameters, ScenarioParameters.Json) ?? new ScenarioParameters();
        var container = g.Get(s.ContainerId);
        var title = container?.Title ?? s.Name;
        var c = new Candidate
        {
            Source = RecommendationSources.Simulation, SourceId = w.Scenario.Id, Template = "simulation_scenario", DedupKey = $"simulation:{s.Id}",
            SubjectId = s.ContainerId, GroupId = s.ContainerId, GroupTitle = title,
            Title = $"Consider \"{w.Scenario.Name}\" for {title}",
            Problem = $"With the current plan, {title} is 85% likely to finish by {baseP85:yyyy-MM-dd}" + (baseOnTime is { } bo ? $" ({bo:P0} chance of meeting {b.Str("deadline")})." : ".") +
                      $" The scenario \"{w.Scenario.Name}\" estimates {w.Result.Str("p85Date")}.",
            Urgency = baseOnTime is { } on && on < 0.5 ? "high" : "medium",
            Confidence = 0.5,
            ConfidenceBasis = "Simulation estimate from measured throughput; not a commitment",
            RootCause = null,
        };
        if (w.DaysEarlier > 0) c.Benefits.Add($"About {w.DaysEarlier} day(s) earlier at 85% confidence ({baseP85:yyyy-MM-dd} → {w.Result.Str("p85Date")}).");
        if (w.Gain > 0 && baseOnTime is { } bot) c.Benefits.Add($"Chance of meeting the target rises from {bot:P0} to {bot + w.Gain:P0}.");
        if (p.CapacityChangePct > 0)
        {
            c.Consequences.Add($"Needs about {p.CapacityChangePct}% more delivery capacity, taken from elsewhere or added.");
            c.Tasks.Add(Task($"Arrange {p.CapacityChangePct}% more capacity for {title}", "Agree where the extra capacity comes from and for how long.", "Capacity change agreed and recorded.", 2, s.ContainerId, null));
        }
        if (p.CapacityChangePct < 0) c.Consequences.Add($"Assumes {-p.CapacityChangePct}% less capacity.");
        foreach (var id in p.RemoveItems.Take(8))
            c.Tasks.Add(Task($"Move out of scope: {g.TitleOf(id)}", "Remove from this release in the source system and inform stakeholders.", "The item is out of scope in the source system.", 0.5, s.ContainerId, id));
        if (p.RemoveItems.Count > 0) c.Consequences.Add($"{p.RemoveItems.Count} item(s) leave the scope.");
        foreach (var id in p.Prioritize.Take(8))
            c.Tasks.Add(Task($"Prioritize {g.TitleOf(id)}", "Raise its priority in the source system so it is worked on first.", "The item is at the top of the queue.", 0.5, s.ContainerId, id));
        foreach (var id in p.ResolveDependencies.Take(8))
            c.Tasks.Add(Task($"Resolve the dependency of {g.TitleOf(id)}", "Clear or work around what blocks it.", "It is no longer blocked.", 4, s.ContainerId, id));
        if (p.AddItems > 0) c.Consequences.Add($"Includes {p.AddItems} additional item(s) of scope.");
        if (p.DelayWeeks > 0) c.Consequences.Add($"Starts {p.DelayWeeks} week(s) later.");
        var later = (w.Result["items"] as JsonArray ?? []).OfType<JsonObject>().Count(it =>
            (b["items"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(x => x.Str("id") == it.Str("id") && it.Str("id") != null) is { } bi
            && Date(it.Str("p85Date")) > Date(bi.Str("p85Date")));
        if (later > 0) c.Consequences.Add($"{later} item(s) are estimated to finish later than in the current plan.");
        if (c.Tasks.Count == 0)
            c.Tasks.Add(Task($"Apply the scenario \"{w.Scenario.Name}\"", "Make the changes the scenario assumes in the source systems.", "The changes are in place.", 2, s.ContainerId, null));
        foreach (var a in (w.Result["assumptions"] as JsonArray ?? []).Take(4)) c.Consequences.Add($"Assumption: {a}");
        c.Alternatives.Add(Alt("Keep the current plan", $"85% likely by {baseP85:yyyy-MM-dd}."));
        foreach (var other in scenarios.Where(x => !x.IsBaseline && x.Id != w.Scenario.Id).Take(3))
            if (JsonNode.Parse(other.Result) is JsonObject or && or.Str("status") == "ok") c.Alternatives.Add(Alt(other.Name, $"85% likely by {or.Str("p85Date")}."));
        c.Evidence.Add(Ref("simulation", s.Id, $"{s.Name}: {w.Scenario.Name}", $"/app/simulations/{s.Id}", "Estimate"));
        if (container is not null) c.Affected.Add(Affected(container));
        c.Deadline = AddWorkingDays(today, 3); c.DeadlineBasis = "Assumed: decide and apply within three working days.";
        c.Owner = g.OwnerFor(s.ContainerId);
        c.Expected = new JsonObject
        {
            ["kind"] = "container_done_by", ["subjectId"] = s.ContainerId.ToString(), ["date"] = w.Result.Str("p85Date"),
            ["statement"] = $"All open work in {title} at decision time is finished by {w.Result.Str("p85Date")} (scenario's 85% estimate).",
            ["items"] = new JsonArray([.. (w.Result["items"] as JsonArray ?? []).OfType<JsonObject>().Select(it => it.Str("id")).Where(x => x != null).Select(x => (JsonNode)x!)]),
        };
        c.Factors.Add(($"{Math.Max(0, w.DaysEarlier)} day(s) earlier", Math.Min(15, Math.Max(0, w.DaysEarlier) / 2)));
        return c;
    }

    // ---------- Plan monitoring ----------

    /// <summary>Days without any change in the task's system before an open task counts as stalled.</summary>
    public const int StalledDays = 7;

    /// <summary>
    /// An executed plan that deviates becomes a recovery recommendation. Accepting it drafts a new plan, which needs its own
    /// approval: revised actions are never applied automatically.
    /// </summary>
    private static Candidate? FromPlan(ActionPlan plan, List<ActionTask> tasks, Recommendation? origin, DateOnly today)
    {
        var now = DateTimeOffset.UtcNow;
        var open = tasks.Where(t => t.State == TaskStates.Created).ToList();
        var overdue = open.Where(t => (t.ExternalDue ?? t.Due) is { } d && d < today).ToList();
        var reopened = open.Where(t => t.ReopenedAt is { } r && r > now.AddDays(-30)).ToList();
        var stalled = open.Where(t => t.ExternalId is not null && !overdue.Contains(t) && (t.ExternalUpdatedAt ?? t.LastCheckedAt) is { } u && u < now.AddDays(-StalledDays)).ToList();
        var failed = tasks.Where(t => t.State == TaskStates.Failed).ToList();
        var moved = open.Where(t => t.ExternalDue is { } ed && plan.Deadline is { } pd && ed > pd).ToList();
        if (overdue.Count + reopened.Count + stalled.Count + failed.Count + moved.Count == 0) return null;
        var deadlinePassed = plan.Deadline is { } dl && dl < today;

        var parts = new List<string>();
        if (overdue.Count > 0) parts.Add($"{overdue.Count} task(s) past their due date ({string.Join(", ", overdue.Take(3).Select(t => t.Title))})");
        if (reopened.Count > 0) parts.Add($"{reopened.Count} task(s) reopened after being done");
        if (stalled.Count > 0) parts.Add($"{stalled.Count} task(s) unchanged in their system for more than {StalledDays} days");
        if (failed.Count > 0) parts.Add($"{failed.Count} task(s) could not be created");
        if (moved.Count > 0) parts.Add($"{moved.Count} task(s) now due after the plan deadline {plan.Deadline:yyyy-MM-dd}");
        var urgency = deadlinePassed ? "critical" : overdue.Count + reopened.Count > 0 ? "high" : "medium";

        var c = new Candidate
        {
            Source = RecommendationSources.Monitoring, SourceId = plan.Id, Template = "plan_recovery", DedupKey = $"plan:{plan.Id}:recovery",
            SubjectId = origin?.SubjectId, GroupId = origin?.GroupId, GroupTitle = origin?.GroupTitle,
            Title = $"Recover the action plan \"{Clip(plan.Title, 200)}\"",
            Problem = $"The executed plan \"{plan.Title}\" is off track: {string.Join("; ", parts)}." + (deadlinePassed ? $" Its deadline {plan.Deadline:yyyy-MM-dd} has passed." : ""),
            Urgency = urgency, Confidence = 0.9,
            ConfidenceBasis = "Measured: task status, due dates and last changes read from Jira and GitHub (or recorded in PRUDENCE).",
            EffortBasis = "Assumed one to two hours per task to re-plan or investigate.",
        };
        c.Evidence.Add(Ref("action_plan", plan.Id, plan.Title, $"/app/action-center/{plan.Id}", $"Executed {plan.ExecutedAt:yyyy-MM-dd}"));
        foreach (var t in overdue.Concat(reopened).Concat(stalled).Concat(failed).Concat(moved).DistinctBy(t => t.Id).Take(12))
        {
            var why = overdue.Contains(t) ? $"overdue since {(t.ExternalDue ?? t.Due):yyyy-MM-dd}" : reopened.Contains(t) ? $"reopened {t.ReopenedAt:yyyy-MM-dd}"
                : failed.Contains(t) ? $"failed: {Clip(t.LastError ?? "unknown error", 160)}" : stalled.Contains(t) ? $"no change since {(t.ExternalUpdatedAt ?? t.LastCheckedAt):yyyy-MM-dd}" : $"now due {t.ExternalDue:yyyy-MM-dd}";
            c.Evidence.Add(Ref("action_task", t.Id, (t.ExternalKey is null ? "" : t.ExternalKey + " ") + t.Title, t.ExternalUrl ?? $"/app/action-center/{plan.Id}", why));
        }
        foreach (var t in overdue.Concat(moved).DistinctBy(t => t.Id).Take(8))
            c.Tasks.Add(Task($"Re-plan \"{Clip(t.Title, 200)}\"", "Agree a realistic due date and owner, or split the work.", "A new due date is agreed and set in the task's system.", 1, null, null));
        foreach (var t in reopened.Take(5))
            c.Tasks.Add(Task($"Find out why \"{Clip(t.Title, 190)}\" reopened", "Check what failed after completion and what is needed to finish it.", "The cause is recorded and the remaining work is planned.", 2, null, null));
        foreach (var t in stalled.Take(5))
            c.Tasks.Add(Task($"Check in on \"{Clip(t.Title, 200)}\"", "Ask the owner what blocks progress.", "Progress resumed or a blocker is recorded.", 1, null, null));
        if (failed.Count > 0)
            c.Tasks.Add(Task("Fix the failed task creations and retry the plan", $"Errors: {Clip(string.Join(" | ", failed.Select(f => f.LastError).OfType<string>().Distinct()), 600)}", "Every task exists in its system.", 1, null, null));
        c.Factors.Add(("Executed plan off track", 10));
        if (deadlinePassed) c.Factors.Add(("Plan deadline passed", 20));
        if (overdue.Count > 0) c.Factors.Add(($"{overdue.Count} overdue task(s)", Math.Min(15, overdue.Count * 5)));
        if (reopened.Count > 0) c.Factors.Add(($"{reopened.Count} reopened task(s)", Math.Min(10, reopened.Count * 5)));
        c.Benefits.Add("The plan's owners agree new dates before the delay grows.");
        c.Consequences.Add("Further delay of the original recommendation's expected outcome.");
        c.Alternatives.Add(Alt("Keep the plan unchanged", "Wait for the overdue tasks to finish; PRUDENCE keeps monitoring them."));
        c.Alternatives.Add(Alt("Cancel the plan", "Stop tracking it; tasks already created stay in their systems."));
        if (origin?.SuggestedOwner is { } so && JsonNode.Parse(so) is JsonObject owner) c.Owner = owner;
        c.Deadline = AddWorkingDays(today, 2); c.DeadlineBasis = "Assumed: re-plan within two working days.";
        var target = plan.Deadline is { } pdl && pdl > today ? pdl : AddWorkingDays(today, 10);
        c.Expected = new JsonObject
        {
            ["kind"] = "plan_recovered_by", ["subjectId"] = plan.Id.ToString(), ["date"] = target.ToString("yyyy-MM-dd"),
            ["statement"] = $"The original plan \"{plan.Title}\" is completed by {target:yyyy-MM-dd}.",
        };
        return c;
    }

    // ---------- Outcomes ----------

    /// <summary>Compares accepted recommendations with what happened, once the expected date has passed or the outcome is known.</summary>
    private async Task<int> EvaluateOutcomesAsync(Guid orgId, List<Recommendation> recs, DateTimeOffset now, CancellationToken ct)
    {
        var pending = recs.Where(r => r.Status is RecommendationStatuses.Accepted or RecommendationStatuses.Completed && r.OutcomeStatus == OutcomeStatuses.Pending).ToList();
        if (pending.Count == 0) return 0;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var exp = pending.ToDictionary(r => r.Id, r => JsonNode.Parse(r.ExpectedOutcome) as JsonObject ?? []);
        Guid? Id(JsonObject o) => Guid.TryParse(o.Str("subjectId"), out var g) ? g : null;
        var subjectIds = exp.Values.Select(Id).OfType<Guid>().ToList();
        var itemIds = exp.Values.SelectMany(o => (o["items"] as JsonArray ?? []).Select(x => x?.GetValue<string>())).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        var entities = await db.Entities.AsNoTracking().Where(e => subjectIds.Contains(e.Id) || itemIds.Contains(e.Id))
            .Select(e => new { e.Id, e.StatusCategory, e.DeletedAtSource, e.SourceUpdatedAt }).ToDictionaryAsync(e => e.Id, ct);
        var events = await db.BusinessEvents.AsNoTracking().Where(e => subjectIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var planIds = pending.Where(r => r.PlanId is not null).Select(r => r.PlanId!.Value).ToList();
        planIds.AddRange(exp.Values.Where(o => o.Str("kind") == "plan_recovered_by").Select(Id).OfType<Guid>());
        var plans = await db.ActionPlans.AsNoTracking().Where(p => planIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var facts = (await predictionData.LoadAsync(ct)).ToDictionary(f => f.Id);
        var count = 0;
        foreach (var r in pending)
        {
            var o = exp[r.Id];
            var date = Date(o.Str("date"));
            string? status = null, note = null;
            switch (o.Str("kind"))
            {
                case "event_cleared_by" when Id(o) is { } eid:
                    if (!events.TryGetValue(eid, out var ev)) { status = OutcomeStatuses.Unknown; note = "The event no longer exists."; break; }
                    var cleared = ev.ClearedAt ?? ev.ResolvedAt;
                    if (cleared is { } ca && (date is null || DateOnly.FromDateTime(ca.UtcDateTime) <= date)) { status = OutcomeStatuses.Met; note = $"Cleared on {ca:yyyy-MM-dd}."; }
                    else if (date is { } d1 && today > d1) { status = OutcomeStatuses.Missed; note = cleared is { } late ? $"Cleared on {late:yyyy-MM-dd}, after {d1:yyyy-MM-dd}." : $"Still active after {d1:yyyy-MM-dd}."; }
                    break;
                case "item_done_by" when Id(o) is { } iid:
                    if (!entities.TryGetValue(iid, out var ent) || ent.DeletedAtSource is not null) { status = OutcomeStatuses.Unknown; note = "The item was removed at the source."; break; }
                    var completed = facts.GetValueOrDefault(iid)?.Completed;
                    if (ent.StatusCategory == StatusCategories.Done && completed is { } cd)
                    {
                        var on = date is null || DateOnly.FromDateTime(cd.UtcDateTime) <= date;
                        status = on ? OutcomeStatuses.Met : OutcomeStatuses.Missed; note = $"Finished on {cd:yyyy-MM-dd}" + (date is null ? "." : $" (expected by {date:yyyy-MM-dd}).");
                    }
                    else if (ent.StatusCategory == StatusCategories.Cancelled) { status = OutcomeStatuses.Unknown; note = "The item was cancelled."; }
                    else if (date is { } d2 && today > d2) { status = OutcomeStatuses.Missed; note = $"Not finished by {d2:yyyy-MM-dd}."; }
                    break;
                case "container_done_by":
                    var items = (o["items"] as JsonArray ?? []).Select(x => Guid.TryParse(x?.GetValue<string>(), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
                    var open = items.Count(id => entities.TryGetValue(id, out var e) && e.DeletedAtSource is null && e.StatusCategory is not (StatusCategories.Done or StatusCategories.Cancelled));
                    if (items.Count > 0 && open == 0) { status = OutcomeStatuses.Met; note = $"All {items.Count} items finished or closed by {today:yyyy-MM-dd}."; }
                    else if (date is { } d3 && today > d3) { status = OutcomeStatuses.Missed; note = $"{open} of {items.Count} items still open after {d3:yyyy-MM-dd}."; }
                    break;
                case "plan_completed_by":
                    if (r.PlanId is { } pid && plans.TryGetValue(pid, out var plan) && plan.CompletedAt is { } pc)
                    { status = date is null || DateOnly.FromDateTime(pc.UtcDateTime) <= date ? OutcomeStatuses.Met : OutcomeStatuses.Missed; note = $"Plan completed on {pc:yyyy-MM-dd}."; }
                    else if (date is { } d4 && today > d4.AddDays(7) && r.PlanId is null) { status = OutcomeStatuses.Unknown; note = "No action plan was created, so there is nothing to measure."; }
                    else if (date is { } d5 && today > d5 && r.PlanId is not null) { status = OutcomeStatuses.Missed; note = $"Plan not completed by {d5:yyyy-MM-dd}."; }
                    break;
                case "plan_recovered_by" when Id(o) is { } opid:
                    if (!plans.TryGetValue(opid, out var original)) { status = OutcomeStatuses.Unknown; note = "The original plan no longer exists."; break; }
                    if (original.CompletedAt is { } oc)
                    { status = date is null || DateOnly.FromDateTime(oc.UtcDateTime) <= date ? OutcomeStatuses.Met : OutcomeStatuses.Missed; note = $"Original plan completed on {oc:yyyy-MM-dd}."; }
                    else if (original.Status == PlanStatuses.Cancelled) { status = OutcomeStatuses.Unknown; note = "The original plan was cancelled."; }
                    else if (date is { } d6 && today > d6) { status = OutcomeStatuses.Missed; note = $"Original plan still open after {d6:yyyy-MM-dd}."; }
                    break;
                default:
                    status = OutcomeStatuses.NotApplicable; note = "No measurable outcome was defined.";
                    break;
            }
            if (status is null) continue;
            r.OutcomeStatus = status; r.OutcomeNote = note; r.OutcomeAt = now; r.UpdatedAt = now;
            db.RecommendationActivities.Add(new RecommendationActivity(orgId, r.Id, "outcome", $"{status switch { OutcomeStatuses.Met => "Expected outcome met", OutcomeStatuses.Missed => "Expected outcome missed", _ => "Outcome could not be measured" }}: {note}", null, now));
            count++;
        }
        return count;
    }

    // ---------- Helpers ----------

    internal static JsonObject Task(string title, string description, string criteria, double hours, Guid? containerId, Guid? subjectId) => new()
    {
        ["title"] = Clip(title, 250), ["description"] = description, ["criteria"] = criteria, ["effortHours"] = hours,
        ["containerId"] = containerId?.ToString(), ["subjectId"] = subjectId?.ToString(),
    };

    private static JsonObject Alt(string title, string detail) => new() { ["title"] = title, ["detail"] = detail };

    internal static JsonObject Ref(string kind, Guid id, string label, string? url, string? detail = null) => new()
    { ["kind"] = kind, ["id"] = id.ToString(), ["label"] = Clip(label, 300), ["url"] = url, ["detail"] = detail };

    private static JsonObject Affected(KnowledgeEntity e) => new() { ["id"] = e.Id.ToString(), ["kind"] = e.Kind, ["title"] = e.Title };

    private static JsonObject Expected(string kind, Guid? subject, DateOnly? date, string statement) => new()
    { ["kind"] = kind, ["subjectId"] = subject?.ToString(), ["date"] = date?.ToString("yyyy-MM-dd"), ["statement"] = statement };

    private static string? EvidenceLink(string? kind, Guid id) => kind switch
    {
        "entity" => $"/app/organization-map/entities/{id}",
        "record" => "/app/data-explorer",
        "memory" => "/app/memory",
        _ => null,
    };

    private static void AddDueFactor(Candidate c, DateOnly? due, DateOnly today)
    {
        if (due is not { } d) return;
        var days = d.DayNumber - today.DayNumber;
        if (days < 0) c.Factors.Add(("Overdue", 20));
        else if (days <= 3) c.Factors.Add(($"Due in {days} day(s)", 15));
        else if (days <= 7) c.Factors.Add(($"Due in {days} days", 10));
    }

    private static string Basis(string basis) => basis switch { "measured" => "measured", "inferred" => "inferred", "ai_interpreted" => "AI interpretation", "estimated" => "estimate", _ => basis };

    private static JsonArray ParseArray(string json) { try { return JsonNode.Parse(json) as JsonArray ?? []; } catch (JsonException) { return []; } }

    internal static DateOnly? Date(string? s) => DateOnly.TryParse(s, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateOnly Earliest(DateOnly? a, DateOnly b, DateOnly floor) => (a is { } x && x < b ? x : b) is var r && r < floor ? floor : r;

    internal static DateOnly AddWorkingDays(DateOnly from, int days)
    {
        var d = from;
        while (days > 0) { d = d.AddDays(1); if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--; }
        return d;
    }

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

internal static class JsonObjectExtensions
{
    public static string? Str(this JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
