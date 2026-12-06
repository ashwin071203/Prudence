using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Domain.Analytics;
using Prudence.Domain.Decisions;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Integrations;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Observability;

public sealed class OperationsOptions
{
    public bool MonitorEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Raw records waiting longer than this for normalization raise an alert.</summary>
    public TimeSpan BacklogAge { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// Evaluates operational conditions per organization (failing syncs, unhealthy integrations, processing backlogs,
/// failed provider writes, stalled workers). Each condition is one alert while it lasts; admins are notified once
/// when it starts, and it is marked resolved when the condition clears.
/// </summary>
public sealed class OperationsMonitor(IServiceScopeFactory scopes, OperationsOptions options, ILogger<OperationsMonitor> log) : BackgroundService
{
    public sealed record Condition(string Key, string Severity, string Title, string Detail, string? Link);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.MonitorEnabled) return;
        Telemetry.Workers.Register("operations", "Operations monitor", options.Interval);
        try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(options.Interval);
        do
        {
            try { Telemetry.Workers.Busy("operations"); await RunOnceAsync(stoppingToken); Telemetry.Workers.Ok("operations"); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Telemetry.Workers.Fail("operations", ex); log.LogError(ex, "Operations monitor pass failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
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
            try { await EvaluateAsync(scope.ServiceProvider, org, options, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Operations check failed for {Org}", org); }
        }
    }

    public static async Task<List<Condition>> ConditionsAsync(PrudenceDbContext db, OperationsOptions options, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var list = new List<Condition>();

        var installs = await db.IntegrationInstallations.AsNoTracking().Where(i => i.Status != InstallationStatus.Disabled).ToListAsync(ct);
        var recentJobs = await db.SyncJobs.AsNoTracking().Where(j => j.FinishedAt != null && j.FinishedAt > now.AddDays(-7))
            .OrderByDescending(j => j.FinishedAt).Select(j => new { j.InstallationId, j.Status, j.Message }).ToListAsync(ct);
        foreach (var i in installs)
        {
            var last = recentJobs.Where(j => j.InstallationId == i.Id).Take(3).ToList();
            if (last.Count == 3 && last.All(j => j.Status == SyncJobStatus.Failed))
                list.Add(new($"sync_failing:{i.Id}", AlertSeverities.Critical, $"Sync keeps failing: {i.DisplayName}", $"The last 3 sync runs failed. Latest: {last[0].Message}", $"/app/integrations/{i.Id}?tab=sync"));
            if (i.ConsecutiveFailures >= 3)
                list.Add(new($"integration_unhealthy:{i.Id}", AlertSeverities.Warning, $"Connection check failing: {i.DisplayName}", $"{i.ConsecutiveFailures} consecutive connection checks failed.", $"/app/integrations/{i.Id}"));
        }

        var backlogCutoff = now - options.BacklogAge;
        var backlog = await db.RawRecords.AsNoTracking().CountAsync(r => r.NormalizedVersion != r.Version && r.ChangedAt < backlogCutoff, ct);
        if (backlog > 0)
            list.Add(new("normalization_backlog", AlertSeverities.Warning, "Records waiting for processing",
                $"{backlog:N0} stored record(s) have waited more than {options.BacklogAge.TotalMinutes:N0} minutes to be added to the knowledge graph.", "/app/administration/platform"));

        var failedWrites = await db.ActionExecutions.AsNoTracking().Where(e => e.Status == ExecutionStatuses.Failed && e.StartedAt > now.AddHours(-24))
            .GroupBy(e => e.PlanId).Select(g => new { PlanId = g.Key, n = g.Count() }).ToListAsync(ct);
        foreach (var f in failedWrites)
            list.Add(new($"writes_failed:{f.PlanId}", AlertSeverities.Warning, "Approved actions failed in another system",
                $"{f.n} call(s) to Jira, GitHub or Google Calendar failed in the last 24 hours. Fix the cause and retry the plan.", $"/app/action-center/{f.PlanId}"));

        var failedInvestigations = await db.Investigations.AsNoTracking().CountAsync(i => i.Status == InvestigationStatuses.Failed && i.CompletedAt > now.AddHours(-24), ct);
        if (failedInvestigations > 0)
            list.Add(new("investigations_failed", AlertSeverities.Warning, "Investigations failed",
                $"{failedInvestigations} investigation(s) failed in the last 24 hours.", "/app/investigations"));

        foreach (var w in Telemetry.Workers.All)
        {
            var status = w.Status(now);
            if (status is "stalled" or "failing")
                list.Add(new($"worker:{w.Key}", AlertSeverities.Critical, $"Background worker {status}: {w.Label}",
                    status == "failing" ? $"{w.ConsecutiveFailures} consecutive failures. Last error: {w.LastError}" : $"No report since {(w.LastSuccessAt ?? w.LastFailureAt ?? w.StartedAt):u}.",
                    "/app/administration/platform"));
        }
        return list;
    }

    /// <summary>Raises new alerts (notifying admins once), refreshes ongoing ones and resolves those whose condition cleared.</summary>
    public static async Task<List<Condition>> EvaluateAsync(IServiceProvider sp, Guid org, OperationsOptions options, CancellationToken ct)
    {
        var db = sp.GetRequiredService<PrudenceDbContext>();
        var now = DateTimeOffset.UtcNow;
        var conditions = await ConditionsAsync(db, options, ct);
        var open = await db.OperationalAlerts.Where(a => a.ResolvedAt == null).ToDictionaryAsync(a => a.Key, ct);
        var raised = new List<OperationalAlert>();
        foreach (var c in conditions)
        {
            if (open.TryGetValue(c.Key, out var a))
            {
                a.LastSeenAt = now; a.Occurrences++; a.Detail = c.Detail; a.Severity = c.Severity; a.Title = c.Title;
                continue;
            }
            var alert = new OperationalAlert(org, c.Key, c.Severity, c.Title, c.Detail, c.Link, now);
            db.OperationalAlerts.Add(alert);
            raised.Add(alert);
            Telemetry.Alerts.Add(1, new KeyValuePair<string, object?>("kind", c.Key.Split(':')[0]));
        }
        var active = conditions.Select(c => c.Key).ToHashSet();
        foreach (var a in open.Values.Where(a => !active.Contains(a.Key))) a.ResolvedAt = now;

        if (raised.Count > 0)
        {
            var notify = sp.GetRequiredService<NotificationPublisher>();
            var admins = await db.Memberships.AsNoTracking().Select(m => new { m.UserId, m.Role }).ToListAsync(ct);
            foreach (var m in admins.Where(m => Permissions.Has(m.Role, Permissions.AuditRead)))
                foreach (var a in raised)
                    notify.Stage(m.UserId, a.Severity == AlertSeverities.Critical ? Severity.Critical : Severity.Warning, "operations", a.Title, a.Detail, a.Link);
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
        }
        else await db.SaveChangesAsync(ct);
        return conditions;
    }
}
