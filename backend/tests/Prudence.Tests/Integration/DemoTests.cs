using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Common;
using Prudence.Api.Demo;
using Prudence.Api.Integrations;
using Prudence.Connectors.BuiltIn;
using Prudence.Connectors.Sdk;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class DemoTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode} {res.RequestMessage?.Method} {res.RequestMessage?.RequestUri?.AbsolutePath}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text, ApiFixture.Json);
    }

    private static async Task<Session> SwitchAsync(Session s, Guid orgId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh") { Content = JsonContent.Create(new { organizationId = orgId }) };
        req.Headers.Add("X-Requested-With", "prudence");
        var res = await s.Client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await Session.FromAsync(s.Client, res);
    }

    private static JsonElement Step(JsonElement status, string key) => status.GetProperty("steps").EnumerateArray().Single(x => x.GetProperty("key").GetString() == key);

    [Fact]
    public async Task The_shopping_app_demo_runs_the_whole_lifecycle_without_contacting_any_provider()
    {
        var requestsBefore = api.Providers.Requests.Count;
        var owner = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync("/api/demo/status")).StatusCode); // not a demo organization

        var created = await owner.Client.PostAsync("/api/demo", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var orgId = (await Json(created)).GetProperty("organizationId").GetGuid();
        var again = await Json(await owner.Client.PostAsync("/api/demo", null));
        Assert.Equal(orgId, again.GetProperty("organizationId").GetGuid());
        Assert.False(again.GetProperty("created").GetBoolean());

        var s = await SwitchAsync(owner, orgId);
        Assert.Equal("Demo", s.Body.GetProperty("organization").GetProperty("origin").GetString());

        // Demo integrations are labelled, connected to the sandbox, and refuse to sync, discover or take credentials.
        var integrations = (await Json(await s.Client.GetAsync("/api/integrations"))).EnumerateArray().ToList();
        Assert.Equal(5, integrations.Count);
        Assert.All(integrations, i =>
        {
            Assert.True(i.GetProperty("isDemo").GetBoolean());
            Assert.Contains("(demo)", i.GetProperty("displayName").GetString());
            Assert.Equal("connected", i.GetProperty("status").GetString());
            Assert.False(i.GetProperty("sync").GetProperty("syncable").GetBoolean());
        });
        var jira = integrations.Single(i => i.GetProperty("connectorKey").GetString() == "jira").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync($"/api/integrations/{jira}/sync", new { mode = "incremental" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PutAsJsonAsync($"/api/integrations/{jira}/credentials", new { credentials = new { email = "a@b.c", apiToken = "x" } })).StatusCode);
        var check = await Json(await s.Client.PostAsync($"/api/integrations/{jira}/check", null));
        Assert.Contains("Demo sandbox", check.GetRawText());
        var discover = await s.Client.PostAsync($"/api/integrations/{jira}/discover", null);
        Assert.False(discover.IsSuccessStatusCode);

        // The ordinary pipeline processes the scenario.
        await api.Services.GetRequiredService<DemoPreparer>().PrepareAsync(orgId, CancellationToken.None);
        var status = await Json(await s.Client.GetAsync("/api/demo/status"));
        Assert.Equal("done", Step(status, "data").GetProperty("state").GetString());
        Assert.Equal("done", Step(status, "correlate").GetProperty("state").GetString());
        Assert.Equal("done", Step(status, "detect").GetProperty("state").GetString());
        Assert.Equal(3, status.GetProperty("story").GetProperty("issues").GetArrayLength());

        var events = (await Json(await s.Client.GetAsync("/api/events"))).GetProperty("items").EnumerateArray().Select(e => e.GetProperty("rule").GetString()).ToList();
        Assert.Contains("work_blocked", events);
        Assert.Contains("pull_request_stale", events);
        Assert.Contains("deadline_risk", events);
        Assert.Contains("missing_owner", events);
        Assert.Contains("work_reopened", events);
        Assert.Contains(await InvestigationsAsync(s), i => i.GetProperty("trigger").GetString() == "event"); // started automatically

        // A recommendation about the blocked chain, decided by the owner (a manager role).
        var recs = (await Json(await s.Client.GetAsync("/api/recommendations"))).GetProperty("items").EnumerateArray().ToList();
        var rec = recs.First(r => r.GetProperty("title").GetString()!.Contains("SHOP-21") && r.GetProperty("title").GetString()!.StartsWith("Unblock"));
        var recId = rec.GetProperty("id").GetGuid();
        var detail = (await Json(await s.Client.GetAsync($"/api/recommendations/{recId}"))).GetProperty("recommendation");
        Assert.Contains("SHOP-2", detail.GetProperty("rootCause").GetString());
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsJsonAsync($"/api/recommendations/{recId}/decision", new { action = "accept", reason = "Unblock payments first" })).StatusCode);

        // Plan → approve → execute: tasks become issues in the demo Jira sandbox, through the real Jira writer.
        var planId = (await Json(await s.Client.PostAsJsonAsync($"/api/recommendations/{recId}/plan", new { timeZone = "UTC" }))).GetProperty("id").GetGuid();
        await s.Client.PostAsync($"/api/actions/plans/{planId}/submit", null);
        Assert.Equal("approved", (await Json(await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { note = "Go" }))).GetProperty("plan").GetProperty("status").GetString());
        var exec = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        var tasks = exec.GetProperty("plan").GetProperty("tasks").EnumerateArray().ToList();
        Assert.NotEmpty(tasks);
        Assert.All(tasks, t =>
        {
            Assert.Equal("created", t.GetProperty("state").GetString());
            Assert.StartsWith("https://brightcart.demo.invalid/browse/SHOP-3", t.GetProperty("externalUrl").GetString());
        });
        status = await Json(await s.Client.GetAsync("/api/demo/status"));
        Assert.Equal("done", Step(status, "act").GetProperty("state").GetString());
        var sandbox = status.GetProperty("sandbox").EnumerateArray().ToList();
        Assert.Equal(tasks.Count, sandbox.Count(i => i.GetProperty("kind").GetString() == "jira_issue"));
        Assert.Contains(sandbox, i => i.GetProperty("kind").GetString() == "calendar_event"); // the plan also booked time on the demo calendar
        Assert.Contains("calendar event", Step(status, "act").GetProperty("detail").GetString());

        // Playing the team: the created issues are finished in the demo Jira; monitoring verifies them and completes the plan.
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/demo/jira/{tasks[0].GetProperty("externalKey").GetString()}/status", new { status = "Shipped" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.PostAsJsonAsync("/api/demo/jira/SHOP-9999/status", new { status = "Done" })).StatusCode);
        foreach (var t in tasks)
        {
            var change = await Json(await s.Client.PostAsJsonAsync($"/api/demo/jira/{t.GetProperty("externalKey").GetString()}/status", new { status = "Done" }));
            Assert.Equal("sandbox", change.GetProperty("where").GetString());
        }
        var refreshed = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/refresh", null));
        Assert.True(refreshed.GetProperty("summary").GetProperty("planCompleted").GetBoolean());
        status = await Json(await s.Client.GetAsync("/api/demo/status"));
        Assert.Equal("done", Step(status, "monitor").GetProperty("state").GetString());

        // A scenario issue can be changed too; the change arrives as a demo sync and the blocked event clears.
        var scenarioChange = await Json(await s.Client.PostAsJsonAsync("/api/demo/jira/SHOP-205/status", new { status = "Done" }));
        Assert.Equal("scenario", scenarioChange.GetProperty("where").GetString());
        await api.Services.GetRequiredService<DemoPreparer>().RefreshAsync(orgId, CancellationToken.None);
        var jobs = (await Json(await s.Client.GetAsync($"/api/sync/jobs?installationId={jira}"))).GetProperty("items").EnumerateArray().ToList();
        Assert.All(jobs, j => Assert.Equal("demo", j.GetProperty("trigger").GetString()));

        // Nothing was sent to any provider during the whole demo.
        Assert.Equal(requestsBefore, api.Providers.Requests.Count);

        // Other organizations cannot see the demo; changes are refused outside it.
        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await other.Client.PostAsJsonAsync("/api/demo/jira/SHOP-205/status", new { status = "Done" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/actions/plans/{planId}")).StatusCode);
    }

    [Fact]
    public async Task The_calendar_sandbox_answers_free_busy_and_keeps_created_events()
    {
        var owner = await api.RegisterAsync();
        var orgId = (await Json(await owner.Client.PostAsync("/api/demo", null))).GetProperty("organizationId").GetGuid();
        using var scope = api.Services.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = orgId;
        var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
        var svc = scope.ServiceProvider.GetRequiredService<IntegrationService>();
        var installation = await db.IntegrationInstallations.SingleAsync(i => i.ConnectorKey == "google-calendar");
        var connector = (GoogleCalendarConnector)(await svc.ResolveAsync(installation, CancellationToken.None))!;
        var (context, _) = await svc.ContextForAsync(installation, connector, CancellationToken.None);
        Assert.True(connector.CanWrite(context!));

        var priya = DemoScenario.People[0].Email;
        var day = DateTimeOffset.UtcNow.Date.AddDays(1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
        var from = new DateTimeOffset(day, TimeSpan.Zero);
        var busy = await connector.FreeBusyAsync(context!, [priya], from, from.AddDays(1), CancellationToken.None);
        Assert.Contains(busy.Busy[priya], b => b.Start == from.AddHours(9).AddMinutes(30)); // the daily stand-up

        var draft = new CalendarEventDraft("demotest00001", "Focus: payments", "Planned by PRUDENCE", from.AddHours(14), from.AddHours(15), "UTC", [priya], null, null, true, new Dictionary<string, string>());
        var created = await connector.UpsertEventAsync(context!, DemoScenario.CalendarId, draft, CancellationToken.None);
        Assert.StartsWith("https://calendar.demo.invalid/", created.Url);
        var again = await connector.UpsertEventAsync(context!, DemoScenario.CalendarId, draft with { Title = "Focus: payments (moved)" }, CancellationToken.None);
        Assert.Equal(created.Id, again.Id); // 409 → update, never a duplicate
        busy = await connector.FreeBusyAsync(context!, [priya], from, from.AddDays(1), CancellationToken.None);
        Assert.Contains(busy.Busy[priya], b => b.Start == from.AddHours(14));
        await connector.CancelEventAsync(context!, DemoScenario.CalendarId, created.Id, false, CancellationToken.None);
        Assert.Equal("cancelled", (await connector.GetEventAsync(context!, DemoScenario.CalendarId, created.Id, CancellationToken.None))!.Status);
        Assert.Equal(1, await db.DemoSandboxItems.CountAsync());
    }

    [Fact]
    public async Task The_API_reference_is_generated_from_the_endpoints()
    {
        var doc = await Json(await api.NewClient().GetAsync("/openapi/v1.json"));
        Assert.Equal("PRUDENCE API", doc.GetProperty("info").GetProperty("title").GetString());
        var paths = doc.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("/api/demo", paths);
        Assert.Contains("/api/recommendations/{id}/decision", paths);
        Assert.True(paths.Count > 120, $"only {paths.Count} paths documented");
    }

    private static async Task<List<JsonElement>> InvestigationsAsync(Session s) =>
        (await Json(await s.Client.GetAsync("/api/investigations"))).GetProperty("items").EnumerateArray().ToList();
}
