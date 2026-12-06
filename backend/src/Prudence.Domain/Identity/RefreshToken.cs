using Prudence.Domain.Common;

namespace Prudence.Domain.Identity;

/// <summary>
/// Rotating refresh token. Only a SHA-256 hash of the token is stored. Each refresh revokes the presented token
/// and issues a new one in the same family; presenting an already-revoked token revokes the whole family
/// (refresh-token reuse detection).
/// </summary>
public sealed class RefreshToken : Entity
{
    private RefreshToken() { }

    public RefreshToken(Guid userId, Guid organizationId, string tokenHash, Guid familyId, DateTimeOffset expiresAt, string? createdByIp)
    {
        UserId = userId;
        OrganizationId = organizationId;
        TokenHash = tokenHash;
        FamilyId = familyId;
        ExpiresAt = expiresAt;
        CreatedAt = DateTimeOffset.UtcNow;
        CreatedByIp = createdByIp;
    }

    public Guid UserId { get; private set; }
    /// <summary>The organization the session is currently acting in.</summary>
    public Guid OrganizationId { get; private set; }
    public string TokenHash { get; private set; } = "";
    public Guid FamilyId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? RevokedReason { get; private set; }
    public string? CreatedByIp { get; private set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;

    public void Revoke(string reason, DateTimeOffset now)
    {
        if (RevokedAt is not null) return;
        RevokedAt = now;
        RevokedReason = reason;
    }
}
