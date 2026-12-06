using System.Security.Claims;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Common;

public sealed class HttpCurrentActor(IHttpContextAccessor accessor) : ICurrentActor
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    /// <summary>Set explicitly during flows (registration, invitation acceptance) that create a tenant before a token exists.</summary>
    public Guid? OverrideOrganizationId { get; set; }
    public Guid? OverrideUserId { get; set; }

    public Guid? UserId => OverrideUserId ?? ParseGuid(PrudenceClaims.UserId);
    public Guid? OrganizationId => OverrideOrganizationId ?? ParseGuid(PrudenceClaims.OrganizationId);
    public Role? Role => Enum.TryParse<Role>(Principal?.FindFirstValue(PrudenceClaims.Role), out var r) ? r : null;
    /// <summary>Set to "system" for background work so audit entries are attributed correctly.</summary>
    public string? OverrideKind { get; set; }

    public string Kind => OverrideKind ?? "user";
    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();
    public string? CorrelationId => accessor.HttpContext?.TraceIdentifier;

    private Guid? ParseGuid(string claim) =>
        Guid.TryParse(Principal?.FindFirstValue(claim), out var id) ? id : null;
}

public static class PrudenceClaims
{
    public const string UserId = "sub";
    public const string OrganizationId = "org";
    public const string Role = "role";
    public const string Name = "name";
    public const string Email = "email";
}
