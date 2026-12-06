using Prudence.Domain.Organizations;

namespace Prudence.Infrastructure.Security;

/// <summary>The authenticated principal for the current unit of work (HTTP request, background job, agent run).</summary>
public interface ICurrentActor
{
    Guid? UserId { get; }
    Guid? OrganizationId { get; }
    Role? Role { get; }
    string Kind { get; }
    string? IpAddress { get; }
    string? CorrelationId { get; }

    bool Has(string permission) => Role is { } r && Permissions.Has(r, permission);
}

/// <summary>Explicit actor for background/system work. Tenant must be set deliberately.</summary>
public sealed class SystemActor(Guid? organizationId) : ICurrentActor
{
    public Guid? UserId => null;
    public Guid? OrganizationId { get; } = organizationId;
    public Role? Role => null;
    public string Kind => "system";
    public string? IpAddress => null;
    public string? CorrelationId => null;
}
