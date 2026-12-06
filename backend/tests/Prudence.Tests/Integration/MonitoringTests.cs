using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Common;
using Prudence.Domain.Decisions;
using Prudence.Domain.Ingestion;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Tests.Integration;

/// <summary>Milestone 8: plan monitoring and recovery, analytics, operations and security hardening.</summary>
[Collection("api")]
public sealed class MonitoringTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode} {res.RequestMessage?.Method} {res.RequestMessage?.RequestUri?.PathAndQuery}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text, ApiFixture.Json);
    }
    private static string Jira(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'");
    private static JsonObject Status(string name, string category) => new() { ["name"] = name, ["statusCategory"] = new JsonObject { ["key"] = category } };

    private T InOrg<T>(Guid org, Func<PrudenceDbContext, T> f)
    {
        using var scope = api.Services.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = org;
        actor.OverrideKind = "system";
        return f(scope.ServiceProvider.GetRequiredService<PrudenceDbContext>());
    }

    private async Task InOrgAsync(Guid org, Func<PrudenceDbContext, Task> f)
    {
        using var scope = api.Services.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = org;
        actor.OverrideKind = "system";
        await f(scope.ServiceProvider.GetRequiredService<PrudenceDbContext>());
    }

    /// <summary>A Jira installation with three issues: two finished (one late, one on time) and one open and overdue.</summary>
    private async Task<Guid> SeedAsync(Session s)
    {
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new
        {
            connectorKey = "jira", displayName = "Jira (Acme)", config = new { siteUrl = "https://acme.atlassian.net" },
            credentials = new { email = FakeProviders.JiraEmail, apiToken = FakeProviders.JiraToken },
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var installation = (await Json(res)).GetProperty("installationId").GetGuid();
        var now = DateTimeOffset.UtcNow;
        var issues = new List<(string Id, string Key, string Summary, JsonObject Fields)>
        {
            ("9901", "OPS-1", "Rotate the signing keys", new JsonObject
            {
                ["status"] = Status("Done", "done"), ["created"] = Jira(now.AddDays(-20)), ["resolutiondate"] = Jira(now.AddDays(-3)), ["duedate"] = now.AddDays(-5).ToString("yyyy-MM-dd"),
            }),
            ("9902", "OPS-2", "Document the restore drill", new JsonObject
            {
                ["status"] = Status("Done", "done"), ["created"] = Jira(now.AddDays(-10)), ["resolutiondate"] = Jira(now.AddDays(-2)), ["duedate"] = now.AddDays(5).ToString("yyyy-MM-dd"),
            }),
            ("9903", "OPS-3", "Upgrade the database", new JsonObject
            {
                ["status"] = Status("To Do", "new"), ["created"] = Jira(now.AddDays(-8)), ["duedate"] = now.AddDays(-1).ToString("yyyy-MM-dd"),
            }),
        };
        await InOrgAsync(s.OrganizationId, async db =>
        {
            foreach (var (id, key, summary, fields) in issues)
            {
                fields["summary"] = summary;
                fields["updated"] = Jira(now.AddDays(-1));
                fields["project"] = new JsonObject { ["id"] = "700", ["key"] = "OPS", ["name"] = "Operations" };
                var json = new JsonObject { ["id"] = id, ["key"] = key, ["fields"] = fields }.ToJsonString();
                var record = new RawRecord(s.OrganizationId, installation, "project:OPS", "issues", id);
                db.RawRecords.Add(record);
                record.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), $"{key} {summary}", $"https://acme.atlassian.net/browse/{key}", null, false, "jira", "1.0.0", Guid.NewGuid(), summary.ToLowerInvariant(), now);
            }
            await db.SaveChangesAsync();
        });
        await api.RunKnowledgeAsync(s.OrganizationId);
        return installation;
    }

    private static JsonElement Series(JsonElement body, string key) => body.GetProperty("series").EnumerateArray().Single(x => x.GetProperty("kpi").GetProperty("key").GetString() == key);
    private static double? Current(JsonElement series) => series.GetProperty("summary").GetProperty("current") is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    [Fact]
    public async Task An_off_track_plan_gets_a_recovery_recommendation_an_investigation_and_timeline_entries()
    {
        var s = await api.RegisterAsync();
        await SeedAsync(s);
        var subject = InOrg(s.OrganizationId, db => db.Entities.Single(e => e.Kind == "work_item" && e.Title.StartsWith("OPS-3")).Id);

        // A manual recommendation about OPS-3, planned with PRUDENCE-only tasks, approved and executed.
        var created = await Json(await s.Client.PostAsJsonAsync("/api/recommendations", new
        {
            title = "Finish the database upgrade", problem = "The upgrade is overdue and blocks the next release.", urgency = "high", subjectId = subject,
            tasks = new[] { new { title = "Schedule the maintenance window", effortHours = 1 }, new { title = "Run the upgrade", effortHours = 3 } },
        }));
        var recId = created.GetProperty("id").GetGuid();
        await Json(await s.Client.PostAsJsonAsync($"/api/recommendations/{recId}/decision", new { action = "accept" }));
        var planId = (await Json(await s.Client.PostAsJsonAsync($"/api/recommendations/{recId}/plan", new { timeZone = "UTC" }))).GetProperty("id").GetGuid();
        await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/submit", null));
        await Json(await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { note = "Go" }));
        var exec = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        Assert.Equal("active", exec.GetProperty("plan").GetProperty("plan").GetProperty("status").GetString());

        // On track: no recovery recommendation.
        await api.RunDecisionsAsync(s.OrganizationId);
        var monitoring = (await Json(await s.Client.GetAsync("/api/recommendations?source=monitoring"))).GetProperty("items");
        Assert.Empty(monitoring.EnumerateArray());

        // The first task's due date passes.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await InOrgAsync(s.OrganizationId, async db =>
        {
            var tasks = await db.ActionTasks.Where(t => t.PlanId == planId).OrderBy(t => t.Order).ToListAsync();
            tasks[0].Due = today.AddDays(-2);
            foreach (var t in tasks.Skip(1)) t.Due = today.AddDays(5);
            (await db.ActionPlans.SingleAsync(p => p.Id == planId)).LastCheckedAt = null;
            await db.SaveChangesAsync();
        });

        // The monitor notices it: an investigation of the subject starts, and a recovery recommendation appears.
        await api.RunDecisionWorkerAsync();
        var investigations = InOrg(s.OrganizationId, db => db.Investigations.Where(i => i.Trigger == "monitoring").ToList());
        var inv = Assert.Single(investigations);
        Assert.Equal(subject, inv.SubjectId);
        Assert.Contains("Schedule the maintenance window", inv.Question);
        await api.RunDecisionsAsync(s.OrganizationId);
        var recovery = Assert.Single((await Json(await s.Client.GetAsync("/api/recommendations?source=monitoring"))).GetProperty("items").EnumerateArray());
        Assert.Equal("plan_recovery", recovery.GetProperty("template").GetString());
        Assert.StartsWith("Recover the action plan", recovery.GetProperty("title").GetString());
        var detail = (await Json(await s.Client.GetAsync($"/api/recommendations/{recovery.GetProperty("id").GetGuid()}"))).GetProperty("recommendation");
        Assert.Contains("past their due date", detail.GetProperty("problem").GetString());
        Assert.Equal("plan_recovered_by", detail.GetProperty("expectedOutcome").GetProperty("kind").GetString());
        Assert.Contains(detail.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("kind").GetString() == "action_task");

        // A second pass does not duplicate the investigation or the recommendation.
        await InOrgAsync(s.OrganizationId, async db => { (await db.ActionPlans.SingleAsync(p => p.Id == planId)).LastCheckedAt = null; await db.SaveChangesAsync(); });
        await api.RunDecisionWorkerAsync();
        await api.RunDecisionsAsync(s.OrganizationId);
        Assert.Single(InOrg(s.OrganizationId, db => db.Investigations.Where(i => i.Trigger == "monitoring").ToList()));
        Assert.Single((await Json(await s.Client.GetAsync("/api/recommendations?source=monitoring"))).GetProperty("items").EnumerateArray());

        // Done → the plan completes; the subject's timeline shows the plan's history.
        var plan = await Json(await s.Client.GetAsync($"/api/actions/plans/{planId}"));
        foreach (var t in plan.GetProperty("tasks").EnumerateArray())
            await Json(await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/tasks/{t.GetProperty("id").GetGuid()}/complete", new { note = "done" }));
        var kinds = InOrg(s.OrganizationId, db => db.TimelineEvents.Where(t => t.EntityId == subject).Select(t => t.Kind).ToList());
        Assert.Contains("prudence_plan_executed", kinds);
        Assert.Contains("prudence_plan_completed", kinds);

        // The recovery recommendation's track record is shown alongside it.
        var withTrack = await Json(await s.Client.GetAsync($"/api/recommendations/{recovery.GetProperty("id").GetGuid()}"));
        Assert.Equal(JsonValueKind.Object, withTrack.GetProperty("trackRecord").ValueKind);
        var eff = (await Json(await s.Client.GetAsync("/api/recommendations/effectiveness?days=30"))).EnumerateArray().ToList();
        Assert.Equal("all", eff[0].GetProperty("key").GetString());
        Assert.Contains(eff, r => r.GetProperty("key").GetString() == "monitoring:plan_recovery");
        Assert.Equal(1, eff.Single(r => r.GetProperty("key").GetString() == "manual:manual").GetProperty("accepted").GetInt32());
    }

    [Fact]
    public async Task Analytics_series_are_traceable_filterable_exportable_and_permissioned()
    {
        var s = await api.RegisterAsync();
        await SeedAsync(s);

        var catalog = (await Json(await s.Client.GetAsync("/api/analytics/kpis"))).EnumerateArray().ToList();
        Assert.Contains(catalog, k => k.GetProperty("key").GetString() == "throughput" && k.GetProperty("sources").GetArrayLength() > 0 && k.GetProperty("calculation").GetString()!.Length > 20);
        Assert.Contains(catalog, k => k.GetProperty("key").GetString() == "open_items" && k.GetProperty("basis").GetString() == "estimated");

        var body = await Json(await s.Client.GetAsync("/api/analytics/series?kpis=throughput,intake,cycle_time,on_time_rate,open_items,overdue_open&weeks=4"));
        Assert.Equal(4, Series(body, "throughput").GetProperty("points").GetArrayLength());
        Assert.Equal(2, Current(Series(body, "throughput")));
        Assert.Equal(3, Current(Series(body, "intake")));
        Assert.Equal(12.5, Current(Series(body, "cycle_time"))!.Value, 1);
        Assert.Equal(0.5, Current(Series(body, "on_time_rate")));
        Assert.Equal(1, Current(Series(body, "open_items")));
        Assert.Equal(1, Current(Series(body, "overdue_open")));
        Assert.Equal(JsonValueKind.String, Series(body, "throughput").GetProperty("dataAsOf").ValueKind);
        Assert.Equal("improved", Series(body, "throughput").GetProperty("summary").GetProperty("direction").GetString()); // 2 now vs 0 before

        // Drill-down lists the records behind a week's value.
        var week = Prudence.Api.Analytics.AnalyticsService.WeekStart(DateTimeOffset.UtcNow.AddDays(-3)).ToString("yyyy-MM-dd");
        var drill = await Json(await s.Client.GetAsync($"/api/analytics/kpis/throughput/drill?week={week}"));
        Assert.Contains(drill.GetProperty("rows").EnumerateArray(), r => r.GetProperty("title").GetString()!.StartsWith("OPS-1") && r.GetProperty("link").GetString()!.StartsWith("/app/organization-map/entities/"));
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.GetAsync("/api/analytics/kpis/throughput/drill?week=2026-01-06")).StatusCode); // a Tuesday
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync($"/api/analytics/kpis/nope/drill?week={week}")).StatusCode);

        // Project filter: the project's own id keeps the items; another id has none.
        var containers = (await Json(await s.Client.GetAsync("/api/analytics/containers"))).EnumerateArray().ToList();
        var ops = containers.Single(c => c.GetProperty("title").GetString()!.Contains("Operations")).GetProperty("id").GetGuid();
        Assert.Equal(2, Current(Series(await Json(await s.Client.GetAsync($"/api/analytics/series?kpis=throughput&weeks=4&containerId={ops}")), "throughput")));
        Assert.Equal(0, Current(Series(await Json(await s.Client.GetAsync($"/api/analytics/series?kpis=throughput&weeks=4&containerId={Guid.NewGuid()}")), "throughput")));

        // CSV export (formula-safe) and the executive summary.
        var csv = await s.Client.GetAsync("/api/analytics/export.csv?kpis=throughput&weeks=4");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        var lines = (await csv.Content.ReadAsStringAsync()).Trim().Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.StartsWith("week_start,kpi,name,value", lines[0]);
        var md = await (await s.Client.GetAsync("/api/analytics/report?kpis=throughput,on_time_rate&weeks=4&format=md")).Content.ReadAsStringAsync();
        Assert.Contains("# Executive summary", md);
        Assert.Contains("**Throughput:** 2 items over the last 4 weeks", md);
        Assert.Contains("none describe an individual", md);
        Assert.Equal("'=1+1", Prudence.Api.Analytics.AnalyticsService.Csv("=1+1"));

        // Validation and permissions: unknown KPIs are rejected; viewers cannot see operations KPIs.
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.GetAsync("/api/analytics/series?kpis=nope")).StatusCode);
        var viewer = await api.InviteAndAcceptAsync(s, "Viewer");
        var visible = (await Json(await viewer.Client.GetAsync("/api/analytics/kpis"))).EnumerateArray().Select(k => k.GetProperty("key").GetString()).ToList();
        Assert.Contains("throughput", visible);
        Assert.DoesNotContain("sync_failures", visible);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync("/api/analytics/series?kpis=sync_failures")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync($"/api/analytics/kpis/sync_failures/drill?week={week}")).StatusCode);

        var audit = (await Json(await s.Client.GetAsync("/api/audit?pageSize=100"))).GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("analytics.exported", audit);
    }

    [Fact]
    public async Task Saved_dashboards_are_private_until_shared_and_only_their_owner_changes_them()
    {
        var s = await api.RegisterAsync();
        var analyst = await api.InviteAndAcceptAsync(s, "Analyst");

        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync("/api/analytics/dashboards", new { name = "", kpis = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync("/api/analytics/dashboards", new { name = "X", kpis = new[] { "throughput" }, weeks = 7 })).StatusCode);
        var created = await s.Client.PostAsJsonAsync("/api/analytics/dashboards", new { name = "Delivery health", kpis = new[] { "throughput", "cycle_time" }, weeks = 26 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var d = await Json(created);
        var id = d.GetProperty("id").GetGuid();
        Assert.Equal(26, d.GetProperty("weeks").GetInt32());
        Assert.Equal(["throughput", "cycle_time"], d.GetProperty("kpis").EnumerateArray().Select(k => k.GetString()!).ToArray());

        Assert.Empty((await Json(await analyst.Client.GetAsync("/api/analytics/dashboards"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await analyst.Client.PutAsJsonAsync($"/api/analytics/dashboards/{id}", new { name = "Mine now", kpis = new[] { "intake" } })).StatusCode);

        await Json(await s.Client.PutAsJsonAsync($"/api/analytics/dashboards/{id}", new { name = "Delivery health", shared = true, kpis = new[] { "throughput" }, weeks = 12 }));
        var seen = Assert.Single((await Json(await analyst.Client.GetAsync("/api/analytics/dashboards"))).EnumerateArray());
        Assert.False(seen.GetProperty("mine").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PutAsJsonAsync($"/api/analytics/dashboards/{id}", new { name = "Mine now", kpis = new[] { "intake" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.DeleteAsync($"/api/analytics/dashboards/{id}")).StatusCode);

        var other = await api.RegisterAsync();
        Assert.Empty((await Json(await other.Client.GetAsync("/api/analytics/dashboards"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.DeleteAsync($"/api/analytics/dashboards/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.DeleteAsync($"/api/analytics/dashboards/{id}")).StatusCode);
        Assert.Empty((await Json(await s.Client.GetAsync("/api/analytics/dashboards"))).EnumerateArray());
    }

    [Fact]
    public async Task Operations_view_shows_failures_raises_and_resolves_alerts_for_admins_only()
    {
        var s = await api.RegisterAsync();
        var installation = await SeedAsync(s);
        var analyst = await api.InviteAndAcceptAsync(s, "Analyst");
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.GetAsync("/api/platform/operations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync("/api/platform/operations/check", null)).StatusCode);

        // Three failed syncs in a row → a critical alert, with a notification for admins.
        await InOrgAsync(s.OrganizationId, async db =>
        {
            for (var i = 0; i < 3; i++)
            {
                var job = new SyncJob(s.OrganizationId, installation, "incremental", "schedule", null, null);
                job.Begin(1);
                job.Finish(SyncJobStatus.Failed, "Provider returned 503");
                db.SyncJobs.Add(job);
            }
            await db.SaveChangesAsync();
        });
        var conditions = (await Json(await s.Client.PostAsync("/api/platform/operations/check", null))).EnumerateArray().ToList();
        Assert.Contains(conditions, c => c.GetProperty("key").GetString() == $"sync_failing:{installation}");
        await Json(await s.Client.PostAsync("/api/platform/operations/check", null)); // a second check does not duplicate the alert

        var ops = await Json(await s.Client.GetAsync("/api/platform/operations"));
        var alert = Assert.Single(ops.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("key").GetString() == $"sync_failing:{installation}");
        Assert.Equal("critical", alert.GetProperty("severity").GetString());
        Assert.Equal(2, alert.GetProperty("occurrences").GetInt32());
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("resolvedAt").ValueKind);
        Assert.Contains(ops.GetProperty("failures").GetProperty("syncs").EnumerateArray(), f => f.GetProperty("retry").GetString()!.Contains(installation.ToString()));
        Assert.True(ops.GetProperty("queues").GetProperty("recordsAwaitingNormalization").GetInt32() >= 0);
        Assert.Contains(ops.GetProperty("apiUsage").GetProperty("routes").EnumerateArray(), r => r.GetProperty("route").GetString()!.Contains("/api/platform/operations"));
        var notes = await Json(await s.Client.GetAsync("/api/notifications"));
        Assert.Contains(notes.GetProperty("items").EnumerateArray(), n => n.GetProperty("title").GetString()!.StartsWith("Sync keeps failing"));

        // A successful sync clears the condition and resolves the alert.
        await InOrgAsync(s.OrganizationId, async db =>
        {
            var job = new SyncJob(s.OrganizationId, installation, "incremental", "manual", null, null);
            job.Begin(1);
            job.Finish(SyncJobStatus.Succeeded, null);
            db.SyncJobs.Add(job);
            await db.SaveChangesAsync();
        });
        await Json(await s.Client.PostAsync("/api/platform/operations/check", null));
        var after = await Json(await s.Client.GetAsync("/api/platform/operations"));
        var resolved = after.GetProperty("alerts").EnumerateArray().Single(a => a.GetProperty("key").GetString() == $"sync_failing:{installation}");
        Assert.NotEqual(JsonValueKind.Null, resolved.GetProperty("resolvedAt").ValueKind);

        // Tenant isolation: another organization sees none of it.
        var other = await api.RegisterAsync();
        var theirs = await Json(await other.Client.GetAsync("/api/platform/operations"));
        Assert.DoesNotContain(theirs.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("key").GetString()!.StartsWith("sync_failing"));
        Assert.Empty(theirs.GetProperty("failures").GetProperty("syncs").EnumerateArray());
    }

    [Fact]
    public async Task Responses_carry_security_headers_and_metrics_are_not_public()
    {
        var client = api.NewClient();
        var res = await client.GetAsync("/health/live");
        Assert.Contains("default-src 'self'", res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("same-origin", res.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.False(res.Headers.Contains("Server"));
        Assert.False(res.Headers.Contains("Strict-Transport-Security")); // plain http in tests; set only over https

        var metrics = await client.GetAsync("/metrics");
        Assert.DoesNotContain("# TYPE", await metrics.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }
}
