using Prudence.Api.Observability;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Domain.Integrations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Integrations;

/// <summary>
/// Periodically re-checks connected and failing integrations so expired tokens, revoked access and provider outages
/// surface on their own. Health transitions notify everyone who can manage integrations and are audited as system actions.
/// </summary>
public sealed class IntegrationHealthMonitor(IServiceScopeFactory scopes, IConfiguration config, ILogger<IntegrationHealthMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Connectors:HealthCheckMinutes", 30)));
        if (!config.GetValue("Connectors:HealthMonitorEnabled", true)) return;
        Telemetry.Workers.Register("integration-health", "Integration health monitor", TimeSpan.FromMinutes(Math.Min(5, interval.TotalMinutes)) + TimeSpan.FromMinutes(1));
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Min(5, interval.TotalMinutes)));
        do
        {
            try { Telemetry.Workers.Busy("integration-health"); await RunOnceAsync(interval, stoppingToken); Telemetry.Workers.Ok("integration-health"); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Telemetry.Workers.Fail("integration-health", ex); log.LogError(ex, "Integration health sweep failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> RunOnceAsync(TimeSpan interval, CancellationToken ct)
    {
        List<(Guid Org, Guid Id)> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var cutoff = DateTimeOffset.UtcNow - interval;
            // Cross-tenant read of ids only; each check then runs inside its own tenant-scoped unit of work.
            due = (await db.IntegrationInstallations.IgnoreQueryFilters()
                .Where(i => (i.Status == InstallationStatus.Connected || i.Status == InstallationStatus.Error)
                            && i.EncryptedCredentials != null && (i.LastCheckedAt == null || i.LastCheckedAt < cutoff))
                .OrderBy(i => i.LastCheckedAt).Take(200)
                .Select(i => new { i.OrganizationId, i.Id }).ToListAsync(ct))
                .Select(x => (x.OrganizationId, x.Id)).ToList();
        }

        foreach (var (org, id) in due)
        {
            using var scope = scopes.CreateScope();
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = org;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var svc = scope.ServiceProvider.GetRequiredService<IntegrationService>();
            var notify = scope.ServiceProvider.GetRequiredService<NotificationPublisher>();
            var audit = scope.ServiceProvider.GetRequiredService<AuditWriter>();

            var installation = await db.IntegrationInstallations.SingleOrDefaultAsync(i => i.Id == id, ct);
            if (installation is null || installation.Status is InstallationStatus.Disabled) continue;
            var before = installation.Status;
            var (check, changed) = await svc.CheckAsync(installation, ct);
            if (changed)
            {
                audit.Record("integration.health_changed", "integration", installation.Id.ToString(),
                    $"{installation.DisplayName}: {IntegrationService.StatusName(before)} → {IntegrationService.StatusName(installation.Status)}. {check.Message}");
                await IntegrationEndpoints.StageHealthChangeAsync(db, notify, installation, before, check, ct);
            }
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            if (changed) log.LogInformation("Integration {Installation} health changed from {Before} to {After}", id, before, installation.Status);
        }
        return due.Count;
    }
}
