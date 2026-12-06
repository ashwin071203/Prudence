using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Actions;
using Prudence.Api.Agents;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Domain.Decisions;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Decisions;

public sealed record DecisionBody(string? Action, string? Reason, DateOnly? DeferUntil, DecisionChanges? Changes);
public sealed record DecisionChanges(string? Title, string? Urgency, DateOnly? ProposedDeadline, Guid? OwnerPersonId, string? OwnerName, List<ProposedTaskBody>? Tasks);
public sealed record ProposedTaskBody(string? Title, string? Description, string? Criteria, double? EffortHours, Guid? ContainerId);
public sealed record ManualRecommendationBody(string? Title, string? Problem, string? Urgency, DateOnly? ProposedDeadline, Guid? SubjectId, List<ProposedTaskBody>? Tasks);
public sealed record CommentBody(string? Text, string? Kind);
public sealed record CreatePlanBody(string? TimeZone);

public static class DecisionEndpoints
{
    private static readonly string[] Urgencies = ["low", "medium", "high", "critical"];

    public static void MapDecisions(WebApplication app)
    {
        var g = app.MapGroup("/api/recommendations").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Decisions");

        g.MapGet("", async (string? status, string? source, string? urgency, Guid? group, PrudenceDbContext db, CancellationToken ct) =>
        {
            var q = db.Recommendations.AsNoTracking();
            q = status switch
            {
                null or "" or "open" => q.Where(r => RecommendationStatuses.Open.Contains(r.Status)),
                "all" => q,
                "decided" => q.Where(r => r.Status == RecommendationStatuses.Accepted || r.Status == RecommendationStatuses.Rejected || r.Status == RecommendationStatuses.Completed),
                _ => q.Where(r => r.Status == status),
            };
            if (!string.IsNullOrEmpty(source)) q = q.Where(r => r.Source == source);
            if (!string.IsNullOrEmpty(urgency)) q = q.Where(r => r.Urgency == urgency);
            if (group is { } gid) q = q.Where(r => r.GroupId == gid);
            var list = await q.OrderByDescending(r => r.Priority).ThenByDescending(r => r.UpdatedAt).Take(300).ToListAsync(ct);
            var counts = await db.Recommendations.AsNoTracking().GroupBy(r => r.Status).Select(x => new { status = x.Key, count = x.Count() }).ToListAsync(ct);
            var lastRun = await db.Recommendations.AsNoTracking().MaxAsync(r => (DateTimeOffset?)r.LastDetectedAt, ct);
            return Results.Ok(new { items = list.Select(Row), counts = counts.ToDictionary(c => c.status, c => c.count), lastDetectedAt = lastRun });
        });

        g.MapGet("/effectiveness", async (int? days, PrudenceDbContext db, CancellationToken ct) =>
            Results.Ok(await Effectiveness.ComputeAsync(db, days is > 0 and <= 3650 ? DateTimeOffset.UtcNow.AddDays(-days.Value) : null, ct)));

        g.MapGet("/{id:guid}", async (Guid id, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var r = await db.Recommendations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Recommendation");
            var activity = await db.RecommendationActivities.AsNoTracking().Where(a => a.RecommendationId == id).OrderByDescending(a => a.At).Take(200).ToListAsync(ct);
            var userIds = activity.Select(a => a.UserId).Append(r.DecidedByUserId).OfType<Guid>().Distinct().ToList();
            var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            var plans = await db.ActionPlans.AsNoTracking().Where(p => p.RecommendationId == id).OrderByDescending(p => p.CreatedAt)
                .Select(p => new { p.Id, p.Title, p.Status, p.CreatedAt }).ToListAsync(ct);
            var related = r.GroupId is { } gid
                ? await db.Recommendations.AsNoTracking().Where(x => x.GroupId == gid && x.Id != id && RecommendationStatuses.Open.Contains(x.Status))
                    .OrderByDescending(x => x.Priority).Take(10).Select(x => new { x.Id, x.Title, x.Status, x.Urgency, x.Priority }).ToListAsync(ct)
                : [];
            var track = (await Effectiveness.ComputeAsync(db, null, ct)).FirstOrDefault(x => x.Source == r.Source && x.Template == r.Template);
            return Results.Ok(new
            {
                trackRecord = track,
                recommendation = Detail(r, r.DecidedByUserId is { } du ? users.GetValueOrDefault(du) : null),
                activity = activity.Select(a => new { a.Id, a.Kind, a.Note, changes = Parse(a.Changes), a.At, user = a.UserId is { } u ? users.GetValueOrDefault(u) : null }),
                plans,
                related,
                can = new { decide = actor.Has(Permissions.DecisionsApprove) && Allowed(actor, r), comment = actor.Has(Permissions.InvestigationsRun) || actor.Has(Permissions.DecisionsApprove) },
            });
        });

        g.MapPost("/refresh", async (DecisionRunner runner, ICurrentActor actor, AuditWriter audit, PrudenceDbContext db, CancellationToken ct) =>
        {
            var r = await runner.RunAsync(actor.OrganizationId!.Value, ct);
            if (r is null) return Problems.Conflict("Recommendations are being refreshed right now. Try again in a moment.");
            audit.Record("recommendations.refreshed", "recommendation", "all", $"Refreshed recommendations: {r.Created} new, {r.Obsolete} no longer detected");
            await db.SaveChangesAsync(ct);
            return Results.Ok(r);
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("", async (ManualRecommendationBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var v = new Validator().Required("title", body.Title, 300, 3).Required("problem", body.Problem, 4000, 3)
                .Must(body.Urgency is null || Urgencies.Contains(body.Urgency), "urgency", "Choose low, medium, high or critical.")
                .Must(body.Tasks is null || body.Tasks.Count <= 20, "tasks", "At most 20 tasks.");
            ValidateTasks(v, body.Tasks);
            if (!v.IsValid) return v.Problem();
            var now = DateTimeOffset.UtcNow;
            var r = new Recommendation(actor.OrganizationId!.Value, RecommendationSources.Manual, $"manual:{Guid.CreateVersion7():N}", now)
            {
                Template = "manual", Title = body.Title!.Trim(), Problem = body.Problem!.Trim(), Urgency = body.Urgency ?? "medium",
                Confidence = 1, ConfidenceBasis = "Entered by a person", SubjectId = body.SubjectId, ProposedDeadline = body.ProposedDeadline,
                DeadlineBasis = body.ProposedDeadline is null ? null : "Entered by a person", CreatedByUserId = actor.UserId,
                EffortBasis = "Entered by a person", Benefits = [], Consequences = [],
            };
            r.ProposedTasks = TasksJson(body.Tasks);
            r.EffortHours = body.Tasks?.Sum(t => t.EffortHours ?? 2);
            r.Priority = Math.Clamp(r.Urgency switch { "critical" => 40, "high" => 30, "medium" => 20, _ => 10 } + 20, 0, 100);
            r.PriorityFactors = new JsonArray(new JsonObject { ["factor"] = $"Urgency: {r.Urgency}", ["points"] = r.Priority - 20 }, new JsonObject { ["factor"] = "Entered by a person", ["points"] = 20 }).ToJsonString();
            r.ExpectedOutcome = new JsonObject { ["kind"] = "plan_completed_by", ["date"] = body.ProposedDeadline?.ToString("yyyy-MM-dd"), ["statement"] = "The action plan is completed" + (body.ProposedDeadline is { } d ? $" by {d:yyyy-MM-dd}." : ".") }.ToJsonString();
            if (body.SubjectId is { } sid && await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == sid, ct) is { } subject)
                r.Affected = new JsonArray(new JsonObject { ["id"] = subject.Id.ToString(), ["kind"] = subject.Kind, ["title"] = subject.Title }).ToJsonString();
            db.Recommendations.Add(r);
            db.RecommendationActivities.Add(new RecommendationActivity(r.OrganizationId, r.Id, "created", "Entered manually.", actor.UserId, now));
            audit.Record("recommendation.created", "recommendation", r.Id.ToString(), $"Created recommendation \"{r.Title}\"");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/recommendations/{r.Id}", new { r.Id });
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/{id:guid}/decision", async (Guid id, DecisionBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit,
            InvestigationService investigations, CancellationToken ct) =>
        {
            var r = await db.Recommendations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Recommendation");
            if (!Allowed(actor, r)) return Problems.Forbidden($"Deciding this recommendation requires the {r.ApprovalRole} role or higher.");
            var v = new Validator().Optional("reason", body.Reason, 2000);
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var open = RecommendationStatuses.Open.Contains(r.Status);
            string kind, summary;
            var changes = new JsonObject();
            switch (body.Action)
            {
                case "accept" or "modify":
                    if (!open) return Problems.Conflict($"Only open recommendations can be accepted; this one is {r.Status}.");
                    if (body.Changes is { } c)
                    {
                        v.Must(c.Title is null || c.Title.Trim().Length is >= 3 and <= 300, "changes.title", "Use 3–300 characters.")
                         .Must(c.Urgency is null || Urgencies.Contains(c.Urgency), "changes.urgency", "Choose low, medium, high or critical.")
                         .Must(c.ProposedDeadline is null || c.ProposedDeadline >= today, "changes.proposedDeadline", "Choose today or a later date.")
                         .Must(c.Tasks is null || c.Tasks.Count is >= 1 and <= 20, "changes.tasks", "Keep 1–20 tasks.");
                        ValidateTasks(v, c.Tasks, "changes.tasks");
                        if (!v.IsValid) return v.Problem();
                        if (c.Title is { } t && t.Trim() != r.Title) { changes["title"] = new JsonObject { ["from"] = r.Title, ["to"] = t.Trim() }; r.Title = t.Trim(); }
                        if (c.Urgency is { } u && u != r.Urgency) { changes["urgency"] = new JsonObject { ["from"] = r.Urgency, ["to"] = u }; r.Urgency = u; }
                        if (c.ProposedDeadline is { } pd && pd != r.ProposedDeadline)
                        { changes["proposedDeadline"] = new JsonObject { ["from"] = r.ProposedDeadline?.ToString("yyyy-MM-dd"), ["to"] = pd.ToString("yyyy-MM-dd") }; r.ProposedDeadline = pd; r.DeadlineBasis = "Set by the decision maker"; }
                        if (c.OwnerPersonId is { } op)
                        {
                            var person = await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == op && e.Kind == "person", ct);
                            if (person is null) { v.Add("changes.ownerPersonId", "Choose a known person."); return v.Problem(); }
                            changes["owner"] = new JsonObject { ["from"] = (JsonNode.Parse(r.SuggestedOwner ?? "{}") as JsonObject)?["name"]?.DeepClone(), ["to"] = person.Title };
                            r.SuggestedOwner = new JsonObject { ["personId"] = person.Id.ToString(), ["name"] = person.Title, ["basis"] = "Chosen by the decision maker" }.ToJsonString();
                        }
                        if (c.Tasks is { } tasks)
                        {
                            changes["tasks"] = new JsonObject { ["from"] = (JsonNode.Parse(r.ProposedTasks) as JsonArray)?.Count, ["to"] = tasks.Count };
                            r.ProposedTasks = TasksJson(tasks);
                            r.EffortHours = tasks.Sum(x => x.EffortHours ?? 2); r.EffortBasis = "Set by the decision maker";
                        }
                    }
                    if (!v.IsValid) return v.Problem();
                    r.Status = RecommendationStatuses.Accepted;
                    kind = changes.Count > 0 ? "modified" : "accepted";
                    summary = changes.Count > 0 ? $"Accepted with changes: \"{r.Title}\"" : $"Accepted \"{r.Title}\"";
                    break;
                case "reject":
                    if (!open) return Problems.Conflict($"Only open recommendations can be rejected; this one is {r.Status}.");
                    v.Required("reason", body.Reason, 2000, 3);
                    if (!v.IsValid) return v.Problem();
                    r.Status = RecommendationStatuses.Rejected; kind = "rejected"; summary = $"Rejected \"{r.Title}\"";
                    break;
                case "defer":
                    if (!open) return Problems.Conflict($"Only open recommendations can be deferred; this one is {r.Status}.");
                    v.Required("reason", body.Reason, 2000, 3).Must(body.DeferUntil > today, "deferUntil", "Choose a date after today.");
                    if (!v.IsValid) return v.Problem();
                    r.Status = RecommendationStatuses.Deferred; r.DeferredUntil = body.DeferUntil; kind = "deferred"; summary = $"Deferred \"{r.Title}\" until {body.DeferUntil:yyyy-MM-dd}";
                    break;
                case "investigate":
                    if (!open) return Problems.Conflict($"Only open recommendations can be investigated further; this one is {r.Status}.");
                    InvestigationService.Created created;
                    try
                    {
                        var question = string.IsNullOrWhiteSpace(body.Reason) ? $"What evidence supports or contradicts: {r.Title}?" : body.Reason.Trim();
                        Guid? eventId = r.Source == RecommendationSources.Event ? r.SourceId : null;
                        if (eventId is { } eid && !await db.BusinessEvents.AnyAsync(e => e.Id == eid, ct)) eventId = null;
                        var subject = r.Source == RecommendationSources.Simulation ? r.GroupId : r.SubjectId;
                        if (subject is { } s && !await db.Entities.AnyAsync(e => e.Id == s, ct)) subject = null;
                        created = await investigations.CreateAsync(r.OrganizationId, "manual", eventId is null ? question : null, eventId is null ? subject : null, eventId, null, actor.UserId, ct);
                    }
                    catch (InvestigationRequestException ex) { return Problems.Conflict(ex.Message); }
                    r.Status = RecommendationStatuses.Investigating; r.InvestigationId = created.Investigation.Id;
                    kind = "investigation_requested"; summary = $"Requested an investigation for \"{r.Title}\"";
                    changes["investigationId"] = created.Investigation.Id.ToString();
                    break;
                case "reopen":
                    if (r.Status is not (RecommendationStatuses.Rejected or RecommendationStatuses.Deferred or RecommendationStatuses.Obsolete))
                        return Problems.Conflict("Only rejected, deferred or obsolete recommendations can be reopened.");
                    r.Status = RecommendationStatuses.Proposed; r.DeferredUntil = null; kind = "reopened"; summary = $"Reopened \"{r.Title}\"";
                    break;
                default:
                    v.Add("action", "Choose accept, modify, reject, defer, investigate or reopen.");
                    return v.Problem();
            }
            r.DecisionReason = string.IsNullOrWhiteSpace(body.Reason) ? r.DecisionReason : body.Reason.Trim();
            if (kind is "accepted" or "modified" or "rejected" or "deferred") { r.DecidedAt = now; r.DecidedByUserId = actor.UserId; }
            if (kind == "reopened") { r.DecidedAt = null; r.DecidedByUserId = null; r.DecisionReason = body.Reason?.Trim(); }
            r.UpdatedAt = now;
            db.RecommendationActivities.Add(new RecommendationActivity(r.OrganizationId, r.Id, kind, body.Reason?.Trim(), actor.UserId, now, changes.ToJsonString()));
            audit.Record($"recommendation.{kind}", "recommendation", r.Id.ToString(), summary, string.IsNullOrWhiteSpace(body.Reason) ? null : new() { ["reason"] = body.Reason.Trim() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { r.Id, r.Status, r.InvestigationId });
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/{id:guid}/comments", async (Guid id, CommentBody body, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            if (!actor.Has(Permissions.InvestigationsRun) && !actor.Has(Permissions.DecisionsApprove)) return Problems.Forbidden("Commenting requires the Analyst role or higher.");
            var r = await db.Recommendations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Recommendation");
            var kind = body.Kind ?? "comment";
            var v = new Validator().Must(kind is "comment" or "helpful" or "not_helpful", "kind", "Choose comment, helpful or not_helpful.");
            if (kind == "comment") v.Required("text", body.Text, 4000); else v.Optional("text", body.Text, 4000);
            if (!v.IsValid) return v.Problem();
            var a = new RecommendationActivity(r.OrganizationId, r.Id, kind == "comment" ? "comment" : $"feedback_{kind}", body.Text?.Trim(), actor.UserId, DateTimeOffset.UtcNow);
            db.RecommendationActivities.Add(a);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { a.Id });
        });

        g.MapPost("/{id:guid}/plan", async (Guid id, CreatePlanBody body, PrudenceDbContext db, PlanFactory factory, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var r = await db.Recommendations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Recommendation");
            if (r.Status != RecommendationStatuses.Accepted) return Problems.Conflict("Accept the recommendation before planning actions for it.");
            if (await db.ActionPlans.AnyAsync(p => p.RecommendationId == id && p.Status != PlanStatuses.Cancelled, ct))
                return Problems.Conflict("This recommendation already has an action plan.");
            var tz = string.IsNullOrWhiteSpace(body.TimeZone) ? "UTC" : body.TimeZone.Trim();
            if (!DeadlinePlanner.ValidZone(tz)) { var v = new Validator(); v.Add("timeZone", "Unknown time zone."); return v.Problem(); }
            var (plan, notes) = await factory.CreateAsync(r, actor.UserId!.Value, tz, ct);
            r.PlanId = plan.Id; r.UpdatedAt = DateTimeOffset.UtcNow;
            db.RecommendationActivities.Add(new RecommendationActivity(r.OrganizationId, r.Id, "plan_created", $"Action plan drafted ({notes.Count} note(s)); nothing is created in other systems until the plan is approved and executed.", actor.UserId, DateTimeOffset.UtcNow));
            audit.Record("plan.created", "action_plan", plan.Id.ToString(), $"Drafted action plan \"{plan.Title}\"");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/actions/plans/{plan.Id}", new { plan.Id, notes });
        }).RequirePermission(Permissions.DecisionsApprove);
    }

    internal static bool Allowed(ICurrentActor actor, Recommendation r) =>
        actor.Role is { } role && (!Enum.TryParse<Role>(r.ApprovalRole, out var needed) || role <= needed);

    private static void ValidateTasks(Validator v, List<ProposedTaskBody>? tasks, string field = "tasks")
    {
        if (tasks is null) return;
        for (var i = 0; i < tasks.Count; i++)
        {
            v.Required($"{field}[{i}].title", tasks[i].Title, 250, 3).Optional($"{field}[{i}].description", tasks[i].Description, 8000).Optional($"{field}[{i}].criteria", tasks[i].Criteria, 2000)
             .Must(tasks[i].EffortHours is null or (> 0 and <= 400), $"{field}[{i}].effortHours", "Use 0–400 hours.");
        }
    }

    private static string TasksJson(List<ProposedTaskBody>? tasks) => new JsonArray([.. (tasks ?? []).Select(t => (JsonNode)RecommendationEngine.Task(
        t.Title!.Trim(), t.Description?.Trim() ?? "", t.Criteria?.Trim() ?? "", t.EffortHours ?? 2, t.ContainerId, null))]).ToJsonString();

    internal static JsonNode? Parse(string? json) { if (string.IsNullOrEmpty(json)) return null; try { return JsonNode.Parse(json); } catch (System.Text.Json.JsonException) { return null; } }

    private static object Row(Recommendation r) => new
    {
        r.Id, r.Title, r.Source, r.Template, r.Status, r.Urgency, r.Priority, r.Confidence, r.GroupId, r.GroupTitle, r.SubjectId,
        r.ProposedDeadline, r.EffortHours, owner = Parse(r.SuggestedOwner), r.CreatedAt, r.UpdatedAt, r.LastDetectedAt, r.Detections,
        r.OutcomeStatus, r.DeferredUntil, r.PlanId, evidenceCount = (Parse(r.Evidence) as JsonArray)?.Count ?? 0,
    };

    private static object Detail(Recommendation r, string? decidedBy) => new
    {
        r.Id, r.Title, r.Problem, r.RootCause, r.Source, r.SourceId, r.Template, r.Status, r.Urgency, r.Priority, priorityFactors = Parse(r.PriorityFactors),
        r.Confidence, r.ConfidenceBasis, evidence = Parse(r.Evidence), affected = Parse(r.Affected), r.Benefits, r.Consequences,
        alternatives = Parse(r.Alternatives), dependencies = Parse(r.Dependencies), proposedTasks = Parse(r.ProposedTasks), r.EffortHours, r.EffortBasis,
        owner = Parse(r.SuggestedOwner), r.ProposedDeadline, r.DeadlineBasis, r.ApprovalRole, r.GroupId, r.GroupTitle, r.SubjectId,
        r.DecisionReason, decidedBy, r.DecidedAt, r.DeferredUntil, r.InvestigationId, r.PlanId,
        expectedOutcome = Parse(r.ExpectedOutcome), r.OutcomeStatus, r.OutcomeNote, r.OutcomeAt,
        r.CreatedAt, r.UpdatedAt, r.LastDetectedAt, r.Detections,
    };
}

/// <summary>Runs the recommendation engine for one organization at a time, across instances.</summary>
public sealed class DecisionRunner(PrudenceDbContext db, RecommendationEngine engine)
{
    public async Task<RecommendationEngine.RunResult?> RunAsync(Guid orgId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var locked = await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(hashtext({0})) AS \"Value\"", $"decisions:{orgId}").SingleAsync(ct);
            if (!locked) return null;
            try { return await engine.RunAsync(orgId, ct); }
            finally { await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(hashtext({0}))", [$"decisions:{orgId}"], CancellationToken.None); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
