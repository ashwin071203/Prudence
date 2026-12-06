using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Prudence.Domain.Notifications;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Notifications;

/// <summary>Real-time channel. Clients join a group scoped to (organization, user); nothing crosses tenants.</summary>
[Authorize]
public sealed class LiveHub(ICurrentActor actor) : Hub
{
    public static string GroupFor(Guid orgId, Guid userId) => $"org:{orgId}:user:{userId}";
    /// <summary>Organization-wide channel for operational progress (sync counts). Never carries record content.</summary>
    public static string OrgGroup(Guid orgId) => $"org:{orgId}";

    public override async Task OnConnectedAsync()
    {
        if (actor.OrganizationId is { } org && actor.UserId is { } user)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupFor(org, user));
            await Groups.AddToGroupAsync(Context.ConnectionId, OrgGroup(org));
        }
        await base.OnConnectedAsync();
    }
}

/// <summary>Stages notifications on the unit of work, then pushes them over SignalR once committed.</summary>
public sealed class NotificationPublisher(PrudenceDbContext db, ICurrentActor actor, IHubContext<LiveHub> hub)
{
    private readonly List<Notification> _staged = [];

    public void Stage(Guid userId, Severity severity, string category, string title, string? body, string? link)
    {
        var n = new Notification(actor.OrganizationId!.Value, userId, severity, category, title, body, link);
        db.Notifications.Add(n);
        _staged.Add(n);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        foreach (var n in _staged)
            await hub.Clients.Group(LiveHub.GroupFor(n.OrganizationId, n.UserId)).SendAsync("notification", NotificationEndpoints.ToDto(n), ct);
        _staged.Clear();
    }
}
