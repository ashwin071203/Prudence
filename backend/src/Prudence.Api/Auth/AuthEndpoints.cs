using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Common;
using Prudence.Domain.Identity;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Auth;

public static class AuthEndpoints
{
    public sealed record RegisterRequest(string? OrganizationName, string? DisplayName, string? Email, string? Password, string? TimeZone);
    public sealed record LoginRequest(string? Email, string? Password);
    public sealed record RefreshRequest(Guid? OrganizationId);
    public sealed record AcceptInvitationRequest(string? Token, string? DisplayName, string? Password);
    public sealed record InvitationPreview(string OrganizationName, string Email, Role Role, bool AccountExists, DateTimeOffset ExpiresAt);

    /// <summary>A precomputed hash used to equalize timing when the account does not exist.</summary>
    private static readonly Lazy<string> DummyHash = new(() => new PasswordService().Hash(new User("x@x.x", "x"), "Dummy-password-1"));

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth");

        g.MapPost("/register", async (RegisterRequest req, PrudenceDbContext db, PasswordService passwords, TokenService tokens,
            HttpCurrentActor actor, AuditWriter audit, HttpContext http, CancellationToken ct) =>
        {
            var v = new Validator()
                .Required("organizationName", req.OrganizationName, 160, 2)
                .Required("displayName", req.DisplayName, 120, 2)
                .Email("email", req.Email);
            if (PasswordService.Validate(req.Password) is { } pwErr) v.Add("password", pwErr);
            var tz = string.IsNullOrWhiteSpace(req.TimeZone) ? "UTC" : req.TimeZone!;
            v.Must(TimeZoneInfo.TryFindSystemTimeZoneById(tz, out _), "timeZone", "Unknown time zone.");
            if (!v.IsValid) return v.Problem();

            var normalized = User.Normalize(req.Email!);
            if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalized, ct))
                return Problems.Conflict("An account with this email already exists. Sign in instead.");

            var user = new User(req.Email!, req.DisplayName!);
            user.SetPasswordHash(passwords.Hash(user, req.Password!));
            user.RecordSuccessfulLogin(DateTimeOffset.UtcNow);

            var baseSlug = Slug.From(req.OrganizationName!);
            var slug = baseSlug;
            for (var i = 2; await db.Organizations.AnyAsync(o => o.Slug == slug, ct); i++) slug = $"{baseSlug}-{i}";

            var org = new Organization(req.OrganizationName!, slug, tz);
            var membership = new Membership(org.Id, user.Id, Role.Owner);
            db.AddRange(user, org, membership);

            actor.OverrideOrganizationId = org.Id;
            actor.OverrideUserId = user.Id;
            audit.Record("organization.created", "organization", org.Id.ToString(), $"Created organization {org.Name}");

            var session = tokens.Issue(user, membership, actor.IpAddress);
            await db.SaveChangesAsync(ct);
            tokens.WriteRefreshCookie(http.Response, session);
            return Results.Ok(await SessionResponse.BuildAsync(db, session, user, membership, ct));
        }).RequireRateLimiting("auth");

        g.MapPost("/login", async (LoginRequest req, PrudenceDbContext db, PasswordService passwords, TokenService tokens,
            HttpCurrentActor actor, AuditWriter audit, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrEmpty(req.Password))
                return new Validator().Must(false, "email", "Enter your email and password.").Problem();

            var now = clock.GetUtcNow();
            var normalized = User.Normalize(req.Email);
            var user = await db.Users.SingleOrDefaultAsync(u => u.NormalizedEmail == normalized, ct);
            if (user is null)
            {
                _ = new Microsoft.AspNetCore.Identity.PasswordHasher<User>().VerifyHashedPassword(new User("x@x.x", "x"), DummyHash.Value, req.Password);
                return Problems.Unauthorized("Email or password is incorrect.");
            }
            if (user.IsLockedOut(now))
                return Results.Problem(statusCode: 423, title: "Account temporarily locked", detail: "Too many failed attempts. Try again in a few minutes.");
            if (user.IsDisabled || !passwords.Verify(user, req.Password))
            {
                user.RecordFailedLogin(now);
                await db.SaveChangesAsync(ct);
                return Problems.Unauthorized("Email or password is incorrect.");
            }

            var membership = await db.Memberships.IgnoreQueryFilters().Where(m => m.UserId == user.Id).OrderBy(m => m.JoinedAt).FirstOrDefaultAsync(ct);
            if (membership is null) return Problems.Forbidden("This account does not belong to any organization.");

            user.RecordSuccessfulLogin(now);
            actor.OverrideOrganizationId = membership.OrganizationId;
            actor.OverrideUserId = user.Id;
            audit.Record("auth.signed_in", "user", user.Id.ToString(), $"{user.DisplayName} signed in");
            var session = tokens.Issue(user, membership, actor.IpAddress);
            await db.SaveChangesAsync(ct);
            tokens.WriteRefreshCookie(http.Response, session);
            return Results.Ok(await SessionResponse.BuildAsync(db, session, user, membership, ct));
        }).RequireRateLimiting("auth");

        // Refresh and organization switching both rotate the HttpOnly refresh cookie.
        // The custom header forces a CORS preflight, so cross-site pages cannot trigger it (CSRF defence beyond SameSite=Strict).
        g.MapPost("/refresh", async (RefreshRequest? req, PrudenceDbContext db, TokenService tokens, HttpCurrentActor actor,
            AuditWriter audit, HttpContext http, CancellationToken ct) =>
        {
            if (http.Request.Headers["X-Requested-With"] != "prudence") return Problems.Forbidden("Missing anti-forgery header.");
            var raw = http.Request.Cookies[TokenService.RefreshCookie];
            if (string.IsNullOrEmpty(raw)) return Problems.Unauthorized("No active session.");

            var (outcome, session, user, membership) = await tokens.RotateAsync(raw, actor.IpAddress, req?.OrganizationId, ct);
            if (outcome != TokenService.RotateOutcome.Ok)
            {
                tokens.ClearRefreshCookie(http.Response);
                return Problems.Unauthorized(outcome == TokenService.RotateOutcome.Reused
                    ? "This session was invalidated for security reasons. Please sign in again."
                    : req?.OrganizationId is not null ? "You are not a member of that organization." : "Your session has expired.");
            }
            if (req?.OrganizationId is not null)
            {
                actor.OverrideOrganizationId = membership!.OrganizationId;
                actor.OverrideUserId = user!.Id;
                audit.Record("auth.switched_organization", "organization", membership.OrganizationId.ToString(), $"{user.DisplayName} switched into this organization");
                await db.SaveChangesAsync(ct);
            }
            tokens.WriteRefreshCookie(http.Response, session!);
            return Results.Ok(await SessionResponse.BuildAsync(db, session!, user!, membership!, ct));
        }).RequireRateLimiting("session");

        g.MapPost("/logout", async (PrudenceDbContext db, TokenService tokens, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        {
            if (http.Request.Headers["X-Requested-With"] != "prudence") return Problems.Forbidden("Missing anti-forgery header.");
            var raw = http.Request.Cookies[TokenService.RefreshCookie];
            if (!string.IsNullOrEmpty(raw))
            {
                var hash = TokenHashing.Hash(raw);
                var token = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
                if (token is not null)
                {
                    var family = await db.RefreshTokens.Where(t => t.FamilyId == token.FamilyId && t.RevokedAt == null).ToListAsync(ct);
                    foreach (var t in family) t.Revoke("signed-out", clock.GetUtcNow());
                    await db.SaveChangesAsync(ct);
                }
            }
            tokens.ClearRefreshCookie(http.Response);
            return Results.NoContent();
        }).RequireRateLimiting("session");

        g.MapGet("/invitations/{token}", async (string token, PrudenceDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var hash = TokenHashing.Hash(token);
            var inv = await db.Invitations.IgnoreQueryFilters().SingleOrDefaultAsync(i => i.TokenHash == hash, ct);
            if (inv is null || inv.StatusAt(clock.GetUtcNow()) != InvitationStatus.Pending)
                return Problems.NotFound("Invitation (it may have expired, been revoked or already used)");
            var org = await db.Organizations.SingleAsync(o => o.Id == inv.OrganizationId, ct);
            var exists = await db.Users.AnyAsync(u => u.NormalizedEmail == inv.NormalizedEmail, ct);
            return Results.Ok(new InvitationPreview(org.Name, inv.Email, inv.Role, exists, inv.ExpiresAt));
        }).RequireRateLimiting("auth");

        g.MapPost("/invitations/accept", async (AcceptInvitationRequest req, PrudenceDbContext db, PasswordService passwords,
            TokenService tokens, HttpCurrentActor actor, AuditWriter audit, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Token)) return new Validator().Must(false, "token", "Invitation token is required.").Problem();
            var now = clock.GetUtcNow();
            var hash = TokenHashing.Hash(req.Token);
            var inv = await db.Invitations.IgnoreQueryFilters().SingleOrDefaultAsync(i => i.TokenHash == hash, ct);
            if (inv is null || inv.StatusAt(now) != InvitationStatus.Pending)
                return Problems.NotFound("Invitation (it may have expired, been revoked or already used)");

            var user = await db.Users.SingleOrDefaultAsync(u => u.NormalizedEmail == inv.NormalizedEmail, ct);
            if (user is null)
            {
                var v = new Validator().Required("displayName", req.DisplayName, 120, 2);
                if (PasswordService.Validate(req.Password) is { } pwErr) v.Add("password", pwErr);
                if (!v.IsValid) return v.Problem();
                user = new User(inv.Email, req.DisplayName!);
                user.SetPasswordHash(passwords.Hash(user, req.Password!));
                db.Users.Add(user);
            }
            else if (string.IsNullOrEmpty(req.Password) || !passwords.Verify(user, req.Password))
            {
                return Problems.Unauthorized("Enter the password for your existing PRUDENCE account to accept.");
            }

            var membership = await db.Memberships.IgnoreQueryFilters().SingleOrDefaultAsync(m => m.UserId == user.Id && m.OrganizationId == inv.OrganizationId, ct);
            if (membership is null)
            {
                membership = new Membership(inv.OrganizationId, user.Id, inv.Role);
                db.Memberships.Add(membership);
            }
            inv.Accept(now);
            user.RecordSuccessfulLogin(now);

            actor.OverrideOrganizationId = inv.OrganizationId;
            actor.OverrideUserId = user.Id;
            audit.Record("invitation.accepted", "invitation", inv.Id.ToString(), $"{user.DisplayName} joined as {inv.Role}");
            var session = tokens.Issue(user, membership, actor.IpAddress);
            await db.SaveChangesAsync(ct);
            tokens.WriteRefreshCookie(http.Response, session);
            return Results.Ok(await SessionResponse.BuildAsync(db, session, user, membership, ct));
        }).RequireRateLimiting("auth");
    }
}
