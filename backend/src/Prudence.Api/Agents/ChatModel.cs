using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Prudence.Api.Agents;

public sealed class AgentOptions
{
    /// <summary>Run the investigation worker and scheduler in this process.</summary>
    public bool WorkerEnabled { get; set; } = true;
    /// <summary>Use a local language model to interpret evidence. Off → investigations report measured findings only.</summary>
    public bool LlmEnabled { get; set; } = true;
    /// <summary>Ollama chat model. A CPU-friendly 3B model is enough: it interprets evidence, it does not choose tools.</summary>
    public string ChatModel { get; set; } = "llama3.2";
    public int MaxOutputTokens { get; set; } = 700;
    public int ContextTokens { get; set; } = 4096;
    /// <summary>Evidence sent to the model is cut to this many characters.</summary>
    public int MaxPromptChars { get; set; } = 9000;
    public int LlmTimeoutSeconds { get; set; } = 240;
    public int LlmAttempts { get; set; } = 2;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan EventInterval { get; set; } = TimeSpan.FromMinutes(5);
}

public sealed record ChatResult(JsonObject Json, string Model, int PromptTokens, int CompletionTokens, long DurationMs);

public sealed class ModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A language model that returns JSON matching a schema. Implementations must not have side effects.</summary>
public interface IChatModel
{
    Task<ChatResult> CompleteJsonAsync(string model, string system, string user, JsonObject schema, CancellationToken ct);
    Task<ModelStatus> StatusAsync(string model, CancellationToken ct);
}

public sealed record ModelStatus(bool Reachable, bool Installed, string Model, string Message, IReadOnlyList<string> Available);

public sealed class OllamaChatModel(IHttpClientFactory http, IConfiguration config, AgentOptions options) : IChatModel
{
    private Uri Base => new((config["Ollama:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/') + "/");

    public async Task<ChatResult> CompleteJsonAsync(string model, string system, string user, JsonObject schema, CancellationToken ct)
    {
        var client = http.CreateClient("ollama");
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["format"] = schema.DeepClone(),
            ["keep_alive"] = "5m",
            ["options"] = new JsonObject { ["temperature"] = 0.2, ["num_predict"] = options.MaxOutputTokens, ["num_ctx"] = options.ContextTokens },
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        var sw = Stopwatch.StartNew();
        HttpResponseMessage res;
        try { res = await client.PostAsJsonAsync(new Uri(Base, "api/chat"), body, ct); }
        catch (HttpRequestException ex) { throw new ModelUnavailableException($"Ollama is not reachable at {Base}. Start Ollama, or turn the language model off (Agents__LlmEnabled=false).", ex); }
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new ModelUnavailableException($"The model \"{model}\" is not installed in Ollama. Run: ollama pull {model}");
        if (!res.IsSuccessStatusCode)
            throw new ModelUnavailableException($"Ollama returned {(int)res.StatusCode}: {Clip(await res.Content.ReadAsStringAsync(ct), 300)}");
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new ModelUnavailableException("Ollama returned an empty response.");
        var content = doc["message"]?["content"]?.GetValue<string>() ?? "";
        JsonObject json;
        try { json = JsonNode.Parse(content) as JsonObject ?? throw new JsonException("not an object"); }
        catch (JsonException ex) { throw new InvalidModelOutputException($"The model did not return valid JSON ({ex.Message}).", content); }
        return new ChatResult(json, model, doc["prompt_eval_count"]?.GetValue<int>() ?? 0, doc["eval_count"]?.GetValue<int>() ?? 0, sw.ElapsedMilliseconds);
    }

    public async Task<ModelStatus> StatusAsync(string model, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("ollama");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var doc = await client.GetFromJsonAsync<JsonObject>(new Uri(Base, "api/tags"), cts.Token);
            var names = (doc?["models"] as JsonArray ?? []).Select(m => m?["name"]?.GetValue<string>()).OfType<string>().ToList();
            var installed = names.Any(n => n == model || n == model + ":latest" || n.Split(':')[0] == model);
            return new ModelStatus(true, installed, model, installed ? $"{model} is installed." : $"{model} is not installed. Run: ollama pull {model}", names);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new ModelStatus(false, false, model, $"Ollama is not reachable at {Base}.", []);
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

public sealed class InvalidModelOutputException(string message, string raw) : Exception(message)
{
    public string Raw { get; } = raw;
}
