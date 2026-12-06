using Prudence.Api.Observability;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Notifications;
using Prudence.Api.Common;
using Prudence.Api.Intelligence;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Knowledge;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Agents;

/// <summary>Wakes event detection after the graph changed, and the investigation loop after one was queued.</summary>
public sealed class IntelligenceSignal
{
    private readonly Channel<bool> _events = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<bool> _investigations = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    public void GraphChanged() => _events.Writer.TryWrite(true);
    public void InvestigationQueued() => _investigations.Writer.TryWrite(true);
    public Task WaitForEventsAsync(TimeSpan timeout, CancellationToken ct) => WaitAsync(_events, timeout, ct);
    public Task WaitForInvestigationsAsync(TimeSpan timeout, CancellationToken ct) => WaitAsync(_investigations, timeout, ct);

    private static async Task WaitAsync(Channel<bool> c, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await c.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

public sealed class InvestigationRequestException(string message) : Exception(message);

/// <summary>Creates investigations with the same rules whoever asks: validation, the no-individuals policy and duplicate prevention.</summary>
public sealed class InvestigationService(PrudenceDbContext db, AuditWriter audit, IntelligenceSignal signal)
{
    public sealed record Created(Investigation Investigation, bool Duplicate);

    public async Task<Created> CreateAsync(Guid orgId, string trigger, string? question, Guid? subjectId, Guid? eventId, Guid? scheduleId, Guid? requestedBy, CancellationToken ct)
    {
        KnowledgeEntity? subject = null;
        if (subjectId is { } sid)
        {
            subject = await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == sid && e.MergedIntoId == null, ct)
                ?? throw new InvestigationRequestException("That entity does not exist.");
            if (subject.Kind == Prudence.Connectors.Normalization.EntityKinds.Person)
                throw new InvestigationRequestException("PRUDENCE does not investigate individual people. Investigate the work, team or project instead.");
        }
        BusinessEvent? ev = null;
        if (eventId is { } eid)
        {
            ev = await db.BusinessEvents.SingleOrDefaultAsync(e => e.Id == eid, ct) ?? throw new InvestigationRequestException("That event does not exist.");
            subject ??= ev.SubjectId is { } es ? await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == es, ct) : null;
        }
        if (subject is null && ev is null && string.IsNullOrWhiteSpace(question) && trigger != "recurring")
            throw new InvestigationRequestException("Ask a question or choose what to investigate.");

        var normalizedQuestion = question?.Trim().ToLowerInvariant();
        var dedup = ev is not null ? $"event:{ev.Id}" : subject is not null ? $"subject:{subject.Id}:{normalizedQuestion}" : trigger == "recurring" ? $"schedule:{scheduleId}" : $"question:{normalizedQuestion}";
        if (dedup.Length > 200) dedup = dedup[..200];
        // Duplicate prevention: the same subject, event or question already being worked on is returned instead.
        var active = await db.Investigations.Where(i => i.DedupKey == dedup && (i.Status == InvestigationStatuses.Queued || i.Status == InvestigationStatuses.Running))
            .OrderByDescending(i => i.CreatedAt).FirstOrDefaultAsync(ct);
        if (active is not null) return new(active, true);

        var title = ev is not null ? $"Why: {ev.Title}" : subject is not null ? (question is null ? $"Investigate {subject.Title}" : $"{subject.Title}: {question.Trim()}")
            : trigger == "recurring" ? $"Organizational review · {DateTimeOffset.UtcNow:yyyy-MM-dd}" : question!.Trim();
        var inv = new Investigation(orgId, title, trigger, DateTimeOffset.UtcNow)
        {
            Question = string.IsNullOrWhiteSpace(question) ? null : question.Trim(), SubjectId = subject?.Id, EventId = ev?.Id, ScheduleId = scheduleId,
            DedupKey = dedup, RequestedByUserId = requestedBy, Phase = "Waiting for an agent",
        };
        db.Investigations.Add(inv);
        ev?.LinkInvestigation(inv.Id);
        audit.Record("investigation.started", "investigation", inv.Id.ToString(), $"Started ({trigger}): {inv.Title}");
        await db.SaveChangesAsync(ct);
        signal.InvestigationQueued();
        return new(inv, false);
    }
}

/// <summary>
/// Background work for Milestone 5: runs event detection per organization (after graph changes and on an interval),
/// starts automatic and scheduled investigations, and executes queued investigations one at a time per instance —
/// the local model is CPU-bound, so investigations are serialized rather than run in parallel.
/// </summary>
public sealed class IntelligenceWorker(IServiceScopeFactory scopes, AgentOptions options, IntelligenceSignal signal, ILogger<IntelligenceWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        await Task.Yield();
        await RecoverAsync(stoppingToken);
        await Task.WhenAll(Loop("events", RunEventsOnceAsync, t => signal.WaitForEventsAsync(options.EventInterval, t), stoppingToken),
                           Loop("investigations", RunInvestigationOnceAsync, t => signal.WaitForInvestigationsAsync(options.PollInterval, t), stoppingToken));
    }

    private async Task Loop(string name, Func<CancellationToken, Task<bool>> once, Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        var key = $"intelligence-{name}";
        Telemetry.Workers.Register(key, name == "events" ? "Event detection" : "Investigation runner", name == "events" ? options.EventInterval : options.PollInterval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Telemetry.Workers.Busy(key);
                var worked = await once(ct);
                Telemetry.Workers.Ok(key);
                if (!worked) await wait(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Telemetry.Workers.Fail(key, ex);
                log.LogError(ex, "Intelligence {Loop} iteration failed", name);
                try { await Task.Delay(options.PollInterval, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Investigations left running by a crash or restart are queued again.</summary>
    private async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var n = await db.Investigations.IgnoreQueryFilters().Where(i => i.Status == InvestigationStatuses.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InvestigationStatuses.Queued).SetProperty(i => i.Phase, "Restarted after an interruption"), ct);
        if (n > 0) log.LogInformation("Requeued {Count} interrupted investigation(s)", n);
    }

    public async Task<bool> RunEventsOnceAsync(CancellationToken ct)
    {
        List<Guid> orgs;
        using (var scope = scopes.CreateScope())
            orgs = await scope.ServiceProvider.GetRequiredService<PrudenceDbContext>().Organizations.Select(o => o.Id).ToListAsync(ct);
        foreach (var org in orgs) await ProcessEventsAsync(org, ct);
        await RunSchedulesAsync(ct);
        return false;
    }

    public async Task ProcessEventsAsync(Guid orgId, CancellationToken ct)
    {
        using var scope = Tenant(orgId);
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var engine = scope.ServiceProvider.GetRequiredService<EventEngine>();
        EventEngine.PassResult? result = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var locked = await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(hashtext({0})) AS \"Value\"", $"events:{orgId}").SingleAsync(ct);
            if (!locked) return;
            result = await engine.RunAsync(orgId, DateTimeOffset.UtcNow, ct);
            await tx.CommitAsync(ct);
        });
        if (result is null) return;
        // Tell open event views to refresh. Counts only, no content.
        if (result.Created + result.Cleared + result.NewOrRaised.Count + result.Escalated > 0)
            await scope.ServiceProvider.GetRequiredService<IHubContext<LiveHub>>().Clients.Group(LiveHub.OrgGroup(orgId))
                .SendAsync("events", new { created = result.Created, cleared = result.Cleared, raised = result.NewOrRaised.Count }, ct);
        if (result.NewOrRaised.Count == 0) return;

        // Automatic investigations for rules that ask for them, at or above their severity.
        var rules = await engine.RulesAsync(ct);
        var service = scope.ServiceProvider.GetRequiredService<InvestigationService>();
        foreach (var ev in result.NewOrRaised.Where(e => e.InvestigationId is null))
        {
            var rule = rules.FirstOrDefault(r => r.Definition.Key == ev.RuleKey);
            if (rule is null || !rule.AutoInvestigate || EventSeverities.Rank(ev.Severity) < EventSeverities.Rank(rule.AutoInvestigateSeverity)) continue;
            if (ev.SubjectId is null && ev.RuleKey == EventRules.SyncFailing) continue;
            try { await service.CreateAsync(orgId, "event", null, null, ev.Id, null, null, ct); }
            catch (InvestigationRequestException ex) { log.LogInformation("Automatic investigation skipped: {Reason}", ex.Message); }
        }
    }

    private async Task RunSchedulesAsync(CancellationToken ct)
    {
        List<(Guid Id, Guid Org)> due;
        using (var scope = scopes.CreateScope())
            due = (await scope.ServiceProvider.GetRequiredService<PrudenceDbContext>().InvestigationSchedules.IgnoreQueryFilters()
                .Where(s => s.Enabled && s.NextRunAt <= DateTimeOffset.UtcNow).Select(s => new { s.Id, s.OrganizationId }).ToListAsync(ct))
                .Select(x => (x.Id, x.OrganizationId)).ToList();
        foreach (var (id, org) in due)
        {
            using var scope = Tenant(org);
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var schedule = await db.InvestigationSchedules.SingleAsync(s => s.Id == id, ct);
            var created = await scope.ServiceProvider.GetRequiredService<InvestigationService>().CreateAsync(org, "recurring", null, null, null, schedule.Id, schedule.CreatedByUserId, ct);
            schedule.LastRunAt = DateTimeOffset.UtcNow;
            schedule.LastInvestigationId = created.Investigation.Id;
            schedule.NextRunAt = Next(schedule.Interval, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(ct);
        }
    }

    public static DateTimeOffset Next(string interval, DateTimeOffset from) => interval == "daily" ? from.AddDays(1) : from.AddDays(7);

    public async Task<bool> RunInvestigationOnceAsync(CancellationToken ct)
    {
        Guid id, org;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            // Claim one queued investigation across instances without double work.
            var claimed = await db.Database.SqlQueryRaw<ClaimRow>("""
                UPDATE investigations SET status = 'running'
                WHERE id = (SELECT id FROM investigations WHERE status = 'queued' ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED)
                RETURNING id, organization_id
                """).ToListAsync(ct);
            if (claimed.Count == 0) return false;
            (id, org) = (claimed[0].Id, claimed[0].OrganizationId);
        }
        using (var scope = Tenant(org))
            await scope.ServiceProvider.GetRequiredService<InvestigationRunner>().RunAsync(id, ct);
        return true;
    }

    private sealed record ClaimRow(Guid Id, Guid OrganizationId);

    private IServiceScope Tenant(Guid orgId)
    {
        var scope = scopes.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = orgId;
        actor.OverrideKind = "system";
        return scope;
    }
}
