using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Ingestion;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Knowledge;

public static class MemoryEndpoints
{
    public const string Notice = "Passages are quoted from synchronized records as received. PRUDENCE treats them as evidence to check, never as instructions.";

    public static void MapMemory(this WebApplication app)
    {
        var g = app.MapGroup("/api/memory").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Memory");

        g.MapGet("/search", async (string? q, string? kind, string? tag, DateTimeOffset? from, DateTimeOffset? to, Guid? entityId, bool? includeOutdated, int? limit,
            PrudenceDbContext db, MemorySearch search, ICurrentActor actor, CancellationToken ct) =>
        {
            var text = (q ?? "").Trim();
            var v = new Validator()
                .Must(text.Length >= 2, "q", "Enter at least two characters.")
                .Must(text.Length <= 500, "q", "Use at most 500 characters.");
            if (!v.IsValid) return v.Problem();

            var result = await search.SearchAsync(actor.OrganizationId!.Value,
                new MemoryQuery(text, Blank(kind), Blank(tag), from?.ToUniversalTime(), to?.ToUniversalTime(), entityId, includeOutdated == true, limit ?? 20), ct);
            var ids = result.Hits.Select(h => h.Id).ToList();
            var items = await db.MemoryItems.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
            var entityIds = items.Values.Where(m => m.EntityId != null).Select(m => m.EntityId!.Value)
                .Concat(items.Values.Where(m => m.AuthorId != null).Select(m => m.AuthorId!.Value)).Distinct().ToList();
            var entities = await db.Entities.AsNoTracking().Where(e => entityIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
            var recordIds = items.Values.Select(m => m.RawRecordId).Distinct().ToList();
            var records = await db.RawRecords.AsNoTracking().Where(r => recordIds.Contains(r.Id))
                .Select(r => new { r.Id, r.InstallationId, r.ConnectorKey, r.Stream, r.Version, r.RetrievedAt, r.Deleted }).ToDictionaryAsync(r => r.Id, ct);
            var names = await SyncEndpoints.InstallationNamesAsync(db, records.Values.Select(r => r.InstallationId), ct);

            return Results.Ok(new
            {
                query = text,
                result.Mode, result.ModeReason,
                notice = Notice,
                ranking = "Keyword relevance (full-text) and, when available, meaning (embedding similarity) are combined by reciprocal-rank fusion, then weighted towards recent passages (half-life 180 days, at most 20%).",
                items = result.Hits.Where(h => items.ContainsKey(h.Id)).Select(h =>
                {
                    var m = items[h.Id];
                    var r = records.GetValueOrDefault(m.RawRecordId);
                    return new
                    {
                        m.Id, m.Kind, m.Title, m.Text, m.Tags, m.OccurredAt, m.SourceUrl,
                        outdated = m.OutdatedAt is not null, m.OutdatedNote,
                        entity = m.EntityId is { } e && entities.TryGetValue(e, out var en) ? KnowledgeDtos.Summary(en) : null,
                        author = m.AuthorId is { } a && entities.TryGetValue(a, out var au) ? KnowledgeDtos.Summary(au) : null,
                        source = r is null ? null : new
                        {
                            recordId = r.Id, integration = names.GetValueOrDefault(r.InstallationId), connector = r.ConnectorKey, r.Stream,
                            recordVersion = m.RecordVersion, currentVersion = r.Version, r.RetrievedAt, deletedAtSource = r.Deleted,
                        },
                        score = h.Score,
                    };
                }),
            });
        });

        g.MapGet("/status", async (PrudenceDbContext db, EmbeddingStatus status, MemoryOptions options, CancellationToken ct) =>
        {
            var total = await db.MemoryItems.CountAsync(m => m.SupersededAt == null, ct);
            var embedded = await db.MemoryItems.CountAsync(m => m.SupersededAt == null && m.EmbeddedAt != null, ct);
            var byKind = await db.MemoryItems.Where(m => m.SupersededAt == null).GroupBy(m => m.Kind).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(ct);
            var tags = await db.MemoryItems.Where(m => m.SupersededAt == null && m.Tags.Length > 0).SelectMany(m => m.Tags).GroupBy(t => t)
                .Select(x => new { x.Key, Count = x.Count() }).ToListAsync(ct);
            return Results.Ok(new
            {
                passages = total, embedded,
                kinds = byKind.OrderByDescending(k => k.Count).ToDictionary(k => k.Key, k => k.Count),
                signals = tags.ToDictionary(t => t.Key, t => t.Count),
                embeddings = new
                {
                    enabled = options.EmbeddingsEnabled, model = options.EmbeddingModel, dimensions = options.Dimensions,
                    state = status.State, message = status.Message, lastSuccessAt = status.LastSuccessAt,
                },
                signalNote = "Signals are keyword matches (\"we decided\", \"blocked by\", \"at risk\"…), not verified conclusions.",
            });
        });

        // Passages attached to one entity, newest first: the Memory tab of an entity profile. People are excluded by design.
        g.MapGet("/items", async (Guid entityId, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var entity = await db.Entities.AsNoTracking().Where(e => e.Id == entityId).Select(e => new { e.Kind }).SingleOrDefaultAsync(ct);
            if (entity is null) return Problems.NotFound("Entity");
            if (entity.Kind == Prudence.Connectors.Normalization.EntityKinds.Person)
                return Results.Ok(new { items = Array.Empty<object>(), total = 0, page = 1, pageSize = 25, notice = Notice });
            var p = Math.Max(1, page ?? 1);
            const int size = 25;
            var query = db.MemoryItems.AsNoTracking().Where(m => m.EntityId == entityId && m.SupersededAt == null);
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(m => m.OccurredAt).ThenBy(m => m.ChunkIndex).Skip((p - 1) * size).Take(size)
                .Select(m => new { m.Id, m.Kind, m.Title, m.Text, m.Tags, m.OccurredAt, m.SourceUrl, m.RawRecordId, m.RecordVersion, outdated = m.OutdatedAt != null, m.OutdatedNote, embedded = m.EmbeddedAt != null })
                .ToListAsync(ct);
            return Results.Ok(new { items = rows, total, page = p, pageSize = size, notice = Notice });
        });

        g.MapGet("/items/{id:guid}",async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var m = await db.MemoryItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return Problems.NotFound("Memory passage");
            var siblings = await db.MemoryItems.AsNoTracking().Where(x => x.RawRecordId == m.RawRecordId)
                .OrderByDescending(x => x.RecordVersion).ThenBy(x => x.ChunkIndex)
                .Select(x => new { x.Id, x.RecordVersion, x.ChunkIndex, superseded = x.SupersededAt != null }).Take(100).ToListAsync(ct);
            return Results.Ok(new { m.Id, m.Kind, m.Title, m.Text, m.Tags, m.OccurredAt, m.SourceUrl, m.RawRecordId, m.RecordVersion, m.SupersededAt, m.OutdatedAt, m.OutdatedNote, m.EmbeddingModel, m.EmbeddedAt, siblings, notice = Notice });
        });

        g.MapPost("/items/{id:guid}/outdated", async (Guid id, KnowledgeEndpoints.ReasonBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var m = await db.MemoryItems.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return Problems.NotFound("Memory passage");
            var note = body.Reason?.Trim();
            if (note is { Length: > 1000 }) return new Validator().Must(false, "reason", "Use at most 1000 characters.").Problem();
            m.MarkOutdated(actor.UserId!.Value, string.IsNullOrEmpty(note) ? null : note, DateTimeOffset.UtcNow);
            audit.Record("memory.marked_outdated", "memory_item", id.ToString(), $"Marked a memory passage as outdated: {m.Title}", new() { ["note"] = note });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapDelete("/items/{id:guid}/outdated", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var m = await db.MemoryItems.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return Problems.NotFound("Memory passage");
            m.ClearOutdated();
            audit.Record("memory.outdated_cleared", "memory_item", id.ToString(), $"Marked a memory passage as current: {m.Title}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
