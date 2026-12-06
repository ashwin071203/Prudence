using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Prudence.Api.Predictions;

namespace Prudence.Tests.Integration;

/// <summary>
/// Stands in for the Python ML service (tested separately with pytest). Enforces the same minimum-data rules so the
/// API's insufficient-data paths are exercised, and records what it was sent.
/// </summary>
public sealed class FakeMlClient : IMlClient
{
    public sealed record TrainCall(string Task, IReadOnlyList<string> Names, IReadOnlyList<double?[]> Rows, IReadOnlyList<double> Labels, IReadOnlyList<double> Timestamps);

    public volatile bool Unavailable;
    public ConcurrentQueue<TrainCall> Trains { get; } = new();
    public double Value { get; set; } = 10;
    public double Probability { get; set; } = 0.7;

    public Task<MlTrainResult> TrainAsync(string task, IReadOnlyList<string> featureNames, IReadOnlyList<double?[]> rows, IReadOnlyList<double> labels, IReadOnlyList<double> timestamps, CancellationToken ct)
    {
        if (Unavailable) throw new MlUnavailableException("The ML service is not reachable at http://fake.");
        Trains.Enqueue(new(task, featureNames, rows, labels, timestamps));
        if (rows.Count < 30) throw new MlInsufficientDataException($"{rows.Count} usable examples; at least 30 are needed");
        if (task == "classification")
        {
            var pos = labels.Count(l => l > 0.5);
            if (pos < 5 || rows.Count - pos < 5) throw new MlInsufficientDataException($"{pos} positive and {rows.Count - pos} negative examples; at least 5 of each are needed");
        }
        var metrics = task == "regression"
            ? new JsonObject { ["metric"] = "mae", ["unit"] = "days", ["baseline"] = 4.0, ["model"] = 3.0, ["skill"] = 0.25, ["interval"] = "80%", ["interval_coverage_last_fold"] = 0.8, ["folds"] = 3, ["test_rows"] = 12 }
            : new JsonObject { ["metric"] = "brier", ["unit"] = "probability", ["baseline"] = 0.24, ["model"] = 0.18, ["skill"] = 0.25, ["auc"] = 0.8, ["base_rate"] = 0.4, ["folds"] = 3, ["test_rows"] = 12 };
        var medians = new JsonObject(featureNames.Select(n => KeyValuePair.Create(n, (JsonNode?)1.0)));
        var importances = new JsonArray(new JsonObject { ["feature"] = featureNames[0], ["importance"] = 0.3, ["std"] = 0.05 });
        return Task.FromResult(new MlTrainResult(task == "regression" ? "ridge" : "logistic", metrics, importances, medians, rows.Count, 0, 0,
            [1, 2, 3], task, new JsonObject { ["scikit_learn"] = "fake" }, 5));
    }

    public Task<List<MlPrediction>> PredictAsync(byte[] model, string signature, IReadOnlyList<double?[]> rows, CancellationToken ct)
    {
        if (Unavailable) throw new MlUnavailableException("The ML service is not reachable at http://fake.");
        return Task.FromResult(rows.Select(_ => signature == "regression" ? new MlPrediction(Value, Value / 2, Value * 2, null) : new MlPrediction(null, null, null, Probability)).ToList());
    }

    public Task<MlForecast> ForecastAsync(IReadOnlyList<double> series, int horizon, CancellationToken ct)
    {
        if (Unavailable) throw new MlUnavailableException("The ML service is not reachable at http://fake.");
        if (series.Count < 8) throw new MlInsufficientDataException($"{series.Count} weeks of history; at least 8 are needed");
        var mean = series.TakeLast(4).Average();
        return Task.FromResult(new MlForecast("baseline_mean_4_weeks", Enumerable.Range(1, horizon).Select(h => new MlForecastPoint(h, mean, Math.Max(0, mean - 2), mean + 2)).ToList(),
            new JsonObject { ["metric"] = "mae", ["baseline"] = 1.0, ["model"] = 1.0, ["skill"] = 0.0, ["backtest_weeks"] = series.Count - 4 }, []));
    }

    public Task<MlHealth> HealthAsync(CancellationToken ct) =>
        Task.FromResult(Unavailable ? new MlHealth(false, "The ML service is not reachable at http://fake.", null, null) : new MlHealth(true, "ML service fake", "fake", "3.12"));
}
