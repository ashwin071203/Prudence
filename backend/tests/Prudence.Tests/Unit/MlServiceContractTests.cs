using Prudence.Api.Predictions;

namespace Prudence.Tests.Unit;

/// <summary>
/// Exercises the real HTTP contract between the API and the Python ML service. Runs only when PRUDENCE_ML_URL and
/// PRUDENCE_ML_KEY point at a running service (e.g. docker compose up -d ml → http://localhost:8001); otherwise it
/// returns immediately. The service's own behaviour is covered by its pytest suite.
/// </summary>
public sealed class MlServiceContractTests
{
    private sealed class Factory : IHttpClientFactory { public HttpClient CreateClient(string name) => new(); }

    [Fact]
    public async Task Train_predict_and_forecast_round_trip_against_the_running_service()
    {
        var url = Environment.GetEnvironmentVariable("PRUDENCE_ML_URL");
        if (string.IsNullOrEmpty(url)) return;
        var ml = new HttpMlClient(new Factory(), new MlOptions { BaseUrl = url, ServiceKey = Environment.GetEnvironmentVariable("PRUDENCE_ML_KEY") });

        Assert.True((await ml.HealthAsync(CancellationToken.None)).Reachable);

        // Duration grows with "size"; one feature is sometimes missing (imputed by the service).
        var rng = new Random(4);
        var rows = new List<double?[]>();
        var labels = new List<double>();
        for (var i = 0; i < 80; i++)
        {
            var size = rng.Next(1, 9);
            rows.Add([size, i % 5 == 0 ? null : rng.NextDouble()]);
            labels.Add((2 + 3 * size) * (0.8 + 0.4 * rng.NextDouble()));
        }
        var trained = await ml.TrainAsync("regression", ["size", "noise"], rows, labels, Enumerable.Range(0, 80).Select(i => (double)i).ToList(), CancellationToken.None);
        Assert.NotEqual("baseline_median", trained.Algorithm);
        Assert.Equal("size", trained.Importances[0]!["feature"]!.GetValue<string>());
        Assert.True(trained.ImputedValues > 0);

        var preds = await ml.PredictAsync(trained.Model, trained.Signature, [[1, 0.5], [8, null]], CancellationToken.None);
        Assert.True(preds[1].Value > preds[0].Value);
        Assert.All(preds, p => Assert.True(p.Lower <= p.Value && p.Value <= p.Upper));
        await Assert.ThrowsAsync<MlRejectedException>(() => ml.PredictAsync(trained.Model, new string('0', 64), [[1, 0.5]], CancellationToken.None));
        await Assert.ThrowsAsync<MlInsufficientDataException>(() => ml.TrainAsync("regression", ["a"], [[1], [2]], [1, 2], [0, 1], CancellationToken.None));

        var forecast = await ml.ForecastAsync([5, 6, 5, 7, 6, 5, 6, 30, 6, 5, 7, 6], 3, CancellationToken.None);
        Assert.Equal(3, forecast.Points.Count);
        Assert.Contains(forecast.Anomalies, a => a.Index == 7);

        var wrongKey = new HttpMlClient(new Factory(), new MlOptions { BaseUrl = url, ServiceKey = "wrong-key-0000000000" });
        await Assert.ThrowsAsync<MlUnavailableException>(() => wrongKey.ForecastAsync([1, 2, 3, 4, 5, 6, 7, 8], 2, CancellationToken.None));
    }
}
