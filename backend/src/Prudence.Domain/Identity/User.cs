using Prudence.Domain.Common;

namespace Prudence.Domain.Identity;

/// <summary>A person who can sign in. Users are global; access to data is always granted through a <see cref="Organizations.Membership"/>.</summary>
public sealed class User : Entity
{
    private User() { }

    public User(string email, string displayName)
    {
        Email = email.Trim();
        NormalizedEmail = Normalize(email);
        DisplayName = displayName.Trim();
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string Email { get; private set; } = "";
    public string NormalizedEmail { get; private set; } = "";
    public string DisplayName { get; private set; } = "";
    public string PasswordHash { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? LastLoginAt { get; private set; }
    public bool IsDisabled { get; private set; }
    public int FailedLoginCount { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }

    public static string Normalize(string email) => email.Trim().ToUpperInvariant();

    public void SetPasswordHash(string hash) => PasswordHash = hash;
    public void Rename(string displayName) => DisplayName = displayName.Trim();

    public bool IsLockedOut(DateTimeOffset now) => LockedUntil is { } until && until > now;

    public void RecordSuccessfulLogin(DateTimeOffset now)
    {
        LastLoginAt = now;
        FailedLoginCount = 0;
        LockedUntil = null;
    }

    /// <summary>Five consecutive failures lock the account for 15 minutes.</summary>
    public void RecordFailedLogin(DateTimeOffset now)
    {
        FailedLoginCount++;
        if (FailedLoginCount >= 5)
        {
            LockedUntil = now.AddMinutes(15);
            FailedLoginCount = 0;
        }
    }
}
