using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Knowledge;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Knowledge;

/// <summary>
/// Brings PRUDENCE's own directory into the graph: every member is a person (identity namespace "prudence") and every
/// team a team entity with <c>member_of</c> edges. Members' sign-in addresses anchor e-mail resolution.
/// </summary>
public sealed class DirectorySync(PrudenceDbContext db)
{
    public const string Namespace = "prudence";
    public const string Version = "directory-1";

    /// <summary>A cheap fingerprint of members, names and teams; the worker skips the sync when it has not changed.</summary>
    public async Task<string> SignatureAsync(CancellationToken ct)
    {
        var members = await db.Memberships.Select(m => m.Id + m.User!.DisplayName + m.User.Email).ToListAsync(ct);
        var teams = await db.Teams.Select(t => t.Id + t.Name + t.Description).ToListAsync(ct);
        var teamMembers = await db.TeamMembers.Select(t => t.TeamId.ToString() + t.MembershipId).ToListAsync(ct);
        var all = string.Join("|", members.Order()) + "#" + string.Join("|", teams.Order()) + "#" + string.Join("|", teamMembers.Order());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all)));
    }

    public async Task<IReadOnlyList<(Guid From, Guid To)>> RunAsync(Guid orgId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var merges = new List<(Guid, Guid)>();
        var members = await db.Memberships.Select(m => new { m.Id, m.UserId, m.User!.DisplayName, m.User.Email, m.Title }).ToListAsync(ct);
        var memberIds = members.Select(m => m.UserId.ToString()).ToList();
        var identities = await db.PersonIdentities.Where(i => i.Namespace == Namespace).ToDictionaryAsync(i => i.ExternalId, ct);
        var emails = members.Select(m => m.Email.Trim().ToLowerInvariant()).ToList();
        var byEmail = await db.PersonIdentities.AsNoTracking().Where(i => i.Email != null && emails.Contains(i.Email) && i.Namespace != Namespace && i.Method != "split")
            .Select(i => new { i.Email, i.PersonId }).ToListAsync(ct);

        var personOfMembership = new Dictionary<Guid, Guid>();
        foreach (var m in members)
        {
            var email = m.Email.Trim().ToLowerInvariant();
            if (!identities.TryGetValue(m.UserId.ToString(), out var identity))
            {
                var existing = byEmail.FirstOrDefault(b => b.Email == email)?.PersonId;
                Guid personId;
                if (existing is { } p) personId = p;
                else
                {
                    var person = new KnowledgeEntity(orgId, EntityKinds.Person, $"person:{Guid.CreateVersion7()}", m.DisplayName, now);
                    person.Define(EntityKinds.Person, m.DisplayName, null, null, null, "{}", null, null, null, null, Version, null, null, false, now);
                    db.Entities.Add(person);
                    personId = person.Id;
                }
                identity = new PersonIdentity(orgId, Namespace, m.UserId.ToString(), personId, existing is null ? "directory" : "member_email", now);
                db.PersonIdentities.Add(identity);
                identities[m.UserId.ToString()] = identity;
            }
            identity.Observe(email, m.DisplayName, null, false, null, now);
            personOfMembership[m.Id] = identity.PersonId;
            // Other people already holding this member's address are the same person.
            foreach (var other in byEmail.Where(b => b.Email == email && b.PersonId != identity.PersonId).Select(b => b.PersonId).Distinct())
                merges.Add((other, identity.PersonId));
        }
        await db.SaveChangesAsync(ct);

        // Member names are authoritative for the people they belong to.
        var personIds = personOfMembership.Values.Distinct().ToList();
        var people = await db.Entities.Where(e => personIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        foreach (var m in members)
            if (people.TryGetValue(personOfMembership[m.Id], out var person))
            {
                if (person.Title != m.DisplayName) person.Rename(m.DisplayName);
                person.Define(EntityKinds.Person, m.DisplayName, null, null, null,
                    new System.Text.Json.Nodes.JsonObject { ["title"] = m.Title, ["member"] = true }.ToJsonString(),
                    null, null, null, null, Version, null, null, false, now);
            }

        // Teams and membership edges.
        var teams = await db.Teams.Select(t => new { t.Id, t.Name, t.Description }).ToListAsync(ct);
        var teamKeys = teams.Select(t => TeamKey(t.Id)).ToList();
        var teamEntities = await db.Entities.Where(e => e.Kind == EntityKinds.Team).ToDictionaryAsync(e => e.Key, ct);
        foreach (var t in teams)
        {
            if (!teamEntities.TryGetValue(TeamKey(t.Id), out var entity))
            {
                entity = new KnowledgeEntity(orgId, EntityKinds.Team, TeamKey(t.Id), t.Name, now);
                db.Entities.Add(entity);
                teamEntities[entity.Key] = entity;
            }
            entity.Define(EntityKinds.Team, t.Name, null, "active", null,
                new System.Text.Json.Nodes.JsonObject { ["description"] = t.Description, ["system"] = "PRUDENCE" }.ToJsonString(),
                "/app/administration/teams", null, Namespace, null, Version, null, null, false, now);
        }
        foreach (var gone in teamEntities.Values.Where(e => !teamKeys.Contains(e.Key))) gone.MarkDeletedAtSource(now);
        await db.SaveChangesAsync(ct);

        var desired = (await db.TeamMembers.Select(tm => new { tm.TeamId, tm.MembershipId }).ToListAsync(ct))
            .Where(tm => personOfMembership.ContainsKey(tm.MembershipId) && teamEntities.ContainsKey(TeamKey(tm.TeamId)))
            .Select(tm => (Person: personOfMembership[tm.MembershipId], Team: teamEntities[TeamKey(tm.TeamId)].Id))
            .ToHashSet();
        var current = await db.Relationships.Where(r => r.Method == "directory" && r.Type == RelationTypes.MemberOf && r.ValidTo == null).ToListAsync(ct);
        foreach (var r in current.Where(r => !desired.Contains((r.FromId, r.ToId)))) r.End(now);
        foreach (var (person, team) in desired.Where(d => !current.Any(r => r.FromId == d.Person && r.ToId == d.Team)))
            db.Relationships.Add(new Relationship(orgId, person, RelationTypes.MemberOf, team, null, 0, now, null, false, "directory", 1.0, Version, null, now));
        await db.SaveChangesAsync(ct);
        return merges.Distinct().ToList();
    }

    public static string TeamKey(Guid id) => $"prudence:team:{id}";
}

/// <summary>
/// Corrections people make to the graph: merging and splitting people, accepting or rejecting suggestions. Every edge,
/// event and memory passage follows the person it belongs to.
/// </summary>
public sealed class KnowledgeCurator(PrudenceDbContext db)
{
    /// <summary>Moves everything of <paramref name="fromId"/> onto <paramref name="toId"/> and retires the former.</summary>
    public async Task<bool> MergeAsync(Guid fromId, Guid toId, CancellationToken ct)
    {
        if (fromId == toId) return false;
        var people = await db.Entities.Where(e => (e.Id == fromId || e.Id == toId) && e.Kind == EntityKinds.Person && e.MergedIntoId == null).ToListAsync(ct);
        if (people.Count != 2) return false;
        var from = people.Single(p => p.Id == fromId);

        await db.PersonIdentities.Where(i => i.PersonId == fromId).ExecuteUpdateAsync(s => s.SetProperty(i => i.PersonId, toId).SetProperty(i => i.Method, "merged"), ct);
        await db.Relationships.Where(r => r.FromId == fromId).ExecuteUpdateAsync(s => s.SetProperty(r => r.FromId, toId), ct);
        await db.Relationships.Where(r => r.ToId == fromId).ExecuteUpdateAsync(s => s.SetProperty(r => r.ToId, toId), ct);
        await db.Relationships.Where(r => r.FromId == r.ToId).ExecuteDeleteAsync(ct);
        await db.TimelineEvents.Where(e => e.EntityId == fromId).ExecuteUpdateAsync(s => s.SetProperty(e => e.EntityId, toId), ct);
        await db.TimelineEvents.Where(e => e.ActorId == fromId).ExecuteUpdateAsync(s => s.SetProperty(e => e.ActorId, toId), ct);
        await db.MemoryItems.Where(m => m.EntityId == fromId).ExecuteUpdateAsync(s => s.SetProperty(m => m.EntityId, toId), ct);
        await db.MemoryItems.Where(m => m.AuthorId == fromId).ExecuteUpdateAsync(s => s.SetProperty(m => m.AuthorId, toId), ct);
        await db.IdentitySuggestions.Where(s => s.Status == "open" && (s.PersonAId == fromId || s.PersonBId == fromId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "obsolete").SetProperty(x => x.DecidedAt, DateTimeOffset.UtcNow), ct);
        from.MergeInto(toId);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Detaches one identity into a new person. The records it appears in are normalized again, so edges, events and
    /// memory re-derive against the right person.
    /// </summary>
    public async Task<KnowledgeEntity?> SplitAsync(Guid identityId, CancellationToken ct)
    {
        var identity = await db.PersonIdentities.SingleOrDefaultAsync(i => i.Id == identityId, ct);
        if (identity is null) return null;
        var others = await db.PersonIdentities.CountAsync(i => i.PersonId == identity.PersonId && i.Id != identityId, ct);
        if (others == 0) return null;

        var now = DateTimeOffset.UtcNow;
        var name = identity.DisplayName ?? identity.Handle ?? identity.Email ?? "Unnamed person";
        var person = new KnowledgeEntity(identity.OrganizationId, EntityKinds.Person, $"person:{Guid.CreateVersion7()}", name, now);
        person.Define(EntityKinds.Person, name, null, null, null, "{}", null, null, null, null, "resolver", null, null, false, now);
        db.Entities.Add(person);
        identity.MoveTo(person.Id, "split");
        await db.SaveChangesAsync(ct);

        var records = await db.Relationships.Where(r => r.ViaIdentityId == identityId && r.SourceRecordId != null).Select(r => r.SourceRecordId!.Value)
            .Union(db.TimelineEvents.Where(e => e.ViaIdentityId == identityId && e.SourceRecordId != null).Select(e => e.SourceRecordId!.Value))
            .Union(db.MemoryItems.Where(m => m.ViaIdentityId == identityId).Select(m => m.RawRecordId))
            .ToListAsync(ct);
        if (records.Count > 0)
            await db.RawRecords.Where(r => records.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.NormalizedVersion, 0), ct);
        return person;
    }

    /// <summary>
    /// Suggests (never performs) merges between people whose identities share a full name across systems, or whose
    /// handle equals another's e-mail local part. Pairs already decided are not suggested again.
    /// </summary>
    public async Task<int> SuggestAsync(Guid orgId, CancellationToken ct)
    {
        const string sql = """
            WITH ids AS (
                SELECT i.person_id, i.namespace, lower(regexp_replace(trim(i.display_name), '\s+', ' ', 'g')) AS name, lower(i.handle) AS handle, i.email
                FROM person_identities i JOIN entities e ON e.id = i.person_id
                WHERE i.organization_id = {0} AND NOT i.is_bot AND e.merged_into_id IS NULL AND i.method <> 'split'
            ), pairs AS (
                SELECT a.person_id AS pa, b.person_id AS pb, 'same_name' AS reason, 'Both are named "' || min(a.name) || '"' AS detail
                FROM ids a JOIN ids b ON a.name = b.name AND a.person_id < b.person_id AND a.namespace <> b.namespace
                WHERE a.name LIKE '% %' AND length(a.name) >= 5
                GROUP BY a.person_id, b.person_id
                UNION ALL
                SELECT least(a.person_id, b.person_id), greatest(a.person_id, b.person_id), 'handle_matches_email',
                       'Handle "' || min(a.handle) || '" matches the e-mail ' || min(b.email)
                FROM ids a JOIN ids b ON a.handle = split_part(b.email, '@', 1) AND a.person_id <> b.person_id
                WHERE length(a.handle) >= 4
                GROUP BY a.person_id, b.person_id
            )
            INSERT INTO identity_suggestions (id, organization_id, person_a_id, person_b_id, reason, detail, status, created_at)
            SELECT gen_random_uuid(), {0}, pa, pb, min(reason), left(min(detail), 500), 'open', now()
            FROM pairs GROUP BY pa, pb
            ON CONFLICT (organization_id, person_a_id, person_b_id) DO NOTHING
            """;
        return await db.Database.ExecuteSqlRawAsync(sql, [orgId], ct);
    }

    /// <summary>Accepting keeps the person who is a PRUDENCE member (or the one seen first) and merges the other into them.</summary>
    public async Task<(bool Ok, Guid? KeptId)> AcceptAsync(IdentitySuggestion suggestion, Guid userId, CancellationToken ct)
    {
        var member = await db.PersonIdentities.Where(i => (i.PersonId == suggestion.PersonAId || i.PersonId == suggestion.PersonBId) && i.Namespace == DirectorySync.Namespace)
            .Select(i => (Guid?)i.PersonId).FirstOrDefaultAsync(ct);
        var keep = member ?? suggestion.PersonAId;
        var drop = keep == suggestion.PersonAId ? suggestion.PersonBId : suggestion.PersonAId;
        if (!await MergeAsync(drop, keep, ct)) return (false, null);
        var fresh = await db.IdentitySuggestions.SingleAsync(s => s.Id == suggestion.Id, ct);
        fresh.Decide("accepted", userId, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return (true, keep);
    }
}
