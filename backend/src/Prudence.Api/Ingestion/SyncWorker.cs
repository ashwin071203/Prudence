using Prudence.Api.Observability;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Prudence.Api.Common;
using Prudence.Api.Integrations;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Integrations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Ingestion;

/// <summary>Wakes the worker as soon as a job is queued instead of waiting for the next poll.</summary>
public sealed class SyncSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    public void Notify() => _channel.Writer.TryWrite(true);
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await _channel.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

public enum EnqueueError { None, NotFound, NotSyncable, NotConnected, NothingSelected, AlreadyActive, UnknownResource, Demo }

/// <summary>Creates sync jobs. The database guarantees at most one queued or running job per installation.</summary>
public static class SyncQueue
{
    public static async Task<(SyncJob? Job, EnqueueError Error, string? Detail)> EnqueueAsync(PrudenceDbContext db, IntegrationService integrations,
        IntegrationInstallation installation, string mode, string trigger, Guid? userId, IReadOnlyCollection<string>? resourceKeys, CancellationToken ct)
    {
        if (installation.IsDemo) return (null, EnqueueError.Demo, IntegrationService.DemoNotAvailable);
        var connector = await integrations.ResolveAsync(installation, ct);
        if (connector is not ISyncSource source) return (null, EnqueueError.NotSyncable, "This connector cannot synchronize records.");
        if (installation.Status is InstallationStatus.Disabled) return (null, EnqueueError.NotConnected, "Enable the integration before syncing it.");
        if (installation.Status is InstallationStatus.PendingAuthorization) return (null, EnqueueError.NotConnected, "Finish connecting the integration before syncing it.");

        var selected = await db.DiscoveredResources.AsNoTracking()
            .Where(r => r.InstallationId == installation.Id && r.Selected && r.Present && r.Access != "unavailable")
            .Select(r => new { r.Key, r.Type }).ToListAsync(ct);
        var syncable = selected.Where(r => source.StreamsFor(r.Type).Count > 0).Select(r => r.Key).ToHashSet();
        if (resourceKeys is { Count: > 0 })
        {
            var unknown = resourceKeys.FirstOrDefault(k => !syncable.Contains(k));
            if (unknown is not null) return (null, EnqueueError.UnknownResource, $"'{unknown}' is not a selected, syncable resource.");
        }
        if (syncable.Count == 0)
            return (null, EnqueueError.NothingSelected, selected.Count == 0
                ? "Select at least one resource on the Resources tab first."
                : "None of the selected resources can be synchronized by this connector.");

        if (await db.SyncJobs.AnyAsync(j => j.InstallationId == installation.Id && SyncJobStatus.Active.Contains(j.Status), ct))
            return (null, EnqueueError.AlreadyActive, "A sync is already queued or running for this integration.");

        var job = new SyncJob(installation.OrganizationId, installation.Id, mode, trigger, userId, resourceKeys);
        db.SyncJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(job).State = EntityState.Detached;
            return (null, EnqueueError.AlreadyActive, "A sync is already queued or running for this integration.");
        }
        return (job, EnqueueError.None, null);
    }
}

/// <summary>
/// Claims queued jobs with <c>FOR UPDATE SKIP LOCKED</c> (safe with several API instances), runs them, recovers jobs
/// orphaned by a crash or restart, and queues scheduled syncs.
/// </summary>
public sealed class SyncWorker(IServiceScopeFactory scopes, IngestionOptions options, SyncSignal signal, ILogger<SyncWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        await Task.Yield();
        try { await RecoverAsync(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Sync recovery failed"); }

        Telemetry.Workers.Register("sync", "Sync runner", options.PollInterval);
        Telemetry.Workers.Register("sync-scheduler", "Sync scheduler", TimeSpan.FromMinutes(1));
        var loops = Enumerable.Range(0, Math.Clamp(options.WorkerConcurrency, 1, 8)).Select(_ => RunLoopAsync(stoppingToken)).ToList();
        loops.Add(ScheduleLoopAsync(stoppingToken));
        await Task.WhenAll(loops);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Telemetry.Workers.Busy("sync");
                var ran = await RunNextAsync(ct);
                Telemetry.Workers.Ok("sync");
                if (!ran) await signal.WaitAsync(options.PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Telemetry.Workers.Fail("sync", ex);
                log.LogError(ex, "Sync worker iteration failed");
                try { await Task.Delay(options.PollInterval, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ScheduleLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    Telemetry.Workers.Busy("sync-scheduler");
                    await RecoverAsync(options.StaleAfter, ct);
                    if (await EnqueueDueAsync(ct) > 0) signal.Notify();
                    Telemetry.Workers.Ok("sync-scheduler");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { Telemetry.Workers.Fail("sync-scheduler", ex); log.LogError(ex, "Sync scheduler iteration failed"); }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Claims and runs the oldest queued job. Returns false when the queue is empty.</summary>
    public async Task<bool> RunNextAsync(CancellationToken ct)
    {
        Guid jobId, orgId;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var conn = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sync_jobs SET status = 'running', started_at = now(), heartbeat_at = now()
                WHERE id = (SELECT id FROM sync_jobs WHERE status = 'queued' ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1)
                RETURNING id, organization_id
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return false;
            jobId = reader.GetGuid(0);
            orgId = reader.GetGuid(1);
        }

        using (var scope = scopes.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = orgId;
            actor.OverrideKind = "system";
            var engine = scope.ServiceProvider.GetRequiredService<SyncEngine>();
            log.LogInformation("Running sync job {Job}", jobId);
            await engine.RunAsync(jobId, ct);
            // New and changed records are normalized into the graph and memory next.
            scope.ServiceProvider.GetService<Knowledge.KnowledgeSignal>()?.Notify();
            scope.ServiceProvider.GetService<Agents.IntelligenceSignal>()?.GraphChanged();
            scope.ServiceProvider.GetService<Predictions.PredictionSignal>()?.DataChanged();
        }
        return true;
    }

    /// <summary>Marks running jobs whose heartbeat stopped as failed; their checkpoints stay, so the next run resumes.</summary>
    public async Task<int> RecoverAsync(TimeSpan staleAfter, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var cutoff = DateTimeOffset.UtcNow - staleAfter;
        return await db.SyncJobs.IgnoreQueryFilters()
            .Where(j => j.Status == SyncJobStatus.Running && (j.HeartbeatAt == null || j.HeartbeatAt < cutoff))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, SyncJobStatus.Failed)
                .SetProperty(j => j.FinishedAt, DateTimeOffset.UtcNow)
                .SetProperty(j => j.Message, "Interrupted: the server restarted or stopped responding. The next run resumes from the last checkpoint."), ct);
    }

    /// <summary>Queues a job for every connected installation whose schedule is due.</summary>
    public async Task<int> EnqueueDueAsync(CancellationToken ct)
    {
        List<(Guid Org, Guid Id)> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var now = DateTimeOffset.UtcNow;
            // Cross-tenant read of ids only; each job is then created inside its own tenant-scoped unit of work.
            var candidates = await db.IntegrationInstallations.IgnoreQueryFilters()
                .Where(i => i.SyncIntervalMinutes != null && i.Status == InstallationStatus.Connected)
                .Select(i => new { i.OrganizationId, i.Id, i.SyncIntervalMinutes, i.LastSyncAt, i.CreatedAt })
                .ToListAsync(ct);
            due = candidates
                .Where(c => (c.LastSyncAt ?? DateTimeOffset.MinValue).AddMinutes(c.SyncIntervalMinutes!.Value) <= now)
                .Select(c => (c.OrganizationId, c.Id)).ToList();
        }

        var queued = 0;
        foreach (var (org, id) in due)
        {
            using var scope = scopes.CreateScope();
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = org;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var integrations = scope.ServiceProvider.GetRequiredService<IntegrationService>();
            var installation = await db.IntegrationInstallations.SingleOrDefaultAsync(i => i.Id == id, ct);
            if (installation is null) continue;
            var (job, _, _) = await SyncQueue.EnqueueAsync(db, integrations, installation, SyncModesKnown.Incremental, "schedule", null, null, ct);
            if (job is not null) queued++;
        }
        return queued;
    }
}
