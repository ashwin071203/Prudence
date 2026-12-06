using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Prudence.Api.Common;
using Prudence.Domain.Identity;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Auth;

public sealed record IssuedSession(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

public sealed class TokenService(IOptions<AuthOptions> options, PrudenceDbContext db, TimeProvider clock)
{
    public const string RefreshCookie = "prudence_rt";
    private readonly AuthOptions _o = options.Value;

    public static SymmetricSecurityKey KeyFrom(string signingKey) => new(Encoding.UTF8.GetBytes(signingKey));

    public string CreateAccessToken(User user, Membership membership, out DateTimeOffset expires)
    {
        var now = clock.GetUtcNow();
        expires = now.AddMinutes(_o.AccessTokenMinutes);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _o.Issuer,
            Audience = _o.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(KeyFrom(_o.SigningKey), SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(
            [
                new Claim(PrudenceClaims.UserId, user.Id.ToString()),
                new Claim(PrudenceClaims.OrganizationId, membership.OrganizationId.ToString()),
                new Claim(PrudenceClaims.Role, membership.Role.ToString()),
                new Claim(PrudenceClaims.Name, user.DisplayName),
                new Claim(PrudenceClaims.Email, user.Email),
            ]),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <summary>Issues an access token and a new refresh token (staged on the context; caller saves).</summary>
    public IssuedSession Issue(User user, Membership membership, string? ip, Guid? familyId = null)
    {
        var access = CreateAccessToken(user, membership, out var accessExpires);
        var raw = TokenHashing.NewToken();
        var refreshExpires = clock.GetUtcNow().AddDays(_o.RefreshTokenDays);
        db.RefreshTokens.Add(new RefreshToken(user.Id, membership.OrganizationId, TokenHashing.Hash(raw), familyId ?? Guid.CreateVersion7(), refreshExpires, ip));
        return new IssuedSession(access, accessExpires, raw, refreshExpires);
    }

    public enum RotateOutcome { Ok, Invalid, Reused }

    /// <summary>
    /// Rotates a refresh token. Reuse of a revoked token revokes the entire family (likely theft), except within a short
    /// grace window after rotation, which absorbs lost responses without weakening theft detection.
    /// When <paramref name="switchTo"/> is given, the new session acts in that organization (membership required).
    /// </summary>
    public async Task<(RotateOutcome Outcome, IssuedSession? Session, User? User, Membership? Membership)> RotateAsync(
        string raw, string? ip, Guid? switchTo, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = TokenHashing.Hash(raw);
        var token = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null) return (RotateOutcome.Invalid, null, null, null);

        var inGrace = token.RevokedReason == "rotated" && token.RevokedAt is { } rotatedAt
                      && now - rotatedAt < TimeSpan.FromSeconds(_o.RefreshReuseGraceSeconds);
        if (token.RevokedAt is not null && !inGrace)
        {
            var family = await db.RefreshTokens.Where(t => t.FamilyId == token.FamilyId && t.RevokedAt == null).ToListAsync(ct);
            foreach (var t in family) t.Revoke("reuse-detected", now);
            await db.SaveChangesAsync(ct);
            return (RotateOutcome.Reused, null, null, null);
        }
        if (token.ExpiresAt <= now) return (RotateOutcome.Invalid, null, null, null);

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == token.UserId, ct);
        if (user is null || user.IsDisabled) return (RotateOutcome.Invalid, null, null, null);

        var orgId = switchTo ?? token.OrganizationId;
        var membership = await db.Memberships.IgnoreQueryFilters()
            .SingleOrDefaultAsync(m => m.UserId == user.Id && m.OrganizationId == orgId, ct);
        if (membership is null)
        {
            if (switchTo is not null) return (RotateOutcome.Invalid, null, null, null);
            // Removed from the organization: fall back to any remaining membership.
            membership = await db.Memberships.IgnoreQueryFilters().Where(m => m.UserId == user.Id).OrderBy(m => m.JoinedAt).FirstOrDefaultAsync(ct);
            if (membership is null) return (RotateOutcome.Invalid, null, null, null);
        }

        token.Revoke("rotated", now); // no-op when already rotated (grace path)
        var session = Issue(user, membership, ip, token.FamilyId);
        await db.SaveChangesAsync(ct);
        return (RotateOutcome.Ok, session, user, membership);
    }

    public void WriteRefreshCookie(HttpResponse response, IssuedSession session) =>
        response.Cookies.Append(RefreshCookie, session.RefreshToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = _o.CookieSecure,
            SameSite = SameSiteMode.Strict,
            Path = "/api/auth",
            Expires = session.RefreshTokenExpiresAt,
            IsEssential = true,
        });

    public void ClearRefreshCookie(HttpResponse response) =>
        response.Cookies.Delete(RefreshCookie, new CookieOptions { Path = "/api/auth", Secure = _o.CookieSecure, SameSite = SameSiteMode.Strict, HttpOnly = true });
}
