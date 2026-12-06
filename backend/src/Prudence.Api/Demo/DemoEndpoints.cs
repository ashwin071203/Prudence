using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Common;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Demo;

public sealed record DemoStatusChange(string? Status);

/// <summary>
/// The guided Shopping App demo: create the demo organization, follow its live progress through the lifecycle, and
/// play the part of the team in the demo Jira. Every number in the status comes from the organization's own data.
/// </summary>
public static class DemoEndpoints
{
    public static void MapDemo(WebApplication app)
    {
        var g = app.MapGroup("/api/demo").RequireAuthorization().WithTags("Demo");

        // Creates (or returns) the caller's demo organization. The client then switches into it.
        g.MapPost("", async (PrudenceDbContext db, DemoService demo, DemoPreparer preparer, DemoOptions options, ICurrentActor actor, CancellationToken ct) =>
        {
            if (actor.UserId is not { } userId) return Problems.Unauthorized("Sign in first.");
            var existing = await db.Memberships.IgnoreQueryFilters()
                .Where(m => m.UserId == userId && m.Role == Role.Owner)
                .Join(db.Organizations.IgnoreQueryFilters().Where(o => o.Origin == DataOrigin.Demo), m => m.OrganizationId, o => o.Id, (m, o) => o.Id)
                .FirstOrDefaultAsync(ct);
            if (existing != Guid.Empty) return Results.Ok(new { organizationId = existing, created = false });

            var timeZone = actor.OrganizationId is { } current
                ? await db.Organizations.IgnoreQueryFilters().Where(o => o.Id == current).Select(o => o.TimeZone).SingleOrDefaultAsync(ct) ?? "UTC"
                : "UTC";
            var org = await demo.CreateAsync(userId, timeZone, ct);
            if (options.PrepareInBackground) preparer.Enqueue(org.Id);
            return Results.Created($"/api/demo/status", new { organizationId = org.Id, created = true });
        }).RequireRateLimiting("session");

        g.MapGet("/status", async (PrudenceDbContext db, DemoPreparer preparer, ICurrentActor actor, CancellationToken ct) =>
        {
            var org = await db.Organizations.SingleAsync(o => o.Id == actor.OrganizationId, ct);
            if (org.Origin != DataOrigin.Demo) return Problems.NotFound("Demo");
            return Results.Ok(await DemoStatus.BuildAsync(db, preparer.Phase(org.Id), ct));
        }).RequirePermission(Permissions.DataRead);

        g.MapPost("/jira/{key}/status", async (string key, DemoStatusChange body, PrudenceDbContext db, DemoService demo, DemoPreparer preparer,
            DemoOptions options, ICurrentActor actor, CancellationToken ct) =>
        {
            var org = await db.Organizations.SingleAsync(o => o.Id == actor.OrganizationId, ct);
            if (org.Origin != DataOrigin.Demo) return Problems.Conflict("Simulated changes exist only in the demo organization.");
            if (body.Status is null || !DemoService.JiraStatuses.Contains(body.Status))
                return new Validator().Must(false, "status", $"Choose one of: {string.Join(", ", DemoService.JiraStatuses)}.").Problem();
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Z][A-Z0-9]{0,9}-[0-9]{1,6}$")) return Problems.NotFound("Issue");
            var change = await demo.ChangeJiraStatusAsync(org.Id, actor.UserId!.Value, key, body.Status, ct);
            if (change is null) return Problems.NotFound("Issue");
            if (options.PrepareInBackground)
                _ = Task.Run(async () =>
                {
                    try { await preparer.RefreshAsync(org.Id, CancellationToken.None); }
                    catch (Exception) { /* the periodic workers pick the change up anyway */ }
                }, CancellationToken.None);
            return Results.Ok(change);
        }).RequirePermission(Permissions.IntegrationsManage);
    }
}

public static class DemoStatus
{
    public sealed record Step(string Key, string Title, string State, string Detail, string? Link);

    public static async Task<object> BuildAsync(PrudenceDbContext db, string? phase, CancellationToken ct)
    {
        var installations = await db.IntegrationInstallations.AsNoTracking().Where(i => i.IsDemo)
            .Select(i => new { i.Id, i.DisplayName, i.ConnectorKey }).ToListAsync(ct);
        var ids = installations.Select(i => i.Id).ToList();
        var records = await db.RawRecords.AsNoTracking().Where(r => ids.Contains(r.InstallationId)).GroupBy(r => r.InstallationId)
            .Select(g => new { g.Key, Total = g.Count(), Pending = g.Count(r => r.NormalizedVersion < r.Version) }).ToListAsync(ct);
        var totalRecords = records.Sum(r => r.Total);
        var pending = records.Sum(r => r.Pending);

        var keys = new[] { DemoScenario.CredentialsKey, DemoScenario.IntegrationKey, DemoScenario.SavedCardsKey }.Select(k => $"jira:{k}").ToList();
        var story = await db.Entities.AsNoTracking().Where(e => e.RefKey != null && keys.Contains(e.RefKey) && e.MergedIntoId == null)
            .Select(e => new { e.Id, e.RefKey, e.Title, e.Status }).ToListAsync(ct);
        var storyIds = story.Select(s => s.Id).ToList();
        var saved = story.FirstOrDefault(s => s.RefKey == $"jira:{DemoScenario.SavedCardsKey}");
        var links = storyIds.Count == 0 ? 0 : await db.Relationships.AsNoTracking().CountAsync(r => storyIds.Contains(r.FromId) || storyIds.Contains(r.ToId), ct);

        var events = await db.BusinessEvents.AsNoTracking().Where(e => e.ClearedAt == null).Select(e => new { e.Id, e.RuleKey, e.Title, e.SubjectId, e.Severity }).ToListAsync(ct);
        var blocked = events.Where(e => e.RuleKey == "work_blocked" && e.SubjectId != null && storyIds.Contains(e.SubjectId.Value)).ToList();
        var investigations = await db.Investigations.AsNoTracking().OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.Id, i.Title, i.Status, i.EventId, i.Phase }).Take(20).ToListAsync(ct);
        var models = await db.PredictionModels.AsNoTracking().Where(m => m.Active).Select(m => new { m.Kind, m.Rows }).ToListAsync(ct);
        var risk = saved is null ? null : await db.Predictions.AsNoTracking().Where(p => p.SubjectId == saved.Id && p.Kind == Domain.Predictions.PredictionKinds.DeadlineRisk)
            .OrderByDescending(p => p.MadeAt).Select(p => new { p.Probability, p.Basis }).FirstOrDefaultAsync(ct);
        var simulations = await db.Simulations.AsNoTracking().CountAsync(ct);
        var recs = await db.Recommendations.AsNoTracking().Select(r => new { r.Id, r.Title, r.Status, r.SubjectId, r.PlanId }).ToListAsync(ct);
        var storyRec = recs.Where(r => r.SubjectId is { } s && storyIds.Contains(s)).OrderBy(r => r.Status == "proposed" ? 0 : 1).FirstOrDefault() ?? recs.FirstOrDefault();
        var decided = recs.Where(r => r.Status is "accepted" or "completed").ToList();
        var plans = await db.ActionPlans.AsNoTracking().OrderByDescending(p => p.CreatedAt).Select(p => new { p.Id, p.Title, p.Status, p.ExecutedAt }).ToListAsync(ct);
        var plan = plans.FirstOrDefault();
        var tasks = plan is null ? [] : await db.ActionTasks.AsNoTracking().Where(t => t.PlanId == plan.Id).OrderBy(t => t.Order)
            .Select(t => new { t.Id, t.Title, t.State, t.ExternalKey, t.ExternalStatus, t.TargetConnector }).ToListAsync(ct);
        var bookings = plan is null ? 0 : await db.CalendarBookings.AsNoTracking().CountAsync(b => b.PlanId == plan.Id && b.State == "scheduled", ct);
        var sandbox = await db.DemoSandboxItems.AsNoTracking().OrderBy(i => i.CreatedAt).Select(i => new { i.Id, i.Kind, i.Key, i.ExternalId, i.Json, i.CreatedAt }).ToListAsync(ct);

        string State(bool done, bool started = false) => done ? "done" : started ? "in_progress" : "todo";
        var steps = new List<Step>
        {
            new("data", "Demo data loaded", State(totalRecords > 0),
                $"{totalRecords:N0} fictional records in {installations.Count} demo integrations (Jira, GitHub, Slack, Google Drive, Google Calendar).", "/app/integrations"),
            new("correlate", "PRUDENCE correlates the work", State(pending == 0 && story.Count == 3, totalRecords > 0),
                pending > 0 ? $"{pending:N0} records still being processed." : $"{story.Count} of the 3 story issues are in the knowledge graph with {links} relationships (blocking links, the pull request, Slack threads, documents, meetings).",
                saved is null ? "/app/organization-map" : $"/app/organization-map/entities/{saved.Id}"),
            new("detect", "The blocked payment integration is detected", State(blocked.Count > 0),
                blocked.Count > 0 ? $"{events.Count} active events, including: {string.Join("; ", blocked.Select(b => b.Title).Take(2))}." : "No blocked-work event yet.",
                "/app/intelligence"),
            new("investigate", "Agents investigate and show their evidence", State(investigations.Any(i => i.Status == "completed"), investigations.Count > 0),
                investigations.Count == 0 ? "No investigation yet. Investigations start automatically for high-severity events, or start one from an event." :
                    string.Join("; ", investigations.Take(3).Select(i => $"{i.Title} ({i.Status})")),
                investigations.Count == 0 ? "/app/investigations" : $"/app/investigations/{investigations[0].Id}"),
            new("predict", "Delivery risk is estimated", State(risk is not null, models.Count > 0),
                risk?.Probability is { } p ? $"Deadline risk for {DemoScenario.SavedCardsKey}: {p:P0} ({risk.Basis})." :
                    models.Count > 0 ? $"{models.Count} model(s) trained; no deadline risk for {DemoScenario.SavedCardsKey} yet." :
                    "No prediction model yet (the ML service must be running; models train from the scenario's finished work).",
                "/app/predictions"),
            new("simulate", "Recovery scenarios are compared", State(simulations > 0),
                simulations > 0 ? $"{simulations} simulation(s)." : "Create a simulation for the Shopping App project and compare scenarios such as adding a payments engineer or moving saved cards to the next release.",
                "/app/simulations"),
            new("decide", "A manager approves a recommendation", State(decided.Count > 0, recs.Count > 0),
                decided.Count > 0 ? $"Accepted: {decided[0].Title}." : recs.Count > 0 ? $"{recs.Count} recommendation(s) waiting for a decision, such as: {storyRec!.Title}." : "No recommendation yet.",
                storyRec is null ? "/app/decisions" : $"/app/decisions/{storyRec.Id}"),
            new("act", "Jira tasks and calendar events are created (demo sandbox)", State(plan?.ExecutedAt is not null, plan is not null),
                plan is null ? "No action plan yet. Accept the recommendation, then create, approve and execute its plan." :
                    plan.ExecutedAt is null ? $"Plan \"{plan.Title}\" is {plan.Status}. It must be approved, then executed." :
                    $"{tasks.Count(t => t.ExternalKey != null)} task(s) and {bookings} calendar event(s) created in the demo sandbox.",
                plan is null ? "/app/action-center" : $"/app/action-center/{plan.Id}"),
            new("monitor", "Progress is monitored", State(plan?.Status == "completed", plan?.ExecutedAt is not null),
                plan?.ExecutedAt is null ? "Starts once the plan is executed." :
                    $"{tasks.Count(t => t.State == "done")} of {tasks.Count} task(s) verified done in the demo Jira. Use “Simulate a change” below to play the team.",
                plan is null ? "/app/action-center" : $"/app/action-center/{plan.Id}"),
        };

        return new
        {
            phase,
            steps,
            story = new
            {
                credentials = DemoScenario.CredentialsKey, integration = DemoScenario.IntegrationKey, savedCards = DemoScenario.SavedCardsKey,
                rollout = DemoScenario.RolloutKey, rounding = DemoScenario.RoundingKey, project = DemoScenario.ProjectKey, provider = DemoScenario.PaymentProvider,
                issues = story.Select(s => new { id = s.Id, key = s.RefKey![5..], s.Title, s.Status }),
            },
            sandbox = sandbox.Select(i =>
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(i.Json);
                var status = i.Kind == Domain.Integrations.DemoSandboxKinds.JiraIssue ? node?["fields"]?["status"]?["name"]?.GetValue<string>()
                    : node?["status"]?.GetValue<string>() ?? node?["state"]?.GetValue<string>();
                var title = node?["fields"]?["summary"]?.GetValue<string>() ?? node?["summary"]?.GetValue<string>() ?? node?["title"]?.GetValue<string>();
                return new { i.Id, i.Kind, key = i.Key ?? i.ExternalId, title, status, i.CreatedAt };
            }),
            statuses = DemoService.JiraStatuses,
        };
    }
}
