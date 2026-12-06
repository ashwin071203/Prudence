using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Domain.Decisions;
using Prudence.Domain.Knowledge;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Actions;

/// <summary>
/// Writes action-plan milestones (executed, task done or reopened, plan completed) to the organizational timeline of the
/// entity the plan is about, so the history of a project or work item shows what was decided and done about it.
/// Kinds are prefixed <c>prudence_</c> so they never mix with facts read from source systems.
/// </summary>
public static class ActionTimeline
{
    public static async Task<Guid?> SubjectAsync(PrudenceDbContext db, ActionPlan plan, CancellationToken ct)
    {
        if (plan.RecommendationId is not { } rid) return null;
        var rec = await db.Recommendations.AsNoTracking().Where(r => r.Id == rid).Select(r => new { r.SubjectId, r.GroupId }).SingleOrDefaultAsync(ct);
        var id = rec?.SubjectId ?? rec?.GroupId;
        return id is { } e && await db.Entities.AnyAsync(x => x.Id == e, ct) ? id : null;
    }

    public static async Task AddAsync(PrudenceDbContext db, ActionPlan plan, Guid? subject, string key, string kind, string summary, JsonObject? data, CancellationToken ct)
    {
        if (subject is not { } entityId) return;
        var fullKey = $"prudence:{key}";
        if (await db.TimelineEvents.AnyAsync(t => t.Key == fullKey, ct) || db.TimelineEvents.Local.Any(t => t.Key == fullKey)) return;
        var now = DateTimeOffset.UtcNow;
        var ev = new TimelineEvent(plan.OrganizationId, fullKey, entityId, kind, now, summary);
        data ??= [];
        data["planId"] = plan.Id.ToString();
        data["link"] = $"/app/action-center/{plan.Id}";
        ev.Set(entityId, kind, now, summary, null, null, data.ToJsonString(), null, "prudence-actions/1");
        db.TimelineEvents.Add(ev);
    }
}
