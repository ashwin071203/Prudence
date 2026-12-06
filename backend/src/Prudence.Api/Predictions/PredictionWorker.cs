using Prudence.Api.Observability;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Predictions;

/// <summary>Runs the prediction engine for one organization at a time, across instances.</summary>
public sealed class PredictionRunner(PrudenceDbContext db, PredictionEngine engine)
{
    /// <summary>Null when another run for this organization holds the lock.</summary>
    public async Task<PredictionEngine.RunResult?> RunAsync(Guid orgId, bool forceTrain, Guid? userId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var locked = await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(hashtext({0})) AS \"Value\"", $"predictions:{orgId}").SingleAsync(ct);
            if (!locked) return null;
            try { return await engine.RunAsync(orgId, forceTrain, userId, ct); }
            finally { await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(hashtext({0}))", [$"predictions:{orgId}"], CancellationToken.None); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}

public sealed class PredictionSignal
{
    private readonly Channel<bool> _c = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    public void DataChanged() => _c.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await _c.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

/// <summary>Periodically retrains (when there is enough new data), scores open work, forecasts and resolves outcomes.</summary>
public sealed class PredictionWorker(IServiceScopeFactory scopes, PredictionOptions options, PredictionSignal signal, ILogger<PredictionWorker> log) : BackgroundService
{
    // After a sync, wait a little so bursts of syncs cause one run.
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        await Task.Yield();
        Telemetry.Workers.Register("predictions", "Prediction worker", options.Interval);
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Telemetry.Workers.Busy("predictions"); await RunOnceAsync(stoppingToken); Telemetry.Workers.Ok("predictions"); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Telemetry.Workers.Fail("predictions", ex); log.LogError(ex, "Prediction run failed"); }
            await signal.WaitAsync(options.Interval, stoppingToken);
            try { await Task.Delay(Settle, stoppingToken); } catch (OperationCanceledException) { return; }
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
                var r = await scope.ServiceProvider.GetRequiredService<PredictionRunner>().RunAsync(org, false, null, ct);
                if (r is null || r.Trained.Count + r.Scored + r.Resolved + r.Forecasts == 0) continue;
                log.LogInformation("Predictions for {Org}: trained [{Trained}], {Scored} scored, {Resolved} resolved, {Forecasts} forecast points",
                    org, string.Join(", ", r.Trained), r.Scored, r.Resolved, r.Forecasts);
                await scope.ServiceProvider.GetRequiredService<IHubContext<LiveHub>>().Clients.Group(LiveHub.OrgGroup(org))
                    .SendAsync("predictions", new { scored = r.Scored, resolved = r.Resolved, trained = r.Trained.Count }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Predictions failed for {Org}", org); }
        }
    }
}
