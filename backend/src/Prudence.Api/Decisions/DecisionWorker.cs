using Prudence.Api.Observability;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Actions;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Domain.Decisions;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Decisions;

public sealed class DecisionOptions
{
    public bool WorkerEnabled { get; set; } = true;
    /// <summary>How often recommendations are refreshed and executed plans are checked against their systems.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>An executed plan's external tasks are re-read at most this often.</summary>
    public TimeSpan PlanCheckInterval { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>Start an investigation when a task of an executed plan reopens or becomes overdue (one per task and deviation).</summary>
    public bool InvestigateDeviations { get; set; } = true;
}

/// <summary>Refreshes recommendations and monitors executed plans: task status, completion, overdue tasks and outcomes.</summary>
public sealed class DecisionWorker(IServiceScopeFactory scopes, DecisionOptions options, ILogger<DecisionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        await Task.Yield();
        Telemetry.Workers.Register("decisions", "Decisions and plan monitoring", options.Interval);
        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Telemetry.Workers.Busy("decisions"); await RunOnceAsync(stoppingToken); Telemetry.Workers.Ok("decisions"); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Telemetry.Workers.Fail("decisions", ex); log.LogError(ex, "Decision pass failed"); }
            try { await Task.Delay(options.Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        List<Guid> orgs;
        using (var scope = scopes.CreateScope())
            orgs = await scope.ServiceProvider.GetRequiredService<PrudenceDbContext>().Organizations.Select(o => o.Id).ToListAsync(ct);
        foreach (var org in orgs)
        {
            using var scope = scopes.CreateScope();
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = org;
            actor.OverrideKind = "system";
            try
            {
                var r = await scope.ServiceProvider.GetRequiredService<DecisionRunner>().RunAsync(org, ct);
                var monitored = await MonitorPlansAsync(scope.ServiceProvider, org, ct);
                if ((r is not null && r.Created + r.Obsolete + r.Reopened + r.Outcomes > 0) || monitored > 0)
                    await scope.ServiceProvider.GetRequiredService<IHubContext<LiveHub>>().Clients.Group(LiveHub.OrgGroup(org))
                        .SendAsync("decisions", new { created = r?.Created ?? 0, plansChecked = monitored }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Decisions failed for {Org}", org); }
        }
    }

    private async Task<int> MonitorPlansAsync(IServiceProvider sp, Guid org, CancellationToken ct)
    {
        var db = sp.GetRequiredService<PrudenceDbContext>();
        var executor = sp.GetRequiredService<ActionExecutor>();
        var notify = sp.GetRequiredService<NotificationPublisher>();
        var due = DateTimeOffset.UtcNow - options.PlanCheckInterval;
        var plans = await db.ActionPlans.Where(p => (p.Status == PlanStatuses.Active || p.Status == PlanStatuses.Attention) && (p.LastCheckedAt == null || p.LastCheckedAt < due))
            .OrderBy(p => p.LastCheckedAt).Take(20).ToListAsync(ct);
        foreach (var plan in plans)
        {
            var passStart = DateTimeOffset.UtcNow;
            var s = await executor.RefreshAsync(plan, ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, DeadlinePlanner.Zone(plan.TimeZone)).DateTime);
            var tasks = await db.ActionTasks.Where(t => t.PlanId == plan.Id).ToListAsync(ct);
            var newlyOverdue = new List<ActionTask>();
            foreach (var t in tasks)
            {
                var overdue = t.State == TaskStates.Created && (t.ExternalDue ?? t.Due) < today;
                if (overdue && t.OverdueNotifiedAt is null) { t.OverdueNotifiedAt = DateTimeOffset.UtcNow; newlyOverdue.Add(t); }
                else if (!overdue) t.OverdueNotifiedAt = null;
            }
            foreach (var u in new[] { plan.CreatedByUserId, plan.ApprovedByUserId }.OfType<Guid>().Distinct())
            {
                if (s.PlanCompleted) notify.Stage(u, Severity.Info, "actions", "Action plan completed", plan.Title, $"/app/action-center/{plan.Id}");
                if (s.Reopened > 0) notify.Stage(u, Severity.Warning, "actions", $"{s.Reopened} task(s) reopened", plan.Title, $"/app/action-center/{plan.Id}");
                if (newlyOverdue.Count > 0) notify.Stage(u, Severity.Warning, "actions", $"Overdue: {string.Join(", ", newlyOverdue.Select(t => t.Title).Take(3))}", plan.Title, $"/app/action-center/{plan.Id}");
            }
            await db.SaveChangesAsync(ct);
            if (options.InvestigateDeviations)
            {
                var reopenedNow = tasks.Where(t => t.ReopenedAt >= passStart).ToList();
                foreach (var (t, why) in reopenedNow.Select(t => (t, "reopened after it was done")).Concat(newlyOverdue.Select(t => (t, "missed its due date"))).Take(3))
                    await InvestigateAsync(sp, plan, t, why, ct);
            }
        }
        await notify.FlushAsync(ct);
        return plans.Count;
    }

    /// <summary>Deviation → a targeted investigation of what the plan is about. Duplicates are prevented by the investigation service.</summary>
    private async Task InvestigateAsync(IServiceProvider sp, ActionPlan plan, ActionTask task, string why, CancellationToken ct)
    {
        var db = sp.GetRequiredService<PrudenceDbContext>();
        var subject = await ActionTimeline.SubjectAsync(db, plan, ct);
        if (subject is null) return; // Nothing in the organization map to investigate; the recovery recommendation still appears.
        try
        {
            var created = await sp.GetRequiredService<Agents.InvestigationService>().CreateAsync(plan.OrganizationId, "monitoring",
                $"Why the action task \"{RecommendationEngine.Clip(task.Title, 150)}\" {why}", subject, null, null, null, ct);
            if (!created.Duplicate)
            {
                sp.GetRequiredService<Prudence.Infrastructure.Auditing.AuditWriter>().Record("plan.deviation_investigated", "action_plan", plan.Id.ToString(),
                    $"Started an investigation because \"{task.Title}\" {why}");
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Agents.InvestigationRequestException ex) { log.LogInformation("Deviation investigation not started: {Reason}", ex.Message); }
    }
}
