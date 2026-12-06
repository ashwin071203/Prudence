using Prudence.Domain.Audit;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Infrastructure.Auditing;

/// <summary>Stages audit events on the same DbContext so they commit atomically with the change they describe.</summary>
public sealed class AuditWriter(PrudenceDbContext db, ICurrentActor actor)
{
    public void Record(string action, string? targetType = null, string? targetId = null, string? summary = null,
        Dictionary<string, string?>? details = null, Guid? organizationId = null, Guid? actorUserId = null)
    {
        var org = organizationId ?? actor.OrganizationId
                  ?? throw new InvalidOperationException("Audit events require an organization.");
        db.AuditEvents.Add(new AuditEvent(org, actorUserId ?? actor.UserId, actor.Kind, action, targetType, targetId, summary, details,
            actor.IpAddress, actor.CorrelationId));
    }
}
