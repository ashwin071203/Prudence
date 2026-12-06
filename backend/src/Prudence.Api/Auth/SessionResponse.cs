using Microsoft.EntityFrameworkCore;
using Prudence.Domain.Identity;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Auth;

public sealed record UserDto(Guid Id, string Email, string DisplayName);
public sealed record OrganizationSummaryDto(Guid Id, string Name, string Slug, string Origin, DateTimeOffset? OnboardingCompletedAt);
public sealed record MembershipSummaryDto(Guid OrganizationId, string Name, string Slug, Role Role);

public sealed record SessionResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    UserDto User,
    OrganizationSummaryDto Organization,
    Role Role,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<MembershipSummaryDto> Memberships)
{
    public static async Task<SessionResponse> BuildAsync(PrudenceDbContext db, IssuedSession session, User user, Membership membership, CancellationToken ct)
    {
        var memberships = await db.Memberships.IgnoreQueryFilters().Where(m => m.UserId == user.Id)
            .Join(db.Organizations, m => m.OrganizationId, o => o.Id, (m, o) => new { o.Id, o.Name, o.Slug, m.Role })
            .OrderBy(x => x.Name).Select(x => new MembershipSummaryDto(x.Id, x.Name, x.Slug, x.Role)).ToListAsync(ct);
        var org = await db.Organizations.SingleAsync(o => o.Id == membership.OrganizationId, ct);
        return new SessionResponse(session.AccessToken, session.AccessTokenExpiresAt,
            new UserDto(user.Id, user.Email, user.DisplayName),
            new OrganizationSummaryDto(org.Id, org.Name, org.Slug, org.Origin.ToString(), org.OnboardingCompletedAt),
            membership.Role, Domain.Organizations.Permissions.For(membership.Role), memberships);
    }
}
