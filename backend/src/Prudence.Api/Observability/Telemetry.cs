using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Prudence.Api.Observability;

/// <summary>
/// PRUDENCE's own telemetry: an OpenTelemetry meter and activity source (exported to Prometheus and, when configured,
/// OTLP), and a process-wide registry of background-worker heartbeats used by health checks and the operations view.
/// Metric labels never carry tenant data or content — only operation names and outcomes.
/// </summary>
public static class Telemetry
{
    public const string Name = "Prudence";
    public static readonly ActivitySource Activities = new(Name);
    public static readonly Meter Meter = new(Name);

    public static readonly Counter<long> WorkerRuns = Meter.CreateCounter<long>("prudence.worker.runs", description: "Background worker iterations by worker and outcome");
    public static readonly Histogram<double> WorkerDuration = Meter.CreateHistogram<double>("prudence.worker.duration", "s", "Duration of background worker iterations");
    public static readonly Counter<long> SyncJobs = Meter.CreateCounter<long>("prudence.sync.jobs", description: "Finished sync jobs by status");
    public static readonly Counter<long> RecordsIngested = Meter.CreateCounter<long>("prudence.sync.records", description: "Raw records stored by sync jobs");
    public static readonly Counter<long> ProviderCalls = Meter.CreateCounter<long>("prudence.actions.provider_calls", description: "Approved write calls to other systems by operation and outcome");
    public static readonly Counter<long> Recommendations = Meter.CreateCounter<long>("prudence.recommendations.changes", description: "Recommendations created, obsoleted or reopened by the engine");
    public static readonly Counter<long> Alerts = Meter.CreateCounter<long>("prudence.alerts.raised", description: "Operational alerts raised by kind");

    public static readonly WorkerRegistry Workers = new();
}

public sealed class WorkerRegistry
{
    public sealed class State
    {
        public required string Key { get; init; }
        public required string Label { get; init; }
        public TimeSpan MaxQuiet { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? BusySince { get; set; }
        public DateTimeOffset? LastSuccessAt { get; set; }
        public DateTimeOffset? LastFailureAt { get; set; }
        public string? LastError { get; set; }
        public int ConsecutiveFailures { get; set; }
        public long Runs { get; set; }
        public long Failures { get; set; }
        public double? LastDurationSeconds { get; set; }

        /// <summary>healthy, working, stalled, failing or starting.</summary>
        public string Status(DateTimeOffset now)
        {
            if (ConsecutiveFailures >= 3) return "failing";
            if (BusySince is not null) return "working";
            var last = LastSuccessAt ?? LastFailureAt;
            var grace = MaxQuiet * 2 + TimeSpan.FromMinutes(2);
            if (last is null) return now - StartedAt > grace ? "stalled" : "starting";
            return now - last > grace ? "stalled" : "healthy";
        }
    }

    private readonly ConcurrentDictionary<string, State> _states = new();
    private readonly ConcurrentDictionary<string, long> _busyTicks = new();

    public void Register(string key, string label, TimeSpan maxQuiet) =>
        _states.AddOrUpdate(key, _ => new State { Key = key, Label = label, MaxQuiet = maxQuiet, StartedAt = DateTimeOffset.UtcNow },
            (_, s) => { s.MaxQuiet = maxQuiet; return s; });

    public void Busy(string key)
    {
        if (!_states.TryGetValue(key, out var s)) return;
        s.BusySince ??= DateTimeOffset.UtcNow;
        _busyTicks[key] = Stopwatch.GetTimestamp();
    }

    public void Ok(string key) => Finish(key, null);
    public void Fail(string key, Exception ex) => Finish(key, ex);

    private void Finish(string key, Exception? ex)
    {
        if (!_states.TryGetValue(key, out var s)) return;
        var now = DateTimeOffset.UtcNow;
        if (_busyTicks.TryRemove(key, out var t))
        {
            var seconds = Stopwatch.GetElapsedTime(t).TotalSeconds;
            s.LastDurationSeconds = seconds;
            Telemetry.WorkerDuration.Record(seconds, new KeyValuePair<string, object?>("worker", key));
        }
        s.BusySince = null;
        s.Runs++;
        if (ex is null) { s.LastSuccessAt = now; s.ConsecutiveFailures = 0; }
        else { s.LastFailureAt = now; s.ConsecutiveFailures++; s.Failures++; s.LastError = ex.GetType().Name + ": " + (ex.Message.Length > 300 ? ex.Message[..300] : ex.Message); }
        Telemetry.WorkerRuns.Add(1, new KeyValuePair<string, object?>("worker", key), new KeyValuePair<string, object?>("outcome", ex is null ? "ok" : "error"));
    }

    public IReadOnlyList<State> All => [.. _states.Values.OrderBy(s => s.Label)];
}

/// <summary>Ready check: degraded when a background worker has stalled or keeps failing. Never unhealthy: the API still serves.</summary>
public sealed class WorkersHealthCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var bad = Telemetry.Workers.All.Where(w => w.Status(now) is "stalled" or "failing").Select(w => $"{w.Label}: {w.Status(now)}").ToList();
        return Task.FromResult(bad.Count == 0 ? HealthCheckResult.Healthy("All background workers report in.") : HealthCheckResult.Degraded(string.Join("; ", bad)));
    }
}

/// <summary>Request counts per organization and endpoint for the last 24 hours (in this process), for the operations view.</summary>
public sealed class ApiUsage
{
    private readonly ConcurrentDictionary<(Guid Org, long Hour, string Route, int StatusClass), long> _counts = new();

    public void Record(Guid org, string route, int status)
    {
        var hour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
        _counts.AddOrUpdate((org, hour, route, status / 100), 1, (_, n) => n + 1);
        if (_counts.Count > 50_000) Prune(hour);
    }

    private void Prune(long hour) { foreach (var k in _counts.Keys.Where(k => k.Hour < hour - 24)) _counts.TryRemove(k, out _); }

    public sealed record Usage(string Route, long Requests, long ClientErrors, long ServerErrors);
    public sealed record Hourly(DateTimeOffset Hour, long Requests, long Errors);

    public (List<Usage> Routes, List<Hourly> Hours, DateTimeOffset Since) For(Guid org)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
        Prune(now);
        var mine = _counts.Where(k => k.Key.Org == org && k.Key.Hour > now - 24).ToList();
        var routes = mine.GroupBy(k => k.Key.Route).Select(g => new Usage(g.Key, g.Sum(x => x.Value), g.Where(x => x.Key.StatusClass == 4).Sum(x => x.Value), g.Where(x => x.Key.StatusClass == 5).Sum(x => x.Value)))
            .OrderByDescending(u => u.Requests).Take(25).ToList();
        var hours = Enumerable.Range(0, 24).Select(i => now - 23 + i).Select(h => new Hourly(DateTimeOffset.FromUnixTimeSeconds(h * 3600),
            mine.Where(x => x.Key.Hour == h).Sum(x => x.Value), mine.Where(x => x.Key.Hour == h && x.Key.StatusClass >= 4).Sum(x => x.Value))).ToList();
        return (routes, hours, StartedAt);
    }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
}
