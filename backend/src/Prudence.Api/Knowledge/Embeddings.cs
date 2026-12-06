using Prudence.Api.Observability;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Knowledge;

public sealed record MemoryOptions
{
    /// <summary>Compute embeddings with a local model. Off: memory search is keyword-only and says so.</summary>
    public bool EmbeddingsEnabled { get; init; } = true;
    /// <summary>An Ollama embedding model producing <see cref="Dimensions"/>-dimensional vectors (default nomic-embed-text, Apache-2.0).</summary>
    public string EmbeddingModel { get; init; } = "nomic-embed-text";
    /// <summary>Fixed by the database column (vector(768)). A model with another size is refused, not truncated.</summary>
    public int Dimensions { get; init; } = 768;
    /// <summary>Task prefixes nomic-embed-text expects; set both empty for models without them.</summary>
    public string DocumentPrefix { get; init; } = "search_document: ";
    public string QueryPrefix { get; init; } = "search_query: ";
    public int BatchSize { get; init; } = 16;
    /// <summary>Passages less similar than this to the query are not returned by the semantic leg of search.</summary>
    public double MinSimilarity { get; init; } = 0.5;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Turns text into vectors. Implementations must be deterministic for a given model.</summary>
public interface IEmbeddingProvider
{
    string Model { get; }
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, bool query, CancellationToken ct);
}

public sealed class EmbeddingUnavailableException(string message) : Exception(message);

/// <summary>Local embeddings through Ollama's /api/embed. Nothing leaves the machine.</summary>
public sealed class OllamaEmbeddingProvider(IHttpClientFactory http, IConfiguration config, MemoryOptions options) : IEmbeddingProvider
{
    public string Model => options.EmbeddingModel;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, bool query, CancellationToken ct)
    {
        var baseUrl = config["Ollama:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new EmbeddingUnavailableException("No Ollama endpoint is configured (Ollama__BaseUrl).");
        var prefix = query ? options.QueryPrefix : options.DocumentPrefix;
        var client = http.CreateClient("ollama");
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync(baseUrl.TrimEnd('/') + "/api/embed",
                new { model = options.EmbeddingModel, input = texts.Select(t => prefix + t).ToArray(), truncate = true }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new EmbeddingUnavailableException($"Ollama is not reachable at {baseUrl}.");
        }
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = (JsonNode.Parse(body) as JsonObject)?["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}";
                throw new EmbeddingUnavailableException(error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    ? $"The embedding model '{options.EmbeddingModel}' is not installed. Run: ollama pull {options.EmbeddingModel}"
                    : $"Ollama could not embed: {error}");
            }
            var vectors = ((JsonNode.Parse(body) as JsonObject)?["embeddings"] as JsonArray ?? [])
                .Select(v => (v as JsonArray ?? []).Select(x => x!.GetValue<float>()).ToArray()).ToList();
            if (vectors.Count != texts.Count) throw new EmbeddingUnavailableException("Ollama returned an unexpected number of embeddings.");
            if (vectors.Any(v => v.Length != options.Dimensions))
                throw new EmbeddingUnavailableException($"'{options.EmbeddingModel}' produces {vectors[0].Length}-dimensional vectors; PRUDENCE stores {options.Dimensions}. Choose a {options.Dimensions}-dimensional model.");
            return vectors;
        }
    }
}

/// <summary>What the embedding pipeline is doing right now, for the Memory page and the platform health view.</summary>
public sealed class EmbeddingStatus
{
    public volatile string State = "starting";
    public string? Message;
    public DateTimeOffset? LastSuccessAt;
    public DateTimeOffset? LastAttemptAt;
}

public sealed class EmbeddingSignal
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

public static class VectorSql
{
    /// <summary>pgvector's text form, e.g. "[0.1,0.2]". Passed as a parameter and cast with ::vector.</summary>
    public static string Literal(float[] v)
    {
        var sb = new StringBuilder(v.Length * 10).Append('[');
        for (var i = 0; i < v.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(v[i].ToString("R", CultureInfo.InvariantCulture));
        }
        return sb.Append(']').ToString();
    }
}

/// <summary>
/// Embeds memory passages that have none yet. Vectors carry no tenant data beyond their row, so passages are read
/// across tenants by id; a vector is written only if the passage's text is unchanged since it was read.
/// </summary>
public sealed class EmbeddingWorker(IServiceScopeFactory scopes, MemoryOptions options, EmbeddingStatus status, EmbeddingSignal signal,
    ILogger<EmbeddingWorker> log, KnowledgeOptions knowledge) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!knowledge.WorkerEnabled) { status.State = "disabled"; status.Message = "The knowledge worker is disabled on this instance."; return; }
        if (!options.EmbeddingsEnabled) { status.State = "disabled"; status.Message = "Embeddings are turned off (Memory__EmbeddingsEnabled=false). Search is keyword-only."; return; }
        await Task.Yield();
        var backoff = options.PollInterval;
        Telemetry.Workers.Register("embeddings", "Embedding worker", TimeSpan.FromSeconds(Math.Max(300, options.PollInterval.TotalSeconds)));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Telemetry.Workers.Busy("embeddings");
                var embedded = await RunOnceAsync(stoppingToken);
                Telemetry.Workers.Ok("embeddings");
                backoff = options.PollInterval;
                if (embedded == 0) await signal.WaitAsync(options.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (EmbeddingUnavailableException ex)
            {
                Telemetry.Workers.Ok("embeddings"); // Waiting for the model is a known state, reported by the memory status, not a worker failure.
                status.State = "unavailable";
                status.Message = ex.Message;
                // Back off while the model is missing or Ollama is down; a signal still wakes the worker early.
                backoff = TimeSpan.FromSeconds(Math.Min(300, backoff.TotalSeconds * 2));
                await signal.WaitAsync(backoff, stoppingToken);
            }
            catch (Exception ex)
            {
                Telemetry.Workers.Fail("embeddings", ex);
                log.LogError(ex, "Embedding worker iteration failed");
                status.State = "error";
                status.Message = "Embedding failed unexpectedly; see server logs.";
                try { await Task.Delay(backoff, stoppingToken); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Embeds up to one batch. Returns how many passages were embedded.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IEmbeddingProvider>();
        status.LastAttemptAt = DateTimeOffset.UtcNow;

        var batch = await db.MemoryItems.IgnoreQueryFilters()
            .Where(m => m.EmbeddedAt == null && m.SupersededAt == null)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new { m.Id, m.Title, m.Text, m.ContentHash })
            .Take(Math.Clamp(options.BatchSize, 1, 64))
            .ToListAsync(ct);
        if (batch.Count == 0)
        {
            status.State = "idle";
            status.Message = $"All memory passages are embedded with {provider.Model}.";
            return 0;
        }

        status.State = "working";
        status.Message = $"Embedding with {provider.Model}…";
        var vectors = await provider.EmbedAsync(batch.Select(b => $"{b.Title}\n{b.Text}").ToList(), query: false, ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE memory_items SET embedding = @v::vector, embedded_at = now(), embedding_model = @m WHERE id = @id AND content_hash = @h";
                cmd.Parameters.AddWithValue("v", VectorSql.Literal(vectors[i]));
                cmd.Parameters.AddWithValue("m", provider.Model);
                cmd.Parameters.AddWithValue("id", batch[i].Id);
                cmd.Parameters.AddWithValue("h", batch[i].ContentHash);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
        status.LastSuccessAt = DateTimeOffset.UtcNow;
        return batch.Count;
    }
}
