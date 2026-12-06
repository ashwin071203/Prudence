using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Ingestion;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Knowledge;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Knowledge;

public static class KnowledgeDtos
{
    public sealed record EntitySummary(Guid Id, string Kind, string Title, string? Status, string? StatusCategory, string? SourceUrl, string? ConnectorKey,
        bool IsStub, bool Deleted, bool Outdated);

    public sealed record Node(Guid Id, string Kind, string Title, string? Status, string? StatusCategory, bool IsStub, bool Deleted, bool Outdated, int Depth);

    public sealed record Edge(string Id, Guid From, Guid To, string Type, bool Current, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo,
        int Evidence, IReadOnlyList<string> Methods, double Confidence, bool Rejected);

    public sealed record RelationRow(Guid Id, string Type, string Direction, EntitySummary Other, bool Current, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo,
        bool ExplicitPeriod, string Method, double Confidence, bool Rejected, string? RejectedReason, Guid? SourceRecordId);

    public sealed record Event(Guid Id, string Kind, DateTimeOffset OccurredAt, string Summary, EntitySummary Entity, EntitySummary? Actor, JsonNode? Data, Guid? SourceRecordId);

    public sealed record Identity(Guid Id, string Namespace, string System, string ExternalId, string? Email, string? DisplayName, string? Handle,
        bool IsBot, string Method, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt);

    public static EntitySummary Summary(KnowledgeEntity e) =>
        new(e.Id, e.Kind, e.Title, e.Status, e.StatusCategory, e.SourceUrl, e.ConnectorKey, e.IsStub, e.DeletedAtSource is not null, e.OutdatedAt is not null);

    /// <summary>Human name of an identity namespace ("slack:{installation}" → "Slack").</summary>
    public static string SystemName(string ns) => ns.Split(':')[0] switch
    {
        "github" => "GitHub",
        "atlassian" => "Jira (Atlassian)",
        "slack" => "Slack",
        "notion" => "Notion",
        "google" => "Google",
        "email" => "E-mail (git commits)",
        "prudence" => "PRUDENCE member",
        var other => other,
    };

    public static readonly IReadOnlyDictionary<string, string> MethodExplanations = new Dictionary<string, string>
    {
        ["new"] = "First seen in this system; no other account matched.",
        ["email"] = "Matched to an existing person by an identical e-mail address.",
        ["member_email"] = "Matched to a PRUDENCE member by their sign-in e-mail address.",
        ["directory"] = "A PRUDENCE member.",
        ["merged"] = "Moved here when two people were merged.",
        ["split"] = "Separated from another person by a curator.",
    };
}

public static class KnowledgeEndpoints
{
    private const int MaxGraphNodes = 120;

    public static void MapKnowledge(this WebApplication app)
    {
        var g = app.MapGroup("/api/knowledge").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Knowledge");

        g.MapGet("/overview", async (PrudenceDbContext db, EmbeddingStatus embedding, MemoryOptions memory, NormalizerRegistry registry, CancellationToken ct) =>
        {
            var kinds = await db.Entities.Where(e => e.MergedIntoId == null && !e.IsStub).GroupBy(e => e.Kind)
                .Select(x => new { Kind = x.Key, Count = x.Count() }).ToListAsync(ct);
            var stubs = await db.Entities.CountAsync(e => e.IsStub, ct);
            var identities = await db.PersonIdentities.CountAsync(ct);
            var relationsCurrent = await db.Relationships.CountAsync(r => r.ValidTo == null && r.RejectedAt == null, ct);
            var relationsHistorical = await db.Relationships.CountAsync(r => r.ValidTo != null && r.RejectedAt == null, ct);
            var rejected = await db.Relationships.CountAsync(r => r.RejectedAt != null, ct);
            var events = await db.TimelineEvents.CountAsync(ct);
            var memoryTotal = await db.MemoryItems.CountAsync(m => m.SupersededAt == null, ct);
            var memoryEmbedded = await db.MemoryItems.CountAsync(m => m.SupersededAt == null && m.EmbeddedAt != null, ct);
            var superseded = await db.MemoryItems.CountAsync(m => m.SupersededAt != null, ct);
            var pending = await db.RawRecords.CountAsync(r => r.NormalizedVersion != r.Version, ct);
            var failed = await db.RawRecords.CountAsync(r => r.NormalizationError != null, ct);
            var records = await db.RawRecords.CountAsync(ct);
            var lastNormalized = await db.RawRecords.MaxAsync(r => r.NormalizedAt, ct);
            var suggestions = await db.IdentitySuggestions.CountAsync(s => s.Status == "open", ct);
            var unresolved = await db.UnresolvedReferences.CountAsync(ct);
            return Results.Ok(new
            {
                entities = kinds.OrderByDescending(k => k.Count).ToDictionary(k => k.Kind, k => k.Count),
                stubs, identities,
                relationships = new { current = relationsCurrent, historical = relationsHistorical, rejected },
                events,
                memory = new
                {
                    passages = memoryTotal, embedded = memoryEmbedded, superseded,
                    embeddingModel = memory.EmbeddingsEnabled ? memory.EmbeddingModel : null,
                    embeddingState = embedding.State, embeddingMessage = embedding.Message, lastEmbeddedAt = embedding.LastSuccessAt,
                },
                normalization = new { records, pending, failed, lastNormalizedAt = lastNormalized, unresolvedReferences = unresolved, pipeline = KnowledgePipeline.Version },
                openSuggestions = suggestions,
                normalizers = registry.All.Select(n => new { n.Name, n.Version }),
            });
        });

        g.MapGet("/entities", async (string? kind, string? q, string? status, bool? includeStubs, int? page, int? pageSize, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? 50, 1, 200);
            var query = db.Entities.Where(e => e.MergedIntoId == null);
            if (includeStubs != true) query = query.Where(e => !e.IsStub);
            if (!string.IsNullOrWhiteSpace(kind)) query = query.Where(e => e.Kind == kind);
            if (!string.IsNullOrWhiteSpace(status)) query = query.Where(e => e.StatusCategory == status);
            if (!string.IsNullOrWhiteSpace(q))
            {
                if (q.Length > 200) return new Validator().Must(false, "q", "Use at most 200 characters.").Problem();
                var like = $"%{EscapeLike(q.Trim().ToLowerInvariant())}%";
                query = query.Where(e => EF.Functions.Like(e.SearchText, like));
            }
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(e => e.SourceUpdatedAt ?? e.LastSeenAt).ThenBy(e => e.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var degree = await db.Relationships.Where(r => r.ValidTo == null && r.RejectedAt == null && (ids.Contains(r.FromId) || ids.Contains(r.ToId)))
                .Select(r => new { r.FromId, r.ToId }).ToListAsync(ct);
            return Results.Ok(new
            {
                items = rows.Select(e => new
                {
                    entity = KnowledgeDtos.Summary(e),
                    e.SourceUpdatedAt, e.LastSeenAt,
                    connections = degree.Count(d => d.FromId == e.Id || d.ToId == e.Id),
                }),
                total, page = p, pageSize = size,
            });
        });

        g.MapGet("/entities/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var e = await db.Entities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return Problems.NotFound("Entity");

            var rels = await db.Relationships.AsNoTracking().Where(r => r.FromId == id || r.ToId == id)
                .OrderBy(r => r.ValidTo != null).ThenByDescending(r => r.ValidFrom).Take(400).ToListAsync(ct);
            var otherIds = rels.Select(r => r.FromId == id ? r.ToId : r.FromId).Distinct().ToList();
            var others = await db.Entities.AsNoTracking().Where(x => otherIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
            var relationships = rels.Where(r => others.ContainsKey(r.FromId == id ? r.ToId : r.FromId))
                .Select(r => new KnowledgeDtos.RelationRow(r.Id, r.Type, r.FromId == id ? "out" : "in", KnowledgeDtos.Summary(others[r.FromId == id ? r.ToId : r.FromId]),
                    r.ValidTo is null, r.ValidFrom, r.ValidTo, r.ExplicitPeriod, r.Method, r.Confidence, r.RejectedAt is not null, r.RejectedReason, r.SourceRecordId))
                .ToList();

            var identities = e.Kind == EntityKinds.Person
                ? (await db.PersonIdentities.AsNoTracking().Where(i => i.PersonId == id).OrderBy(i => i.Namespace).ToListAsync(ct))
                    .Select(i => new KnowledgeDtos.Identity(i.Id, i.Namespace, KnowledgeDtos.SystemName(i.Namespace), i.ExternalId, i.Email, i.DisplayName, i.Handle,
                        i.IsBot, i.Method, i.FirstSeenAt, i.LastSeenAt)).ToList()
                : [];

            object? source = null;
            if (e.PrimaryRecordId is { } recordId)
            {
                var r = await db.RawRecords.AsNoTracking().Where(x => x.Id == recordId)
                    .Select(x => new { x.Id, x.Title, x.Stream, x.ResourceKey, x.InstallationId, x.Version, x.RetrievedAt, x.ChangedAt, x.Deleted, x.NormalizedAt }).SingleOrDefaultAsync(ct);
                if (r is not null)
                {
                    var names = await SyncEndpoints.InstallationNamesAsync(db, [r.InstallationId], ct);
                    source = new { r.Id, r.Title, r.Stream, r.ResourceKey, r.InstallationId, integration = names.GetValueOrDefault(r.InstallationId), r.Version, r.RetrievedAt, r.ChangedAt, r.Deleted, r.NormalizedAt };
                }
            }
            var evidenceRecords = await db.Relationships.Where(r => (r.FromId == id || r.ToId == id) && r.SourceRecordId != null).Select(r => r.SourceRecordId).Distinct().CountAsync(ct);
            var memory = await db.MemoryItems.CountAsync(m => m.EntityId == id && m.SupersededAt == null, ct);
            var events = e.Kind == EntityKinds.Person ? 0 : await db.TimelineEvents.CountAsync(t => t.EntityId == id, ct);
            var merged = e.MergedIntoId is { } into ? await db.Entities.Where(x => x.Id == into).Select(x => new { x.Id, x.Title }).SingleOrDefaultAsync(ct) : null;

            return Results.Ok(new
            {
                entity = KnowledgeDtos.Summary(e),
                e.Key, e.RefKey,
                attributes = JsonNode.Parse(e.Attributes),
                e.SourceCreatedAt, e.SourceUpdatedAt, e.FirstSeenAt, e.LastSeenAt, e.DeletedAtSource,
                e.OutdatedAt, e.OutdatedNote, e.NormalizerVersion, e.InstallationId,
                mergedInto = merged,
                identities,
                identityMethods = KnowledgeDtos.MethodExplanations,
                relationships,
                source, evidenceRecords, memoryPassages = memory, timelineEvents = events,
                // People pages deliberately carry no activity feed, message history or activity counts.
                personPolicy = e.Kind == EntityKinds.Person
                    ? "PRUDENCE shows the accounts and work relationships of a person. It does not keep per-person activity feeds, message histories or productivity scores."
                    : null,
            });
        });

        g.MapGet("/graph", async (Guid? focus, int? depth, string? kinds, bool? historical, PrudenceDbContext db, CancellationToken ct) =>
        {
            var kindFilter = string.IsNullOrWhiteSpace(kinds) ? null : kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            var includeHistorical = historical == true;
            var maxDepth = Math.Clamp(depth ?? 1, 1, 2);

            KnowledgeEntity? center;
            if (focus is { } f) center = await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == f && e.MergedIntoId == null, ct);
            else
            {
                // No focus: start from the most connected current entity, so the first view is meaningful.
                var top = await db.Relationships.Where(r => r.ValidTo == null && r.RejectedAt == null)
                    .GroupBy(r => r.ToId).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefaultAsync(ct);
                center = top == Guid.Empty ? null : await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == top, ct);
            }
            if (center is null) return focus is null ? Results.Ok(new { focus = (Guid?)null, nodes = Array.Empty<object>(), edges = Array.Empty<object>(), truncated = false }) : Problems.NotFound("Entity");

            var nodes = new Dictionary<Guid, (KnowledgeEntity Entity, int Depth)> { [center.Id] = (center, 0) };
            var rows = new List<Relationship>();
            var frontier = new List<Guid> { center.Id };
            var truncated = false;
            for (var level = 1; level <= maxDepth && frontier.Count > 0; level++)
            {
                var perNode = level == 1 ? 80 : 8;
                var q = db.Relationships.AsNoTracking().Where(r => r.RejectedAt == null && (frontier.Contains(r.FromId) || frontier.Contains(r.ToId)));
                if (!includeHistorical) q = q.Where(r => r.ValidTo == null);
                var found = await q.OrderByDescending(r => r.UpdatedAt).Take(2000).ToListAsync(ct);
                var neighborIds = found.Select(r => frontier.Contains(r.FromId) ? r.ToId : r.FromId).Where(n => !nodes.ContainsKey(n)).Distinct().ToList();
                var neighbors = await db.Entities.AsNoTracking().Where(e => neighborIds.Contains(e.Id) && e.MergedIntoId == null).ToDictionaryAsync(e => e.Id, ct);
                var next = new List<Guid>();
                foreach (var from in frontier)
                {
                    var added = 0;
                    foreach (var r in found.Where(r => r.FromId == from || r.ToId == from))
                    {
                        var other = r.FromId == from ? r.ToId : r.FromId;
                        if (nodes.ContainsKey(other)) { rows.Add(r); continue; }
                        if (!neighbors.TryGetValue(other, out var entity)) continue;
                        if (kindFilter is not null && !kindFilter.Contains(entity.Kind)) continue;
                        if (added >= perNode || nodes.Count >= MaxGraphNodes) { truncated = true; continue; }
                        nodes[other] = (entity, level);
                        next.Add(other);
                        rows.Add(r);
                        added++;
                    }
                }
                frontier = next.Where(n => nodes[n].Entity.Kind != EntityKinds.Person || level == 0).ToList();
            }
            // Edges between nodes already on screen.
            var ids = nodes.Keys.ToList();
            var between = db.Relationships.AsNoTracking().Where(r => r.RejectedAt == null && ids.Contains(r.FromId) && ids.Contains(r.ToId));
            if (!includeHistorical) between = between.Where(r => r.ValidTo == null);
            rows.AddRange(await between.Take(4000).ToListAsync(ct));

            var edges = rows.DistinctBy(r => r.Id).GroupBy(r => (r.FromId, r.Type, r.ToId))
                .Select(x => new KnowledgeDtos.Edge($"{x.Key.FromId}:{x.Key.Type}:{x.Key.ToId}", x.Key.FromId, x.Key.ToId, x.Key.Type,
                    x.Any(r => r.ValidTo == null), x.Min(r => r.ValidFrom), x.All(r => r.ValidTo != null) ? x.Max(r => r.ValidTo) : null,
                    x.Count(), x.Select(r => r.Method).Distinct().ToList(), x.Max(r => r.Confidence), false))
                .ToList();
            return Results.Ok(new
            {
                focus = center.Id,
                nodes = nodes.Values.Select(n => new KnowledgeDtos.Node(n.Entity.Id, n.Entity.Kind, n.Entity.Title, n.Entity.Status, n.Entity.StatusCategory,
                    n.Entity.IsStub, n.Entity.DeletedAtSource is not null, n.Entity.OutdatedAt is not null, n.Depth)),
                edges, truncated,
            });
        });

        // The evidence behind one edge of the graph: every row, with the record that asserted it.
        g.MapGet("/edges", async (Guid from, Guid to, string type, PrudenceDbContext db, CancellationToken ct) =>
        {
            var rows = await db.Relationships.AsNoTracking().Where(r => r.FromId == from && r.ToId == to && r.Type == type)
                .OrderByDescending(r => r.ValidFrom).Take(100).ToListAsync(ct);
            if (rows.Count == 0) return Problems.NotFound("Relationship");
            var ends = await db.Entities.AsNoTracking().Where(e => e.Id == from || e.Id == to).ToDictionaryAsync(e => e.Id, ct);
            var recordIds = rows.Where(r => r.SourceRecordId != null).Select(r => r.SourceRecordId!.Value).Distinct().ToList();
            var records = await db.RawRecords.AsNoTracking().Where(r => recordIds.Contains(r.Id))
                .Select(r => new { r.Id, r.Title, r.Stream, r.InstallationId, r.Version, r.RetrievedAt, r.SourceUrl, r.Deleted }).ToDictionaryAsync(r => r.Id, ct);
            var names = await SyncEndpoints.InstallationNamesAsync(db, records.Values.Select(r => r.InstallationId), ct);
            var viaIds = rows.Where(r => r.ViaIdentityId != null).Select(r => r.ViaIdentityId!.Value).Distinct().ToList();
            var via = await db.PersonIdentities.AsNoTracking().Where(i => viaIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
            return Results.Ok(new
            {
                from = ends.TryGetValue(from, out var f) ? KnowledgeDtos.Summary(f) : null,
                to = ends.TryGetValue(to, out var t) ? KnowledgeDtos.Summary(t) : null,
                type,
                rows = rows.Select(r => new
                {
                    r.Id, current = r.ValidTo is null, r.ValidFrom, r.ValidTo, r.ExplicitPeriod, r.Method, r.Confidence, r.NormalizerVersion,
                    rejected = r.RejectedAt is not null, r.RejectedReason, r.RejectedAt,
                    record = r.SourceRecordId is { } rid && records.TryGetValue(rid, out var rec)
                        ? new { rec.Id, rec.Title, rec.Stream, integration = names.GetValueOrDefault(rec.InstallationId), rec.Version, rec.RetrievedAt, rec.SourceUrl, rec.Deleted }
                        : null,
                    identity = r.ViaIdentityId is { } vid && via.TryGetValue(vid, out var i)
                        ? new { system = KnowledgeDtos.SystemName(i.Namespace), i.DisplayName, i.Handle, i.Method }
                        : null,
                }),
            });
        });

        g.MapPost("/relationships/{id:guid}/reject", async (Guid id, ReasonBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var r = await db.Relationships.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Relationship");
            var reason = body.Reason?.Trim();
            if (reason is { Length: > 1000 }) return new Validator().Must(false, "reason", "Use at most 1000 characters.").Problem();
            r.Reject(actor.UserId!.Value, string.IsNullOrEmpty(reason) ? null : reason, DateTimeOffset.UtcNow);
            audit.Record("knowledge.relationship_rejected", "relationship", id.ToString(), $"Marked a '{r.Type}' relationship as incorrect",
                new() { ["reason"] = reason });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapPost("/relationships/{id:guid}/restore", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var r = await db.Relationships.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Relationship");
            r.Restore(DateTimeOffset.UtcNow);
            audit.Record("knowledge.relationship_restored", "relationship", id.ToString(), $"Restored a '{r.Type}' relationship");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapPost("/entities/{id:guid}/outdated", async (Guid id, ReasonBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var e = await db.Entities.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return Problems.NotFound("Entity");
            var note = body.Reason?.Trim();
            if (note is { Length: > 1000 }) return new Validator().Must(false, "reason", "Use at most 1000 characters.").Problem();
            e.MarkOutdated(actor.UserId!.Value, string.IsNullOrEmpty(note) ? null : note, DateTimeOffset.UtcNow);
            audit.Record("knowledge.marked_outdated", "entity", id.ToString(), $"Marked {e.Title} as outdated", new() { ["note"] = note });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapDelete("/entities/{id:guid}/outdated", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var e = await db.Entities.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return Problems.NotFound("Entity");
            e.ClearOutdated();
            audit.Record("knowledge.outdated_cleared", "entity", id.ToString(), $"Marked {e.Title} as current again");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        // Reprocessing re-derives from the preserved raw records; nothing is fetched from providers.
        g.MapPost("/reprocess", async (ReprocessBody body, PrudenceDbContext db, KnowledgeSignal signal, AuditWriter audit, CancellationToken ct) =>
        {
            var query = db.RawRecords.AsQueryable();
            string scope;
            if (body.EntityId is { } entityId)
            {
                var e = await db.Entities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == entityId, ct);
                if (e is null) return Problems.NotFound("Entity");
                var ids = await db.Relationships.Where(r => (r.FromId == entityId || r.ToId == entityId) && r.SourceRecordId != null).Select(r => r.SourceRecordId!.Value)
                    .Union(db.MemoryItems.Where(m => m.EntityId == entityId).Select(m => m.RawRecordId))
                    .ToListAsync(ct);
                if (e.PrimaryRecordId is { } p) ids.Add(p);
                query = query.Where(r => ids.Contains(r.Id));
                scope = e.Title;
            }
            else if (body.InstallationId is { } installationId)
            {
                if (!await db.IntegrationInstallations.AnyAsync(i => i.Id == installationId, ct)) return Problems.NotFound("Integration");
                query = query.Where(r => r.InstallationId == installationId);
                scope = "one integration";
            }
            else scope = "all synchronized data";
            var n = await query.ExecuteUpdateAsync(s => s.SetProperty(r => r.NormalizedVersion, 0).SetProperty(r => r.NormalizationError, (string?)null), ct);
            audit.Record("knowledge.reprocess_requested", body.EntityId is not null ? "entity" : body.InstallationId is not null ? "integration" : "organization",
                (body.EntityId ?? body.InstallationId)?.ToString(), $"Requested reprocessing of {scope} ({n} record(s))");
            await db.SaveChangesAsync(ct);
            signal.Notify();
            return Results.Accepted(value: new { records = n });
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapGet("/people", async (string? q, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            const int size = 50;
            var query = db.Entities.Where(e => e.Kind == EntityKinds.Person && e.MergedIntoId == null);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{EscapeLike(q.Trim().ToLowerInvariant())}%";
                query = query.Where(e => EF.Functions.Like(e.SearchText, like)
                    || db.PersonIdentities.Any(i => i.PersonId == e.Id && ((i.Email != null && EF.Functions.Like(i.Email, like)) || (i.Handle != null && EF.Functions.ILike(i.Handle, like)))));
            }
            var total = await query.CountAsync(ct);
            var people = await query.OrderBy(e => e.Title).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var ids = people.Select(x => x.Id).ToList();
            var identities = await db.PersonIdentities.AsNoTracking().Where(i => ids.Contains(i.PersonId)).ToListAsync(ct);
            return Results.Ok(new
            {
                items = people.Select(x => new
                {
                    entity = KnowledgeDtos.Summary(x),
                    systems = identities.Where(i => i.PersonId == x.Id).Select(i => KnowledgeDtos.SystemName(i.Namespace)).Distinct().Order(),
                    identities = identities.Count(i => i.PersonId == x.Id),
                    member = identities.Any(i => i.PersonId == x.Id && i.Namespace == DirectorySync.Namespace),
                    bot = identities.Where(i => i.PersonId == x.Id).All(i => i.IsBot),
                }),
                total, page = p, pageSize = size,
            });
        });

        g.MapGet("/suggestions", async (string? status, PrudenceDbContext db, CancellationToken ct) =>
        {
            var s = string.IsNullOrWhiteSpace(status) ? "open" : status;
            var rows = await db.IdentitySuggestions.AsNoTracking().Where(x => x.Status == s).OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ct);
            var personIds = rows.SelectMany(r => new[] { r.PersonAId, r.PersonBId }).Distinct().ToList();
            var people = await db.Entities.AsNoTracking().Where(e => personIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
            var identities = (await db.PersonIdentities.AsNoTracking().Where(i => personIds.Contains(i.PersonId)).ToListAsync(ct)).ToLookup(i => i.PersonId);
            object Person(Guid id) => new
            {
                entity = people.TryGetValue(id, out var e) ? KnowledgeDtos.Summary(e) : null,
                identities = identities[id].Select(i => new { system = KnowledgeDtos.SystemName(i.Namespace), i.DisplayName, i.Handle, i.Email }),
            };
            return Results.Ok(rows.Where(r => people.ContainsKey(r.PersonAId) && people.ContainsKey(r.PersonBId))
                .Select(r => new { r.Id, r.Reason, r.Detail, r.Status, r.CreatedAt, r.DecidedAt, a = Person(r.PersonAId), b = Person(r.PersonBId) }));
        });

        g.MapPost("/suggestions/{id:guid}/accept", async (Guid id, PrudenceDbContext db, KnowledgeCurator curator, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var s = await db.IdentitySuggestions.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Problems.NotFound("Suggestion");
            if (s.Status != "open") return Problems.Conflict("This suggestion has already been decided.");
            var (ok, kept) = await curator.AcceptAsync(s, actor.UserId!.Value, ct);
            if (!ok) return Problems.Conflict("One of these people no longer exists or was already merged.");
            audit.Record("knowledge.people_merged", "entity", kept.ToString(), "Confirmed two accounts belong to the same person", new() { ["reason"] = s.Reason, ["detail"] = s.Detail });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { personId = kept });
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapPost("/suggestions/{id:guid}/reject", async (Guid id, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var s = await db.IdentitySuggestions.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Problems.NotFound("Suggestion");
            if (s.Status != "open") return Problems.Conflict("This suggestion has already been decided.");
            s.Decide("rejected", actor.UserId, DateTimeOffset.UtcNow);
            audit.Record("knowledge.suggestion_rejected", "identity_suggestion", id.ToString(), "Confirmed two accounts are different people", new() { ["detail"] = s.Detail });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapPost("/people/{id:guid}/merge", async (Guid id, MergeBody body, PrudenceDbContext db, KnowledgeCurator curator, AuditWriter audit, CancellationToken ct) =>
        {
            if (body.IntoId == id) return new Validator().Must(false, "intoId", "Choose a different person.").Problem();
            var names = await db.Entities.Where(e => (e.Id == id || e.Id == body.IntoId) && e.Kind == EntityKinds.Person).Select(e => new { e.Id, e.Title }).ToListAsync(ct);
            if (names.Count != 2) return Problems.NotFound("Person");
            if (!await curator.MergeAsync(id, body.IntoId, ct)) return Problems.Conflict("One of these people was already merged.");
            audit.Record("knowledge.people_merged", "entity", body.IntoId.ToString(),
                $"Merged {names.Single(n => n.Id == id).Title} into {names.Single(n => n.Id == body.IntoId).Title}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { personId = body.IntoId });
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapPost("/identities/{id:guid}/split", async (Guid id, PrudenceDbContext db, KnowledgeCurator curator, KnowledgeSignal signal, AuditWriter audit, CancellationToken ct) =>
        {
            var identity = await db.PersonIdentities.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            if (identity is null) return Problems.NotFound("Identity");
            var person = await curator.SplitAsync(id, ct);
            if (person is null) return Problems.Conflict("This is the person's only account; there is nothing to separate it from.");
            audit.Record("knowledge.identity_split", "entity", person.Id.ToString(),
                $"Separated the {KnowledgeDtos.SystemName(identity.Namespace)} account {identity.DisplayName ?? identity.Handle ?? identity.ExternalId} into its own person");
            await db.SaveChangesAsync(ct);
            signal.Notify();
            return Results.Ok(new { personId = person.Id });
        }).RequirePermission(Permissions.KnowledgeCurate);

        g.MapGet("/timeline", async (Guid? entityId, string? kind, DateTimeOffset? from, DateTimeOffset? to, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            const int size = 50;
            var query = db.TimelineEvents.AsQueryable();
            if (entityId is { } eid) query = query.Where(e => e.EntityId == eid);
            if (!string.IsNullOrWhiteSpace(kind)) query = query.Where(e => e.Kind == kind);
            if (from is { } f) query = query.Where(e => e.OccurredAt >= f.ToUniversalTime());
            if (to is { } t) query = query.Where(e => e.OccurredAt < t.ToUniversalTime());
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var ids = rows.Select(r => r.EntityId).Concat(rows.Where(r => r.ActorId != null).Select(r => r.ActorId!.Value)).Distinct().ToList();
            var entities = await db.Entities.AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
            return Results.Ok(new
            {
                items = rows.Where(r => entities.ContainsKey(r.EntityId)).Select(r => new KnowledgeDtos.Event(r.Id, r.Kind, r.OccurredAt, r.Summary, KnowledgeDtos.Summary(entities[r.EntityId]),
                    r.ActorId is { } a && entities.TryGetValue(a, out var actorEntity) ? KnowledgeDtos.Summary(actorEntity) : null,
                    r.Data is null ? null : JsonNode.Parse(r.Data), r.SourceRecordId)),
                total, page = p, pageSize = size,
            });
        });

        // What a raw record became: lineage from the Data Explorer into the graph and memory.
        g.MapGet("/lineage/{recordId:guid}", async (Guid recordId, PrudenceDbContext db, NormalizerRegistry registry, CancellationToken ct) =>
        {
            var r = await db.RawRecords.AsNoTracking().Where(x => x.Id == recordId)
                .Select(x => new { x.Id, x.ConnectorKey, x.Version, x.NormalizedVersion, x.NormalizedAt, x.NormalizationError }).SingleOrDefaultAsync(ct);
            if (r is null) return Problems.NotFound("Record");
            var defines = await db.Entities.AsNoTracking().Where(e => e.PrimaryRecordId == recordId).ToListAsync(ct);
            var relations = await db.Relationships.CountAsync(x => x.SourceRecordId == recordId, ct);
            var events = await db.TimelineEvents.CountAsync(x => x.SourceRecordId == recordId, ct);
            var memory = await db.MemoryItems.CountAsync(x => x.RawRecordId == recordId && x.SupersededAt == null, ct);
            var pendingRefs = await db.UnresolvedReferences.Where(x => x.SourceRecordId == recordId).Select(x => x.RefKey).ToListAsync(ct);
            return Results.Ok(new
            {
                normalizer = registry.For(r.ConnectorKey).Name,
                state = r.NormalizationError is not null ? "failed" : r.NormalizedVersion == r.Version ? "normalized" : "pending",
                r.NormalizedAt, error = r.NormalizationError,
                entities = defines.Select(KnowledgeDtos.Summary), relationships = relations, events, memoryPassages = memory,
                unresolvedReferences = pendingRefs,
            });
        });
    }

    public sealed record ReasonBody(string? Reason);
    public sealed record ReprocessBody(Guid? EntityId, Guid? InstallationId);
    public sealed record MergeBody(Guid IntoId);

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
