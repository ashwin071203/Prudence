using Microsoft.EntityFrameworkCore;
using Prudence.Domain.Decisions;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Decisions;

/// <summary>
/// How well recommendations of each kind worked out: decisions people made, expected outcomes met or missed, and their
/// feedback. These are measured counts that people can use to judge a rule; PRUDENCE does not silently re-weight rules.
/// </summary>
public static class Effectiveness
{
    public sealed record Row(
        string Key, string Source, string Template, int Total, int Open, int Accepted, int Rejected, int Deferred, int Obsolete,
        int Met, int Missed, int Unknown, int Helpful, int NotHelpful, double? AcceptanceRate, double? OutcomeMetRate, double? MedianHoursToDecision, int PlansCompleted);

    public static async Task<List<Row>> ComputeAsync(PrudenceDbContext db, DateTimeOffset? since, CancellationToken ct)
    {
        var q = db.Recommendations.AsNoTracking();
        if (since is { } s) q = q.Where(r => r.CreatedAt >= s);
        var recs = await q.Select(r => new { r.Id, r.Source, r.Template, r.Status, r.OutcomeStatus, r.CreatedAt, r.DecidedAt }).ToListAsync(ct);
        var ids = recs.Select(r => r.Id).ToList();
        var feedback = await db.RecommendationActivities.AsNoTracking()
            .Where(a => ids.Contains(a.RecommendationId) && (a.Kind == "feedback_helpful" || a.Kind == "feedback_not_helpful"))
            .GroupBy(a => new { a.RecommendationId, a.Kind }).Select(g => new { g.Key.RecommendationId, g.Key.Kind, n = g.Count() }).ToListAsync(ct);
        var completedPlans = await db.ActionPlans.AsNoTracking().Where(p => p.RecommendationId != null && ids.Contains(p.RecommendationId.Value) && p.Status == PlanStatuses.Completed)
            .Select(p => p.RecommendationId!.Value).ToListAsync(ct);

        static double? Median(List<double> v) { if (v.Count == 0) return null; v.Sort(); return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2; }
        Row Build(string key, string source, string template, IEnumerable<Guid> members)
        {
            var set = members.ToHashSet();
            var rs = recs.Where(r => set.Contains(r.Id)).ToList();
            int accepted = rs.Count(r => r.Status is RecommendationStatuses.Accepted or RecommendationStatuses.Completed);
            int rejected = rs.Count(r => r.Status == RecommendationStatuses.Rejected);
            int met = rs.Count(r => r.OutcomeStatus == OutcomeStatuses.Met), missed = rs.Count(r => r.OutcomeStatus == OutcomeStatuses.Missed);
            return new Row(key, source, template, rs.Count, rs.Count(r => RecommendationStatuses.Open.Contains(r.Status)), accepted, rejected,
                rs.Count(r => r.Status == RecommendationStatuses.Deferred), rs.Count(r => r.Status == RecommendationStatuses.Obsolete),
                met, missed, rs.Count(r => r.OutcomeStatus is OutcomeStatuses.Unknown),
                feedback.Where(f => set.Contains(f.RecommendationId) && f.Kind == "feedback_helpful").Sum(f => f.n),
                feedback.Where(f => set.Contains(f.RecommendationId) && f.Kind == "feedback_not_helpful").Sum(f => f.n),
                accepted + rejected > 0 ? (double)accepted / (accepted + rejected) : null,
                met + missed > 0 ? (double)met / (met + missed) : null,
                Median(rs.Where(r => r.DecidedAt is not null && r.Status is not RecommendationStatuses.Deferred).Select(r => (r.DecidedAt!.Value - r.CreatedAt).TotalHours).ToList()),
                completedPlans.Count(set.Contains));
        }

        var rows = recs.GroupBy(r => (r.Source, r.Template)).OrderByDescending(g => g.Count())
            .Select(g => Build($"{g.Key.Source}:{g.Key.Template}", g.Key.Source, g.Key.Template, g.Select(r => r.Id))).ToList();
        rows.Insert(0, Build("all", "all", "all", recs.Select(r => r.Id)));
        return rows;
    }
}
