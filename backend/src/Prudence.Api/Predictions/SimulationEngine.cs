using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Prudence.Connectors.Normalization;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Predictions;

/// <summary>What a scenario changes relative to current plans. Everything is optional; an empty set is the baseline.</summary>
public sealed class ScenarioParameters
{
    /// <summary>Target date for all remaining work (yyyy-MM-dd).</summary>
    public DateOnly? Deadline { get; set; }
    /// <summary>Change to delivery capacity in percent (−80 … +200). Applied to measured weekly throughput.</summary>
    public int CapacityChangePct { get; set; }
    /// <summary>Items taken out of scope.</summary>
    public List<Guid> RemoveItems { get; set; } = [];
    /// <summary>Extra items of typical size added to scope, worked last.</summary>
    public int AddItems { get; set; }
    /// <summary>Blocked items whose blockers are assumed resolved now.</summary>
    public List<Guid> ResolveDependencies { get; set; } = [];
    /// <summary>Items moved to the front of the queue, in this order.</summary>
    public List<Guid> Prioritize { get; set; } = [];
    /// <summary>Weeks before work starts (e.g. a delayed start or a freeze).</summary>
    public int DelayWeeks { get; set; }
    /// <summary>Used instead of measured throughput when set (items per week). Labelled as an assumption.</summary>
    public double? AssumedThroughput { get; set; }
    /// <summary>Weeks after which blockers outside this project are assumed to clear.</summary>
    public int ExternalBlockerWeeks { get; set; } = 2;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string? Validate()
    {
        if (CapacityChangePct is < -80 or > 200) return "Capacity change must be between −80% and +200%.";
        if (AddItems is < 0 or > 500) return "Added items must be between 0 and 500.";
        if (DelayWeeks is < 0 or > 104) return "Delay must be between 0 and 104 weeks.";
        if (ExternalBlockerWeeks is < 0 or > 52) return "External blocker clearance must be between 0 and 52 weeks.";
        if (AssumedThroughput is { } t && (t <= 0 || t > 1000)) return "Assumed throughput must be above 0 and at most 1000 items per week.";
        if (RemoveItems.Count + ResolveDependencies.Count + Prioritize.Count > 2000) return "Too many items in the scenario.";
        return null;
    }
}

/// <summary>
/// Deterministic Monte Carlo delivery simulation for one project or repository. Each trial replays the remaining
/// work week by week, drawing a weekly throughput from the project's own measured history (bootstrap), scaled by the
/// scenario's capacity change, and never finishing an item before the items blocking it. Results are estimates.
/// </summary>
public sealed class SimulationEngine(PrudenceDbContext db, PredictionData data)
{
    public const int Runs = 2000;
    public const int SensitivityRuns = 500;
    public const int HistoryWeeks = 12;
    public const int HorizonWeeks = 260;

    public sealed record Item(Guid Id, string Title, int? Priority, DateTimeOffset? Due, DateTimeOffset Created, List<Guid> BlockedBy, List<Guid> ExternalBlockers, bool Added = false);

    public sealed class Inputs
    {
        public required Guid ContainerId { get; init; }
        public required string ContainerTitle { get; init; }
        public required List<Item> Items { get; init; }
        public required Dictionary<Guid, string> ExternalTitles { get; init; }
        public required List<double> WeeklyThroughput { get; init; }
        public required List<string> CycleEdges { get; init; }
        public required string DataHash { get; init; }
    }

    public async Task<Inputs?> LoadAsync(Guid containerId, CancellationToken ct)
    {
        var container = await db.Entities.AsNoTracking().Where(e => e.Id == containerId && (e.Kind == EntityKinds.Project || e.Kind == EntityKinds.Repository))
            .Select(e => new { e.Id, e.Title }).SingleOrDefaultAsync(ct);
        if (container is null) return null;
        var facts = (await data.LoadAsync(ct)).Where(f => f.ContainerId == containerId).ToList();
        var open = facts.Where(f => f.Open).ToList();
        var openIds = open.Select(f => f.Id).ToHashSet();
        var idList = openIds.ToList();
        var blocks = await db.Relationships.AsNoTracking()
            .Where(r => idList.Contains(r.ToId) && r.Type == RelationTypes.Blocks && r.ValidTo == null && r.RejectedAt == null)
            .Join(db.Entities, r => r.FromId, e => e.Id, (r, e) => new { Blocked = r.ToId, Blocker = e.Id, e.Title, e.StatusCategory })
            .ToListAsync(ct);
        var active = blocks.Where(b => b.StatusCategory is not (StatusCategories.Done or StatusCategories.Cancelled) && b.Blocker != b.Blocked).ToList();
        var internalEdges = active.Where(b => openIds.Contains(b.Blocker)).Select(b => (b.Blocker, b.Blocked)).Distinct().ToList();
        var cycles = CycleEdges(internalEdges);
        var items = open.OrderBy(f => f.Created).Select(f => new Item(f.Id, f.Title, f.PriorityRank, f.DueEnd, f.Created,
            internalEdges.Where(e => e.Blocked == f.Id && !cycles.Contains(e)).Select(e => e.Blocker).ToList(),
            active.Where(b => b.Blocked == f.Id && !openIds.Contains(b.Blocker)).Select(b => b.Blocker).Distinct().ToList())).ToList();

        var thisWeek = PredictionData.WeekStart(DateTimeOffset.UtcNow);
        var throughput = Enumerable.Range(1, HistoryWeeks).Select(i => thisWeek.AddDays(-7 * i))
            .Select(w => (double)facts.Count(f => f.Completed is { } c && c >= w && c < w.AddDays(7))).Reverse().ToList();
        var hash = PredictionData.Hash(string.Join(',', items.Select(i => $"{i.Id}:{i.Priority}:{i.Due:yyyyMMdd}:{string.Join('+', i.BlockedBy)}:{string.Join('+', i.ExternalBlockers)}")),
            string.Join(',', throughput), thisWeek.ToString("yyyyMMdd"));
        return new Inputs
        {
            ContainerId = container.Id, ContainerTitle = container.Title, Items = items, WeeklyThroughput = throughput, DataHash = hash,
            ExternalTitles = active.Where(b => !openIds.Contains(b.Blocker)).GroupBy(b => b.Blocker).ToDictionary(g => g.Key, g => g.First().Title),
            CycleEdges = cycles.Select(c => $"{c.Blocker}->{c.Blocked}").ToList(),
        };
    }

    /// <summary>Edges that take part in a dependency cycle; they cannot be honoured and are ignored (reported as an assumption).</summary>
    private static HashSet<(Guid Blocker, Guid Blocked)> CycleEdges(List<(Guid Blocker, Guid Blocked)> edges)
    {
        var next = edges.GroupBy(e => e.Blocker).ToDictionary(g => g.Key, g => g.Select(e => e.Blocked).ToList());
        bool Reaches(Guid from, Guid target)
        {
            var seen = new HashSet<Guid>();
            var stack = new Stack<Guid>([from]);
            while (stack.TryPop(out var n))
            {
                if (n == target) return true;
                if (!seen.Add(n)) continue;
                foreach (var m in next.GetValueOrDefault(n) ?? []) stack.Push(m);
            }
            return false;
        }
        return edges.Where(e => Reaches(e.Blocked, e.Blocker)).ToHashSet();
    }

    public static JsonObject Run(Inputs input, ScenarioParameters p, DateTimeOffset now)
    {
        var thisWeek = PredictionData.WeekStart(now);
        var measured = input.WeeklyThroughput;
        var assumed = p.AssumedThroughput is not null;
        if (!assumed && measured.Sum() == 0)
            return new JsonObject
            {
                ["status"] = "insufficient_data",
                ["reason"] = $"No items in {input.ContainerTitle} were completed in the last {HistoryWeeks} weeks, so there is no measured throughput to simulate with. Set an assumed weekly throughput to run an explicitly assumption-based scenario.",
                ["throughput"] = Throughput(measured, false, null),
            };

        // Scope after the scenario's changes.
        var removed = p.RemoveItems.ToHashSet();
        var resolved = p.ResolveDependencies.ToHashSet();
        var items = input.Items.Where(i => !removed.Contains(i.Id))
            .Select(i => resolved.Contains(i.Id) ? i with { BlockedBy = [], ExternalBlockers = [] } : i).ToList();
        var kept = items.Select(i => i.Id).ToHashSet();
        items = items.Select(i => i with { BlockedBy = i.BlockedBy.Where(kept.Contains).ToList() }).ToList();
        for (var k = 1; k <= p.AddItems; k++) items.Add(new Item(Guid.Empty, $"Added scope #{k}", null, null, now, [], [], true));

        // Queue order: explicitly prioritized first, then priority, then oldest.
        var prio = p.Prioritize.Select((id, i) => (id, i)).GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().i);
        var order = items.Select((it, idx) => (it, idx))
            .OrderBy(x => prio.TryGetValue(x.it.Id, out var r) && !x.it.Added ? r : int.MaxValue)
            .ThenBy(x => x.it.Added ? 1 : 0).ThenByDescending(x => x.it.Priority ?? 2).ThenBy(x => x.it.Created).ThenBy(x => x.idx)
            .Select(x => x.it).ToList();

        var factor = 1 + p.CapacityChangePct / 100.0;
        var samples = assumed ? [p.AssumedThroughput!.Value] : measured;
        // Common random numbers: every scenario on the same data replays the same draws, so differences between
        // scenarios come from their parameters, not from sampling noise. Same data + same parameters = same result.
        var seed = (int)(Convert.ToUInt32(input.DataHash[..8], 16) & 0x7FFFFFFF);
        var trial = Simulate(order, samples, factor, p.DelayWeeks, p.ExternalBlockerWeeks, Runs, seed);
        var sensitivity = new JsonArray();
        foreach (var delta in new[] { -40, -20, 0, 20, 40 })
        {
            var f2 = Math.Max(0.2, factor + delta / 100.0);
            var s = Simulate(order, samples, f2, p.DelayWeeks, p.ExternalBlockerWeeks, SensitivityRuns, seed);
            sensitivity.Add(new JsonObject
            {
                ["capacityChangePct"] = p.CapacityChangePct + delta,
                ["p50Weeks"] = Pct(s.Totals, 0.5), ["p85Weeks"] = Pct(s.Totals, 0.85),
                ["onTimeProbability"] = Deadline(p, thisWeek) is { } dw ? OnTime(s.Totals, dw) : null,
            });
        }

        DateTimeOffset At(double weeks) => thisWeek.AddDays(7 * weeks);
        var deadlineWeeks = Deadline(p, thisWeek);
        var itemResults = new JsonArray();
        for (var i = 0; i < order.Count; i++)
        {
            var it = order[i];
            var finishes = trial.ItemFinish[i];
            itemResults.Add(new JsonObject
            {
                ["id"] = it.Added ? null : it.Id.ToString(), ["title"] = it.Title, ["added"] = it.Added, ["priority"] = it.Priority, ["due"] = it.Due?.ToString("O"),
                ["queuePosition"] = i + 1, ["prioritized"] = prio.ContainsKey(it.Id), ["blockedBy"] = new JsonArray([.. it.BlockedBy.Select(b => (JsonNode)b.ToString())]),
                ["externalBlockers"] = new JsonArray([.. it.ExternalBlockers.Select(b => (JsonNode)b.ToString())]),
                ["p50Week"] = Pct(finishes, 0.5), ["p85Week"] = Pct(finishes, 0.85),
                ["p50Date"] = At(Pct(finishes, 0.5)).ToString("yyyy-MM-dd"), ["p85Date"] = At(Pct(finishes, 0.85)).ToString("yyyy-MM-dd"),
                ["onTimeProbability"] = it.Due is { } due ? OnTime(finishes, (due - thisWeek).TotalDays / 7) : null,
            });
        }

        var hist = trial.Totals.GroupBy(t => t).OrderBy(g => g.Key).Select(g => (JsonNode)new JsonObject { ["week"] = g.Key, ["runs"] = g.Count() });
        var burndown = new JsonArray();
        var maxWeek = (int)Math.Min(HorizonWeeks, Pct(trial.Totals, 0.95));
        // remaining[w][r]: items still open after week w in run r.
        var remainingByWeek = Enumerable.Range(0, maxWeek + 1).Select(_ => new double[Runs]).ToArray();
        for (var r = 0; r < Runs; r++)
        {
            var finishedAt = new int[maxWeek + 2];
            foreach (var f in trial.ItemFinish) finishedAt[(int)Math.Min(f[r], maxWeek + 1)]++;
            var left = order.Count;
            for (var w = 0; w <= maxWeek; w++) { left -= finishedAt[w]; remainingByWeek[w][r] = left; }
        }
        for (var w = 0; w <= maxWeek; w++)
            burndown.Add(new JsonObject
            {
                ["week"] = w, ["date"] = At(w).ToString("yyyy-MM-dd"),
                ["p15"] = Pct(remainingByWeek[w], 0.15), ["p50"] = Pct(remainingByWeek[w], 0.5), ["p85"] = Pct(remainingByWeek[w], 0.85),
            });

        var assumptions = new List<string>
        {
            "This is an estimate from repeated random replays of past delivery speed, not a commitment or a measurement of the future.",
            assumed ? $"Weekly throughput is assumed to be {p.AssumedThroughput:0.#} items, as entered — not measured."
                    : $"Weekly throughput is drawn from the {HistoryWeeks} measured weeks of completions in {input.ContainerTitle} (mean {measured.Average():0.#} items/week).",
            "All items are treated as typical in size; size estimates are not used.",
            "Throughput scales in proportion to capacity. In practice added people often slow delivery at first.",
            "An item is never finished before the items in this project that block it.",
        };
        if (p.CapacityChangePct != 0) assumptions.Add($"Capacity changes by {p.CapacityChangePct:+0;-0}% from week {p.DelayWeeks + 1}.");
        if (p.DelayWeeks > 0) assumptions.Add($"No work is completed for the first {p.DelayWeeks} week(s).");
        if (items.Any(i => i.ExternalBlockers.Count > 0)) assumptions.Add($"Blockers outside this project are assumed to clear after {p.ExternalBlockerWeeks} week(s).");
        if (resolved.Count > 0) assumptions.Add($"{resolved.Count} item(s) are assumed unblocked now.");
        if (input.CycleEdges.Count > 0) assumptions.Add($"{input.CycleEdges.Count} dependency link(s) form a cycle and were ignored.");
        if (trial.Unfinished > 0) assumptions.Add($"{trial.Unfinished} of {Runs} runs did not finish within {HorizonWeeks} weeks; they are counted at that limit.");

        return new JsonObject
        {
            ["status"] = "ok",
            ["label"] = "Estimate",
            ["runs"] = Runs, ["seed"] = seed, ["start"] = thisWeek.ToString("yyyy-MM-dd"),
            ["scope"] = new JsonObject { ["open"] = input.Items.Count, ["removed"] = input.Items.Count(i => removed.Contains(i.Id)), ["added"] = p.AddItems, ["total"] = order.Count },
            ["throughput"] = Throughput(measured, assumed, p.AssumedThroughput),
            ["capacityFactor"] = factor,
            ["p50Weeks"] = Pct(trial.Totals, 0.5), ["p85Weeks"] = Pct(trial.Totals, 0.85), ["p95Weeks"] = Pct(trial.Totals, 0.95),
            ["p50Date"] = At(Pct(trial.Totals, 0.5)).ToString("yyyy-MM-dd"), ["p85Date"] = At(Pct(trial.Totals, 0.85)).ToString("yyyy-MM-dd"), ["p95Date"] = At(Pct(trial.Totals, 0.95)).ToString("yyyy-MM-dd"),
            ["deadline"] = p.Deadline?.ToString("yyyy-MM-dd"),
            ["onTimeProbability"] = deadlineWeeks is { } dws ? OnTime(trial.Totals, dws) : null,
            ["items"] = itemResults,
            ["histogram"] = new JsonArray([.. hist]),
            ["burndown"] = burndown,
            ["sensitivity"] = sensitivity,
            ["graph"] = Graph(input, items),
            ["assumptions"] = new JsonArray([.. assumptions.Select(a => (JsonNode)a)]),
        };
    }

    private static double? Deadline(ScenarioParameters p, DateTimeOffset thisWeek) =>
        p.Deadline is { } d ? (new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue).AddDays(1), TimeSpan.Zero) - thisWeek).TotalDays / 7 : null;

    /// <summary>Finishing in week w means by the end of week w (weeks counted from 1).</summary>
    private static double OnTime(IEnumerable<double> finishWeeks, double deadlineWeeks)
    {
        var list = finishWeeks.ToList();
        return list.Count == 0 ? 1 : Math.Round(list.Count(w => w <= deadlineWeeks) / (double)list.Count, 3);
    }

    private static double Pct(IEnumerable<double> values, double q)
    {
        var list = values.ToList();
        return list.Count == 0 ? 0 : Math.Ceiling(PredictionData.Quantile(list, q));
    }

    private static JsonObject Throughput(List<double> measured, bool assumed, double? value) => new()
    {
        ["source"] = assumed ? "assumed" : "measured",
        ["weeks"] = measured.Count,
        ["samples"] = new JsonArray([.. measured.Select(v => (JsonNode)v)]),
        ["mean"] = measured.Count == 0 ? 0 : Math.Round(measured.Average(), 2),
        ["assumed"] = value,
    };

    private static JsonObject Graph(Inputs input, List<Item> items)
    {
        var nodes = new JsonArray();
        var edges = new JsonArray();
        var involved = items.Where(i => !i.Added && (i.BlockedBy.Count > 0 || i.ExternalBlockers.Count > 0)).ToList();
        var ids = involved.SelectMany(i => i.BlockedBy.Append(i.Id)).ToHashSet();
        foreach (var i in input.Items.Where(i => ids.Contains(i.Id))) nodes.Add(new JsonObject { ["id"] = i.Id.ToString(), ["title"] = i.Title, ["external"] = false });
        foreach (var ext in involved.SelectMany(i => i.ExternalBlockers).Distinct())
            nodes.Add(new JsonObject { ["id"] = ext.ToString(), ["title"] = input.ExternalTitles.GetValueOrDefault(ext, "Outside this project"), ["external"] = true });
        foreach (var i in involved)
            foreach (var b in i.BlockedBy.Concat(i.ExternalBlockers)) edges.Add(new JsonObject { ["from"] = b.ToString(), ["to"] = i.Id.ToString() });
        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private sealed record TrialSet(double[] Totals, double[][] ItemFinish, int Unfinished);

    private static TrialSet Simulate(List<Item> order, List<double> samples, double factor, int delayWeeks, int externalWeeks, int runs, int seed)
    {
        var rng = new Random(seed);
        var n = order.Count;
        var index = order.Select((it, i) => (it, i)).Where(x => !x.it.Added).ToDictionary(x => x.it.Id, x => x.i);
        var blockers = order.Select(it => it.BlockedBy.Where(index.ContainsKey).Select(b => index[b]).ToArray()).ToArray();
        var external = order.Select(it => it.ExternalBlockers.Count > 0).ToArray();
        var totals = new double[runs];
        var finish = Enumerable.Range(0, n).Select(_ => new double[runs]).ToArray();
        var unfinished = 0;
        var done = new int[n];
        for (var r = 0; r < runs; r++)
        {
            Array.Fill(done, 0);
            var remaining = n;
            var week = 0;
            var carry = 0.0;
            while (remaining > 0 && week < HorizonWeeks)
            {
                week++;
                if (week <= delayWeeks) continue;
                // Fractional throughput accumulates across weeks so small teams still progress.
                carry += samples[rng.Next(samples.Count)] * factor;
                var capacity = (int)Math.Floor(carry);
                carry -= capacity;
                for (var i = 0; i < n && capacity > 0; i++)
                {
                    if (done[i] > 0) continue;
                    if (external[i] && week <= externalWeeks) continue;
                    var ready = true;
                    foreach (var b in blockers[i]) if (done[b] == 0 || done[b] >= week) { ready = false; break; }
                    if (!ready) continue;
                    done[i] = week;
                    capacity--;
                    remaining--;
                }
            }
            if (remaining > 0) unfinished++;
            for (var i = 0; i < n; i++) finish[i][r] = done[i] > 0 ? done[i] : HorizonWeeks;
            totals[r] = n == 0 ? 0 : remaining > 0 ? HorizonWeeks : week;
        }
        return new TrialSet(totals, finish, unfinished);
    }
}
