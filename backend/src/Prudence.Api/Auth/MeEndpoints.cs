using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Auth;

public static class MeEndpoints
{
    public sealed record UpdateProfileRequest(string? DisplayName);
    public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

    public static void MapMe(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/me").RequireAuthorization().WithTags("Me");

        g.MapPut("/profile", async (UpdateProfileRequest req, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var v = new Validator().Required("displayName", req.DisplayName, 120, 2);
            if (!v.IsValid) return v.Problem();
            var user = await db.Users.SingleAsync(u => u.Id == actor.UserId, ct);
            user.Rename(req.DisplayName!);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new UserDto(user.Id, user.Email, user.DisplayName));
        });

        g.MapPost("/password", async (ChangePasswordRequest req, PrudenceDbContext db, ICurrentActor actor, PasswordService passwords,
            AuditWriter audit, TimeProvider clock, HttpContext http, CancellationToken ct) =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == actor.UserId, ct);
            if (string.IsNullOrEmpty(req.CurrentPassword) || !passwords.Verify(user, req.CurrentPassword))
                return new Validator().Must(false, "currentPassword", "Current password is incorrect.").Problem();
            if (PasswordService.Validate(req.NewPassword) is { } err) return new Validator().Must(false, "newPassword", err).Problem();
            user.SetPasswordHash(passwords.Hash(user, req.NewPassword!));

            // Sign out every other session for this user.
            var current = http.Request.Cookies[TokenService.RefreshCookie];
            var currentHash = current is null ? null : TokenHashing.Hash(current);
            var sessions = await db.RefreshTokens.Where(t => t.UserId == user.Id && t.RevokedAt == null && t.TokenHash != currentHash).ToListAsync(ct);
            foreach (var s in sessions) s.Revoke("password-changed", clock.GetUtcNow());
            audit.Record("auth.password_changed", "user", user.Id.ToString(), $"{user.DisplayName} changed their password");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}
