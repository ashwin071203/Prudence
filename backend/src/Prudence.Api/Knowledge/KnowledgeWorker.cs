using Prudence.Api.Observability;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Knowledge;

/// <summary>Wakes the knowledge worker when a sync finishes or someone requests reprocessing.</summary>
public sealed class KnowledgeSignal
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

/// <summary>
/// Normalizes new and changed raw records into the graph and memory, per organization, in small transactions. Each
/// organization is processed under a PostgreSQL advisory lock, so several API instances never work on the same tenant
/// at once. Also keeps the PRUDENCE directory in the graph and refreshes identity suggestions.
/// </summary>
public sealed class KnowledgeWorker(IServiceScopeFactory scopes, KnowledgeOptions options, KnowledgeSignal signal, IHubContext<LiveHub> hub, ILogger<KnowledgeWorker> log)
    : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, string> _directorySignatures = new();
    private const int MaxBatchesPerTurn = 25;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        await Task.Yield();
        try { await RequeueForPipelineAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Knowledge pipeline upgrade check failed"); }

        Telemetry.Workers.Register("knowledge", "Knowledge pipeline", options.PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Telemetry.Workers.Busy("knowledge");
                var worked = await RunOnceAsync(stoppingToken);
                Telemetry.Workers.Ok("knowledge");
                if (!worked) await signal.WaitAsync(options.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Telemetry.Workers.Fail("knowledge", ex);
                log.LogError(ex, "Knowledge worker iteration failed");
                try { await Task.Delay(options.PollInterval, stoppingToken); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Records normalized by an older pipeline are normalized again.</summary>
    public async Task RequeueForPipelineAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var n = await db.RawRecords.IgnoreQueryFilters()
            .Where(r => r.NormalizedPipeline < KnowledgePipeline.Version && r.NormalizedVersion != 0)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NormalizedVersion, 0), ct);
        if (n > 0) log.LogInformation("Knowledge pipeline v{Version}: {Count} record(s) queued for normalization", KnowledgePipeline.Version, n);
    }

    /// <summary>One pass over every organization with pending work. Returns whether anything was processed.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        List<Guid> orgs;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            // Cross-tenant read of ids only; the work itself runs inside each tenant's scope.
            orgs = await db.Organizations.Select(o => o.Id).ToListAsync(ct);
        }
        var worked = false;
        foreach (var org in orgs)
            worked |= await ProcessOrganizationAsync(org, ct);
        return worked;
    }

    public async Task<bool> ProcessOrganizationAsync(Guid orgId, CancellationToken ct)
    {
        var worked = false;
        var processed = 0;
        var merges = new List<(Guid, Guid)>();

        // Directory first, so members' addresses anchor e-mail resolution.
        using (var scope = Tenant(orgId))
        {
            var directory = scope.ServiceProvider.GetRequiredService<DirectorySync>();
            var signature = await directory.SignatureAsync(ct);
            if (!_directorySignatures.TryGetValue(orgId, out var last) || last != signature)
            {
                merges.AddRange(await directory.RunAsync(orgId, ct));
                _directorySignatures[orgId] = signature;
                worked = true;
            }
        }

        for (var i = 0; i < MaxBatchesPerTurn; i++)
        {
            using var scope = Tenant(orgId);
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            if (!await db.RawRecords.AnyAsync(r => r.NormalizedVersion != r.Version, ct)) break;
            var engine = scope.ServiceProvider.GetRequiredService<NormalizationEngine>();
            BatchResult? result = null;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var locked = await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(hashtext({0})) AS \"Value\"", $"knowledge:{orgId}").SingleAsync(ct);
                if (!locked) { result = null; return; }
                result = await engine.RunBatchAsync(options.BatchSize, ct);
                await tx.CommitAsync(ct);
            });
            if (result is null || result.Records == 0) break;
            processed += result.Records;
            merges.AddRange(result.EmailMerges);
            worked = true;
        }

        if (merges.Count > 0 || processed > 0)
        {
            using var scope = Tenant(orgId);
            var curator = scope.ServiceProvider.GetRequiredService<KnowledgeCurator>();
            foreach (var (from, to) in merges.Distinct())
                if (await curator.MergeAsync(from, to, ct))
                    log.LogInformation("Merged person {From} into {To}: same e-mail address", from, to);
            await curator.SuggestAsync(orgId, ct);
            scope.ServiceProvider.GetRequiredService<EmbeddingSignal>().Notify();
            scope.ServiceProvider.GetRequiredService<Agents.IntelligenceSignal>().GraphChanged();
            await hub.Clients.Group(LiveHub.OrgGroup(orgId)).SendAsync("knowledge", new { processed }, ct);
        }
        return worked;
    }

    private IServiceScope Tenant(Guid orgId)
    {
        var scope = scopes.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = orgId;
        actor.OverrideKind = "system";
        return scope;
    }
}
