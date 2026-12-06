using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Audit;
using Prudence.Api.Common;
using Prudence.Api.Integrations;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Ingestion;

public static class SyncDtos
{
    public sealed record RecordCounts(long Read, long Created, long Updated, long Unchanged, long Deleted);

    public sealed record JobDto(Guid Id, Guid InstallationId, string? InstallationName, string Status, string Mode, string Trigger,
        string? RequestedBy, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long? DurationMs,
        int ResourcesTotal, int ResourcesDone, int ResourcesFailed, RecordCounts Records, bool CapReached, bool CancelRequested,
        string? Message, IReadOnlyList<string> Warnings, IReadOnlyList<SyncResourceResult> Results);

    public static JobDto Job(SyncJob j, string? installationName, string? requestedBy = null) => new(
        j.Id, j.InstallationId, installationName, j.Status, j.Mode, j.Trigger, requestedBy, j.CreatedAt, j.StartedAt, j.FinishedAt,
        j.StartedAt is { } s ? (long)((j.FinishedAt ?? DateTimeOffset.UtcNow) - s).TotalMilliseconds : null,
        j.ResourcesTotal, j.ResourcesDone, j.ResourcesFailed,
        new RecordCounts(j.RecordsRead, j.RecordsCreated, j.RecordsUpdated, j.RecordsUnchanged, j.RecordsDeleted),
        j.CapReached, j.CancelRequested, j.Message, j.Warnings, j.Results);
}

public static class SyncEndpoints
{
    public static readonly int[] AllowedIntervals = [15, 60, 360, 1440];

    public sealed record SyncRequestBody(string? Mode, List<string>? ResourceKeys);
    public sealed record ScheduleBody(int? IntervalMinutes);

    public sealed record StreamCount(string Stream, long Records, long Deleted, DateTimeOffset? LastRetrievedAt);
    public sealed record CheckpointDto(string Key, string Cursor, DateTimeOffset UpdatedAt);
    public sealed record SyncResourceDto(string Key, string Name, string Type, IReadOnlyList<string> Streams, IReadOnlyList<StreamCount> Counts, IReadOnlyList<CheckpointDto> Checkpoints);
    public sealed record SyncOverview(bool Syncable, bool Incremental, int? IntervalMinutes, IReadOnlyList<int> AllowedIntervals,
        DateTimeOffset? LastSyncAt, string? LastStatus, DateTimeOffset? LastSuccessAt, SyncDtos.JobDto? ActiveJob,
        IReadOnlyList<SyncDtos.JobDto> RecentJobs, IReadOnlyList<SyncResourceDto> Resources, long Records, long Deleted, long Versions, string? Note);

    public static void MapSync(this WebApplication app)
    {
        var g = app.MapGroup("/api").RequireAuthorization().WithTags("Sync");

        g.MapGet("/integrations/{id:guid}/sync", async (Guid id, PrudenceDbContext db, IntegrationService svc, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            var connector = await svc.ResolveAsync(i, ct);
            var source = connector as ISyncSource;

            var jobs = await db.SyncJobs.Where(j => j.InstallationId == id).OrderByDescending(j => j.CreatedAt).Take(15).ToListAsync(ct);
            var names = await AuditEndpoints.ActorNames(db, jobs.Select(j => j.RequestedByUserId), ct);
            var dtos = jobs.Select(j => SyncDtos.Job(j, i.DisplayName, j.RequestedByUserId is { } u ? names.GetValueOrDefault(u) : null)).ToList();

            var selected = await db.DiscoveredResources.Where(r => r.InstallationId == id && r.Selected && r.Present)
                .OrderBy(r => r.Name).Take(500).ToListAsync(ct);
            var counts = await db.RawRecords.Where(r => r.InstallationId == id)
                .GroupBy(r => new { r.ResourceKey, r.Stream })
                .Select(x => new { x.Key.ResourceKey, x.Key.Stream, Records = x.LongCount(), Deleted = x.LongCount(r => r.Deleted), Last = x.Max(r => r.RetrievedAt) })
                .ToListAsync(ct);
            var states = await db.SyncStates.Where(s => s.InstallationId == id).ToListAsync(ct);
            var versions = await db.RawRecordVersions.Join(db.RawRecords.Where(r => r.InstallationId == id), v => v.RecordId, r => r.Id, (v, _) => v.Id).LongCountAsync(ct);

            var resources = selected.Select(r => new SyncResourceDto(r.Key, r.Name, r.Type, source?.StreamsFor(r.Type) ?? [],
                counts.Where(c => c.ResourceKey == r.Key).Select(c => new StreamCount(c.Stream, c.Records, c.Deleted, c.Last)).OrderBy(c => c.Stream).ToList(),
                states.Where(s => s.ResourceKey == r.Key).Select(s => new CheckpointDto(s.StateKey, s.Cursor, s.UpdatedAt)).OrderBy(s => s.Key).ToList())).ToList();

            string? note = source is null ? "This connector describes tools and resources but does not hold records to synchronize."
                : resources.Count == 0 ? "No resources are selected. Choose what to synchronize on the Resources tab."
                : resources.All(r => r.Streams.Count == 0) ? "None of the selected resources hold records (for example organizations or folders). Select repositories, projects, channels, pages or calendars."
                : null;

            return Results.Ok(new SyncOverview(source is not null, connector?.Manifest.Capabilities.Incremental == true, i.SyncIntervalMinutes, AllowedIntervals,
                i.LastSyncAt, i.LastSyncStatus, i.LastSyncSucceededAt,
                dtos.FirstOrDefault(j => SyncJobStatus.Active.Contains(j.Status)), dtos, resources,
                counts.Sum(c => c.Records), counts.Sum(c => c.Deleted), versions, note));
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapPost("/integrations/{id:guid}/sync", async (Guid id, SyncRequestBody? body, PrudenceDbContext db, IntegrationService svc,
            ICurrentActor actor, AuditWriter audit, SyncSignal signal, CancellationToken ct) =>
        {
            var mode = body?.Mode ?? SyncModesKnown.Incremental;
            if (mode is not (SyncModesKnown.Incremental or SyncModesKnown.FullRefresh))
                return new Validator().Must(false, "mode", "Mode must be incremental or full_refresh.").Problem();
            if (body?.ResourceKeys is { Count: > 200 })
                return new Validator().Must(false, "resourceKeys", "Choose at most 200 resources per run.").Problem();

            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            var (job, error, detail) = await SyncQueue.EnqueueAsync(db, svc, i, mode, "manual", actor.UserId, body?.ResourceKeys, ct);
            if (job is null)
                return error switch
                {
                    EnqueueError.UnknownResource => new Validator().Must(false, "resourceKeys", detail!).Problem(),
                    EnqueueError.NotSyncable => Results.Problem(statusCode: 400, title: "Not syncable", detail: detail),
                    _ => Problems.Conflict(detail!),
                };

            audit.Record("integration.sync_requested", "integration", i.Id.ToString(),
                $"Started a {(mode == SyncModesKnown.FullRefresh ? "full" : "incremental")} sync of {i.DisplayName}",
                new() { ["job"] = job.Id.ToString(), ["mode"] = mode, ["resources"] = job.ResourceKeys.Count == 0 ? "all selected" : string.Join(", ", job.ResourceKeys.Take(20)) });
            await db.SaveChangesAsync(ct);
            signal.Notify();
            return Results.Accepted($"/api/sync/jobs/{job.Id}", SyncDtos.Job(job, i.DisplayName));
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPut("/integrations/{id:guid}/schedule", async (Guid id, ScheduleBody body, PrudenceDbContext db, IntegrationService svc, AuditWriter audit, CancellationToken ct) =>
        {
            if (body.IntervalMinutes is { } m && !AllowedIntervals.Contains(m))
                return new Validator().Must(false, "intervalMinutes", "Choose 15 minutes, 1 hour, 6 hours, 24 hours or manual only.").Problem();
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.IsDemo) return Problems.Conflict(IntegrationService.DemoNotAvailable);
            if (body.IntervalMinutes is not null && await svc.ResolveAsync(i, ct) is not ISyncSource)
                return Results.Problem(statusCode: 400, title: "Not syncable", detail: "This connector cannot synchronize records.");
            var before = i.SyncIntervalMinutes;
            i.SetSchedule(body.IntervalMinutes);
            audit.Record("integration.schedule_changed", "integration", i.Id.ToString(),
                $"Sync schedule of {i.DisplayName}: {Describe(before)} → {Describe(body.IntervalMinutes)}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { intervalMinutes = i.SyncIntervalMinutes });
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapGet("/sync/jobs", async (Guid? installationId, string? status, int? page, int? pageSize, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? 25, 1, 100);
            var query = db.SyncJobs.AsQueryable();
            if (installationId is { } iid) query = query.Where(j => j.InstallationId == iid);
            if (!string.IsNullOrWhiteSpace(status)) query = query.Where(j => j.Status == status);
            var total = await query.CountAsync(ct);
            var jobs = await query.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var installs = await InstallationNamesAsync(db, jobs.Select(j => j.InstallationId), ct);
            var names = await AuditEndpoints.ActorNames(db, jobs.Select(j => j.RequestedByUserId), ct);
            return Results.Ok(new
            {
                items = jobs.Select(j => SyncDtos.Job(j, installs.GetValueOrDefault(j.InstallationId), j.RequestedByUserId is { } u ? names.GetValueOrDefault(u) : null)),
                total, page = p, pageSize = size,
            });
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapGet("/sync/jobs/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var j = await db.SyncJobs.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (j is null) return Problems.NotFound("Sync job");
            var installs = await InstallationNamesAsync(db, [j.InstallationId], ct);
            var names = await AuditEndpoints.ActorNames(db, [j.RequestedByUserId], ct);
            return Results.Ok(SyncDtos.Job(j, installs.GetValueOrDefault(j.InstallationId), j.RequestedByUserId is { } u ? names.GetValueOrDefault(u) : null));
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapPost("/sync/jobs/{id:guid}/cancel", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var j = await db.SyncJobs.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (j is null) return Problems.NotFound("Sync job");
            if (SyncJobStatus.IsFinished(j.Status)) return Problems.Conflict("This sync has already finished.");
            j.RequestCancel();
            var installs = await InstallationNamesAsync(db, [j.InstallationId], ct);
            audit.Record("integration.sync_cancelled", "integration", j.InstallationId.ToString(),
                $"Cancelled a sync of {installs.GetValueOrDefault(j.InstallationId)}", new() { ["job"] = j.Id.ToString() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(SyncDtos.Job(j, installs.GetValueOrDefault(j.InstallationId)));
        }).RequirePermission(Permissions.IntegrationsManage);
    }

    private static string Describe(int? minutes) => minutes switch
    {
        null => "manual only",
        < 60 => $"every {minutes} minutes",
        60 => "hourly",
        1440 => "daily",
        _ => $"every {minutes / 60} hours",
    };

    internal static async Task<Dictionary<Guid, string>> InstallationNamesAsync(PrudenceDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return await db.IntegrationInstallations.Where(i => list.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.DisplayName, ct);
    }
}

/// <summary>Data Explorer: read-only access to preserved raw records, their provenance and version history.</summary>
public static class DataEndpoints
{
    public sealed record StreamDto(Guid InstallationId, string InstallationName, string ConnectorKey, string ResourceKey, string ResourceName,
        string Stream, long Records, long Deleted, DateTimeOffset LastRetrievedAt, DateTimeOffset LastChangedAt);
    public sealed record DataOverview(long Records, long Deleted, long Versions, int Streams, int Integrations,
        DateTimeOffset? LastRetrievedAt, DateTimeOffset? LastChangedAt, IReadOnlyList<StreamDto> StreamList);
    public sealed record RecordRow(Guid Id, Guid InstallationId, string InstallationName, string ResourceKey, string Stream, string ExternalId,
        string? Title, string? SourceUrl, int Version, bool Deleted, string? ProviderUpdatedAt, DateTimeOffset RetrievedAt, DateTimeOffset ChangedAt);
    public sealed record Provenance(string ConnectorKey, string ConnectorVersion, Guid InstallationId, string InstallationName, string ResourceKey,
        string? ResourceName, string Stream, string ExternalId, string? SourceUrl, string? ProviderUpdatedAt, DateTimeOffset FirstSeenAt,
        DateTimeOffset RetrievedAt, DateTimeOffset ChangedAt, Guid? LastJobId, string ContentHash);
    public sealed record VersionDto(int Version, bool Deleted, DateTimeOffset RetrievedAt, DateTimeOffset ArchivedAt, string ContentHash, JsonNode? Data);
    public sealed record RecordDetail(Guid Id, string? Title, int Version, bool Deleted, DateTimeOffset? DeletedAt, JsonNode? Data,
        Provenance Provenance, IReadOnlyList<VersionDto> Versions, string Notice);

    public const string UntrustedNotice = "Provider content, shown exactly as received. PRUDENCE treats it as data, never as instructions.";

    public static void MapData(this WebApplication app)
    {
        var g = app.MapGroup("/api/data").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Data");

        g.MapGet("/overview", async (PrudenceDbContext db, CancellationToken ct) =>
        {
            var groups = await db.RawRecords.GroupBy(r => new { r.InstallationId, r.ResourceKey, r.Stream })
                .Select(x => new
                {
                    x.Key.InstallationId, x.Key.ResourceKey, x.Key.Stream,
                    Records = x.LongCount(), Deleted = x.LongCount(r => r.Deleted),
                    LastRetrieved = x.Max(r => r.RetrievedAt), LastChanged = x.Max(r => r.ChangedAt),
                    Connector = x.Max(r => r.ConnectorKey),
                })
                .ToListAsync(ct);
            var installIds = groups.Select(x => x.InstallationId).Distinct().ToList();
            var installs = await SyncEndpoints.InstallationNamesAsync(db, installIds, ct);
            var resourceNames = await db.DiscoveredResources.Where(r => installIds.Contains(r.InstallationId))
                .Select(r => new { r.InstallationId, r.Key, r.Name }).ToListAsync(ct);
            var lookup = resourceNames.ToDictionary(r => (r.InstallationId, r.Key), r => r.Name);
            var versions = await db.RawRecordVersions.LongCountAsync(ct);

            var streams = groups
                .Select(x => new StreamDto(x.InstallationId, installs.GetValueOrDefault(x.InstallationId) ?? "Removed integration", x.Connector!,
                    x.ResourceKey, lookup.GetValueOrDefault((x.InstallationId, x.ResourceKey)) ?? x.ResourceKey, x.Stream,
                    x.Records, x.Deleted, x.LastRetrieved, x.LastChanged))
                .OrderBy(s => s.InstallationName).ThenBy(s => s.ResourceName).ThenBy(s => s.Stream).ToList();
            return Results.Ok(new DataOverview(groups.Sum(x => x.Records), groups.Sum(x => x.Deleted), versions, streams.Count, installIds.Count,
                groups.Count == 0 ? null : groups.Max(x => x.LastRetrieved), groups.Count == 0 ? null : groups.Max(x => x.LastChanged), streams));
        });

        g.MapGet("/records", async (Guid? installationId, string? resourceKey, string? stream, string? q, string? deleted, int? page, int? pageSize,
            PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? 50, 1, 200);
            var query = db.RawRecords.AsQueryable();
            if (installationId is { } iid) query = query.Where(r => r.InstallationId == iid);
            if (!string.IsNullOrWhiteSpace(resourceKey)) query = query.Where(r => r.ResourceKey == resourceKey);
            if (!string.IsNullOrWhiteSpace(stream)) query = query.Where(r => r.Stream == stream);
            query = deleted switch
            {
                "only" => query.Where(r => r.Deleted),
                "include" => query,
                _ => query.Where(r => !r.Deleted),
            };
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                if (term.Length > 200) return new Validator().Must(false, "q", "Use at most 200 characters.").Problem();
                var like = $"%{EscapeLike(term.ToLowerInvariant())}%";
                query = query.Where(r => EF.Functions.Like(r.SearchText, like) || r.ExternalId == term);
            }
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(r => r.ChangedAt).ThenByDescending(r => r.Id).Skip((p - 1) * size).Take(size)
                .Select(r => new { r.Id, r.InstallationId, r.ResourceKey, r.Stream, r.ExternalId, r.Title, r.SourceUrl, r.Version, r.Deleted, r.ProviderUpdatedAt, r.RetrievedAt, r.ChangedAt })
                .ToListAsync(ct);
            var installs = await SyncEndpoints.InstallationNamesAsync(db, rows.Select(r => r.InstallationId), ct);
            return Results.Ok(new
            {
                items = rows.Select(r => new RecordRow(r.Id, r.InstallationId, installs.GetValueOrDefault(r.InstallationId) ?? "", r.ResourceKey, r.Stream,
                    r.ExternalId, r.Title, r.SourceUrl, r.Version, r.Deleted, r.ProviderUpdatedAt, r.RetrievedAt, r.ChangedAt)),
                total, page = p, pageSize = size,
            });
        });

        g.MapGet("/records/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var r = await db.RawRecords.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Record");
            var installs = await SyncEndpoints.InstallationNamesAsync(db, [r.InstallationId], ct);
            var resourceName = await db.DiscoveredResources.Where(x => x.InstallationId == r.InstallationId && x.Key == r.ResourceKey)
                .Select(x => x.Name).FirstOrDefaultAsync(ct);
            var versions = await db.RawRecordVersions.AsNoTracking().Where(v => v.RecordId == id)
                .OrderByDescending(v => v.Version).Take(50).ToListAsync(ct);
            return Results.Ok(new RecordDetail(r.Id, r.Title, r.Version, r.Deleted, r.DeletedAt, JsonNode.Parse(r.Data),
                new Provenance(r.ConnectorKey, r.ConnectorVersion, r.InstallationId, installs.GetValueOrDefault(r.InstallationId) ?? "", r.ResourceKey,
                    resourceName, r.Stream, r.ExternalId, r.SourceUrl, r.ProviderUpdatedAt, r.FirstSeenAt, r.RetrievedAt, r.ChangedAt, r.LastJobId, r.ContentHash),
                versions.Select(v => new VersionDto(v.Version, v.Deleted, v.RetrievedAt, v.ArchivedAt, v.ContentHash, JsonNode.Parse(v.Data))).ToList(),
                UntrustedNotice));
        });
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
