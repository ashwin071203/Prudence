using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Domain.Predictions;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Predictions;

/// <summary>
/// Trains models per organization, scores open work, forecasts intake, and compares earlier predictions with what
/// actually happened. When no model is reliable, it says so and falls back to measured history — labelled as such.
/// Must run inside a tenant scope.
/// </summary>
public sealed class PredictionEngine(PrudenceDbContext db, PredictionData data, IMlClient ml, PredictionOptions options, ILogger<PredictionEngine> log)
{
    public const int MinHistory = 10;
    public const int MaxForecastContainers = 20;
    public const int MaxSeriesWeeks = 104;

    public sealed record RunResult(List<string> Trained, int Scored, int Resolved, int Forecasts, List<string> Messages);

    public async Task<RunResult> RunAsync(Guid orgId, bool forceTrain, Guid? userId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var facts = await data.LoadAsync(ct);
        var context = new PredictionData.Context(facts);
        var messages = new List<string>();
        var resolved = await ResolveAsync(facts, now, ct);
        var trained = new List<string>();
        foreach (var kind in new[] { PredictionKinds.CompletionTime, PredictionKinds.DeadlineRisk })
        {
            try
            {
                var model = await TrainIfNeededAsync(orgId, kind, facts, context, now, forceTrain, userId, ct);
                if (model is not null) trained.Add($"{kind} v{model.Version}: {model.Status}");
            }
            catch (MlUnavailableException ex) { messages.Add(ex.Message); break; }
        }
        var scored = 0;
        try { scored = await ScoreAsync(orgId, facts, context, now, ct); }
        catch (MlUnavailableException ex) { messages.Add(ex.Message); }
        var forecasts = 0;
        try { forecasts = await ForecastAsync(orgId, facts, now, ct); }
        catch (MlUnavailableException ex) { messages.Add(ex.Message); }
        await db.SaveChangesAsync(ct);
        return new RunResult(trained, scored, resolved, forecasts, messages.Distinct().ToList());
    }

    // ----------------------------------------------------------------------------------------------- datasets

    public sealed record Dataset(List<WorkItemFact> Items, List<double?[]> Rows, List<double> Labels, List<double> Timestamps, JsonObject Summary);

    public static Dataset CompletionDataset(List<WorkItemFact> facts, PredictionData.Context context)
    {
        var finished = facts.Where(f => f.Finished && !f.Deleted).ToList();
        var usable = finished.Where(f => f.DurationDays is not null).OrderBy(f => f.Created).ToList();
        return Build(usable, context.Completion, f => f.DurationDays!.Value, new JsonObject
        {
            ["examples"] = usable.Count,
            ["excluded"] = new JsonObject
            {
                ["cancelled"] = facts.Count(f => f.Cancelled),
                ["done_without_completion_time"] = finished.Count - usable.Count,
            },
            ["still_open"] = facts.Count(f => f.Open),
            ["label"] = "Days from creation to completion",
        });
    }

    public static Dataset DeadlineDataset(List<WorkItemFact> facts, PredictionData.Context context, DateTimeOffset now)
    {
        // An outcome is known when the item finished, or when it is still open and its due date has passed (missed).
        var known = facts.Where(f => f.Due is not null && !f.Deleted && !f.Cancelled
            && ((f.Finished && f.Completed is not null) || (f.Open && f.DueEnd < now))).OrderBy(f => f.Created).ToList();
        return Build(known, context.Deadline, f => Missed(f, now) ? 1 : 0, new JsonObject
        {
            ["examples"] = known.Count,
            ["missed"] = known.Count(f => Missed(f, now)),
            ["excluded"] = new JsonObject
            {
                ["no_due_date"] = facts.Count(f => f.Due is null),
                ["cancelled"] = facts.Count(f => f.Cancelled),
                ["done_without_completion_time"] = facts.Count(f => f.Due is not null && f.Finished && f.Completed is null),
                ["due_date_still_ahead"] = facts.Count(f => f.Due is not null && f.Open && f.DueEnd >= now),
            },
            ["label"] = "Finished after the end of its due date",
        });
    }

    public static bool Missed(WorkItemFact f, DateTimeOffset now) => f.Completed is { } c ? c > f.DueEnd : now > f.DueEnd;

    private static Dataset Build(List<WorkItemFact> items, Func<WorkItemFact, double?[]> features, Func<WorkItemFact, double> label, JsonObject summary)
    {
        if (items.Count > 0)
            summary["window"] = new JsonObject { ["from"] = items[0].Created.ToString("O"), ["to"] = items[^1].Created.ToString("O") };
        return new Dataset(items, items.Select(features).ToList(), items.Select(label).ToList(), items.Select(f => (double)f.Created.ToUnixTimeSeconds()).ToList(), summary);
    }

    // ----------------------------------------------------------------------------------------------- training

    public async Task<PredictionModel?> TrainIfNeededAsync(Guid orgId, string kind, List<WorkItemFact> facts, PredictionData.Context context, DateTimeOffset now,
        bool force, Guid? userId, CancellationToken ct)
    {
        var set = kind == PredictionKinds.CompletionTime ? CompletionDataset(facts, context) : DeadlineDataset(facts, context, now);
        var latest = await db.PredictionModels.Where(m => m.Kind == kind).OrderByDescending(m => m.Version).FirstOrDefaultAsync(ct);
        var due = force || latest is null || now - latest.TrainedAt > options.MaxModelAge || set.Rows.Count - latest.Rows >= options.RetrainAfterNewExamples;
        if (!due) return null;
        // An organization with no labelled examples at all has nothing to record; the UI says "not trained yet".
        if (!force && set.Rows.Count == 0) return null;
        // Repeated "not enough data" with unchanged data adds nothing to the history.
        if (!force && latest is { Status: ModelStatuses.InsufficientData } && latest.Rows == set.Rows.Count) return null;

        var names = kind == PredictionKinds.CompletionTime ? PredictionData.CompletionFeatures : PredictionData.DeadlineFeatures;
        var model = new PredictionModel(orgId, kind, (latest?.Version ?? 0) + 1, now) { Rows = set.Rows.Count, DataSummary = set.Summary.ToJsonString(), TrainedByUserId = userId };
        try
        {
            var r = await ml.TrainAsync(kind == PredictionKinds.CompletionTime ? "regression" : "classification", names, set.Rows, set.Labels, set.Timestamps, ct);
            model.Status = ModelStatuses.Ready;
            model.Algorithm = r.Algorithm;
            model.Metrics = r.Metrics.ToJsonString();
            model.Features = new JsonObject
            {
                ["names"] = new JsonArray([.. names.Select(n => (JsonNode)n)]),
                ["labels"] = new JsonObject([.. names.Select(n => KeyValuePair.Create(n, (JsonNode?)PredictionData.Labels[n]))]),
                ["medians"] = r.Medians.DeepClone(),
                ["importances"] = r.Importances.DeepClone(),
                ["imputed_values"] = r.ImputedValues,
                ["dropped_rows"] = r.DroppedRows,
            }.ToJsonString();
            model.Rows = r.Rows;
            model.Blob = r.Model;
            model.Signature = r.Signature;
            model.Versions = r.Versions.ToJsonString();
            model.DurationMs = r.DurationMs;
            await db.PredictionModels.Where(m => m.Kind == kind && m.Active).ExecuteUpdateAsync(s => s.SetProperty(m => m.Active, false), ct);
            model.Active = true;
        }
        catch (MlInsufficientDataException ex)
        {
            model.Status = ModelStatuses.InsufficientData;
            model.Reason = $"A reliable model cannot be trained yet: {ex.Message}.";
        }
        catch (MlRejectedException ex)
        {
            model.Status = ModelStatuses.Failed;
            model.Reason = $"The ML service rejected the training data: {ex.Message}";
            log.LogWarning("Training {Kind} rejected: {Reason}", kind, ex.Message);
        }
        db.PredictionModels.Add(model);
        await db.SaveChangesAsync(ct);
        return model;
    }

    // ----------------------------------------------------------------------------------------------- scoring

    private async Task<int> ScoreAsync(Guid orgId, List<WorkItemFact> facts, PredictionData.Context context, DateTimeOffset now, CancellationToken ct)
    {
        var open = facts.Where(f => f.Open).ToList();
        if (open.Count == 0) return 0;
        var ids = open.Select(f => f.Id).ToList();
        var latest = (await db.Predictions.Where(p => p.Status == PredictionStatuses.Open && ids.Contains(p.SubjectId)
                && (p.Kind == PredictionKinds.CompletionTime || p.Kind == PredictionKinds.DeadlineRisk))
            .Select(p => new { p.Kind, p.SubjectId, p.ModelId, p.Basis, p.FeaturesHash, p.MadeAt }).ToListAsync(ct))
            .GroupBy(p => (p.Kind, p.SubjectId)).ToDictionary(g => g.Key, g => g.MaxBy(p => p.MadeAt)!);
        var models = await db.PredictionModels.AsNoTracking().Where(m => m.Active && m.Status == ModelStatuses.Ready).ToDictionaryAsync(m => m.Kind, ct);

        bool Fresh(string kind, Guid subject, Guid? modelId, string basis, string hash) =>
            latest.TryGetValue((kind, subject), out var p) && p.ModelId == modelId && p.Basis == basis && p.FeaturesHash == hash && now - p.MadeAt < options.RefreshAfter;

        var count = 0;
        // Completion time.
        {
            var model = models.GetValueOrDefault(PredictionKinds.CompletionTime);
            var rows = open.Select(f => (Fact: f, Row: context.Completion(f))).ToList();
            var todo = rows.Where(x => !Fresh(PredictionKinds.CompletionTime, x.Fact.Id, model?.Id, model is null ? "history" : "model",
                PredictionData.Hash(x.Row, model is null ? HistoryKey(context, x.Fact, now) : null))).ToList();
            if (model is not null && todo.Count > 0)
            {
                var preds = await ml.PredictAsync(model.Blob!, model.Signature!, todo.Select(x => x.Row).ToList(), ct);
                var factorsInfo = JsonNode.Parse(model.Features)!.AsObject();
                for (var i = 0; i < todo.Count; i++)
                {
                    var (f, row) = todo[i];
                    var p = preds[i];
                    db.Predictions.Add(new Prediction(orgId, PredictionKinds.CompletionTime, f.Id, now)
                    {
                        ModelId = model.Id, ModelVersion = model.Version, Basis = "model", Unit = "days",
                        Value = p.Value, Lower = p.Lower, Upper = p.Upper, TargetDate = p.Value is { } v ? f.Created.AddDays(v) : null,
                        Factors = Factors(factorsInfo, model.Kind == PredictionKinds.CompletionTime ? PredictionData.CompletionFeatures : PredictionData.DeadlineFeatures, row).ToJsonString(),
                        FeaturesHash = PredictionData.Hash(row, null),
                        Note = model.Algorithm?.StartsWith("baseline") == true ? "The model did not beat the median of past items, so this is that median." : null,
                    });
                    count++;
                }
            }
            else if (model is null)
                foreach (var (f, row) in todo)
                {
                    var h = HistoryCompletion(context, f, now);
                    if (h is null) continue;
                    db.Predictions.Add(new Prediction(orgId, PredictionKinds.CompletionTime, f.Id, now)
                    {
                        Basis = "history", Unit = "days", Value = h.Value.Median, Lower = h.Value.Low, Upper = h.Value.High, TargetDate = f.Created.AddDays(h.Value.Median),
                        Factors = new JsonArray(new JsonObject { ["feature"] = "history", ["label"] = h.Value.Description }).ToJsonString(),
                        FeaturesHash = PredictionData.Hash(row, HistoryKey(context, f, now)),
                        Note = "Measured history, not a model: how long comparable past items that were still open at this age took.",
                    });
                    count++;
                }
        }
        // Deadline risk: only items whose due date is still ahead.
        {
            var model = models.GetValueOrDefault(PredictionKinds.DeadlineRisk);
            var withDue = open.Where(f => f.DueEnd > now).Select(f => (Fact: f, Row: context.Deadline(f))).ToList();
            var todo = withDue.Where(x => !Fresh(PredictionKinds.DeadlineRisk, x.Fact.Id, model?.Id, model is null ? "history" : "model",
                PredictionData.Hash(x.Row, model is null ? HistoryKey(context, x.Fact, now) : x.Fact.DueEnd))).ToList();
            if (model is not null && todo.Count > 0)
            {
                var preds = await ml.PredictAsync(model.Blob!, model.Signature!, todo.Select(x => x.Row).ToList(), ct);
                var info = JsonNode.Parse(model.Features)!.AsObject();
                for (var i = 0; i < todo.Count; i++)
                {
                    var (f, row) = todo[i];
                    db.Predictions.Add(new Prediction(orgId, PredictionKinds.DeadlineRisk, f.Id, now)
                    {
                        ModelId = model.Id, ModelVersion = model.Version, Basis = "model", Unit = "probability", Probability = preds[i].Probability, TargetDate = f.DueEnd,
                        Factors = Factors(info, PredictionData.DeadlineFeatures, row).ToJsonString(), FeaturesHash = PredictionData.Hash(row, f.DueEnd),
                        Note = model.Algorithm?.StartsWith("baseline") == true ? "The model did not beat the historical miss rate, so this is that rate." : null,
                    });
                    count++;
                }
            }
            else if (model is null)
                foreach (var (f, row) in todo)
                {
                    var h = HistoryDeadline(context, f, now);
                    if (h is null) continue;
                    db.Predictions.Add(new Prediction(orgId, PredictionKinds.DeadlineRisk, f.Id, now)
                    {
                        Basis = "history", Unit = "probability", Probability = h.Value.Probability, TargetDate = f.DueEnd,
                        Factors = new JsonArray(new JsonObject { ["feature"] = "history", ["label"] = h.Value.Description }).ToJsonString(),
                        FeaturesHash = PredictionData.Hash(row, HistoryKey(context, f, now)),
                        Note = "Measured history, not a model: the share of comparable past items that took longer than the time this one has left.",
                    });
                    count++;
                }
        }
        return count;
    }

    private static string HistoryKey(PredictionData.Context context, WorkItemFact f, DateTimeOffset now) =>
        $"{context.History(f.ContainerId, MinHistory).Durations.Count}:{Math.Floor((now - f.Created).TotalDays)}";

    /// <summary>Survival-style estimate from completed items that were still open at this item's current age.</summary>
    public static (double Median, double Low, double High, string Description)? HistoryCompletion(PredictionData.Context context, WorkItemFact f, DateTimeOffset now)
    {
        var age = Math.Max(0, (now - f.Created).TotalDays);
        var (durations, scope) = context.History(f.ContainerId, MinHistory);
        var longer = durations.Where(d => d >= age).ToList();
        if (longer.Count < MinHistory) return null;
        return (PredictionData.Median(longer), PredictionData.Quantile(longer, 0.1), PredictionData.Quantile(longer, 0.9),
            $"{longer.Count} completed items in this {scope} that were open at least {age:0} days");
    }

    public static (double Probability, string Description)? HistoryDeadline(PredictionData.Context context, WorkItemFact f, DateTimeOffset now)
    {
        if (f.DueEnd is not { } due) return null;
        var age = Math.Max(0, (now - f.Created).TotalDays);
        var (durations, scope) = context.History(f.ContainerId, MinHistory);
        var longer = durations.Where(d => d >= age).ToList();
        if (longer.Count < MinHistory) return null;
        var planned = (due - f.Created).TotalDays;
        var late = longer.Count(d => d > planned);
        return ((double)late / longer.Count, $"{late} of {longer.Count} comparable completed items in this {scope} took longer than {planned:0.#} days");
    }

    /// <summary>The strongest drivers in the model, with this item's value next to the typical value.</summary>
    private static JsonArray Factors(JsonObject info, string[] names, double?[] row)
    {
        var medians = info["medians"]?.AsObject();
        var labels = info["labels"]?.AsObject();
        var list = new JsonArray();
        foreach (var imp in (info["importances"]?.AsArray() ?? []).Take(4))
        {
            var name = imp!["feature"]!.GetValue<string>();
            var i = Array.IndexOf(names, name);
            if (i < 0) continue;
            list.Add(new JsonObject
            {
                ["feature"] = name, ["label"] = labels?[name]?.GetValue<string>() ?? name,
                ["value"] = row[i], ["typical"] = medians?[name]?.GetValue<double>(), ["importance"] = imp["importance"]?.GetValue<double>(),
            });
        }
        return list;
    }

    // ----------------------------------------------------------------------------------------------- forecasts

    private async Task<int> ForecastAsync(Guid orgId, List<WorkItemFact> facts, DateTimeOffset now, CancellationToken ct)
    {
        var thisWeek = PredictionData.WeekStart(now);
        var containers = facts.Where(f => f.ContainerId is not null).GroupBy(f => f.ContainerId!.Value).OrderByDescending(g => g.Count()).Take(MaxForecastContainers).ToList();
        var done = await db.Predictions.Where(p => p.Kind == PredictionKinds.IntakeVolume && p.MadeAt >= thisWeek).Select(p => p.SubjectId).Distinct().ToListAsync(ct);
        var count = 0;
        foreach (var g in containers.Where(g => !done.Contains(g.Key)))
        {
            var series = WeeklySeries(g, thisWeek);
            if (series.Count < 8) continue;
            MlForecast f;
            try { f = await ml.ForecastAsync(series.Select(s => s.Count).ToList(), options.ForecastHorizonWeeks, ct); }
            catch (MlInsufficientDataException) { continue; }
            catch (MlRejectedException ex) { log.LogWarning("Forecast rejected: {Reason}", ex.Message); continue; }
            var factors = new JsonObject
            {
                ["algorithm"] = f.Algorithm, ["metrics"] = f.Metrics.DeepClone(), ["weeks"] = series.Count,
                ["anomalies"] = new JsonArray([.. f.Anomalies.Select(a => (JsonNode)new JsonObject { ["week"] = series[a.Index].Week.ToString("yyyy-MM-dd"), ["value"] = a.Value, ["score"] = Math.Round(a.Score, 2) })]),
            }.ToJsonString();
            foreach (var pt in f.Points)
            {
                db.Predictions.Add(new Prediction(orgId, PredictionKinds.IntakeVolume, g.Key, now)
                {
                    Basis = "model", Unit = "items/week", TargetDate = thisWeek.AddDays(7 * (pt.Step - 1)), Value = pt.Value, Lower = pt.Lower, Upper = pt.Upper,
                    Factors = factors, FeaturesHash = PredictionData.Hash(string.Join(',', series.Select(s => s.Count))),
                    Note = f.Algorithm.StartsWith("baseline") ? "No method beat the 4-week average in backtesting, so the forecast is that average." : null,
                });
                count++;
            }
        }
        return count;
    }

    /// <summary>Items created per complete week, from the first week with any item up to last week (at most two years).</summary>
    public static List<(DateTimeOffset Week, double Count)> WeeklySeries(IEnumerable<WorkItemFact> items, DateTimeOffset thisWeek)
    {
        var weeks = items.Select(i => PredictionData.WeekStart(i.Created)).Where(w => w < thisWeek).ToList();
        if (weeks.Count == 0) return [];
        var start = weeks.Min();
        if ((thisWeek - start).TotalDays / 7 > MaxSeriesWeeks) start = thisWeek.AddDays(-7 * MaxSeriesWeeks);
        var counts = weeks.Where(w => w >= start).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var list = new List<(DateTimeOffset, double)>();
        for (var w = start; w < thisWeek; w = w.AddDays(7)) list.Add((w, counts.GetValueOrDefault(w)));
        return list;
    }

    // ----------------------------------------------------------------------------------------------- outcomes

    /// <summary>Compares open predictions with what happened. Predictions are never edited otherwise.</summary>
    public async Task<int> ResolveAsync(List<WorkItemFact> facts, DateTimeOffset now, CancellationToken ct)
    {
        var open = await db.Predictions.Where(p => p.Status == PredictionStatuses.Open).ToListAsync(ct);
        if (open.Count == 0) return 0;
        var byId = facts.ToDictionary(f => f.Id);
        var subjects = open.Select(p => p.SubjectId).Distinct().ToList();
        var known = (await db.Entities.Where(e => subjects.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        var n = 0;
        foreach (var p in open)
        {
            if (p.Kind == PredictionKinds.IntakeVolume)
            {
                if (p.TargetDate is not { } week || week.AddDays(7) > now) continue;
                var actual = facts.Count(f => f.ContainerId == p.SubjectId && f.Created >= week && f.Created < week.AddDays(7));
                Resolve(p, actual, now);
                n++;
                continue;
            }
            if (!byId.TryGetValue(p.SubjectId, out var f))
            {
                // Outside the loaded window but still present: wait. Gone entirely: nothing to compare with.
                if (!known.Contains(p.SubjectId)) { p.Status = PredictionStatuses.Void; p.ResolvedAt = now; p.Note = "The item no longer exists."; n++; }
                continue;
            }
            if (f.Cancelled || f.Deleted) { p.Status = PredictionStatuses.Void; p.ResolvedAt = now; p.Note = f.Cancelled ? "The item was cancelled." : "The item was deleted at the source."; n++; continue; }
            if (p.Kind == PredictionKinds.CompletionTime && f.DurationDays is { } days) { Resolve(p, days, now); n++; }
            else if (p.Kind == PredictionKinds.DeadlineRisk && p.TargetDate is { } dueEnd)
            {
                if (f.Completed is { } c) { Resolve(p, c > dueEnd ? 1 : 0, now); n++; }
                else if (now > dueEnd && f.Open) { Resolve(p, 1, now); n++; }
            }
        }
        await db.SaveChangesAsync(ct);
        return n;
    }

    private static void Resolve(Prediction p, double actual, DateTimeOffset now)
    {
        p.Status = PredictionStatuses.Resolved;
        p.Actual = actual;
        p.ResolvedAt = now;
        if (p.Probability is { } prob) p.AbsoluteError = Math.Abs(prob - actual);
        else if (p.Value is { } v) p.AbsoluteError = Math.Abs(v - actual);
        if (p.Lower is { } lo && p.Upper is { } hi) p.WithinInterval = actual >= lo && actual <= hi;
    }

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
}
