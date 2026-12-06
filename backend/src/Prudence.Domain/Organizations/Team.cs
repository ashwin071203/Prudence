using Prudence.Domain.Common;

namespace Prudence.Domain.Organizations;

public sealed class Team : Entity, ITenantScoped
{
    private Team() { }

    public Team(Guid organizationId, string name, string? description)
    {
        OrganizationId = organizationId;
        Name = name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public string Name { get; private set; } = "";
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public List<TeamMember> Members { get; private set; } = [];

    public void Update(string name, string? description)
    {
        Name = name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }
}

public sealed class TeamMember : ITenantScoped
{
    private TeamMember() { }

    public TeamMember(Guid organizationId, Guid teamId, Guid membershipId)
    {
        OrganizationId = organizationId;
        TeamId = teamId;
        MembershipId = membershipId;
        AddedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid TeamId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Membership? Membership { get; private set; }
    public DateTimeOffset AddedAt { get; private set; }
}
