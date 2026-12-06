using Prudence.Domain.Common;

namespace Prudence.Domain.Audit;

/// <summary>Append-only record of who did what, when, from where. Never updated or deleted by application code.</summary>
public sealed class AuditEvent : Entity, ITenantScoped
{
    private AuditEvent() { }

    public AuditEvent(Guid organizationId, Guid? actorUserId, string actorKind, string action, string? targetType, string? targetId,
        string? summary, Dictionary<string, string?>? details, string? ipAddress, string? correlationId)
    {
        OrganizationId = organizationId;
        ActorUserId = actorUserId;
        ActorKind = actorKind;
        Action = action;
        TargetType = targetType;
        TargetId = targetId;
        Summary = summary;
        Details = details ?? [];
        IpAddress = ipAddress;
        CorrelationId = correlationId;
        OccurredAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid? ActorUserId { get; private set; }
    /// <summary>"user", "system" or "agent".</summary>
    public string ActorKind { get; private set; } = "user";
    public string Action { get; private set; } = "";
    public string? TargetType { get; private set; }
    public string? TargetId { get; private set; }
    public string? Summary { get; private set; }
    public Dictionary<string, string?> Details { get; private set; } = [];
    public string? IpAddress { get; private set; }
    public string? CorrelationId { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
}
