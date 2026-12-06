using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Organizations;

public static class OrganizationEndpoints
{
    public static readonly string[] KnownFocusAreas = ["delivery", "engineering", "operations", "customers", "finance", "workforce", "risk"];

    public sealed record OrganizationDto(Guid Id, string Name, string Slug, string? Industry, string? Size, string TimeZone,
        string WorkdayStart, string WorkdayEnd, string Origin, DateTimeOffset CreatedAt, DateTimeOffset? OnboardingCompletedAt, IReadOnlyList<string> FocusAreas);
    public sealed record UpdateOrganizationRequest(string? Name, string? Industry, string? Size, string? TimeZone, string? WorkdayStart, string? WorkdayEnd);
    public sealed record OnboardingRequest(IReadOnlyList<string>? FocusAreas, bool Complete);

    public sealed record MemberDto(Guid MembershipId, Guid UserId, string DisplayName, string Email, Role Role, string? Title,
        DateTimeOffset JoinedAt, DateTimeOffset? LastLoginAt, IReadOnlyList<string> Teams);
    public sealed record UpdateMemberRequest(Role? Role, string? Title);

    public sealed record InvitationDto(Guid Id, string Email, Role Role, InvitationStatus Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string InvitedBy);
    public sealed record CreateInvitationRequest(string? Email, Role? Role);
    public sealed record CreatedInvitationDto(InvitationDto Invitation, string AcceptUrl, bool EmailDelivered, string DeliveryNote);

    public sealed record TeamDto(Guid Id, string Name, string? Description, DateTimeOffset CreatedAt, IReadOnlyList<TeamMemberDto> Members);
    public sealed record TeamMemberDto(Guid MembershipId, string DisplayName, Role Role);
    public sealed record TeamRequest(string? Name, string? Description, IReadOnlyList<Guid>? MembershipIds);

    public static OrganizationDto ToDto(Organization o) => new(o.Id, o.Name, o.Slug, o.Industry, o.Size, o.TimeZone,
        o.WorkdayStart.ToString("HH:mm"), o.WorkdayEnd.ToString("HH:mm"), o.Origin.ToString(), o.CreatedAt, o.OnboardingCompletedAt, o.FocusAreas);

    public static void MapOrganizations(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").WithTags("Organization");

        // ---------- Organization profile ----------
        g.MapGet("/organization", async (PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var org = await db.Organizations.SingleOrDefaultAsync(o => o.Id == actor.OrganizationId, ct);
            return org is null ? Problems.NotFound("Organization") : Results.Ok(ToDto(org));
        }).RequirePermission(Permissions.OrganizationRead);

        g.MapPut("/organization", async (UpdateOrganizationRequest req, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var v = new Validator().Required("name", req.Name, 160, 2).Optional("industry", req.Industry, 80).Optional("size", req.Size, 40);
            var tz = req.TimeZone ?? "UTC";
            v.Must(TimeZoneInfo.TryFindSystemTimeZoneById(tz, out _), "timeZone", "Unknown time zone.");
            var startOk = TimeOnly.TryParse(req.WorkdayStart ?? "09:00", out var start);
            var endOk = TimeOnly.TryParse(req.WorkdayEnd ?? "17:30", out var end);
            v.Must(startOk, "workdayStart", "Use HH:mm.").Must(endOk, "workdayEnd", "Use HH:mm.");
            if (startOk && endOk) v.Must(end > start, "workdayEnd", "The workday must end after it starts.");
            if (!v.IsValid) return v.Problem();

            var org = await db.Organizations.SingleAsync(o => o.Id == actor.OrganizationId, ct);
            org.UpdateProfile(req.Name!, req.Industry, req.Size, tz, start, end);
            audit.Record("organization.updated", "organization", org.Id.ToString(), "Updated organization profile");
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(org));
        }).RequirePermission(Permissions.OrganizationManage);

        g.MapPost("/organization/onboarding", async (OnboardingRequest req, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, TimeProvider clock, CancellationToken ct) =>
        {
            var areas = req.FocusAreas ?? [];
            var v = new Validator().Must(areas.All(a => KnownFocusAreas.Contains(a)), "focusAreas", "Unknown focus area.");
            if (!v.IsValid) return v.Problem();
            var org = await db.Organizations.SingleAsync(o => o.Id == actor.OrganizationId, ct);
            org.SetFocusAreas(areas);
            if (req.Complete)
            {
                org.CompleteOnboarding(clock.GetUtcNow());
                audit.Record("organization.onboarding_completed", "organization", org.Id.ToString(), "Completed onboarding");
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(org));
        }).RequirePermission(Permissions.OrganizationManage);

        // ---------- Members ----------
        g.MapGet("/members", async (PrudenceDbContext db, CancellationToken ct) =>
        {
            var teams = await db.TeamMembers.Join(db.Teams, tm => tm.TeamId, t => t.Id, (tm, t) => new { tm.MembershipId, t.Name }).ToListAsync(ct);
            var byMember = teams.GroupBy(x => x.MembershipId).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.Name).Order().ToList());
            var members = await db.Memberships.Include(m => m.User).OrderBy(m => m.Role).ThenBy(m => m.User!.DisplayName).ToListAsync(ct);
            return Results.Ok(members.Select(m => new MemberDto(m.Id, m.UserId, m.User!.DisplayName, m.User.Email, m.Role, m.Title,
                m.JoinedAt, m.User.LastLoginAt, byMember.GetValueOrDefault(m.Id, []))));
        }).RequirePermission(Permissions.MembersRead);

        g.MapPut("/members/{id:guid}", async (Guid id, UpdateMemberRequest req, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit,
            NotificationPublisher notifier, CancellationToken ct) =>
        {
            var m = await db.Memberships.Include(x => x.User).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return Problems.NotFound("Member");
            var v = new Validator().Optional("title", req.Title, 80);
            if (!v.IsValid) return v.Problem();

            if (req.Role is { } newRole && newRole != m.Role)
            {
                if (m.UserId == actor.UserId) return Problems.Forbidden("You cannot change your own role.");
                if (!Permissions.CanAssign(actor.Role!.Value, m.Role) || !Permissions.CanAssign(actor.Role.Value, newRole))
                    return Problems.Forbidden("You can only manage roles below your own.");
                if (m.Role == Role.Owner && await db.Memberships.CountAsync(x => x.Role == Role.Owner, ct) == 1)
                    return Problems.Conflict("An organization must keep at least one owner.");
                var old = m.Role;
                m.ChangeRole(newRole);
                audit.Record("member.role_changed", "membership", m.Id.ToString(), $"{m.User!.DisplayName}: {old} → {newRole}",
                    new() { ["from"] = old.ToString(), ["to"] = newRole.ToString() });
                notifier.Stage(m.UserId, Severity.Notice, "access", $"Your role is now {newRole}", "Your permissions in this organization changed.", "/app/settings");
            }
            if (req.Title is not null) m.SetTitle(req.Title);
            await db.SaveChangesAsync(ct);
            await notifier.FlushAsync(ct);
            return Results.Ok(new { m.Id, m.Role, m.Title });
        }).RequirePermission(Permissions.MembersManage);

        g.MapDelete("/members/{id:guid}", async (Guid id, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, TimeProvider clock, CancellationToken ct) =>
        {
            var m = await db.Memberships.Include(x => x.User).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return Problems.NotFound("Member");
            if (m.UserId == actor.UserId) return Problems.Forbidden("You cannot remove yourself.");
            if (!Permissions.CanAssign(actor.Role!.Value, m.Role)) return Problems.Forbidden("You can only remove members below your own role.");
            db.Memberships.Remove(m);
            // End that user's sessions in this organization.
            var sessions = await db.RefreshTokens.Where(t => t.UserId == m.UserId && t.OrganizationId == m.OrganizationId && t.RevokedAt == null).ToListAsync(ct);
            foreach (var s in sessions) s.Revoke("membership-removed", clock.GetUtcNow());
            audit.Record("member.removed", "membership", m.Id.ToString(), $"Removed {m.User!.DisplayName}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.MembersManage);

        // ---------- Invitations ----------
        g.MapGet("/invitations", async (PrudenceDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var invitations = await db.Invitations.OrderByDescending(i => i.CreatedAt).Take(200).ToListAsync(ct);
            var names = await Audit.AuditEndpoints.ActorNames(db, invitations.Select(i => (Guid?)i.InvitedByUserId), ct);
            var list = invitations.Select(i => new { i, DisplayName = names.GetValueOrDefault(i.InvitedByUserId, "Former member") });
            return Results.Ok(list.Select(x => new InvitationDto(x.i.Id, x.i.Email, x.i.Role, x.i.StatusAt(now), x.i.CreatedAt, x.i.ExpiresAt, x.DisplayName)));
        }).RequirePermission(Permissions.MembersRead);

        g.MapPost("/invitations", async (CreateInvitationRequest req, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit,
            IConfiguration config, TimeProvider clock, CancellationToken ct) =>
        {
            var v = new Validator().Email("email", req.Email).Must(req.Role is not null, "role", "Choose a role.");
            if (!v.IsValid) return v.Problem();
            var role = req.Role!.Value;
            if (!Permissions.CanAssign(actor.Role!.Value, role)) return Problems.Forbidden($"Your role cannot invite {role}s.");

            var normalized = Domain.Identity.User.Normalize(req.Email!);
            var alreadyMember = await db.Memberships.Include(m => m.User).AnyAsync(m => m.User!.NormalizedEmail == normalized, ct);
            if (alreadyMember) return Problems.Conflict("That person is already a member.");
            var now = clock.GetUtcNow();
            var pending = await db.Invitations.Where(i => i.NormalizedEmail == normalized && i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now).ToListAsync(ct);
            foreach (var p in pending) p.Revoke(now); // re-inviting supersedes the previous link

            var raw = TokenHashing.NewToken();
            var inv = new Invitation(actor.OrganizationId!.Value, req.Email!, role, TokenHashing.Hash(raw), actor.UserId!.Value, now.AddDays(7));
            db.Invitations.Add(inv);
            audit.Record("invitation.created", "invitation", inv.Id.ToString(), $"Invited {inv.Email} as {role}");
            await db.SaveChangesAsync(ct);

            var baseUrl = (config["App:PublicUrl"] ?? "http://localhost:5173").TrimEnd('/');
            var inviter = await db.Users.Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleAsync(ct);
            // No email transport is configured in this milestone: say so plainly and hand the link to the inviter.
            return Results.Ok(new CreatedInvitationDto(
                new InvitationDto(inv.Id, inv.Email, inv.Role, InvitationStatus.Pending, inv.CreatedAt, inv.ExpiresAt, inviter),
                $"{baseUrl}/invite/{raw}", false, "Email delivery is not configured. Share this one-time link with the invitee; it expires in 7 days."));
        }).RequirePermission(Permissions.MembersInvite);

        g.MapDelete("/invitations/{id:guid}", async (Guid id, PrudenceDbContext db, AuditWriter audit, TimeProvider clock, CancellationToken ct) =>
        {
            var inv = await db.Invitations.SingleOrDefaultAsync(i => i.Id == id, ct);
            if (inv is null) return Problems.NotFound("Invitation");
            if (inv.StatusAt(clock.GetUtcNow()) != InvitationStatus.Pending) return Problems.Conflict("Only pending invitations can be revoked.");
            inv.Revoke(clock.GetUtcNow());
            audit.Record("invitation.revoked", "invitation", inv.Id.ToString(), $"Revoked invitation for {inv.Email}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.MembersInvite);

        // ---------- Teams ----------
        g.MapGet("/teams", async (PrudenceDbContext db, CancellationToken ct) => Results.Ok(await LoadTeams(db, null, ct)))
            .RequirePermission(Permissions.MembersRead);

        g.MapPost("/teams", async (TeamRequest req, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var v = new Validator().Required("name", req.Name, 120, 2).Optional("description", req.Description, 500);
            if (!v.IsValid) return v.Problem();
            var name = req.Name!.Trim();
            if (await db.Teams.AnyAsync(t => t.Name == name, ct)) return Problems.Conflict("A team with that name already exists.");
            var team = new Team(actor.OrganizationId!.Value, name, req.Description);
            db.Teams.Add(team);
            var err = await SetMembers(db, team, req.MembershipIds, ct);
            if (err is not null) return err;
            audit.Record("team.created", "team", team.Id.ToString(), $"Created team {team.Name}");
            await db.SaveChangesAsync(ct);
            return Results.Ok((await LoadTeams(db, team.Id, ct)).Single());
        }).RequirePermission(Permissions.TeamsManage);

        g.MapPut("/teams/{id:guid}", async (Guid id, TeamRequest req, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var team = await db.Teams.Include(t => t.Members).SingleOrDefaultAsync(t => t.Id == id, ct);
            if (team is null) return Problems.NotFound("Team");
            var v = new Validator().Required("name", req.Name, 120, 2).Optional("description", req.Description, 500);
            if (!v.IsValid) return v.Problem();
            var name = req.Name!.Trim();
            if (await db.Teams.AnyAsync(t => t.Name == name && t.Id != id, ct)) return Problems.Conflict("A team with that name already exists.");
            team.Update(name, req.Description);
            var err = await SetMembers(db, team, req.MembershipIds, ct);
            if (err is not null) return err;
            audit.Record("team.updated", "team", team.Id.ToString(), $"Updated team {team.Name}");
            await db.SaveChangesAsync(ct);
            return Results.Ok((await LoadTeams(db, team.Id, ct)).Single());
        }).RequirePermission(Permissions.TeamsManage);

        g.MapDelete("/teams/{id:guid}", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var team = await db.Teams.SingleOrDefaultAsync(t => t.Id == id, ct);
            if (team is null) return Problems.NotFound("Team");
            db.Teams.Remove(team);
            audit.Record("team.deleted", "team", team.Id.ToString(), $"Deleted team {team.Name}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.TeamsManage);
    }

    private static async Task<IResult?> SetMembers(PrudenceDbContext db, Team team, IReadOnlyList<Guid>? ids, CancellationToken ct)
    {
        if (ids is null) return null;
        var distinct = ids.Distinct().ToList();
        // Tenant filter guarantees that only memberships of the current organization are found.
        var found = await db.Memberships.Where(m => distinct.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct);
        if (found.Count != distinct.Count) return new Validator().Must(false, "membershipIds", "One or more members were not found.").Problem();
        team.Members.RemoveAll(m => !distinct.Contains(m.MembershipId));
        foreach (var id in distinct.Where(id => team.Members.All(m => m.MembershipId != id)))
            team.Members.Add(new TeamMember(team.OrganizationId, team.Id, id));
        return null;
    }

    private static async Task<List<TeamDto>> LoadTeams(PrudenceDbContext db, Guid? id, CancellationToken ct)
    {
        var q = db.Teams.Include(t => t.Members).ThenInclude(m => m.Membership).ThenInclude(m => m!.User).AsQueryable();
        if (id is not null) q = q.Where(t => t.Id == id);
        var teams = await q.OrderBy(t => t.Name).AsSplitQuery().ToListAsync(ct);
        return teams.Select(t => new TeamDto(t.Id, t.Name, t.Description, t.CreatedAt,
            t.Members.Select(m => new TeamMemberDto(m.MembershipId, m.Membership!.User!.DisplayName, m.Membership.Role)).OrderBy(m => m.DisplayName).ToList())).ToList();
    }
}
