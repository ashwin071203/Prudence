using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Knowledge;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Knowledge;

public sealed record KnowledgeOptions
{
    public bool WorkerEnabled { get; init; } = true;
    public int BatchSize { get; init; } = 200;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Bump when the engine's derivation rules change; every raw record is then normalized again.</summary>
public static class KnowledgePipeline
{
    public const int Version = 2;
}

public sealed record BatchResult(int Records, int Failed, int EntitiesTouched, int RelationsWritten, int MemoryWritten, IReadOnlyList<(Guid From, Guid To)> EmailMerges);

/// <summary>
/// Turns raw records into the organizational graph and memory, inside the current tenant. Deterministic and idempotent:
/// normalizing the same record version twice yields the same entities, edges, events and memory.
/// <list type="bullet">
/// <item>Entities are upserted by canonical key; mentioned-but-unread entities are stubs until their own record arrives.</item>
/// <item>People are resolved from identities by exact id, then by e-mail (also to PRUDENCE members); names only suggest.</item>
/// <item>Edges are owned by the record that asserts them. When the record changes and no longer asserts an edge, the
/// edge ends (it becomes history); when only the derivation changed (reprocessing), the edge is re-derived.</item>
/// <item>Memory passages are versioned with the record; earlier passages are superseded, never silently rewritten.</item>
/// </list>
/// </summary>
public sealed class NormalizationEngine(PrudenceDbContext db, NormalizerRegistry registry, ILogger<NormalizationEngine> log)
{
    private sealed record Prepared(RawRecord Record, INormalizer Normalizer, NormalizationResult Result);

    public async Task<BatchResult> RunBatchAsync(int batchSize, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var records = await db.RawRecords
            .Where(r => r.NormalizedVersion != r.Version)
            .OrderBy(r => r.ChangedAt).ThenBy(r => r.Id)
            .Take(batchSize)
            .ToListAsync(ct);
        if (records.Count == 0) return new BatchResult(0, 0, 0, 0, 0, []);
        var orgId = records[0].OrganizationId;

        var installationIds = records.Select(r => r.InstallationId).Distinct().ToList();
        var installations = await db.IntegrationInstallations.AsNoTracking().Where(i => installationIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ConnectorKey, i.ConfigJson }).ToDictionaryAsync(i => i.Id, ct);
        var resourceKeys = records.Select(r => r.ResourceKey).Distinct().ToList();
        var resources = (await db.DiscoveredResources.AsNoTracking()
                .Where(d => installationIds.Contains(d.InstallationId) && resourceKeys.Contains(d.Key))
                .Select(d => new { d.InstallationId, d.Key, d.Name, d.Type }).ToListAsync(ct))
            .ToDictionary(d => (d.InstallationId, d.Key));

        // 1. Normalize (pure). A record a normalizer cannot read is marked with the error and skipped, not retried forever.
        var prepared = new List<Prepared>();
        var failed = 0;
        foreach (var record in records)
        {
            // The record names the connector (and version) that produced it; the installation is the fallback.
            installations.TryGetValue(record.InstallationId, out var inst);
            var connectorKey = !string.IsNullOrEmpty(record.ConnectorKey) ? record.ConnectorKey : inst?.ConnectorKey ?? "";
            var normalizer = registry.For(connectorKey);
            try
            {
                var data = JsonNode.Parse(record.Data) as JsonObject ?? [];
                resources.TryGetValue((record.InstallationId, record.ResourceKey), out var resource);
                var config = inst is null ? new Dictionary<string, string>() : Config(inst.ConfigJson);
                var input = new NormalizationInput(record.Id, record.InstallationId, connectorKey, record.ResourceKey, resource?.Type, resource?.Name,
                    record.Stream, record.ExternalId, data, record.Title, record.SourceUrl, record.ProviderUpdatedAt, record.Deleted, config);
                prepared.Add(new Prepared(record, normalizer, normalizer.Normalize(input)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                log.LogWarning(ex, "Normalizer {Normalizer} failed on record {Record}", normalizer.Name, record.Id);
                record.MarkNormalized(KnowledgePipeline.Version, now, $"{normalizer.Name} could not read this record: {ex.GetType().Name}.");
            }
        }

        // 2. Load everything the batch refers to, in a handful of queries.
        var keys = prepared.SelectMany(p => p.Result.Entities.Select(e => e.Key)
                .Concat(Refs(p.Result).Where(r => r.Key is not null).Select(r => r.Key!)))
            .Distinct().ToList();
        var entities = await db.Entities.Where(e => keys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, ct);
        var refKeys = prepared.SelectMany(p => Refs(p.Result)).Where(r => r.RefKey is not null).Select(r => r.RefKey!).Distinct().ToList();
        var byRef = (await db.Entities.AsNoTracking().Where(e => e.RefKey != null && refKeys.Contains(e.RefKey) && !e.IsStub && e.MergedIntoId == null)
                .Select(e => new { e.RefKey, e.Id }).ToListAsync(ct))
            .GroupBy(e => e.RefKey!).ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        var identityDrafts = prepared.SelectMany(p => p.Result.Identities.Select(i => (Identity: i, p.Record.InstallationId))).ToList();
        var identityKeys = identityDrafts.Select(i => i.Identity.Key).Distinct().ToList();
        var identities = await db.PersonIdentities.Where(i => identityKeys.Contains(i.Namespace + "|" + i.ExternalId))
            .ToDictionaryAsync(i => i.Namespace + "|" + i.ExternalId, ct);
        var emails = identityDrafts.Select(i => i.Identity.Email).Where(e => e is not null).Distinct().ToList();
        var byEmail = (await db.PersonIdentities.AsNoTracking().Where(i => i.Email != null && emails.Contains(i.Email) && i.Method != "split")
                .Select(i => new { i.Email, i.PersonId }).ToListAsync(ct))
            .GroupBy(i => i.Email!).ToDictionary(g => g.Key, g => g.First().PersonId);
        var upperEmails = emails.Select(e => e!.ToUpperInvariant()).ToList();
        // PRUDENCE members (via the directory identities created by DirectorySync) own their sign-in address.
        var members = await (from m in db.Memberships
                             join u in db.Users on m.UserId equals u.Id
                             where upperEmails.Contains(u.NormalizedEmail)
                             select new { u.Id, u.NormalizedEmail }).ToListAsync(ct);
        var memberIds = members.Select(m => m.Id.ToString()).ToList();
        var directory = await db.PersonIdentities.AsNoTracking().Where(i => i.Namespace == DirectorySync.Namespace && memberIds.Contains(i.ExternalId))
            .ToDictionaryAsync(i => i.ExternalId, i => i.PersonId, ct);
        var memberPeople = members.Where(m => directory.ContainsKey(m.Id.ToString()))
            .ToDictionary(m => m.NormalizedEmail.ToLowerInvariant(), m => directory[m.Id.ToString()]);

        // 3. Resolve identities to people.
        var personFor = new Dictionary<string, (Guid PersonId, Guid IdentityId)>();
        var touchedPeople = new Dictionary<Guid, KnowledgeEntity>();
        var emailMerges = new List<(Guid From, Guid To)>();
        foreach (var (draft, installationId) in identityDrafts)
        {
            if (identities.TryGetValue(draft.Key, out var identity))
            {
                var hadEmail = identity.Email;
                identity.Observe(draft.Email, draft.DisplayName, draft.Handle, draft.IsBot, installationId, now);
                // An identity that just revealed its e-mail joins the person who already owns that address.
                if (hadEmail is null && draft.Email is not null && identity.Method != "split"
                    && (byEmail.TryGetValue(draft.Email, out var owner) || memberPeople.TryGetValue(draft.Email, out owner)) && owner != identity.PersonId)
                    emailMerges.Add((identity.PersonId, owner));
                if (draft.Email is not null) byEmail.TryAdd(draft.Email, identity.PersonId);
            }
            else
            {
                Guid personId;
                string method;
                if (draft.Email is not null && byEmail.TryGetValue(draft.Email, out var existing)) { personId = existing; method = "email"; }
                else if (draft.Email is not null && memberPeople.TryGetValue(draft.Email, out var member)) { personId = member; method = "member_email"; }
                else
                {
                    var person = new KnowledgeEntity(orgId, EntityKinds.Person, $"person:{Guid.CreateVersion7()}", PersonName(draft), now);
                    person.Define(EntityKinds.Person, PersonName(draft), null, null, null, "{}", null, null, null, null, "resolver", null, null, false, now);
                    db.Entities.Add(person);
                    entities[person.Key] = person;
                    touchedPeople[person.Id] = person;
                    personId = person.Id;
                    method = "new";
                }
                identity = new PersonIdentity(orgId, draft.Namespace, draft.ExternalId, personId, method, now);
                identity.Observe(draft.Email, draft.DisplayName, draft.Handle, draft.IsBot, installationId, now);
                db.PersonIdentities.Add(identity);
                identities[draft.Key] = identity;
                if (draft.Email is not null) byEmail.TryAdd(draft.Email, personId);
            }
            personFor[draft.Key] = (identity.PersonId, identity.Id);
        }
        // Give people a readable name once one is known.
        var personIds = personFor.Values.Select(p => p.PersonId).Distinct().ToList();
        foreach (var person in await db.Entities.Where(e => personIds.Contains(e.Id)).ToListAsync(ct))
        {
            touchedPeople[person.Id] = person;
            var best = identities.Values.Where(i => i.PersonId == person.Id)
                .OrderByDescending(i => i.Namespace == "prudence").ThenByDescending(i => (i.DisplayName ?? "").Contains(' '))
                .Select(i => i.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (best is not null && IsPlaceholder(person.Title) && best != person.Title) person.Rename(best);
        }

        // 4. Entities.
        var touched = 0;
        foreach (var (record, normalizer, result) in prepared)
        {
            foreach (var draft in result.Entities.OrderByDescending(e => e.Primary))
            {
                if (!entities.TryGetValue(draft.Key, out var entity))
                {
                    entity = new KnowledgeEntity(orgId, draft.Kind, draft.Key, draft.Title, now);
                    db.Entities.Add(entity);
                    entities[draft.Key] = entity;
                }
                if (draft.Primary)
                    entity.Define(draft.Kind, draft.Title, draft.RefKey, draft.Status, draft.StatusCategory, (draft.Attributes ?? []).ToJsonString(), draft.SourceUrl,
                        record.InstallationId, record.ConnectorKey, record.Id, normalizer.Version, draft.CreatedAt, draft.UpdatedAt, record.Deleted,
                        record.Deleted ? record.DeletedAt ?? now : now);
                else if (entity.IsStub)
                {
                    entity.Mention(draft.RefKey, record.InstallationId, record.ConnectorKey, now);
                    if (IsGeneric(entity.Title) && !IsGeneric(draft.Title)) entity.Rename(draft.Title);
                }
                touched++;
            }
        }

        Guid? Resolve(EntityRef? r, out Guid? viaIdentity)
        {
            viaIdentity = null;
            if (r is null) return null;
            if (r.Key is not null) return entities.TryGetValue(r.Key, out var e) ? e.Id : null;
            if (r.Identity is not null && personFor.TryGetValue(r.Identity.Key, out var p)) { viaIdentity = p.IdentityId; return p.PersonId; }
            if (r.RefKey is not null && byRef.TryGetValue(r.RefKey, out var ids) && ids.Count == 1) return ids[0];
            return null;
        }

        // 5. Relationships (owned by their record), timeline events and memory.
        var recordIds = prepared.Select(p => p.Record.Id).ToList();
        var existingRelations = (await db.Relationships.Where(r => r.SourceRecordId != null && recordIds.Contains(r.SourceRecordId.Value)).ToListAsync(ct))
            .ToLookup(r => r.SourceRecordId!.Value);
        var oldUnresolved = await db.UnresolvedReferences.Where(u => recordIds.Contains(u.SourceRecordId)).ToListAsync(ct);
        db.UnresolvedReferences.RemoveRange(oldUnresolved);
        var eventKeys = prepared.SelectMany(p => p.Result.Events.Select(e => e.Key)).Concat(prepared.Where(p => p.Record.Deleted).Select(p => DeletedKey(p.Record))).Distinct().ToList();
        var existingEvents = await db.TimelineEvents.Where(e => eventKeys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, ct);
        var existingMemory = (await db.MemoryItems.Where(m => recordIds.Contains(m.RawRecordId) && m.SupersededAt == null).ToListAsync(ct))
            .ToLookup(m => m.RawRecordId);

        var relationsWritten = 0;
        var memoryWritten = 0;
        foreach (var (record, normalizer, result) in prepared)
        {
            var changedAtSource = TextTools.Time(record.ProviderUpdatedAt) ?? record.ChangedAt;
            var unresolved = new HashSet<string>();

            // Relationships.
            var old = existingRelations[record.Id].ToList();
            var kept = new HashSet<Guid>();
            var seen = new HashSet<(Guid, string, Guid, DateTimeOffset?)>();
            foreach (var draft in result.Relations)
            {
                var from = Resolve(draft.From, out var viaFrom);
                var to = Resolve(draft.To, out var viaTo);
                if (from is null || to is null)
                {
                    foreach (var r in new[] { draft.From, draft.To })
                        // Not synced yet: remember it. (An ambiguous key — two matching entities — is not pending; it stays unlinked.)
                        if (r.RefKey is not null && !byRef.ContainsKey(r.RefKey)) unresolved.Add(r.RefKey);
                    continue;
                }
                if (from == to || !seen.Add((from.Value, draft.Type, to.Value, draft.ValidFrom))) continue;
                var via = viaFrom ?? viaTo;
                var match = old.FirstOrDefault(o => !kept.Contains(o.Id) && o.FromId == from && o.ToId == to && o.Type == draft.Type
                    && (draft.HasExplicitPeriod ? o.ExplicitPeriod && o.ValidFrom == draft.ValidFrom : !o.ExplicitPeriod && o.ValidTo == null));
                if (match is not null)
                {
                    match.Reassert(record.Version, draft.ValidTo, draft.Confidence, normalizer.Version, via, now);
                    kept.Add(match.Id);
                }
                else
                {
                    var rel = new Relationship(orgId, from.Value, draft.Type, to.Value, record.Id, record.Version,
                        // Without provider history, an edge holds "as observed": from first sight, or from the change that introduced it.
                        draft.ValidFrom ?? (record.Version == 1 ? record.FirstSeenAt : changedAtSource), draft.ValidTo, draft.HasExplicitPeriod,
                        draft.Method, draft.Confidence, normalizer.Version, via, now);
                    db.Relationships.Add(rel);
                    kept.Add(rel.Id);
                }
                relationsWritten++;
            }
            foreach (var o in old.Where(o => !kept.Contains(o.Id)))
            {
                if (record.Deleted) o.End(record.DeletedAt ?? now);
                // The source changed: what it no longer asserts is history.
                else if (o.SourceRecordVersion != record.Version) { if (o.ValidTo is null) o.End(changedAtSource); }
                // Same content, new derivation (reprocessing, identity split): the old edge was never asserted.
                else db.Relationships.Remove(o);
            }
            if (record.Deleted)
                foreach (var o in old.Where(o => kept.Contains(o.Id) && o.ValidTo is null)) o.End(record.DeletedAt ?? now);
            foreach (var refKey in unresolved.Take(TextTools.MaxReferencesPerText))
                db.UnresolvedReferences.Add(new UnresolvedReference(orgId, record.Id, refKey));

            // Timeline.
            foreach (var draft in result.Events.DistinctBy(e => e.Key))
            {
                var subject = Resolve(draft.Subject, out _);
                if (subject is null) continue;
                var actor = Resolve(draft.Actor, out var viaActor);
                if (!existingEvents.TryGetValue(draft.Key, out var ev))
                {
                    ev = new TimelineEvent(orgId, draft.Key, subject.Value, draft.Kind, draft.OccurredAt, draft.Summary);
                    db.TimelineEvents.Add(ev);
                    existingEvents[draft.Key] = ev;
                }
                ev.Set(subject.Value, draft.Kind, draft.OccurredAt, draft.Summary, actor, viaActor, draft.Data?.ToJsonString(), record.Id, normalizer.Version);
            }
            var primary = result.Entities.FirstOrDefault(e => e.Primary);
            if (record.Deleted && primary is not null && entities.TryGetValue(primary.Key, out var deletedEntity))
            {
                var key = DeletedKey(record);
                if (!existingEvents.TryGetValue(key, out var ev))
                {
                    ev = new TimelineEvent(orgId, key, deletedEntity.Id, "deleted_at_source", record.DeletedAt ?? now, $"No longer returned by the source: {TextTools.Clip(deletedEntity.Title, 160)}");
                    db.TimelineEvents.Add(ev);
                    existingEvents[key] = ev;
                }
                ev.Set(deletedEntity.Id, "deleted_at_source", record.DeletedAt ?? now, $"No longer returned by the source: {TextTools.Clip(deletedEntity.Title, 160)}", null, null, null, record.Id, normalizer.Version);
            }

            // Memory: passages are versioned with the record.
            var current = existingMemory[record.Id].OrderBy(m => m.ChunkIndex).ToList();
            var passages = record.Deleted ? [] : result.Memory.SelectMany(m => TextTools.Chunk(m.Text).Select(t => (Draft: m, Text: t))).Take(200).ToList();
            for (var i = 0; i < passages.Count; i++)
            {
                var (draft, text) = passages[i];
                var subject = Resolve(draft.Subject, out _);
                var author = Resolve(draft.Author, out var viaAuthor);
                var hash = Hash($"{draft.Title}\n{text}");
                var existing = current.FirstOrDefault(m => m.ChunkIndex == i);
                MemoryItem item;
                if (existing is not null && existing.RecordVersion == record.Version)
                {
                    item = existing;
                    if (existing.ContentHash != hash) existing.ResetEmbedding();
                }
                else
                {
                    existing?.Supersede(now);
                    item = new MemoryItem(orgId, record.Id, record.Version, i, record.InstallationId);
                    db.MemoryItems.Add(item);
                }
                item.Set(subject, author, viaAuthor, draft.Kind, draft.Title, text, hash, [.. TextTools.Signals(text)], draft.OccurredAt, draft.SourceUrl ?? record.SourceUrl, normalizer.Version);
                memoryWritten++;
            }
            foreach (var extra in current.Where(m => m.ChunkIndex >= passages.Count))
            {
                if (extra.RecordVersion == record.Version && !record.Deleted) db.MemoryItems.Remove(extra);
                else extra.Supersede(now);
            }

            record.MarkNormalized(KnowledgePipeline.Version, now);
        }

        await db.SaveChangesAsync(ct);

        // 6. References that can now be resolved: re-normalize the records that made them.
        if (prepared.Any(p => p.Result.Entities.Any(e => e.Primary && e.RefKey is not null)))
            await ResolvePendingReferencesAsync(ct);

        return new BatchResult(records.Count, failed, touched, relationsWritten, memoryWritten, emailMerges.Distinct().ToList());
    }

    /// <summary>Requeues records whose text references now point at an entity that exists.</summary>
    public async Task<int> ResolvePendingReferencesAsync(CancellationToken ct)
    {
        var ready = await db.UnresolvedReferences
            .Where(u => db.Entities.Count(e => e.RefKey == u.RefKey && !e.IsStub && e.MergedIntoId == null) == 1)
            .Select(u => u.SourceRecordId).Distinct().ToListAsync(ct);
        if (ready.Count == 0) return 0;
        await db.RawRecords.Where(r => ready.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.NormalizedVersion, 0), ct);
        await db.UnresolvedReferences.Where(u => ready.Contains(u.SourceRecordId)).ExecuteDeleteAsync(ct);
        return ready.Count;
    }

    private static IEnumerable<EntityRef> Refs(NormalizationResult r) =>
        r.Relations.SelectMany(x => new[] { x.From, x.To })
            .Concat(r.Events.Select(e => e.Subject))
            .Concat(r.Events.Where(e => e.Actor is not null).Select(e => e.Actor!))
            .Concat(r.Memory.Where(m => m.Subject is not null).Select(m => m.Subject!))
            .Concat(r.Memory.Where(m => m.Author is not null).Select(m => m.Author!));

    private static string DeletedKey(RawRecord r) => $"deleted:{r.Id}:{r.DeletedAt?.ToUnixTimeSeconds()}";

    public static string PersonName(IdentityRef i) =>
        !string.IsNullOrWhiteSpace(i.DisplayName) ? i.DisplayName.Trim() : i.Handle ?? i.Email ?? "Unnamed person";

    private static bool IsPlaceholder(string title) => title == "Unnamed person" || title.Contains('@') || !title.Contains(' ');

    private static bool IsGeneric(string title) => title is "Notion page" or "Notion database" or "Drive folder";

    private static Dictionary<string, string> Config(string json)
    {
        var result = new Dictionary<string, string>();
        if (JsonNode.Parse(json) is JsonObject o)
            foreach (var (k, v) in o)
                if (v is JsonValue value && value.TryGetValue<string>(out var s)) result[k] = s;
        return result;
    }

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
