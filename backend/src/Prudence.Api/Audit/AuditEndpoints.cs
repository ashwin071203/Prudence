using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Audit;

public static class AuditEndpoints
{
    public sealed record AuditEventDto(Guid Id, DateTimeOffset OccurredAt, string Action, string ActorKind, string? ActorName,
        string? TargetType, string? TargetId, string? Summary, IReadOnlyDictionary<string, string?> Details, string? IpAddress, string? CorrelationId);
    public sealed record AuditPage(IReadOnlyList<AuditEventDto> Items, int Total, int Page, int PageSize, IReadOnlyList<string> Actions);

    /// <summary>Resolves display names for actors. Users are global, so this lookup cannot leak tenant data.</summary>
    public static async Task<Dictionary<Guid, string>> ActorNames(PrudenceDbContext db, IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var set = ids.Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
        return set.Count == 0 ? [] : await db.Users.Where(u => set.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }

    public static void MapAudit(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/audit", async (PrudenceDbContext db, int? page, int? pageSize, string? action, string? q, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? 25, 1, 100);
            var query = db.AuditEvents.AsQueryable();
            if (!string.IsNullOrWhiteSpace(action)) query = query.Where(a => a.Action == action);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(a => a.Summary != null && EF.Functions.ILike(a.Summary, $"%{q.Replace("%", "").Replace("_", "")}%"));
            var total = await query.CountAsync(ct);
            var events = await query.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var names = await ActorNames(db, events.Select(e => e.ActorUserId), ct);
            var rows = events.Select(a => new { a, Name = a.ActorUserId is { } id ? names.GetValueOrDefault(id) : null }).ToList();
            var actions = await db.AuditEvents.Select(a => a.Action).Distinct().OrderBy(a => a).ToListAsync(ct);
            return Results.Ok(new AuditPage(rows.Select(r => new AuditEventDto(r.a.Id, r.a.OccurredAt, r.a.Action, r.a.ActorKind, r.Name,
                r.a.TargetType, r.a.TargetId, r.a.Summary, r.a.Details, r.a.IpAddress, r.a.CorrelationId)).ToList(), total, p, size, actions));
        }).RequirePermission(Permissions.AuditRead).WithTags("Audit");
    }
}
