using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Prudence.Api.Predictions;

public sealed class MlOptions
{
    public string? BaseUrl { get; set; }
    public string? ServiceKey { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
}

public sealed class PredictionOptions
{
    /// <summary>Train, score and evaluate in this process.</summary>
    public bool WorkerEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);
    /// <summary>Retrain when at least this many new labelled examples exist, or the model is older than MaxModelAge.</summary>
    public int RetrainAfterNewExamples { get; set; } = 5;
    public TimeSpan MaxModelAge { get; set; } = TimeSpan.FromDays(7);
    /// <summary>Do not re-predict an unchanged item with the same model more often than this.</summary>
    public TimeSpan RefreshAfter { get; set; } = TimeSpan.FromDays(7);
    public int ForecastHorizonWeeks { get; set; } = 4;
}

public sealed class MlUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
public sealed class MlInsufficientDataException(string message) : Exception(message);
public sealed class MlRejectedException(string message) : Exception(message);

public sealed record MlTrainResult(string Algorithm, JsonObject Metrics, JsonArray Importances, JsonObject Medians, int Rows, int ImputedValues, int DroppedRows,
    byte[] Model, string Signature, JsonObject Versions, long DurationMs);
public sealed record MlPrediction(double? Value, double? Lower, double? Upper, double? Probability);
public sealed record MlForecastPoint(int Step, double Value, double Lower, double Upper);
public sealed record MlForecast(string Algorithm, List<MlForecastPoint> Points, JsonObject Metrics, List<(int Index, double Value, double Score)> Anomalies);
public sealed record MlHealth(bool Reachable, string Message, string? ScikitLearn, string? Python);

public interface IMlClient
{
    Task<MlTrainResult> TrainAsync(string task, IReadOnlyList<string> featureNames, IReadOnlyList<double?[]> rows, IReadOnlyList<double> labels, IReadOnlyList<double> timestamps, CancellationToken ct);
    Task<List<MlPrediction>> PredictAsync(byte[] model, string signature, IReadOnlyList<double?[]> rows, CancellationToken ct);
    Task<MlForecast> ForecastAsync(IReadOnlyList<double> series, int horizon, CancellationToken ct);
    Task<MlHealth> HealthAsync(CancellationToken ct);
}

/// <summary>HTTP client for the Python ML service. The service is internal; requests carry a shared key.</summary>
public sealed class HttpMlClient(IHttpClientFactory factory, MlOptions options) : IMlClient
{
    public const string HttpClientName = "ml";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private HttpClient Client()
    {
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            throw new MlUnavailableException("The ML service is not configured (Ml__BaseUrl). Predictions fall back to measured history.");
        var c = factory.CreateClient(HttpClientName);
        c.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        c.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ServiceKey ?? "");
        return c;
    }

    private async Task<JsonObject> PostAsync(string path, object body, CancellationToken ct)
    {
        HttpResponseMessage res;
        try { res = await Client().PostAsJsonAsync(path, body, Json, ct); }
        catch (HttpRequestException ex) { throw new MlUnavailableException($"The ML service is not reachable at {options.BaseUrl}.", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new MlUnavailableException("The ML service did not answer in time.", ex); }
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false) ?? [];
        var detail = doc["detail"]?.ToString() ?? res.ReasonPhrase ?? "";
        return res.StatusCode switch
        {
            HttpStatusCode.OK => doc,
            (HttpStatusCode)422 when doc["error"]?.GetValue<string>() == "insufficient_data" => throw new MlInsufficientDataException(detail),
            HttpStatusCode.Unauthorized => throw new MlUnavailableException("The ML service rejected the shared key (check Ml__ServiceKey and ML_SERVICE_KEY)."),
            HttpStatusCode.BadRequest or (HttpStatusCode)422 => throw new MlRejectedException(detail),
            _ => throw new MlUnavailableException($"The ML service returned {(int)res.StatusCode}: {detail}"),
        };
    }

    public async Task<MlTrainResult> TrainAsync(string task, IReadOnlyList<string> featureNames, IReadOnlyList<double?[]> rows, IReadOnlyList<double> labels, IReadOnlyList<double> timestamps, CancellationToken ct)
    {
        var d = await PostAsync("v1/train", new { task, feature_names = featureNames, features = rows, labels, timestamps }, ct);
        return new MlTrainResult(d["algorithm"]!.GetValue<string>(), d["metrics"]!.AsObject(), d["importances"]?.AsArray() ?? [], d["medians"]?.AsObject() ?? [],
            d["rows"]!.GetValue<int>(), d["imputed_values"]?.GetValue<int>() ?? 0, d["dropped_rows"]?.GetValue<int>() ?? 0,
            Convert.FromBase64String(d["model"]!.GetValue<string>()), d["signature"]!.GetValue<string>(), d["versions"]?.AsObject() ?? [], d["duration_ms"]?.GetValue<long>() ?? 0);
    }

    public async Task<List<MlPrediction>> PredictAsync(byte[] model, string signature, IReadOnlyList<double?[]> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var d = await PostAsync("v1/predict", new { model = Convert.ToBase64String(model), signature, rows }, ct);
        return d["predictions"]!.AsArray().Select(p => new MlPrediction(Num(p, "value"), Num(p, "lower"), Num(p, "upper"), Num(p, "probability"))).ToList();
    }

    public async Task<MlForecast> ForecastAsync(IReadOnlyList<double> series, int horizon, CancellationToken ct)
    {
        var d = await PostAsync("v1/forecast", new { series, horizon }, ct);
        return new MlForecast(d["algorithm"]!.GetValue<string>(),
            d["points"]!.AsArray().Select(p => new MlForecastPoint(p!["step"]!.GetValue<int>(), Num(p, "value") ?? 0, Num(p, "lower") ?? 0, Num(p, "upper") ?? 0)).ToList(),
            d["metrics"]!.AsObject(),
            (d["anomalies"]?.AsArray() ?? []).Select(a => (a!["index"]!.GetValue<int>(), Num(a, "value") ?? 0, Num(a, "score") ?? 0)).ToList());
    }

    public async Task<MlHealth> HealthAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var d = await Client().GetFromJsonAsync<JsonObject>("health", cts.Token);
            return new MlHealth(true, $"ML service {d?["version"]} · scikit-learn {d?["scikit_learn"]}", d?["scikit_learn"]?.ToString(), d?["python"]?.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or MlUnavailableException)
        {
            return new MlHealth(false, ex is MlUnavailableException ? ex.Message : $"The ML service is not reachable at {options.BaseUrl}.", null, null);
        }
    }

    private static double? Num(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
}
