using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Integrations;
using Prudence.Api.Notifications;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Integrations;
using Prudence.Domain.Notifications;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using DiscoveredResource = Prudence.Domain.Integrations.DiscoveredResource;

namespace Prudence.Api.Ingestion;

public sealed record IngestionOptions
{
    public bool WorkerEnabled { get; init; } = true;
    public int WorkerConcurrency { get; init; } = 2;
    public int MaxRecordsPerJob { get; init; } = 50_000;
    public int MaxRecordBytes { get; init; } = 1_000_000;
    public int BatchSize { get; init; } = 200;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Runs one sync job: reads every selected resource through the connector's <see cref="ISyncSource"/>, stores records
/// exactly as received in batches, archives previous versions, and commits a checkpoint only after the records that
/// precede it are stored. Runs inside a tenant-scoped unit of work set up by <see cref="SyncWorker"/>.
/// </summary>
public sealed partial class SyncEngine(
    PrudenceDbContext db,
    IntegrationService integrations,
    NotificationPublisher notify,
    AuditWriter audit,
    IHubContext<LiveHub> hub,
    IServiceScopeFactory scopes,
    IngestionOptions options,
    ILogger<SyncEngine> log)
{
    private sealed record Pending(SourceRecord Record, string Data, string Hash);

    public async Task RunAsync(Guid jobId, CancellationToken stoppingToken)
    {
        var job = await db.SyncJobs.SingleAsync(j => j.Id == jobId, stoppingToken);
        var installation = await db.IntegrationInstallations.SingleOrDefaultAsync(i => i.Id == job.InstallationId, stoppingToken);
        if (installation is null) return; // removed while queued; the job row went with it

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var watcher = WatchAsync(job.Id, job.OrganizationId, cancel);
        try
        {
            await ExecuteAsync(job, installation, cancel.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await FinishAsync(job, installation, SyncJobStatus.Failed,
                "Interrupted because the server stopped. The next run resumes from the last checkpoint.", CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(job, installation, SyncJobStatus.Cancelled, CancelMessage(job), CancellationToken.None);
        }
        catch (DbUpdateException ex) when (!InstallationExists(installation.Id))
        {
            log.LogInformation(ex, "Integration {Installation} was removed during sync job {Job}", installation.Id, job.Id);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Sync job {Job} failed unexpectedly", job.Id);
            db.ChangeTracker.Clear();
            job = await db.SyncJobs.SingleAsync(j => j.Id == jobId, CancellationToken.None);
            installation = await db.IntegrationInstallations.SingleAsync(i => i.Id == job.InstallationId, CancellationToken.None);
            await FinishAsync(job, installation, SyncJobStatus.Failed, "The sync stopped because of an internal error. It has been logged.", CancellationToken.None);
        }
        finally
        {
            await cancel.CancelAsync();
        }
    }

    private async Task ExecuteAsync(SyncJob job, IntegrationInstallation installation, CancellationToken ct)
    {
        if (installation.Status is InstallationStatus.Disabled or InstallationStatus.PendingAuthorization)
        {
            await FinishAsync(job, installation, SyncJobStatus.Failed,
                installation.Status == InstallationStatus.Disabled ? "The integration is disabled." : "The integration is not connected yet.", ct);
            return;
        }

        var connector = await integrations.ResolveAsync(installation, ct);
        if (connector is not ISyncSource source)
        {
            await FinishAsync(job, installation, SyncJobStatus.Failed, "This connector cannot synchronize records.", ct);
            return;
        }

        var resources = await db.DiscoveredResources.AsNoTracking()
            .Where(r => r.InstallationId == installation.Id && r.Selected && r.Present && r.Access != "unavailable")
            .OrderBy(r => r.Key).ToListAsync(ct);
        if (job.ResourceKeys.Count > 0) resources = resources.Where(r => job.ResourceKeys.Contains(r.Key)).ToList();
        resources = resources.Where(r => source.StreamsFor(r.Type).Count > 0).ToList();
        if (resources.Count == 0)
        {
            await FinishAsync(job, installation, SyncJobStatus.Failed, "No selected resource can be synchronized. Select resources on the Resources tab.", ct);
            return;
        }

        job.Begin(resources.Count);
        await db.SaveChangesAsync(ct);
        await PushAsync(job, installation, ct);

        var manifest = connector.Manifest;
        var mode = job.Mode == SyncModesKnown.FullRefresh || !manifest.Capabilities.Incremental ? SyncModesKnown.FullRefresh : SyncModesKnown.Incremental;
        string? authFailure = null;

        foreach (var resource in resources)
        {
            if (job.CapReached || authFailure is not null)
            {
                job.CompleteResource(new SyncResourceResult(resource.Key, resource.Name, "skipped", 0, 0, 0, 0,
                    authFailure is not null ? "Skipped: the provider rejected the credentials." : "Skipped: the per-run record limit was reached; the next run continues."));
                continue;
            }

            // Built per resource so OAuth access tokens are refreshed during long jobs.
            var (context, failure) = await integrations.ContextForAsync(installation, connector, ct);
            if (context is null)
            {
                authFailure = failure!.Message;
                job.CompleteResource(new SyncResourceResult(resource.Key, resource.Name, "failed", 0, 0, 0, 0, failure.Message));
                await RecordAuthFailureAsync(installation, failure, ct);
                continue;
            }

            var result = await SyncResourceAsync(job, installation, manifest, source, context, resource, mode, ct);
            job.CompleteResource(result);
            await db.SaveChangesAsync(ct);
            await PushAsync(job, installation, ct);

            if (result.Status == "failed" && result.Error is { } error && LastProviderStatus == CheckStatus.AuthFailed)
            {
                authFailure = error;
                await RecordAuthFailureAsync(installation, ConnectionCheck.Fail(CheckStatus.AuthFailed, error), ct);
            }
        }

        var failed = job.Results.Count(r => r.Status == "failed");
        var status = failed == resources.Count ? SyncJobStatus.Failed
            : failed > 0 || job.CapReached || job.Results.Any(r => r.Status == "skipped") ? SyncJobStatus.Partial
            : SyncJobStatus.Succeeded;
        var message = status switch
        {
            SyncJobStatus.Succeeded => $"Synchronized {Plural(resources.Count, "resource")}: {job.RecordsCreated:N0} new, {job.RecordsUpdated:N0} changed, {job.RecordsUnchanged:N0} unchanged.",
            SyncJobStatus.Failed => failed == 1 ? $"Failed: {job.Results.First(r => r.Status == "failed").Error}" : $"All {resources.Count} resources failed.",
            _ => job.CapReached
                ? $"Stopped at the limit of {options.MaxRecordsPerJob:N0} records per run. The next run continues from the last checkpoint."
                : $"{failed} of {resources.Count} resources failed; the others were synchronized.",
        };
        await FinishAsync(job, installation, status, message, ct);
    }

    private CheckStatus? LastProviderStatus { get; set; }

    private async Task<SyncResourceResult> SyncResourceAsync(SyncJob job, IntegrationInstallation installation, ConnectorManifest manifest,
        ISyncSource source, ConnectorContext context, DiscoveredResource resource, string mode, CancellationToken ct)
    {
        LastProviderStatus = null;
        var states = await db.SyncStates
            .Where(s => s.InstallationId == installation.Id && s.ResourceKey == resource.Key)
            .ToDictionaryAsync(s => s.StateKey, ct);
        var request = new SyncRequest(resource.Key, resource.Type, resource.ProviderId, mode,
            mode == SyncModesKnown.Incremental ? states.ToDictionary(s => s.Key, s => s.Value.Cursor) : new Dictionary<string, string>());

        var buffer = new List<Pending>();
        var pendingStates = new Dictionary<string, string>();
        var complete = new HashSet<string>();
        long read = 0, created = 0, updated = 0, deleted = 0;
        var capped = false;

        async Task Flush()
        {
            var counts = await StoreAsync(job, installation, manifest, resource.Key, buffer, ct);
            created += counts.Created;
            updated += counts.Updated;
            deleted += counts.Deleted;
            foreach (var (key, cursor) in pendingStates)
            {
                if (!states.TryGetValue(key, out var state))
                {
                    state = new SyncState(installation.OrganizationId, installation.Id, resource.Key, key);
                    db.SyncStates.Add(state);
                    states[key] = state;
                }
                state.Advance(cursor, job.Id);
            }
            job.Count(buffer.Count, counts.Created, counts.Updated, counts.Unchanged, counts.Deleted);
            await db.SaveChangesAsync(ct);
            DetachRecords();
            buffer.Clear();
            pendingStates.Clear();
            await PushAsync(job, installation, ct);
        }

        try
        {
            await foreach (var message in source.ReadAsync(context, request, ct).WithCancellation(ct))
            {
                switch (message)
                {
                    case RecordMessage { Record: var record }:
                        var data = Sanitize(record.Data.ToJsonString(RawJson));
                        if (Encoding.UTF8.GetByteCount(data) > options.MaxRecordBytes)
                        {
                            job.Warn($"{resource.Name}: a {record.Stream} record ({Truncate(record.ExternalId, 60)}) is larger than {options.MaxRecordBytes / 1_000_000.0:0.#} MB and was not stored.");
                            continue;
                        }
                        buffer.Add(new Pending(record, data, Hash(data)));
                        read++;
                        if (buffer.Count >= options.BatchSize) await Flush();
                        if (job.RecordsRead + buffer.Count >= options.MaxRecordsPerJob) { capped = true; job.MarkCapReached(); }
                        break;
                    case StateMessage state:
                        // A checkpoint is committed together with the records before it, never ahead of them.
                        pendingStates[state.Key] = state.Cursor;
                        await Flush();
                        break;
                    case CompleteMessage done:
                        complete.Add(done.Stream);
                        break;
                    case LogMessage { Level: "warn" or "error" } logMessage:
                        job.Warn($"{resource.Name}: {Truncate(logMessage.Message, 400)}");
                        break;
                    case LogMessage logMessage:
                        log.LogDebug("Connector {Connector} on {Resource}: {Message}", manifest.Key, resource.Key, logMessage.Message);
                        break;
                }
                if (capped) break;
            }
            if (buffer.Count > 0 || pendingStates.Count > 0) await Flush();

            if (!capped && mode == SyncModesKnown.FullRefresh && complete.Count > 0)
                deleted += await FlagMissingAsync(job, installation, manifest, resource.Key, complete, ct);

            return new SyncResourceResult(resource.Key, resource.Name, capped ? "partial" : "succeeded", read, created, updated, deleted,
                capped ? "Per-run record limit reached; the next run continues from the last checkpoint." : null);
        }
        catch (Exception ex) when (ex is ProviderException or ConnectorConfigurationException or OutboundBlockedException or HttpRequestException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Records stored before the failure stay, and so does the last checkpoint: the next run resumes there.
            db.ChangeTracker.Entries<RawRecord>().ToList().ForEach(e => e.State = EntityState.Detached);
            db.ChangeTracker.Entries<RawRecordVersion>().ToList().ForEach(e => e.State = EntityState.Detached);
            db.ChangeTracker.Entries<SyncState>().Where(e => e.State == EntityState.Added).ToList().ForEach(e => e.State = EntityState.Detached);
            LastProviderStatus = ex is ProviderException pe ? pe.Status : null;
            var reason = ex switch
            {
                ProviderException p => p.Message,
                ConnectorConfigurationException c => c.Message,
                OutboundBlockedException o => o.Message,
                OperationCanceledException => "The provider did not respond in time.",
                _ => "The provider could not be reached.",
            };
            log.LogWarning("Sync of {Resource} on installation {Installation} failed: {Reason}", resource.Key, installation.Id, reason);
            return new SyncResourceResult(resource.Key, resource.Name, "failed", read, created, updated, deleted, reason);
        }
    }

    private sealed record StoreCounts(long Created, long Updated, long Unchanged, long Deleted);

    private async Task<StoreCounts> StoreAsync(SyncJob job, IntegrationInstallation installation, ConnectorManifest manifest,
        string resourceKey, List<Pending> buffer, CancellationToken ct)
    {
        if (buffer.Count == 0) return new StoreCounts(0, 0, 0, 0);
        // The same record can appear twice in one batch (e.g. edited between pages): the later copy wins.
        var latest = new Dictionary<(string, string), Pending>();
        foreach (var p in buffer) latest[(p.Record.Stream, p.Record.ExternalId)] = p;

        var ids = latest.Keys.Select(k => k.Item2).Distinct().ToList();
        var streams = latest.Keys.Select(k => k.Item1).Distinct().ToList();
        var existing = (await db.RawRecords
                .Where(r => r.InstallationId == installation.Id && r.ResourceKey == resourceKey && streams.Contains(r.Stream) && ids.Contains(r.ExternalId))
                .ToListAsync(ct))
            .ToDictionary(r => (r.Stream, r.ExternalId));

        long created = 0, updated = 0, unchanged = 0, deleted = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var ((stream, externalId), p) in latest)
        {
            var isNew = !existing.TryGetValue((stream, externalId), out var record);
            if (record is null)
            {
                record = new RawRecord(installation.OrganizationId, installation.Id, resourceKey, Truncate(stream, 120), Truncate(externalId, 400));
                db.RawRecords.Add(record);
            }
            var wasDeleted = record.Deleted;
            var beforeVersion = record.Version;
            var previous = record.Apply(p.Data, p.Hash, TruncateOrNull(p.Record.Title, 500), TruncateOrNull(p.Record.SourceUrl, 2000),
                TruncateOrNull(p.Record.ProviderUpdatedAt, 64), p.Record.Deleted, manifest.Key, manifest.Version, job.Id,
                SearchText(p.Record.Title, p.Record.Data), now);
            if (previous is not null) db.RawRecordVersions.Add(previous);

            if (isNew) created++;
            else if (p.Record.Deleted && !wasDeleted) deleted++;
            else if (record.Version != beforeVersion) updated++;
            else unchanged++;
        }
        unchanged += buffer.Count - latest.Count;
        return new StoreCounts(created, updated, unchanged, deleted);
    }

    /// <summary>After a complete full read, records the provider no longer returned are flagged as deleted at the source.</summary>
    private async Task<long> FlagMissingAsync(SyncJob job, IntegrationInstallation installation, ConnectorManifest manifest,
        string resourceKey, IReadOnlySet<string> streams, CancellationToken ct)
    {
        long flagged = 0;
        var list = streams.ToList();
        while (true)
        {
            var stale = await db.RawRecords
                .Where(r => r.InstallationId == installation.Id && r.ResourceKey == resourceKey && list.Contains(r.Stream)
                            && !r.Deleted && r.LastJobId != job.Id)
                .OrderBy(r => r.Id).Take(500).ToListAsync(ct);
            if (stale.Count == 0) break;
            var now = DateTimeOffset.UtcNow;
            foreach (var r in stale)
            {
                var previous = r.Apply(r.Data, r.ContentHash, r.Title, r.SourceUrl, r.ProviderUpdatedAt, deleted: true,
                    manifest.Key, manifest.Version, job.Id, r.SearchText, now);
                if (previous is not null) db.RawRecordVersions.Add(previous);
            }
            flagged += stale.Count;
            job.Count(0, 0, 0, 0, stale.Count);
            await db.SaveChangesAsync(ct);
            DetachRecords();
        }
        return flagged;
    }

    private async Task RecordAuthFailureAsync(IntegrationInstallation installation, ConnectionCheck failure, CancellationToken ct)
    {
        var before = installation.Status;
        if (installation.RecordCheck(false, StatusName(failure.Status), failure.Message, null, null, null))
        {
            audit.Record("integration.health_changed", "integration", installation.Id.ToString(),
                $"{installation.DisplayName}: {IntegrationService.StatusName(before)} → {IntegrationService.StatusName(installation.Status)} during sync. {failure.Message}");
            await IntegrationEndpoints.StageHealthChangeAsync(db, notify, installation, before, failure, ct);
        }
        await db.SaveChangesAsync(ct);
        await notify.FlushAsync(ct);
    }

    private static string StatusName(CheckStatus status) =>
        System.Text.Json.JsonSerializer.Serialize(status).Trim('"');

    private async Task FinishAsync(SyncJob job, IntegrationInstallation installation, string status, string message, CancellationToken ct)
    {
        DetachRecords();
        job.Finish(status, message);
        Observability.Telemetry.SyncJobs.Add(1, new KeyValuePair<string, object?>("status", status), new KeyValuePair<string, object?>("connector", installation.ConnectorKey));
        Observability.Telemetry.RecordsIngested.Add(job.RecordsCreated + job.RecordsUpdated, new KeyValuePair<string, object?>("connector", installation.ConnectorKey));
        installation.RecordSync(status, job.FinishedAt!.Value, status is SyncJobStatus.Succeeded or SyncJobStatus.Partial);

        var recipient = job.Trigger == "manual" ? job.RequestedByUserId : installation.CreatedByUserId;
        if (recipient is { } userId && (status == SyncJobStatus.Failed || (status == SyncJobStatus.Partial && job.Trigger == "manual")))
            notify.Stage(userId, status == SyncJobStatus.Failed ? Severity.Warning : Severity.Info, "integrations",
                $"Sync {(status == SyncJobStatus.Failed ? "failed" : "partly completed")}: {installation.DisplayName}", message,
                $"/app/integrations/{installation.Id}?tab=sync");
        try
        {
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            await PushAsync(job, installation, ct);
        }
        catch (DbUpdateException) when (!InstallationExists(installation.Id)) { }
    }

    private bool InstallationExists(Guid id)
    {
        using var scope = scopes.CreateScope();
        var other = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        return other.IntegrationInstallations.IgnoreQueryFilters().Any(i => i.Id == id);
    }

    private void DetachRecords()
    {
        foreach (var e in db.ChangeTracker.Entries<RawRecord>().ToList()) e.State = EntityState.Detached;
        foreach (var e in db.ChangeTracker.Entries<RawRecordVersion>().ToList()) e.State = EntityState.Detached;
    }

    private Task PushAsync(SyncJob job, IntegrationInstallation installation, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.OrgGroup(job.OrganizationId)).SendAsync("sync", SyncDtos.Job(job, installation.DisplayName), ct);

    /// <summary>Polls for a cancellation request and keeps the heartbeat fresh while the provider is slow.</summary>
    private IDisposable WatchAsync(Guid jobId, Guid organizationId, CancellationTokenSource cancel)
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        _ = Task.Run(async () =>
        {
            try
            {
                var beats = 0;
                while (await timer.WaitForNextTickAsync(cancel.Token))
                {
                    using var scope = scopes.CreateScope();
                    scope.ServiceProvider.GetRequiredService<HttpCurrentActor>().OverrideOrganizationId = organizationId;
                    var other = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
                    if (await other.SyncJobs.AnyAsync(j => j.Id == jobId && j.CancelRequested, cancel.Token))
                    {
                        await cancel.CancelAsync();
                        return;
                    }
                    if (++beats % 10 == 0)
                        await other.SyncJobs.Where(j => j.Id == jobId && j.Status == SyncJobStatus.Running)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.HeartbeatAt, DateTimeOffset.UtcNow), cancel.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { log.LogWarning(ex, "Cancellation watcher for sync job {Job} stopped", jobId); }
        });
        return timer;
    }

    private static string CancelMessage(SyncJob job) =>
        $"Cancelled. {job.RecordsRead:N0} records were read before stopping; they are kept and the next run resumes from the last checkpoint.";

    // ---------- Helpers ----------

    /// <summary>Serializes provider JSON without HTML-escaping, so stored text matches what the provider sent.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions RawJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Hash(string data) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

    /// <summary>PostgreSQL jsonb cannot hold U+0000; it is replaced with U+FFFD (the only change ever made to provider data).</summary>
    public static string Sanitize(string json) => json.Contains("\\u0000") ? NulEscape().Replace(json, "\\uFFFD") : json;

    /// <summary>A \u0000 escape that is not itself escaped (preceded by an even number of backslashes).</summary>
    [GeneratedRegex(@"(?<=(?:^|[^\\])(?:\\\\)*)\\u0000")]
    private static partial Regex NulEscape();

    /// <summary>Lower-cased title plus leading string values, for search only. Never used as instructions.</summary>
    public static string SearchText(string? title, JsonObject data)
    {
        var sb = new StringBuilder(title ?? "");
        void Walk(JsonNode? node)
        {
            if (sb.Length >= 2000 || node is null) return;
            switch (node)
            {
                case JsonObject o: foreach (var (_, v) in o) Walk(v); break;
                case JsonArray a: foreach (var v in a) Walk(v); break;
                case JsonValue v when v.TryGetValue<string>(out var s) && s.Length is > 1 and < 500 && !s.StartsWith("http"):
                    sb.Append(' ').Append(s);
                    break;
            }
        }
        Walk(data);
        var text = sb.ToString().ToLowerInvariant();
        return text.Length > 2000 ? text[..2000] : text;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
    private static string? TruncateOrNull(string? value, int max) => value is null ? null : Truncate(value, max);
    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";
}
