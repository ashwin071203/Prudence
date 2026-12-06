using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Connectors.Normalization;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Predictions;

/// <summary>What PRUDENCE knows about one work item, reduced to what the models may use.</summary>
public sealed record WorkItemFact(
    Guid Id, string Title, string? Status, string? Category, DateTimeOffset Created, DateTimeOffset? Completed, string? CompletedFrom,
    Guid? ContainerId, string? ContainerTitle, int? PriorityRank, string? Priority, bool IsBug, double? StoryPoints, int LabelCount, DateTimeOffset? Due,
    string? Connector, int BlockersAtStart, int TextLength, bool Deleted)
{
    public bool Cancelled => Category == StatusCategories.Cancelled;
    public bool Finished => Category == StatusCategories.Done;
    public bool Open => Category is StatusCategories.Open or StatusCategories.InProgress && !Deleted;
    public double? DurationDays => Completed is { } c && c >= Created ? (c - Created).TotalDays : null;
    /// <summary>A due date is a calendar day: missed once that day has fully passed.</summary>
    public DateTimeOffset? DueEnd => Due is { } d ? new DateTimeOffset(d.UtcDateTime.Date.AddDays(1), TimeSpan.Zero) : null;
}

/// <summary>
/// Loads work items and builds feature rows. Every feature is computed as of the item's creation (other items' states,
/// container history and blockers at that time) so a model is never trained on information from its own future.
/// No feature describes an individual person.
/// </summary>
public sealed class PredictionData(PrudenceDbContext db)
{
    public const int MaxItems = 5000;

    public static readonly string[] CompletionFeatures =
        ["priority_rank", "is_bug", "story_points", "label_count", "description_length", "from_jira", "container_open_items", "container_median_days", "org_open_items", "blocked_at_start"];
    public static readonly string[] DeadlineFeatures = [.. CompletionFeatures, "planned_days", "planned_vs_container_median"];

    public static readonly Dictionary<string, string> Labels = new()
    {
        ["priority_rank"] = "Priority (0 lowest – 4 highest)",
        ["is_bug"] = "Is a bug",
        ["story_points"] = "Story points",
        ["label_count"] = "Number of labels",
        ["description_length"] = "Description length (log characters)",
        ["from_jira"] = "From Jira (vs GitHub/other)",
        ["container_open_items"] = "Open items in its project when created",
        ["container_median_days"] = "Project's median completion time before it (days)",
        ["org_open_items"] = "Open items organization-wide when created",
        ["blocked_at_start"] = "Blocked by other items when created",
        ["planned_days"] = "Days planned (created → due)",
        ["planned_vs_container_median"] = "Planned time ÷ project's median completion time",
    };

    public static int? PriorityRank(string? p) => p?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "highest" or "blocker" or "critical" or "urgent" or "p0" => 4,
        "high" or "major" or "p1" => 3,
        "medium" or "normal" or "p2" => 2,
        "low" or "minor" or "p3" => 1,
        "lowest" or "trivial" or "p4" => 0,
        _ => null,
    };

    public async Task<List<WorkItemFact>> LoadAsync(CancellationToken ct)
    {
        var rows = await db.Entities.AsNoTracking()
            .Where(e => e.Kind == EntityKinds.WorkItem && !e.IsStub && e.MergedIntoId == null && e.SourceCreatedAt != null)
            .OrderByDescending(e => e.SourceCreatedAt).Take(MaxItems)
            .Select(e => new { e.Id, e.Title, e.Status, e.StatusCategory, e.Attributes, Created = e.SourceCreatedAt!.Value, e.SourceUpdatedAt, e.ConnectorKey, e.DeletedAtSource })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];
        var ids = rows.Select(r => r.Id).ToList();

        var containers = await db.Relationships.AsNoTracking()
            .Where(r => ids.Contains(r.FromId) && r.Type == RelationTypes.PartOf && r.ValidTo == null && r.RejectedAt == null)
            .Join(db.Entities.Where(c => c.Kind == EntityKinds.Project || c.Kind == EntityKinds.Repository), r => r.ToId, c => c.Id, (r, c) => new { r.FromId, c.Id, c.Title })
            .ToListAsync(ct);
        var containerOf = containers.GroupBy(c => c.FromId).ToDictionary(g => g.Key, g => g.First());
        var blocks = await db.Relationships.AsNoTracking()
            .Where(r => ids.Contains(r.ToId) && r.Type == RelationTypes.Blocks && r.RejectedAt == null)
            .Select(r => new { r.ToId, r.ValidFrom }).ToListAsync(ct);
        var blocksByItem = blocks.GroupBy(b => b.ToId).ToDictionary(g => g.Key, g => g.Select(x => x.ValidFrom).ToList());
        var finishes = await db.TimelineEvents.AsNoTracking()
            .Where(t => ids.Contains(t.EntityId) && (t.Kind == "closed" || t.Kind == "merged" || t.Kind == "status_changed"))
            .Select(t => new { t.EntityId, t.Kind, t.OccurredAt, t.Data }).ToListAsync(ct);
        var finishedAt = finishes
            .Where(t => t.Kind != "status_changed" || (t.Data is not null && JsonNode.Parse(t.Data)?["to"]?.GetValue<string>() is { } to && Intelligence.EventRules.FinishedNames.Contains(to)))
            .GroupBy(t => t.EntityId).ToDictionary(g => g.Key, g => g.Max(x => x.OccurredAt));
        var text = await db.MemoryItems.AsNoTracking().Where(m => m.EntityId != null && ids.Contains(m.EntityId.Value) && m.SupersededAt == null)
            .GroupBy(m => m.EntityId!.Value).Select(g => new { g.Key, Length = g.Sum(m => m.Text.Length) }).ToDictionaryAsync(x => x.Key, x => x.Length, ct);

        var facts = new List<WorkItemFact>(rows.Count);
        foreach (var r in rows)
        {
            var a = JsonNode.Parse(r.Attributes) as JsonObject ?? [];
            DateTimeOffset? completed = null;
            string? from = null;
            foreach (var key in new[] { "resolved_at", "closed_at", "merged_at" })
                if (completed is null && Time(a, key) is { } t) { completed = t; from = key.Replace('_', ' '); }
            if (completed is null && finishedAt.TryGetValue(r.Id, out var f)) { completed = f; from = "status history"; }
            if (r.StatusCategory != StatusCategories.Done) completed = r.StatusCategory == StatusCategories.Cancelled ? completed : null;
            var priority = a["priority"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null;
            var type = a["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : "";
            var labels = a["labels"] as JsonArray ?? [];
            var isBug = type.Contains("bug", StringComparison.OrdinalIgnoreCase)
                || labels.Any(l => l is JsonValue lv && lv.TryGetValue<string>(out var s) && s.Contains("bug", StringComparison.OrdinalIgnoreCase));
            double? points = a["story_points"] is JsonValue sp && sp.TryGetValue<double>(out var d) ? d : null;
            var due = DateTimeOffset.TryParse(a["due"] is JsonValue dv && dv.TryGetValue<string>(out var ds) ? ds : null, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var dueAt) ? dueAt : (DateTimeOffset?)null;
            var c = containerOf.GetValueOrDefault(r.Id);
            var blockedAtStart = blocksByItem.GetValueOrDefault(r.Id)?.Count(v => v <= r.Created.AddDays(1)) ?? 0;
            facts.Add(new WorkItemFact(r.Id, r.Title, r.Status, r.StatusCategory, r.Created, completed, from, c?.Id, c?.Title, PriorityRank(priority), priority, isBug, points,
                labels.Count, due, r.ConnectorKey, blockedAtStart, text.GetValueOrDefault(r.Id), r.DeletedAtSource is not null));
        }
        return facts;
    }

    private static DateTimeOffset? Time(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ----------------------------------------------------------------------------------------------- features

    /// <summary>Precomputed history so features "as of a moment" are cheap to evaluate.</summary>
    public sealed class Context
    {
        private readonly List<WorkItemFact> _all;
        private readonly Dictionary<Guid, List<WorkItemFact>> _byContainer;

        public Context(List<WorkItemFact> facts)
        {
            _all = facts.Where(f => !f.Cancelled).OrderBy(f => f.Created).ToList();
            _byContainer = _all.Where(f => f.ContainerId is not null).GroupBy(f => f.ContainerId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        }

        public static int OpenAt(IEnumerable<WorkItemFact> items, DateTimeOffset t, Guid except) =>
            items.Count(i => i.Id != except && i.Created < t && (i.Completed is null || i.Completed > t));

        public double? ContainerMedianBefore(Guid? container, DateTimeOffset t)
        {
            var source = container is { } c && _byContainer.TryGetValue(c, out var list) ? list : _all;
            var done = source.Where(i => i.Completed is { } x && x < t && i.DurationDays is not null).Select(i => i.DurationDays!.Value).ToList();
            return done.Count == 0 ? null : Median(done);
        }

        public double?[] Completion(WorkItemFact f)
        {
            var siblings = f.ContainerId is { } c && _byContainer.TryGetValue(c, out var list) ? list : [];
            return
            [
                f.PriorityRank, f.IsBug ? 1 : 0, f.StoryPoints, f.LabelCount, Math.Log(1 + f.TextLength), f.Connector == "jira" ? 1 : 0,
                OpenAt(siblings, f.Created, f.Id), ContainerMedianBefore(f.ContainerId, f.Created), OpenAt(_all, f.Created, f.Id), f.BlockersAtStart,
            ];
        }

        public double?[] Deadline(WorkItemFact f)
        {
            var baseRow = Completion(f);
            double? planned = f.DueEnd is { } d ? Math.Max(0, (d - f.Created).TotalDays) : null;
            var median = baseRow[7];
            return [.. baseRow, planned, planned is { } p && median is > 0 ? p / median : null];
        }

        /// <summary>Completed-item durations (days) for a container, or organization-wide when the container has too few.</summary>
        public (List<double> Durations, string Scope) History(Guid? container, int minimum = 10)
        {
            if (container is { } c && _byContainer.TryGetValue(c, out var list))
            {
                var d = list.Where(i => i.DurationDays is not null).Select(i => i.DurationDays!.Value).ToList();
                if (d.Count >= minimum) return (d, "project");
            }
            return (_all.Where(i => i.DurationDays is not null).Select(i => i.DurationDays!.Value).ToList(), "organization");
        }
    }

    public static double Median(List<double> values) => Quantile(values, 0.5);

    public static double Quantile(List<double> values, double q)
    {
        var s = values.OrderBy(v => v).ToList();
        if (s.Count == 0) return double.NaN;
        var pos = (s.Count - 1) * q;
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return s[lo] + (s[hi] - s[lo]) * (pos - lo);
    }

    public static string Hash(params object?[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts.Select(p => p switch
        {
            double?[] a => string.Join(',', a.Select(v => v?.ToString("R", CultureInfo.InvariantCulture) ?? "")),
            null => "",
            _ => Convert.ToString(p, CultureInfo.InvariantCulture),
        })))))[..32];

    /// <summary>Monday 00:00 UTC of the week containing <paramref name="t"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset t)
    {
        var d = t.UtcDateTime.Date;
        var diff = ((int)d.DayOfWeek + 6) % 7;
        return new DateTimeOffset(d.AddDays(-diff), TimeSpan.Zero);
    }
}
