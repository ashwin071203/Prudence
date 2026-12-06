using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Knowledge;
using Prudence.Domain.Knowledge;
using Prudence.Domain.Organizations;
using Prudence.Domain.Predictions;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Predictions;

public static class PredictionStats
{
    public sealed record Accuracy(string Kind, string Basis, int? ModelVersion, int Resolved, double? Mae, double? Coverage, double? Brier, double? BaseRateBrier, double? ObservedRate);

    /// <summary>Live accuracy: predictions compared with outcomes that happened after they were made.</summary>
    public static List<Accuracy> Compute(IEnumerable<Prediction> resolved, bool byVersion)
    {
        return resolved.Where(p => p.Status == PredictionStatuses.Resolved && p.Actual is not null)
            .GroupBy(p => (p.Kind, p.Basis, Version: byVersion ? p.ModelVersion : null))
            .Select(g =>
            {
                var list = g.ToList();
                var withInterval = list.Where(p => p.WithinInterval is not null).ToList();
                double? brier = null, baseBrier = null, rate = null;
                if (g.Key.Kind == PredictionKinds.DeadlineRisk)
                {
                    brier = list.Average(p => Math.Pow((p.Probability ?? 0) - p.Actual!.Value, 2));
                    rate = list.Average(p => p.Actual!.Value);
                    baseBrier = list.Average(p => Math.Pow(rate.Value - p.Actual!.Value, 2));
                }
                return new Accuracy(g.Key.Kind, g.Key.Basis, g.Key.Version, list.Count,
                    g.Key.Kind == PredictionKinds.DeadlineRisk ? null : list.Average(p => p.AbsoluteError ?? 0),
                    withInterval.Count == 0 ? null : withInterval.Count(p => p.WithinInterval == true) / (double)withInterval.Count,
                    brier, baseBrier, rate);
            }).OrderBy(a => a.Kind).ThenBy(a => a.Basis).ThenBy(a => a.ModelVersion).ToList();
    }
}

public static class PredictionEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly Dictionary<string, string> KindNames = new()
    {
        [PredictionKinds.CompletionTime] = "Completion time",
        [PredictionKinds.DeadlineRisk] = "Deadline risk",
        [PredictionKinds.IntakeVolume] = "Weekly intake",
    };

    public static object PredictionDto(Prediction p, KnowledgeDtos.EntitySummary? subject) => new
    {
        p.Id, p.Kind, kindName = KindNames.GetValueOrDefault(p.Kind, p.Kind), p.Basis, subject, p.MadeAt, p.TargetDate, p.Value, p.Lower, p.Upper, p.Probability, p.Unit,
        factors = JsonNode.Parse(p.Factors), p.Status, p.Actual, p.ResolvedAt, p.AbsoluteError, p.WithinInterval, p.Note, p.ModelVersion,
    };

    private static object ModelDto(PredictionModel m) => new
    {
        m.Id, m.Kind, kindName = KindNames.GetValueOrDefault(m.Kind, m.Kind), m.Version, m.Status, m.Active, m.Algorithm, metrics = JsonNode.Parse(m.Metrics),
        features = JsonNode.Parse(m.Features), dataSummary = JsonNode.Parse(m.DataSummary), m.Rows, m.Reason, versions = m.Versions is null ? null : JsonNode.Parse(m.Versions),
        m.DurationMs, m.TrainedAt,
    };

    private static async Task<Dictionary<Guid, KnowledgeDtos.EntitySummary>> SubjectsAsync(PrudenceDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return (await db.Entities.AsNoTracking().Where(e => list.Contains(e.Id)).ToListAsync(ct)).ToDictionary(e => e.Id, KnowledgeDtos.Summary);
    }

    public static void MapPredictions(this WebApplication app)
    {
        var g = app.MapGroup("/api/predictions").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Predictions");

        g.MapGet("/overview", async (PrudenceDbContext db, PredictionData data, IMlClient ml, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var health = await ml.HealthAsync(ct);
            var models = await db.PredictionModels.AsNoTracking().OrderByDescending(m => m.Version).ToListAsync(ct);
            var kinds = PredictionKinds.All.Select(k => new
            {
                kind = k, name = KindNames[k],
                active = models.FirstOrDefault(m => m.Kind == k && m.Active) is { } a ? ModelDto(a) : null,
                latest = models.FirstOrDefault(m => m.Kind == k) is { } l ? ModelDto(l) : null,
                open = 0,
            }).ToList();
            var openCounts = await db.Predictions.Where(p => p.Status == PredictionStatuses.Open).GroupBy(p => p.Kind)
                .Select(x => new { x.Key, Count = x.Select(p => p.SubjectId).Distinct().Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var resolved = await db.Predictions.AsNoTracking().Where(p => p.Status == PredictionStatuses.Resolved).ToListAsync(ct);
            var lastPrediction = await db.Predictions.MaxAsync(p => (DateTimeOffset?)p.MadeAt, ct);

            // Rule-based indicators: computed from current facts, no model involved.
            var facts = await data.LoadAsync(ct);
            var context = new PredictionData.Context(facts);
            var open = facts.Where(f => f.Open).ToList();
            var overdue = open.Where(f => f.DueEnd < now).ToList();
            var blocked = open.Where(f => f.BlockersAtStart > 0).ToList();
            var aging = open.Where(f =>
            {
                var (d, _) = context.History(f.ContainerId, PredictionEngine.MinHistory);
                return d.Count >= PredictionEngine.MinHistory && (now - f.Created).TotalDays > PredictionData.Quantile(d, 0.9);
            }).ToList();
            return Results.Ok(new
            {
                ml = new { health.Reachable, health.Message },
                kinds = kinds.Select(k => new { k.kind, k.name, k.active, k.latest, open = openCounts.GetValueOrDefault(k.kind) }),
                accuracy = PredictionStats.Compute(resolved, false),
                lastPredictionAt = lastPrediction,
                workItems = new { total = facts.Count, open = open.Count, completedWithTime = facts.Count(f => f.DurationDays is not null) },
                indicators = new[]
                {
                    new { key = "overdue", label = "Open items past their due date", count = overdue.Count, basis = "measured", sample = overdue.Take(5).Select(f => new { f.Id, f.Title }) },
                    new { key = "aging", label = "Open longer than 90% of completed items in their project", count = aging.Count, basis = "measured", sample = aging.Take(5).Select(f => new { f.Id, f.Title }) },
                    new { key = "blocked", label = "Open items that were blocked from the start", count = blocked.Count, basis = "measured", sample = blocked.Take(5).Select(f => new { f.Id, f.Title }) },
                },
            });
        });

        g.MapGet("", async (string? kind, string? basis, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var k = kind ?? PredictionKinds.DeadlineRisk;
            if (!PredictionKinds.All.Contains(k)) return Problems.NotFound("Prediction kind");
            var q = db.Predictions.AsNoTracking().Where(p => p.Kind == k && p.Status == PredictionStatuses.Open);
            if (!string.IsNullOrEmpty(basis)) q = q.Where(p => p.Basis == basis);
            var rows = await q.OrderByDescending(p => p.MadeAt).Take(5000).ToListAsync(ct);
            var latest = rows.GroupBy(p => p.SubjectId).Select(x => x.First());
            latest = k == PredictionKinds.DeadlineRisk ? latest.OrderByDescending(p => p.Probability) : latest.OrderByDescending(p => p.TargetDate);
            var all = latest.ToList();
            var p = Math.Max(1, page ?? 1);
            var slice = all.Skip((p - 1) * 50).Take(50).ToList();
            var subjects = await SubjectsAsync(db, slice.Select(x => x.SubjectId), ct);
            return Results.Ok(new { items = slice.Select(x => PredictionDto(x, subjects.GetValueOrDefault(x.SubjectId))), total = all.Count, page = p, pageSize = 50 });
        });

        g.MapGet("/entity/{id:guid}", async (Guid id, PrudenceDbContext db, PredictionData data, CancellationToken ct) =>
        {
            var e = await db.Entities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return Problems.NotFound("Entity");
            var list = await db.Predictions.AsNoTracking().Where(p => p.SubjectId == id).OrderByDescending(p => p.MadeAt).Take(100).ToListAsync(ct);
            var models = await db.PredictionModels.AsNoTracking().Where(m => m.Active).Select(m => new { m.Kind, m.Version, m.Algorithm, m.Metrics, m.TrainedAt }).ToListAsync(ct);
            string? unavailable = null;
            if (list.Count == 0)
                unavailable = e.Kind switch
                {
                    Prudence.Connectors.Normalization.EntityKinds.WorkItem when e.StatusCategory is "done" or "cancelled" => "This item is finished, so there is nothing left to predict.",
                    Prudence.Connectors.Normalization.EntityKinds.WorkItem when e.SourceCreatedAt is null => "The source did not provide a creation date for this item, which every estimate needs.",
                    Prudence.Connectors.Normalization.EntityKinds.WorkItem => "No reliable prediction can be made yet: there is no trained model and fewer than 10 comparable completed items. Predictions run every few hours.",
                    Prudence.Connectors.Normalization.EntityKinds.Project or Prudence.Connectors.Normalization.EntityKinds.Repository => "No intake forecast yet: at least 8 weeks of history are needed.",
                    _ => "PRUDENCE makes predictions for work items, projects and repositories only.",
                };
            return Results.Ok(new
            {
                latest = list.Where(p => p.Status == PredictionStatuses.Open).GroupBy(p => p.Kind == PredictionKinds.IntakeVolume ? $"{p.Kind}:{p.TargetDate:O}" : p.Kind)
                    .Select(x => PredictionDto(x.First(), null)).ToList(),
                history = list.Where(p => p.Status != PredictionStatuses.Open).Select(p => PredictionDto(p, null)),
                models = models.Select(m => new { m.Kind, m.Version, m.Algorithm, metrics = JsonNode.Parse(m.Metrics), m.TrainedAt }),
                unavailable,
            });
        });

        g.MapGet("/accuracy", async (PrudenceDbContext db, CancellationToken ct) =>
        {
            var resolved = await db.Predictions.AsNoTracking().Where(p => p.Status != PredictionStatuses.Open).OrderByDescending(p => p.ResolvedAt).Take(20000).ToListAsync(ct);
            var calibration = resolved.Where(p => p.Kind == PredictionKinds.DeadlineRisk && p.Status == PredictionStatuses.Resolved && p.Probability is not null)
                .GroupBy(p => Math.Min(4, (int)(p.Probability!.Value * 5)))
                .OrderBy(x => x.Key)
                .Select(x => new { bucket = $"{x.Key * 20}–{x.Key * 20 + 20}%", predicted = x.Average(p => p.Probability!.Value), observed = x.Average(p => p.Actual!.Value), count = x.Count() });
            var recent = resolved.Where(p => p.Status == PredictionStatuses.Resolved).Take(50).ToList();
            var subjects = await SubjectsAsync(db, recent.Select(r => r.SubjectId), ct);
            return Results.Ok(new
            {
                byKind = PredictionStats.Compute(resolved, false),
                byVersion = PredictionStats.Compute(resolved, true),
                calibration,
                voided = resolved.Count(p => p.Status == PredictionStatuses.Void),
                recent = recent.Select(p => PredictionDto(p, subjects.GetValueOrDefault(p.SubjectId))),
            });
        });

        g.MapGet("/forecasts", async (PrudenceDbContext db, PredictionData data, CancellationToken ct) =>
        {
            var preds = await db.Predictions.AsNoTracking().Where(p => p.Kind == PredictionKinds.IntakeVolume).OrderByDescending(p => p.MadeAt).Take(5000).ToListAsync(ct);
            var facts = await data.LoadAsync(ct);
            var thisWeek = PredictionData.WeekStart(DateTimeOffset.UtcNow);
            var subjects = await SubjectsAsync(db, preds.Select(p => p.SubjectId), ct);
            var items = preds.GroupBy(p => p.SubjectId).Select(gp =>
            {
                var madeAt = gp.Max(p => p.MadeAt);
                var current = gp.Where(p => p.MadeAt == madeAt).OrderBy(p => p.TargetDate).ToList();
                var history = PredictionEngine.WeeklySeries(facts.Where(f => f.ContainerId == gp.Key), thisWeek).TakeLast(26)
                    .Select(s => new { week = s.Week.ToString("yyyy-MM-dd"), count = s.Count });
                var past = gp.Where(p => p.Status == PredictionStatuses.Resolved).GroupBy(p => p.TargetDate).Select(x => x.OrderBy(p => p.MadeAt).Last())
                    .OrderBy(p => p.TargetDate).TakeLast(12)
                    .Select(p => new { week = p.TargetDate!.Value.ToString("yyyy-MM-dd"), p.Value, p.Lower, p.Upper, p.Actual, p.WithinInterval });
                return new
                {
                    subject = subjects.GetValueOrDefault(gp.Key), madeAt, factors = JsonNode.Parse(current[0].Factors), note = current[0].Note,
                    points = current.Select(p => new { week = p.TargetDate!.Value.ToString("yyyy-MM-dd"), p.Value, p.Lower, p.Upper }),
                    history, past,
                };
            }).Where(x => x.subject is not null).ToList();
            return Results.Ok(new { items });
        });

        g.MapGet("/models", async (PrudenceDbContext db, CancellationToken ct) =>
            Results.Ok((await db.PredictionModels.AsNoTracking().OrderBy(m => m.Kind).ThenByDescending(m => m.Version).Take(200).ToListAsync(ct)).Select(ModelDto)));

        g.MapPost("/run", async (RunBody? body, PredictionRunner runner, ICurrentActor actor, AuditWriter audit, PrudenceDbContext db, CancellationToken ct) =>
        {
            var r = await runner.RunAsync(actor.OrganizationId!.Value, body?.Retrain ?? true, actor.UserId, ct);
            if (r is null) return Problems.Conflict("Predictions are already being computed for this organization. Try again in a minute.");
            audit.Record("predictions.run", "prediction_model", "all", $"Ran predictions{(body?.Retrain ?? true ? " with retraining" : "")}: {string.Join(", ", r.Trained)}",
                new() { ["scored"] = r.Scored.ToString(), ["resolved"] = r.Resolved.ToString() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(r);
        }).RequirePermission(Permissions.PredictionsManage);

        MapSimulations(app);
    }

    public sealed record RunBody(bool Retrain);

    // ------------------------------------------------------------------------------------------ simulations

    public sealed record CreateSimulationBody(string? Name, Guid ContainerId, DateOnly? Deadline);
    public sealed record ScenarioBody(string? Name, ScenarioParameters? Parameters);
    public sealed record CloneBody(string? Name);

    private static object ScenarioDto(SimulationScenario s, string? currentHash) => new
    {
        s.Id, s.Name, s.IsBaseline, parameters = JsonNode.Parse(s.Parameters), result = JsonNode.Parse(s.Result), s.ComputedAt, s.CreatedAt,
        stale = currentHash is not null && s.DataHash != currentHash,
    };

    private static void Compute(SimulationScenario s, SimulationEngine.Inputs input, ScenarioParameters p)
    {
        s.Parameters = JsonSerializer.Serialize(p, ScenarioParameters.Json);
        s.Result = SimulationEngine.Run(input, p, DateTimeOffset.UtcNow).ToJsonString();
        s.DataHash = input.DataHash;
        s.ComputedAt = DateTimeOffset.UtcNow;
    }

    private static string? CheckItems(ScenarioParameters p, SimulationEngine.Inputs input, bool baseline)
    {
        if (p.Validate() is { } err) return err;
        if (baseline && (p.CapacityChangePct != 0 || p.RemoveItems.Count > 0 || p.AddItems > 0 || p.ResolveDependencies.Count > 0 || p.Prioritize.Count > 0 || p.DelayWeeks > 0))
            return "The baseline describes current plans; only the deadline, assumed throughput and external blocker clearance can be set. Add a scenario for changes.";
        var ids = input.Items.Select(i => i.Id).ToHashSet();
        if (p.RemoveItems.Concat(p.ResolveDependencies).Concat(p.Prioritize).Any(i => !ids.Contains(i)))
            return "Some selected items are not open items of this project (they may have finished or moved since).";
        return null;
    }

    private static void MapSimulations(WebApplication app)
    {
        var g = app.MapGroup("/api/simulations").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Simulations");

        g.MapGet("", async (PrudenceDbContext db, CancellationToken ct) =>
        {
            var sims = await db.Simulations.AsNoTracking().OrderByDescending(s => s.UpdatedAt).Take(200).ToListAsync(ct);
            var ids = sims.Select(s => s.Id).ToList();
            var scenarios = await db.SimulationScenarios.AsNoTracking().Where(s => ids.Contains(s.SimulationId)).ToListAsync(ct);
            var containers = await SubjectsAsync(db, sims.Select(s => s.ContainerId), ct);
            return Results.Ok(sims.Select(s =>
            {
                var b = scenarios.FirstOrDefault(x => x.SimulationId == s.Id && x.IsBaseline);
                var r = b is null ? null : JsonNode.Parse(b.Result);
                return new
                {
                    s.Id, s.Name, container = containers.GetValueOrDefault(s.ContainerId), s.CreatedAt, s.UpdatedAt, s.ClonedFromId,
                    scenarios = scenarios.Count(x => x.SimulationId == s.Id),
                    baseline = r is null ? null : new { status = r["status"]?.GetValue<string>(), p85Date = r["p85Date"]?.GetValue<string>(), onTimeProbability = r["onTimeProbability"]?.GetValue<double?>(), deadline = r["deadline"]?.GetValue<string?>() },
                };
            }));
        });

        g.MapGet("/containers", async (PrudenceDbContext db, PredictionData data, CancellationToken ct) =>
        {
            var facts = await data.LoadAsync(ct);
            var groups = facts.Where(f => f.ContainerId is not null).GroupBy(f => (f.ContainerId!.Value, f.ContainerTitle))
                .Select(x => new { id = x.Key.Value, title = x.Key.ContainerTitle, open = x.Count(f => f.Open), completedLast12Weeks = x.Count(f => f.Completed > DateTimeOffset.UtcNow.AddDays(-84)) })
                .Where(x => x.open > 0).OrderByDescending(x => x.open).ToList();
            return Results.Ok(groups);
        });

        g.MapPost("", async (CreateSimulationBody body, PrudenceDbContext db, SimulationEngine engine, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var v = new Validator().Optional("name", body.Name, 120);
            if (!v.IsValid) return v.Problem();
            var input = await engine.LoadAsync(body.ContainerId, ct);
            if (input is null) return Problems.NotFound("Project or repository");
            if (input.Items.Count == 0) return Problems.Conflict($"{input.ContainerTitle} has no open work items to simulate.");
            var now = DateTimeOffset.UtcNow;
            var sim = new Simulation(actor.OrganizationId!.Value, string.IsNullOrWhiteSpace(body.Name) ? $"{input.ContainerTitle} delivery" : body.Name.Trim(), input.ContainerId, actor.UserId, now);
            var baseline = new SimulationScenario(sim.OrganizationId, sim.Id, "Baseline (current plan)", true, now);
            Compute(baseline, input, new ScenarioParameters { Deadline = body.Deadline });
            db.Simulations.Add(sim);
            db.SimulationScenarios.Add(baseline);
            audit.Record("simulation.created", "simulation", sim.Id.ToString(), $"Created simulation \"{sim.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/simulations/{sim.Id}", new { sim.Id });
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapGet("/{id:guid}", async (Guid id, PrudenceDbContext db, SimulationEngine engine, CancellationToken ct) =>
        {
            var sim = await db.Simulations.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            var scenarios = await db.SimulationScenarios.AsNoTracking().Where(s => s.SimulationId == id).OrderByDescending(s => s.IsBaseline).ThenBy(s => s.CreatedAt).ToListAsync(ct);
            var input = await engine.LoadAsync(sim.ContainerId, ct);
            var container = (await SubjectsAsync(db, [sim.ContainerId], ct)).GetValueOrDefault(sim.ContainerId);
            return Results.Ok(new
            {
                sim.Id, sim.Name, container, sim.CreatedAt, sim.UpdatedAt, sim.ClonedFromId,
                scenarios = scenarios.Select(s => ScenarioDto(s, input?.DataHash)),
                items = input?.Items.Select(i => new { i.Id, i.Title, i.Priority, due = i.Due, blockedBy = i.BlockedBy.Count + i.ExternalBlockers.Count }) ?? [],
                throughput = input?.WeeklyThroughput ?? [],
            });
        });

        g.MapPost("/{id:guid}/scenarios", async (Guid id, ScenarioBody body, PrudenceDbContext db, SimulationEngine engine, AuditWriter audit, CancellationToken ct) =>
        {
            var sim = await db.Simulations.SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            var v = new Validator().Required("name", body.Name, 120);
            if (!v.IsValid) return v.Problem();
            if (await db.SimulationScenarios.CountAsync(s => s.SimulationId == id, ct) >= 12) return Problems.Conflict("A simulation can hold at most 12 scenarios. Clone it to explore further.");
            var input = await engine.LoadAsync(sim.ContainerId, ct);
            if (input is null) return Problems.NotFound("Project or repository");
            var p = body.Parameters ?? new ScenarioParameters();
            if (CheckItems(p, input, false) is { } err) { v.Add("parameters", err); return v.Problem(); }
            var s = new SimulationScenario(sim.OrganizationId, id, body.Name!.Trim(), false, DateTimeOffset.UtcNow);
            Compute(s, input, p);
            db.SimulationScenarios.Add(s);
            sim.UpdatedAt = DateTimeOffset.UtcNow;
            audit.Record("simulation.scenario_added", "simulation", id.ToString(), $"Added scenario \"{s.Name}\" to \"{sim.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.Ok(ScenarioDto(s, input.DataHash));
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapPut("/{id:guid}/scenarios/{sid:guid}", async (Guid id, Guid sid, ScenarioBody body, PrudenceDbContext db, SimulationEngine engine, CancellationToken ct) =>
        {
            var sim = await db.Simulations.SingleOrDefaultAsync(s => s.Id == id, ct);
            var s = await db.SimulationScenarios.SingleOrDefaultAsync(x => x.Id == sid && x.SimulationId == id, ct);
            if (sim is null || s is null) return Problems.NotFound("Scenario");
            var v = new Validator().Required("name", body.Name, 120);
            if (!v.IsValid) return v.Problem();
            var input = await engine.LoadAsync(sim.ContainerId, ct);
            if (input is null) return Problems.NotFound("Project or repository");
            var p = body.Parameters ?? new ScenarioParameters();
            if (CheckItems(p, input, s.IsBaseline) is { } err) { v.Add("parameters", err); return v.Problem(); }
            s.Name = body.Name!.Trim();
            Compute(s, input, p);
            sim.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ScenarioDto(s, input.DataHash));
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapDelete("/{id:guid}/scenarios/{sid:guid}", async (Guid id, Guid sid, PrudenceDbContext db, CancellationToken ct) =>
        {
            var s = await db.SimulationScenarios.SingleOrDefaultAsync(x => x.Id == sid && x.SimulationId == id, ct);
            if (s is null) return Problems.NotFound("Scenario");
            if (s.IsBaseline) return Problems.Conflict("The baseline cannot be removed; delete the simulation instead.");
            db.SimulationScenarios.Remove(s);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapPost("/{id:guid}/recompute", async (Guid id, PrudenceDbContext db, SimulationEngine engine, CancellationToken ct) =>
        {
            var sim = await db.Simulations.SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            var input = await engine.LoadAsync(sim.ContainerId, ct);
            if (input is null) return Problems.NotFound("Project or repository");
            var skipped = new List<string>();
            foreach (var s in await db.SimulationScenarios.Where(x => x.SimulationId == id).ToListAsync(ct))
            {
                var p = JsonSerializer.Deserialize<ScenarioParameters>(s.Parameters, ScenarioParameters.Json) ?? new();
                // Items that finished since are dropped from the scenario rather than failing it.
                var open = input.Items.Select(i => i.Id).ToHashSet();
                p.RemoveItems = p.RemoveItems.Where(open.Contains).ToList();
                p.ResolveDependencies = p.ResolveDependencies.Where(open.Contains).ToList();
                p.Prioritize = p.Prioritize.Where(open.Contains).ToList();
                Compute(s, input, p);
            }
            sim.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { recomputed = true });
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapPost("/{id:guid}/clone", async (Guid id, CloneBody? body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var sim = await db.Simulations.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            var now = DateTimeOffset.UtcNow;
            var name = string.IsNullOrWhiteSpace(body?.Name) ? $"{sim.Name} (copy)" : body.Name.Trim();
            if (name.Length > 120) name = name[..120];
            var copy = new Simulation(sim.OrganizationId, name, sim.ContainerId, actor.UserId, now) { ClonedFromId = sim.Id };
            db.Simulations.Add(copy);
            foreach (var s in await db.SimulationScenarios.AsNoTracking().Where(x => x.SimulationId == id).OrderBy(x => x.CreatedAt).ToListAsync(ct))
                db.SimulationScenarios.Add(new SimulationScenario(copy.OrganizationId, copy.Id, s.Name, s.IsBaseline, now)
                    { Parameters = s.Parameters, Result = s.Result, DataHash = s.DataHash, ComputedAt = s.ComputedAt });
            audit.Record("simulation.cloned", "simulation", copy.Id.ToString(), $"Cloned \"{sim.Name}\" as \"{copy.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/simulations/{copy.Id}", new { copy.Id });
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapDelete("/{id:guid}", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var sim = await db.Simulations.SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            db.Simulations.Remove(sim);
            audit.Record("simulation.deleted", "simulation", id.ToString(), $"Deleted simulation \"{sim.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.SimulationsRun);

        g.MapGet("/{id:guid}/report", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var sim = await db.Simulations.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);
            if (sim is null) return Problems.NotFound("Simulation");
            var scenarios = await db.SimulationScenarios.AsNoTracking().Where(s => s.SimulationId == id).OrderByDescending(s => s.IsBaseline).ThenBy(s => s.CreatedAt).ToListAsync(ct);
            var container = (await SubjectsAsync(db, [sim.ContainerId], ct)).GetValueOrDefault(sim.ContainerId);
            return Results.Text(Report(sim, container?.Title ?? "Unknown project", scenarios), "text/markdown; charset=utf-8");
        });
    }

    public static string Report(Simulation sim, string container, List<SimulationScenario> scenarios)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {sim.Name}").AppendLine();
        sb.AppendLine($"Project: {container}  ").AppendLine($"Generated: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC").AppendLine();
        sb.AppendLine("> **Estimates, not commitments.** Each scenario replays measured weekly throughput thousands of times. Ranges show uncertainty; they do not prove what will happen.").AppendLine();
        sb.AppendLine("| Scenario | Likely (P50) | Safe (P85) | Worst-case (P95) | On-time chance |").AppendLine("|---|---|---|---|---|");
        JsonNode? baseline = null;
        foreach (var s in scenarios)
        {
            var r = JsonNode.Parse(s.Result)!;
            if (s.IsBaseline) baseline = r;
            if (r["status"]?.GetValue<string>() != "ok") { sb.AppendLine($"| {s.Name} | — | — | — | {r["reason"]} |"); continue; }
            var on = r["onTimeProbability"] is JsonValue v ? $"{v.GetValue<double>():P0} by {r["deadline"]}" : "no deadline";
            sb.AppendLine($"| {s.Name} | {r["p50Date"]} | {r["p85Date"]} | {r["p95Date"]} | {on} |");
        }
        sb.AppendLine();
        foreach (var s in scenarios)
        {
            var r = JsonNode.Parse(s.Result)!;
            sb.AppendLine($"## {s.Name}").AppendLine();
            var p = JsonNode.Parse(s.Parameters)!.AsObject();
            sb.AppendLine(p.Count == 0 ? "Parameters: none (current plan)." : $"Parameters: `{p.ToJsonString()}`").AppendLine();
            if (r["status"]?.GetValue<string>() != "ok") { sb.AppendLine(r["reason"]?.ToString()).AppendLine(); continue; }
            if (!s.IsBaseline && baseline?["status"]?.GetValue<string>() == "ok")
            {
                var d85 = r["p85Weeks"]!.GetValue<double>() - baseline["p85Weeks"]!.GetValue<double>();
                sb.AppendLine($"Change vs baseline (P85): {(d85 == 0 ? "no change" : $"{d85:+0;-0} week(s)")}.").AppendLine();
                var before = baseline["items"]!.AsArray().Where(i => i?["id"] is not null).ToDictionary(i => i!["id"]!.GetValue<string>(), i => i!["p85Week"]!.GetValue<double>());
                var changed = r["items"]!.AsArray().Where(i => i?["id"] is not null && before.ContainsKey(i!["id"]!.GetValue<string>()))
                    .Select(i => (Title: i!["title"]!.GetValue<string>(), Delta: i["p85Week"]!.GetValue<double>() - before[i["id"]!.GetValue<string>()]))
                    .Where(x => x.Delta != 0).OrderBy(x => x.Delta).Take(15).ToList();
                if (changed.Count > 0)
                {
                    sb.AppendLine("Most affected items (P85 change):");
                    foreach (var c in changed) sb.AppendLine($"- {c.Title}: {c.Delta:+0;-0} week(s)");
                    sb.AppendLine();
                }
            }
            sb.AppendLine("Assumptions:");
            foreach (var a in r["assumptions"]!.AsArray()) sb.AppendLine($"- {a}");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
