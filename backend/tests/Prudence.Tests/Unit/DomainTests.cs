using Prudence.Domain.Common;
using Prudence.Domain.Identity;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Security;

namespace Prudence.Tests.Unit;

public class DomainTests
{
    [Theory]
    [InlineData("Northwind Labs", "northwind-labs")]
    [InlineData("  ACME, Inc.  ", "acme-inc")]
    [InlineData("!!!", "organization")]
    [InlineData("Café Δ 42", "caf-42")]
    public void Slug_is_url_safe(string input, string expected) => Assert.Equal(expected, Slug.From(input));

    [Fact]
    public void Slug_is_capped_at_48_characters() => Assert.True(Slug.From(new string('a', 100)).Length <= 48);

    [Theory]
    [InlineData(Role.Owner, Role.Owner, true)]
    [InlineData(Role.Admin, Role.Admin, false)]
    [InlineData(Role.Admin, Role.Manager, true)]
    [InlineData(Role.Manager, Role.Analyst, true)]
    [InlineData(Role.Manager, Role.Admin, false)]
    [InlineData(Role.Viewer, Role.Viewer, false)]
    public void Role_assignment_is_strictly_downward_except_owner(Role actor, Role target, bool allowed) =>
        Assert.Equal(allowed, Permissions.CanAssign(actor, target));

    [Fact]
    public void Permissions_are_monotonic_by_role()
    {
        var order = new[] { Role.Viewer, Role.Analyst, Role.Manager, Role.Admin, Role.Owner };
        for (var i = 1; i < order.Length; i++)
            Assert.Superset(Permissions.For(order[i - 1]).ToHashSet(), Permissions.For(order[i]).ToHashSet());
    }

    [Fact]
    public void Viewers_cannot_approve_decisions_or_execute_actions()
    {
        Assert.False(Permissions.Has(Role.Viewer, Permissions.DecisionsApprove));
        Assert.False(Permissions.Has(Role.Analyst, Permissions.ActionsExecute));
        Assert.True(Permissions.Has(Role.Manager, Permissions.DecisionsApprove));
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("alllowercaseletters", false)]
    [InlineData("Lowercase123", true)]
    [InlineData("lower-case-123", true)]
    public void Password_policy(string password, bool ok) => Assert.Equal(ok, PasswordService.Validate(password) is null);

    [Fact]
    public void Password_hash_round_trips_and_rejects_wrong_password()
    {
        var svc = new PasswordService();
        var user = new User("a@b.co", "A");
        user.SetPasswordHash(svc.Hash(user, "Correct-Horse-1"));
        Assert.True(svc.Verify(user, "Correct-Horse-1"));
        Assert.False(svc.Verify(user, "correct-horse-1"));
    }

    [Fact]
    public void Five_failed_logins_lock_the_account()
    {
        var user = new User("a@b.co", "A");
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 4; i++) user.RecordFailedLogin(now);
        Assert.False(user.IsLockedOut(now));
        user.RecordFailedLogin(now);
        Assert.True(user.IsLockedOut(now));
        Assert.False(user.IsLockedOut(now.AddMinutes(16)));
    }

    [Fact]
    public void Invitation_status_transitions()
    {
        var now = DateTimeOffset.UtcNow;
        var inv = new Invitation(Guid.NewGuid(), "x@y.co", Role.Viewer, "h", Guid.NewGuid(), now.AddDays(1));
        Assert.Equal(InvitationStatus.Pending, inv.StatusAt(now));
        Assert.Equal(InvitationStatus.Expired, inv.StatusAt(now.AddDays(2)));
        inv.Revoke(now);
        Assert.Equal(InvitationStatus.Revoked, inv.StatusAt(now));
    }

    [Fact]
    public void Token_hash_is_deterministic_and_tokens_are_unique()
    {
        var a = TokenHashing.NewToken();
        Assert.NotEqual(a, TokenHashing.NewToken());
        Assert.Equal(TokenHashing.Hash(a), TokenHashing.Hash(a));
        Assert.Equal(64, TokenHashing.Hash(a).Length);
    }
}
