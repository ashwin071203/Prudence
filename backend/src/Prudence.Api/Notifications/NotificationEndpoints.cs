using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Notifications;

public static class NotificationEndpoints
{
    public sealed record NotificationDto(Guid Id, Severity Severity, string Category, string Title, string? Body, string? Link, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

    public static NotificationDto ToDto(Notification n) => new(n.Id, n.Severity, n.Category, n.Title, n.Body, n.Link, n.CreatedAt, n.ReadAt);

    public static void MapNotifications(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/notifications").WithTags("Notifications");

        g.MapGet("/", async (PrudenceDbContext db, ICurrentActor actor, bool? unreadOnly, CancellationToken ct) =>
        {
            var q = db.Notifications.Where(n => n.UserId == actor.UserId);
            if (unreadOnly == true) q = q.Where(n => n.ReadAt == null);
            var items = await q.OrderByDescending(n => n.CreatedAt).Take(100).ToListAsync(ct);
            var unread = await db.Notifications.CountAsync(n => n.UserId == actor.UserId && n.ReadAt == null, ct);
            return Results.Ok(new { items = items.Select(ToDto), unread });
        }).RequirePermission(Permissions.OrganizationRead);

        g.MapPost("/{id:guid}/read", async (Guid id, PrudenceDbContext db, ICurrentActor actor, TimeProvider clock, CancellationToken ct) =>
        {
            var n = await db.Notifications.SingleOrDefaultAsync(x => x.Id == id && x.UserId == actor.UserId, ct);
            if (n is null) return Problems.NotFound("Notification");
            n.MarkRead(clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.OrganizationRead);

        g.MapPost("/read-all", async (PrudenceDbContext db, ICurrentActor actor, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            await db.Notifications.Where(n => n.UserId == actor.UserId && n.ReadAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.OrganizationRead);
    }
}
