using Prudence.Domain.Common;
using Prudence.Domain.Identity;

namespace Prudence.Domain.Organizations;

public sealed class Membership : Entity, ITenantScoped
{
    private Membership() { }

    public Membership(Guid organizationId, Guid userId, Role role)
    {
        OrganizationId = organizationId;
        UserId = userId;
        Role = role;
        JoinedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid UserId { get; private set; }
    public User? User { get; private set; }
    public Role Role { get; private set; }
    public string? Title { get; private set; }
    public DateTimeOffset JoinedAt { get; private set; }

    public void ChangeRole(Role role) => Role = role;
    public void SetTitle(string? title) => Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
}
