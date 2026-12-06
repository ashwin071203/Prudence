using Microsoft.EntityFrameworkCore;
using Npgsql;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Knowledge;

public sealed record MemoryQuery(string Text, string? Kind = null, string? Tag = null, DateTimeOffset? From = null, DateTimeOffset? To = null,
    Guid? EntityId = null, bool IncludeOutdated = false, int Limit = 20);

public sealed record MemoryScore(double Total, int? KeywordRank, double? Similarity, double Recency);

public sealed record MemoryHit(Guid Id, MemoryScore Score);

public sealed record MemorySearchResult(string Mode, string? ModeReason, IReadOnlyList<MemoryHit> Hits);

/// <summary>
/// Hybrid retrieval over organizational memory, always inside one organization:
/// <list type="number">
/// <item>Keyword: PostgreSQL full-text search (English stemming), falling back to a substring match.</item>
/// <item>Semantic: cosine similarity over pgvector embeddings, when the embedding model is available.</item>
/// <item>The two rankings are fused with reciprocal-rank fusion, then gently weighted towards recent passages.</item>
/// </list>
/// Superseded passages (the source changed), passages from records deleted at the source and anything marked outdated
/// are excluded unless explicitly requested. Identical passages from several sources collapse into one.
/// </summary>
public sealed class MemorySearch(PrudenceDbContext db, IEmbeddingProvider embeddings, MemoryOptions options, EmbeddingStatus status, ILogger<MemorySearch> log)
{
    private const int Candidates = 60;
    private const double RrfK = 60;
    private const double RecencyHalfLifeDays = 180;

    public async Task<MemorySearchResult> SearchAsync(Guid orgId, MemoryQuery q, CancellationToken ct)
    {
        var text = q.Text.Trim();
        var keyword = await KeywordAsync(orgId, text, q, ct);

        List<(Guid Id, double Similarity)> semantic = [];
        string mode = "hybrid";
        string? reason = null;
        if (!options.EmbeddingsEnabled)
        {
            mode = "keyword";
            reason = "Semantic search is turned off on this server.";
        }
        else
        {
            try
            {
                var vector = (await embeddings.EmbedAsync([text], query: true, ct))[0];
                semantic = await SemanticAsync(orgId, vector, q, ct);
            }
            catch (EmbeddingUnavailableException ex)
            {
                mode = "keyword";
                reason = ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Semantic search failed; falling back to keyword search");
                mode = "keyword";
                reason = "Semantic search failed; showing keyword matches only.";
            }
            if (mode == "hybrid" && status.State == "working") reason = "Some passages are still being embedded; they are found by keyword until then.";
        }

        // Reciprocal-rank fusion of both rankings.
        var scores = new Dictionary<Guid, (double Rrf, int? K, double? S)>();
        for (var i = 0; i < keyword.Count; i++)
            scores[keyword[i]] = (1 / (RrfK + i + 1), i + 1, null);
        for (var i = 0; i < semantic.Count; i++)
        {
            var (id, sim) = semantic[i];
            var prev = scores.GetValueOrDefault(id);
            scores[id] = (prev.Rrf + 1 / (RrfK + i + 1), prev.K, sim);
        }
        if (scores.Count == 0) return new MemorySearchResult(mode, reason, []);

        var ids = scores.Keys.ToList();
        var meta = await db.MemoryItems.AsNoTracking().Where(m => ids.Contains(m.Id))
            .Select(m => new { m.Id, m.OccurredAt, m.CreatedAt, m.ContentHash }).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var hits = meta.Select(m =>
            {
                var (rrf, k, s) = scores[m.Id];
                var age = Math.Max(0, (now - (m.OccurredAt ?? m.CreatedAt)).TotalDays);
                var recency = 0.8 + 0.2 * Math.Pow(0.5, age / RecencyHalfLifeDays);
                return (m.ContentHash, Hit: new MemoryHit(m.Id, new MemoryScore(Math.Round(rrf * recency * 1000, 3), k, s is null ? null : Math.Round(s.Value, 3), Math.Round(recency, 3))));
            })
            .OrderByDescending(h => h.Hit.Score.Total)
            .DistinctBy(h => h.ContentHash)
            .Take(Math.Clamp(q.Limit, 1, 50))
            .Select(h => h.Hit)
            .ToList();
        return new MemorySearchResult(mode, reason, hits);
    }

    private const string Filters = """
          AND m.superseded_at IS NULL
          AND (@outdated OR (m.outdated_at IS NULL AND NOT EXISTS (SELECT 1 FROM entities e WHERE e.id = m.entity_id AND (e.outdated_at IS NOT NULL OR e.deleted_at_source IS NOT NULL))))
          AND (@kind IS NULL OR m.kind = @kind)
          AND (@tag IS NULL OR @tag = ANY(m.tags))
          AND (@from IS NULL OR m.occurred_at >= @from)
          AND (@to IS NULL OR m.occurred_at < @to)
          AND (@entity IS NULL OR m.entity_id = @entity)
        """;

    private async Task<List<Guid>> KeywordAsync(Guid orgId, string text, MemoryQuery q, CancellationToken ct)
    {
        var ids = await QueryIdsAsync($"""
            SELECT m.id FROM memory_items m, websearch_to_tsquery('english', @q) query
            WHERE m.organization_id = @org AND m.search_vector @@ query {Filters}
            ORDER BY ts_rank_cd(m.search_vector, query, 32) DESC, m.occurred_at DESC NULLS LAST
            LIMIT {Candidates}
            """, orgId, text, q, null, ct);
        if (ids.Count >= 5 || text.Length < 3) return ids;
        // Identifiers and partial words ("ABC-12", "checko") are not full-text tokens; fall back to a substring match.
        var like = await QueryIdsAsync($"""
            SELECT m.id FROM memory_items m
            WHERE m.organization_id = @org AND (m.text ILIKE @like OR m.title ILIKE @like) {Filters}
            ORDER BY m.occurred_at DESC NULLS LAST
            LIMIT {Candidates}
            """, orgId, text, q, null, ct);
        return ids.Concat(like.Where(i => !ids.Contains(i))).ToList();
    }

    private async Task<List<(Guid, double)>> SemanticAsync(Guid orgId, float[] vector, MemoryQuery q, CancellationToken ct)
    {
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.id, 1 - (m.embedding <=> @v::vector) AS similarity FROM memory_items m
                WHERE m.organization_id = @org AND m.embedded_at IS NOT NULL {Filters}
                ORDER BY m.embedding <=> @v::vector
                LIMIT {Candidates}
                """;
            Bind(cmd, orgId, "", q);
            cmd.Parameters.AddWithValue("v", VectorSql.Literal(vector));
            var results = new List<(Guid, double)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var sim = reader.GetDouble(1);
                if (sim >= options.MinSimilarity) results.Add((reader.GetGuid(0), sim));
            }
            return results;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task<List<Guid>> QueryIdsAsync(string sql, Guid orgId, string text, MemoryQuery q, object? _, CancellationToken ct)
    {
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            Bind(cmd, orgId, text, q);
            var ids = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
            return ids;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static void Bind(NpgsqlCommand cmd, Guid orgId, string text, MemoryQuery q)
    {
        cmd.Parameters.AddWithValue("org", orgId);
        cmd.Parameters.AddWithValue("q", text);
        cmd.Parameters.AddWithValue("like", "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        cmd.Parameters.AddWithValue("outdated", q.IncludeOutdated);
        cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)q.Kind ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tag", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)q.Tag ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("from", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)q.From ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)q.To ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("entity", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)q.EntityId ?? DBNull.Value });
    }
}
