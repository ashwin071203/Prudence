using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Integrations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class IntegrationTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);

    private static async Task<Guid> InstallGitHubAsync(Session s, string token = FakeProviders.GoodGitHubToken)
    {
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", displayName = "GitHub (Acme)", credentials = new { token } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Json(res)).GetProperty("installationId").GetGuid();
    }

    private PrudenceDbContext RawDb(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();

    [Fact]
    public async Task Marketplace_reports_honest_availability()
    {
        var s = await api.RegisterAsync();
        var body = await Json(await s.Client.GetAsync("/api/marketplace/connectors"));
        var items = body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!);

        Assert.Equal("available", items["github"].GetProperty("availability").GetString());
        Assert.Equal("available", items["mcp"].GetProperty("availability").GetString());
        Assert.Equal("available", items["google-drive"].GetProperty("availability").GetString()); // OAuth client configured in the fixture
        Assert.Equal("planned", items["salesforce"].GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, items["salesforce"].GetProperty("plannedMilestone").ValueKind);
        Assert.Contains("Airbyte", items["salesforce"].GetProperty("availabilityNote").GetString());
        // The Airbyte runner exists but this deployment has not been allowed to start containers.
        Assert.Equal("requires_configuration", items["airbyte-source"].GetProperty("availability").GetString());
        var airbyte = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "airbyte-source", config = new { image = "airbyte/source-faker", tag = "6.2.38" }, credentials = new { config = "{}" } });
        Assert.False(airbyte.IsSuccessStatusCode);

        var install = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "salesforce" });
        Assert.Equal(HttpStatusCode.NotFound, install.StatusCode); // planned entries are not installable

        var filtered = await Json(await s.Client.GetAsync("/api/marketplace/connectors?q=slack"));
        Assert.Contains(filtered.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == "slack");
        Assert.DoesNotContain(filtered.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == "github");
    }

    [Fact]
    public async Task Failed_check_stores_nothing_and_explains_why()
    {
        var s = await api.RegisterAsync();
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", credentials = new { token = FakeProviders.BadGitHubToken } });
        Assert.Equal((HttpStatusCode)422, res.StatusCode);
        var body = await Json(res);
        Assert.Equal("auth_failed", body.GetProperty("check").GetProperty("status").GetString());
        Assert.Contains("Bad credentials", body.GetProperty("detail").GetString());
        Assert.Empty((await Json(await s.Client.GetAsync("/api/integrations"))).EnumerateArray());

        var malformed = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", credentials = new { token = "not-a-token" } });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.True((await Json(malformed)).GetProperty("errors").TryGetProperty("credentials.token", out _));
    }

    [Fact]
    public async Task Install_encrypts_credentials_and_never_returns_them()
    {
        var s = await api.RegisterAsync();
        var id = await InstallGitHubAsync(s);

        var raw = await s.Client.GetStringAsync($"/api/integrations/{id}");
        Assert.DoesNotContain(FakeProviders.GoodGitHubToken, raw);
        var detail = JsonDocument.Parse(raw).RootElement.GetProperty("installation");
        Assert.Equal("connected", detail.GetProperty("status").GetString());
        Assert.Equal("Octo Cat (@octo)", detail.GetProperty("identity").GetString());
        Assert.Equal("•••• 0001", detail.GetProperty("credentialHints").GetProperty("token").GetString());
        Assert.Contains("repo", detail.GetProperty("grantedScopes").EnumerateArray().Select(e => e.GetString()));

        using var scope = api.Services.CreateScope();
        var stored = await RawDb(scope).IntegrationInstallations.IgnoreQueryFilters().SingleAsync(i => i.Id == id);
        Assert.StartsWith("v1.test.", stored.EncryptedCredentials);
        Assert.DoesNotContain(FakeProviders.GoodGitHubToken, stored.EncryptedCredentials);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretProtector>();
        Assert.Equal(FakeProviders.GoodGitHubToken,
            secrets.UnprotectDictionary(stored.EncryptedCredentials!, IntegrationService.SecretContext(stored.OrganizationId, stored.Id))["token"]);
        // Bound to its row: the same ciphertext cannot be decrypted as another installation's secret.
        Assert.Throws<SecretDecryptionException>(() => secrets.Unprotect(stored.EncryptedCredentials!, IntegrationService.SecretContext(stored.OrganizationId, Guid.NewGuid())));

        var audit = await Json(await s.Client.GetAsync("/api/audit?action=integration.installed"));
        Assert.Single(audit.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Discovery_follows_pagination_reports_limitations_and_supports_selection()
    {
        var s = await api.RegisterAsync();
        var id = await InstallGitHubAsync(s);

        var discover = await s.Client.PostAsync($"/api/integrations/{id}/discover", null);
        Assert.Equal(HttpStatusCode.OK, discover.StatusCode);
        var outcome = await Json(discover);
        Assert.Equal(4, outcome.GetProperty("found").GetInt32()); // 1 org + 2 repos (page 1) + 1 repo (page 2)

        var page = await Json(await s.Client.GetAsync($"/api/integrations/{id}/resources"));
        var resources = page.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!);
        Assert.Equal("limited", resources["repo:acme/legacy"].GetProperty("access").GetString());
        Assert.Contains("Archived", resources["repo:acme/legacy"].GetProperty("limitationReason").GetString());
        Assert.Equal("org:acme", resources["repo:acme/shop"].GetProperty("parentKey").GetString());
        Assert.Equal(new[] { "organization", "repository" }, page.GetProperty("types").EnumerateArray().Select(t => t.GetString()).ToArray());

        var detail = (await Json(await s.Client.GetAsync($"/api/integrations/{id}"))).GetProperty("schemas").GetProperty("repository");
        var fields = detail.EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("integer", fields["id"].GetProperty("type").GetString());
        Assert.Equal("datetime", fields["pushed_at"].GetProperty("type").GetString());
        Assert.True(fields["description"].GetProperty("nullable").GetBoolean());

        var select = await s.Client.PutAsJsonAsync($"/api/integrations/{id}/resources/selection", new { keys = new[] { "repo:acme/shop", "repo:nope" }, selected = true });
        var sel = await Json(select);
        Assert.Equal(1, sel.GetProperty("changed").GetInt32());
        Assert.Equal(1, sel.GetProperty("notFound").GetInt32());
        var selected = await Json(await s.Client.GetAsync($"/api/integrations/{id}/resources?selected=true"));
        Assert.Equal(1, selected.GetProperty("total").GetInt32());

        // Rediscovery is idempotent.
        var again = await Json(await s.Client.PostAsync($"/api/integrations/{id}/discover", null));
        Assert.Equal(0, again.GetProperty("added").GetInt32());
    }

    [Fact]
    public async Task Rotation_keeps_working_credentials_when_new_ones_fail()
    {
        var s = await api.RegisterAsync();
        var id = await InstallGitHubAsync(s);

        var bad = await s.Client.PutAsJsonAsync($"/api/integrations/{id}/credentials", new { credentials = new { token = FakeProviders.BadGitHubToken } });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        Assert.Contains("existing credentials were kept", (await Json(bad)).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsync($"/api/integrations/{id}/check", null)).StatusCode);

        var good = await s.Client.PutAsJsonAsync($"/api/integrations/{id}/credentials", new { credentials = new { token = FakeProviders.OtherGoodGitHubToken } });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        var detail = (await Json(good)).GetProperty("installation").GetProperty("installation");
        Assert.Equal("•••• 0002", detail.GetProperty("credentialHints").GetProperty("token").GetString());
    }

    [Fact]
    public async Task Roles_and_tenants_are_enforced()
    {
        var owner = await api.RegisterAsync();
        var id = await InstallGitHubAsync(owner);

        var analyst = await api.InviteAndAcceptAsync(owner, "Analyst");
        Assert.Equal(HttpStatusCode.OK, (await analyst.Client.GetAsync($"/api/integrations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync($"/api/integrations/{id}/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.DeleteAsync($"/api/integrations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", credentials = new { token = FakeProviders.GoodGitHubToken } })).StatusCode);

        var viewer = await api.InviteAndAcceptAsync(owner, "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync("/api/integrations")).StatusCode);

        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/integrations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/integrations/{id}/resources")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.DeleteAsync($"/api/integrations/{id}")).StatusCode);
        Assert.Empty((await Json(await other.Client.GetAsync("/api/integrations"))).EnumerateArray());
    }

    [Fact]
    public async Task Disable_enable_and_remove()
    {
        var s = await api.RegisterAsync();
        var id = await InstallGitHubAsync(s);
        await s.Client.PostAsync($"/api/integrations/{id}/discover", null);

        var disabled = await Json(await s.Client.PostAsync($"/api/integrations/{id}/disable", null));
        Assert.Equal("disabled", disabled.GetProperty("installation").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsync($"/api/integrations/{id}/discover", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsync($"/api/integrations/{id}/check", null)).StatusCode);

        var enabled = await Json(await s.Client.PostAsync($"/api/integrations/{id}/enable", null));
        Assert.Equal("connected", enabled.GetProperty("installation").GetProperty("status").GetString());

        var removed = await Json(await s.Client.DeleteAsync($"/api/integrations/{id}"));
        Assert.Equal(4, removed.GetProperty("resourcesDeleted").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync($"/api/integrations/{id}")).StatusCode);
        using var scope = api.Services.CreateScope();
        Assert.Equal(0, await RawDb(scope).DiscoveredResources.IgnoreQueryFilters().CountAsync(r => r.InstallationId == id));
    }

    [Fact]
    public async Task Health_monitor_detects_revoked_access_notifies_and_recovers()
    {
        var s = await api.RegisterAsync();
        const string token = "ghp_goodgoodgoodgoodmonitor000003";
        var id = await InstallGitHubAsync(s, token);
        var monitor = api.Services.GetRequiredService<IntegrationHealthMonitor>();

        api.Providers.RevokedTokens[token] = true;
        await monitor.RunOnceAsync(TimeSpan.Zero, CancellationToken.None);
        var detail = (await Json(await s.Client.GetAsync($"/api/integrations/{id}"))).GetProperty("installation");
        Assert.Equal("error", detail.GetProperty("status").GetString());
        Assert.Equal("auth_failed", detail.GetProperty("health").GetProperty("status").GetString());

        var notes = await Json(await s.Client.GetAsync("/api/notifications"));
        Assert.Contains(notes.GetProperty("items").EnumerateArray(), n => n.GetProperty("title").GetString() == "GitHub (Acme) needs attention");
        var audit = await Json(await s.Client.GetAsync("/api/audit?action=integration.health_changed"));
        Assert.Equal("system", audit.GetProperty("items")[0].GetProperty("actorKind").GetString());

        api.Providers.RevokedTokens.TryRemove(token, out _);
        await monitor.RunOnceAsync(TimeSpan.Zero, CancellationToken.None);
        detail = (await Json(await s.Client.GetAsync($"/api/integrations/{id}"))).GetProperty("installation");
        Assert.Equal("connected", detail.GetProperty("status").GetString());
    }

    [Fact]
    public async Task OAuth_flow_uses_state_and_pkce_and_connects()
    {
        var s = await api.RegisterAsync();
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "google-drive" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await Json(res);
        var id = body.GetProperty("installationId").GetGuid();
        var url = new Uri(body.GetProperty("authorizationUrl").GetString()!);
        Assert.Equal("accounts.google.com", url.Host);
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Contains("drive.metadata.readonly", query["scope"]);
        Assert.EndsWith("/api/integrations/oauth/callback", query["redirect_uri"]);

        var pending = (await Json(await s.Client.GetAsync($"/api/integrations/{id}"))).GetProperty("installation");
        Assert.Equal("pending_authorization", pending.GetProperty("status").GetString());

        // The browser returns from Google without our bearer token.
        var browser = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var forged = await browser.GetAsync($"/api/integrations/oauth/callback?state=forged&code=x");
        Assert.Contains("oauth=error", forged.Headers.Location!.ToString());

        api.Providers.PkceChallenges["auth-code-1"] = query["code_challenge"]!;
        var callback = await browser.GetAsync($"/api/integrations/oauth/callback?state={Uri.EscapeDataString(query["state"]!)}&code=auth-code-1");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal($"/app/integrations/{id}?oauth=connected", callback.Headers.Location!.ToString());

        var replay = await browser.GetAsync($"/api/integrations/oauth/callback?state={Uri.EscapeDataString(query["state"]!)}&code=auth-code-1");
        Assert.Contains("expired_state", replay.Headers.Location!.ToString()); // single use

        var detail = (await Json(await s.Client.GetAsync($"/api/integrations/{id}"))).GetProperty("installation");
        Assert.Equal("connected", detail.GetProperty("status").GetString());
        Assert.Equal("Dana Drive <dana@example.test>", detail.GetProperty("identity").GetString());

        var discover = await Json(await s.Client.PostAsync($"/api/integrations/{id}/discover", null));
        Assert.Equal(2, discover.GetProperty("found").GetInt32()); // My Drive + one shared drive

        var removed = await Json(await s.Client.DeleteAsync($"/api/integrations/{id}"));
        Assert.True(removed.GetProperty("providerTokenRevoked").GetBoolean());
    }

    [Fact]
    public async Task Custom_connector_lifecycle_validate_publish_install_discover_and_version()
    {
        var s = await api.RegisterAsync();
        var key = $"acme-{Guid.NewGuid():N}"[..20];
        string Spec(string version, bool withCustomers = false, string baseUrl = "https://api.acme.test") => JsonSerializer.Serialize(new
        {
            key, name = "Acme Orders", version, category = "Commerce", summary = "Orders from Acme.", protocol = "rest", baseUrl,
            auth = new { kind = "bearer" },
            check = new { path = "/v1/me", identityField = "name" },
            resources = withCustomers
                ? new object[] { new { key = "orders", name = "Orders", path = "/v1/orders", itemsPath = "data", totalPath = "meta.total", cursorField = "updated_at" },
                                 new { key = "customers", name = "Customers", path = "/v1/customers", itemsPath = "data" } }
                : new object[] { new { key = "orders", name = "Orders", path = "/v1/orders", itemsPath = "data", totalPath = "meta.total", cursorField = "updated_at" } },
        });

        // The validator refuses internal addresses and host escapes.
        var invalid = await Json(await s.Client.PostAsJsonAsync("/api/developer/validate", new { spec = Spec("1.0.0", baseUrl: "https://169.254.169.254") }));
        Assert.False(invalid.GetProperty("valid").GetBoolean());
        Assert.Contains(invalid.GetProperty("issues").EnumerateArray(), i => i.GetProperty("path").GetString() == "$.baseUrl");

        var dry = await Json(await s.Client.PostAsJsonAsync("/api/developer/test", new { spec = Spec("1.0.0"), credentials = new { token = FakeProviders.AcmeToken } }));
        Assert.True(dry.GetProperty("check").GetProperty("ok").GetBoolean());
        Assert.Equal("Acme Store", dry.GetProperty("check").GetProperty("identity").GetString());

        var created = await s.Client.PostAsJsonAsync("/api/developer/connectors", new { spec = Spec("1.0.0") });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var connectorId = (await Json(created)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync("/api/developer/connectors", new { spec = Spec("1.0.0") })).StatusCode);

        // Not in the marketplace until published.
        var market = await Json(await s.Client.GetAsync("/api/marketplace/connectors"));
        Assert.DoesNotContain(market.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == $"custom.{key}");
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsync($"/api/developer/connectors/{connectorId}/publish", null)).StatusCode);
        market = await Json(await s.Client.GetAsync("/api/marketplace/connectors"));
        Assert.Contains(market.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == $"custom.{key}" && i.GetProperty("custom").GetBoolean());

        // Other organizations never see it.
        var other = await api.RegisterAsync();
        var otherMarket = await Json(await other.Client.GetAsync("/api/marketplace/connectors"));
        Assert.DoesNotContain(otherMarket.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == $"custom.{key}");

        var install = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = $"custom.{key}", credentials = new { token = FakeProviders.AcmeToken } });
        Assert.Equal(HttpStatusCode.Created, install.StatusCode);
        var installationId = (await Json(install)).GetProperty("installationId").GetGuid();
        var discovered = await Json(await s.Client.PostAsync($"/api/integrations/{installationId}/discover", null));
        Assert.Equal(1, discovered.GetProperty("found").GetInt32());
        var orders = (await Json(await s.Client.GetAsync($"/api/integrations/{installationId}/resources"))).GetProperty("items")[0];
        Assert.Equal(2, orders.GetProperty("estimatedCount").GetInt64());
        Assert.Contains(orders.GetProperty("fields").EnumerateArray(), f => f.GetProperty("name").GetString() == "total" && f.GetProperty("type").GetString() == "number");

        // New versions must increase; published versions are immutable; installations upgrade explicitly.
        var stale = await s.Client.PutAsJsonAsync($"/api/developer/connectors/{connectorId}/draft", new { spec = Spec("1.0.0", true) });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PutAsJsonAsync($"/api/developer/connectors/{connectorId}/draft", new { spec = Spec("1.1.0", true) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsync($"/api/developer/connectors/{connectorId}/publish", null)).StatusCode);

        var before = (await Json(await s.Client.GetAsync($"/api/integrations/{installationId}"))).GetProperty("installation");
        Assert.Equal("1.0.0", before.GetProperty("connectorVersion").GetString());
        Assert.Equal("1.1.0", before.GetProperty("latestVersion").GetString());
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsync($"/api/integrations/{installationId}/upgrade", null)).StatusCode);
        var rediscovered = await Json(await s.Client.PostAsync($"/api/integrations/{installationId}/discover", null));
        Assert.Equal(2, rediscovered.GetProperty("found").GetInt32());
        var customers = (await Json(await s.Client.GetAsync($"/api/integrations/{installationId}/resources?access=unavailable"))).GetProperty("items")[0];
        Assert.Contains("lack permission", customers.GetProperty("limitationReason").GetString());

        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.DeleteAsync($"/api/developer/connectors/{connectorId}")).StatusCode);
        await s.Client.DeleteAsync($"/api/integrations/{installationId}");
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.DeleteAsync($"/api/developer/connectors/{connectorId}")).StatusCode);
    }

    [Fact]
    public async Task Overview_counts_connected_applications_as_measured()
    {
        var s = await api.RegisterAsync();
        await InstallGitHubAsync(s);
        var overview = await Json(await s.Client.GetAsync("/api/overview"));
        var metric = overview.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("key").GetString() == "connected_applications");
        Assert.Equal(1, metric.GetProperty("value").GetDouble());
        Assert.Equal("measured", metric.GetProperty("kind").GetString());
        var connect = overview.GetProperty("checklist").EnumerateArray().Single(c => c.GetProperty("key").GetString() == "connect");
        Assert.True(connect.GetProperty("done").GetBoolean());
    }
}
