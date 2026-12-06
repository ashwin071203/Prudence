using Microsoft.AspNetCore.Identity;
using Prudence.Domain.Identity;

namespace Prudence.Infrastructure.Security;

/// <summary>PBKDF2 (ASP.NET Core Identity v3 format) password hashing plus a minimal strength policy.</summary>
public sealed class PasswordService
{
    private readonly PasswordHasher<User> _hasher = new();

    public string Hash(User user, string password) => _hasher.HashPassword(user, password);

    public bool Verify(User user, string password)
    {
        if (string.IsNullOrEmpty(user.PasswordHash)) return false;
        var result = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        return result is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
    }

    /// <summary>Returns null when acceptable, otherwise a human-readable reason.</summary>
    public static string? Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 10) return "Use at least 10 characters.";
        if (password.Length > 128) return "Use at most 128 characters.";
        var classes = new[] { password.Any(char.IsLower), password.Any(char.IsUpper), password.Any(char.IsDigit), password.Any(c => !char.IsLetterOrDigit(c)) }.Count(x => x);
        return classes < 3 ? "Mix at least three of: lowercase, uppercase, digits, symbols." : null;
    }
}
