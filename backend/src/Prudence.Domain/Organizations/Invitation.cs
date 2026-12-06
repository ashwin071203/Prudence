using Prudence.Domain.Common;

namespace Prudence.Domain.Organizations;

public enum InvitationStatus { Pending, Accepted, Revoked, Expired }

/// <summary>An invitation to join an organization. Only a hash of the secret token is persisted.</summary>
public sealed class Invitation : Entity, ITenantScoped
{
    private Invitation() { }

    public Invitation(Guid organizationId, string email, Role role, string tokenHash, Guid invitedByUserId, DateTimeOffset expiresAt)
    {
        OrganizationId = organizationId;
        Email = email.Trim();
        NormalizedEmail = Identity.User.Normalize(email);
        Role = role;
        TokenHash = tokenHash;
        InvitedByUserId = invitedByUserId;
        ExpiresAt = expiresAt;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public string Email { get; private set; } = "";
    public string NormalizedEmail { get; private set; } = "";
    public Role Role { get; private set; }
    public string TokenHash { get; private set; } = "";
    public Guid InvitedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? AcceptedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public InvitationStatus StatusAt(DateTimeOffset now) =>
        AcceptedAt is not null ? InvitationStatus.Accepted
        : RevokedAt is not null ? InvitationStatus.Revoked
        : ExpiresAt <= now ? InvitationStatus.Expired
        : InvitationStatus.Pending;

    public void Accept(DateTimeOffset now) => AcceptedAt = now;
    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;
}
