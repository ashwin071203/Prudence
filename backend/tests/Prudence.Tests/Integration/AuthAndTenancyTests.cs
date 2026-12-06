using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class AuthAndTenancyTests(ApiFixture api)
{
    private static HttpRequestMessage Refresh(object? body = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh") { Content = JsonContent.Create(body ?? new { }) };
        req.Headers.Add("X-Requested-With", "prudence");
        return req;
    }

    [Fact]
    public async Task Register_creates_owner_with_full_permissions()
    {
        var s = await api.RegisterAsync();
        Assert.Equal("Owner", s.Body.GetProperty("role").GetString());
        Assert.Contains(s.Body.GetProperty("permissions").EnumerateArray(), p => p.GetString() == Permissions.AuditRead);
    }

    [Fact]
    public async Task Duplicate_email_registration_conflicts()
    {
        var email = $"dup-{Guid.NewGuid():N}@example.test";
        await api.RegisterAsync(email: email);
        var res = await api.NewClient().PostAsJsonAsync("/api/auth/register", new { organizationName = "Other", displayName = "X Y", email, password = "Str0ng-Passw0rd!" });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task Weak_password_and_bad_email_are_rejected_with_field_errors()
    {
        var res = await api.NewClient().PostAsJsonAsync("/api/auth/register", new { organizationName = "Org", displayName = "Some One", email = "nope", password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        var errors = body.GetProperty("errors");
        Assert.True(errors.TryGetProperty("email", out _));
        Assert.True(errors.TryGetProperty("password", out _));
    }

    [Fact]
    public async Task Unauthenticated_requests_are_rejected()
    {
        var res = await api.NewClient().GetAsync("/api/members");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Tenants_cannot_see_each_others_members_teams_or_invitations()
    {
        var a = await api.RegisterAsync();
        var b = await api.RegisterAsync();
        (await b.Client.PostAsJsonAsync("/api/teams", new { name = "B-Secret-Team" })).EnsureSuccessStatusCode();
        var bInv = await (await b.Client.PostAsJsonAsync("/api/invitations", new { email = $"x{Guid.NewGuid():N}@example.test", role = "Viewer" }))
            .Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        var bInvId = bInv.GetProperty("invitation").GetProperty("id").GetGuid();

        var aMembers = await a.Client.GetFromJsonAsync<JsonElement>("/api/members");
        Assert.Single(aMembers.EnumerateArray());
        var aTeams = await a.Client.GetFromJsonAsync<JsonElement>("/api/teams");
        Assert.Empty(aTeams.EnumerateArray());
        var search = await a.Client.GetFromJsonAsync<JsonElement>("/api/search?q=B-Secret");
        Assert.Empty(search.EnumerateArray());

        // Direct object references across tenants behave as "not found".
        Assert.Equal(HttpStatusCode.NotFound, (await a.Client.DeleteAsync($"/api/invitations/{bInvId}")).StatusCode);
        var bMember = (await b.Client.GetFromJsonAsync<JsonElement>("/api/members"))[0].GetProperty("membershipId").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await a.Client.DeleteAsync($"/api/members/{bMember}")).StatusCode);
        // ...and cannot be smuggled into a team.
        var res = await a.Client.PostAsJsonAsync("/api/teams", new { name = "Smuggle", membershipIds = new[] { bMember } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Db_context_refuses_to_write_another_tenants_rows()
    {
        var a = await api.RegisterAsync();
        var b = await api.RegisterAsync();
        using var scope = api.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<PrudenceDbContext>>();
        await using var db = new PrudenceDbContext(options, new SystemActor(a.OrganizationId));
        db.Teams.Add(new Team(b.OrganizationId, "Injected", null));
        await Assert.ThrowsAsync<TenantIsolationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Roles_are_enforced_by_the_server()
    {
        var owner = await api.RegisterAsync();
        var viewer = await api.InviteAndAcceptAsync(owner, "Viewer");
        var manager = await api.InviteAndAcceptAsync(owner, "Manager");

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.PostAsJsonAsync("/api/invitations", new { email = "v@example.test", role = "Viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync("/api/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PostAsJsonAsync("/api/invitations", new { email = "a@example.test", role = "Admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.Client.PostAsJsonAsync("/api/invitations", new { email = $"an{Guid.NewGuid():N}@example.test", role = "Analyst" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.PutAsJsonAsync("/api/organization", new { name = "Hijack" })).StatusCode);
    }

    [Fact]
    public async Task Removed_member_loses_access_immediately_even_with_a_valid_token()
    {
        var owner = await api.RegisterAsync();
        var analyst = await api.InviteAndAcceptAsync(owner, "Analyst");
        Assert.Equal(HttpStatusCode.OK, (await analyst.Client.GetAsync("/api/members")).StatusCode);

        var members = await owner.Client.GetFromJsonAsync<JsonElement>("/api/members");
        var id = members.EnumerateArray().Single(m => m.GetProperty("userId").GetGuid() == analyst.UserId).GetProperty("membershipId").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.DeleteAsync($"/api/members/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await analyst.Client.GetAsync("/api/members")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await analyst.Client.SendAsync(Refresh())).StatusCode);
    }

    [Fact]
    public async Task Role_change_takes_effect_without_reissuing_the_token()
    {
        var owner = await api.RegisterAsync();
        var admin = await api.InviteAndAcceptAsync(owner, "Admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync("/api/audit")).StatusCode);
        var id = (await owner.Client.GetFromJsonAsync<JsonElement>("/api/members")).EnumerateArray()
            .Single(m => m.GetProperty("userId").GetGuid() == admin.UserId).GetProperty("membershipId").GetGuid();
        (await owner.Client.PutAsJsonAsync($"/api/members/{id}", new { role = "Viewer" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.GetAsync("/api/audit")).StatusCode);
    }

    [Fact]
    public async Task Last_owner_cannot_be_demoted_and_users_cannot_change_their_own_role()
    {
        var owner = await api.RegisterAsync();
        var self = (await owner.Client.GetFromJsonAsync<JsonElement>("/api/members"))[0].GetProperty("membershipId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.PutAsJsonAsync($"/api/members/{self}", new { role = "Admin" })).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_the_whole_family()
    {
        var s = await api.RegisterAsync();
        var first = await s.Client.SendAsync(Refresh());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var stolen = first.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("prudence_rt=")).Split(';')[0];

        Assert.Equal(HttpStatusCode.OK, (await s.Client.SendAsync(Refresh())).StatusCode); // rotates; 'stolen' is now revoked
        await Task.Delay(TimeSpan.FromSeconds(2.5)); // beyond the grace window

        var attacker = api.CreateClient(new() { HandleCookies = false });
        var replay = Refresh();
        replay.Headers.Add("Cookie", stolen);
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.SendAsync(replay)).StatusCode);

        // Reuse detection revoked the legitimate session too.
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Client.SendAsync(Refresh())).StatusCode);
    }

    [Fact]
    public async Task A_just_rotated_token_survives_a_lost_response_within_the_grace_window()
    {
        var s = await api.RegisterAsync();
        var first = await s.Client.SendAsync(Refresh());
        var previous = first.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("prudence_rt=")).Split(';')[0];
        (await s.Client.SendAsync(Refresh())).EnsureSuccessStatusCode(); // server rotated; pretend the browser lost this response

        var browser = api.CreateClient(new() { HandleCookies = false });
        var retry = Refresh();
        retry.Headers.Add("Cookie", previous);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(retry)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Client.SendAsync(Refresh())).StatusCode); // family intact
    }

    [Fact]
    public async Task Refresh_requires_anti_forgery_header()
    {
        var s = await api.RegisterAsync();
        var res = await s.Client.PostAsJsonAsync("/api/auth/refresh", new { });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Switching_organization_requires_membership()
    {
        var a = await api.RegisterAsync();
        var b = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await a.Client.SendAsync(Refresh(new { organizationId = b.OrganizationId }))).StatusCode);
    }

    [Fact]
    public async Task Existing_user_can_join_a_second_organization_and_switch()
    {
        var a = await api.RegisterAsync();
        var b = await api.RegisterAsync();
        var email = a.Body.GetProperty("user").GetProperty("email").GetString();
        var inv = await (await b.Client.PostAsJsonAsync("/api/invitations", new { email, role = "Analyst" })).Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        var token = inv.GetProperty("acceptUrl").GetString()!.Split("/invite/")[1];

        var wrong = await api.NewClient().PostAsJsonAsync("/api/auth/invitations/accept", new { token, password = "Wrong-Passw0rd" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var ok = await a.Client.PostAsJsonAsync("/api/auth/invitations/accept", new { token, password = "Str0ng-Passw0rd!" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await ok.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        Assert.Equal(2, body.GetProperty("memberships").GetArrayLength());

        var back = await a.Client.SendAsync(Refresh(new { organizationId = a.OrganizationId }));
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        var switched = await back.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        Assert.Equal(a.OrganizationId, switched.GetProperty("organization").GetProperty("id").GetGuid());
        Assert.Equal("Owner", switched.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Invitation_tokens_are_single_use()
    {
        var owner = await api.RegisterAsync();
        var inv = await (await owner.Client.PostAsJsonAsync("/api/invitations", new { email = $"once{Guid.NewGuid():N}@example.test", role = "Viewer" }))
            .Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        var token = inv.GetProperty("acceptUrl").GetString()!.Split("/invite/")[1];
        var body = new { token, displayName = "Once Only", password = "Str0ng-Passw0rd!" };
        Assert.Equal(HttpStatusCode.OK, (await api.NewClient().PostAsJsonAsync("/api/auth/invitations/accept", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.NewClient().PostAsJsonAsync("/api/auth/invitations/accept", body)).StatusCode);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account()
    {
        var email = $"lock-{Guid.NewGuid():N}@example.test";
        await api.RegisterAsync(email: email);
        var c = api.NewClient();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/auth/login", new { email, password = "Wrong-Passw0rd" })).StatusCode);
        Assert.Equal((HttpStatusCode)423, (await c.PostAsJsonAsync("/api/auth/login", new { email, password = "Str0ng-Passw0rd!" })).StatusCode);
    }

    [Fact]
    public async Task Sensitive_actions_are_audited_with_actor_and_correlation_id()
    {
        var owner = await api.RegisterAsync();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/teams") { Content = JsonContent.Create(new { name = "Platform" }) };
        req.Headers.Add("X-Correlation-Id", "test-corr-123");
        (await owner.Client.SendAsync(req)).EnsureSuccessStatusCode();
        var page = await owner.Client.GetFromJsonAsync<JsonElement>("/api/audit?action=team.created");
        var evt = page.GetProperty("items")[0];
        Assert.Equal("test-corr-123", evt.GetProperty("correlationId").GetString());
        Assert.StartsWith("Owner ", evt.GetProperty("actorName").GetString());
    }

    [Fact]
    public async Task Overview_metrics_carry_source_definition_and_freshness()
    {
        var owner = await api.RegisterAsync();
        var o = await owner.Client.GetFromJsonAsync<JsonElement>("/api/overview");
        foreach (var m in o.GetProperty("metrics").EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("source").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("definition").GetString()));
            // Counts are measured; the deadline-risk metric is an estimate and stays empty until predictions exist.
            if (m.GetProperty("key").GetString() == "deadline_risk_items")
            {
                Assert.Equal("estimated", m.GetProperty("kind").GetString());
                Assert.Equal(JsonValueKind.Null, m.GetProperty("value").ValueKind);
            }
            else Assert.Equal("measured", m.GetProperty("kind").GetString());
        }
        // A fresh organization has measured zeros, never invented activity.
        var connected = o.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("key").GetString() == "connected_applications");
        Assert.Equal(0, connected.GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Role_change_notifies_the_member()
    {
        var owner = await api.RegisterAsync();
        var analyst = await api.InviteAndAcceptAsync(owner, "Analyst");
        var id = (await owner.Client.GetFromJsonAsync<JsonElement>("/api/members")).EnumerateArray()
            .Single(m => m.GetProperty("userId").GetGuid() == analyst.UserId).GetProperty("membershipId").GetGuid();
        (await owner.Client.PutAsJsonAsync($"/api/members/{id}", new { role = "Manager" })).EnsureSuccessStatusCode();
        var n = await analyst.Client.GetFromJsonAsync<JsonElement>("/api/notifications");
        Assert.Equal(1, n.GetProperty("unread").GetInt32());
        var nid = n.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.PostAsync($"/api/notifications/{nid}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await analyst.Client.PostAsync($"/api/notifications/{nid}/read", null)).StatusCode);
    }

    [Fact]
    public async Task Unknown_api_routes_return_problem_404()
    {
        var res = await api.NewClient().GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
    }
}
