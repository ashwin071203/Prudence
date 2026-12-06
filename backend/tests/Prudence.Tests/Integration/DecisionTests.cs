using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Common;
using Prudence.Domain.Ingestion;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class DecisionTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode} {res.RequestMessage?.Method} {res.RequestMessage?.RequestUri?.AbsolutePath}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text, ApiFixture.Json);
    }
    private static string Jira(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'");
    private static JsonObject Status(string name, string category) => new() { ["name"] = name, ["statusCategory"] = new JsonObject { ["key"] = category } };

    private async Task<Guid> JiraAsync(Session s)
    {
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new
        {
            connectorKey = "jira", displayName = "Jira (Acme)", config = new { siteUrl = "https://acme.atlassian.net" },
            credentials = new { email = FakeProviders.JiraEmail, apiToken = FakeProviders.JiraToken },
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Json(res)).GetProperty("installationId").GetGuid();
    }

    /// <summary>Writes Jira issue records into the installation, as a sync would, and normalizes them.</summary>
    private async Task SeedAsync(Session s, Guid installation)
    {
        var now = DateTimeOffset.UtcNow;
        var issues = new List<(string Id, string Key, string Summary, JsonObject Fields)>
        {
            ("8801", "DEL-801", "Payment provider integration", new JsonObject
            {
                ["status"] = Status("In Progress", "indeterminate"), ["created"] = Jira(now.AddDays(-6)), ["duedate"] = now.AddDays(12).ToString("yyyy-MM-dd"),
                ["priority"] = new JsonObject { ["name"] = "High" },
            }),
            ("8802", "DEL-802", "Checkout with saved cards", new JsonObject
            {
                ["status"] = Status("Blocked", "indeterminate"), ["created"] = Jira(now.AddDays(-5)),
                ["issuelinks"] = new JsonArray(new JsonObject { ["type"] = new JsonObject { ["name"] = "Blocks" }, ["inwardIssue"] = new JsonObject { ["id"] = "8801", ["key"] = "DEL-801" } }),
            }),
            ("8803", "DEL-803", "Invoice export", new JsonObject
            {
                ["status"] = Status("To Do", "new"), ["created"] = Jira(now.AddDays(-4)), ["duedate"] = now.AddDays(-1).ToString("yyyy-MM-dd"),
            }),
        };
        using (var scope = api.Services.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = s.OrganizationId;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            foreach (var (id, key, summary, fields) in issues)
            {
                fields["summary"] = summary;
                fields["updated"] = Jira(now.AddDays(-1));
                fields["project"] = new JsonObject { ["id"] = "500", ["key"] = "DEL", ["name"] = "Delivery" };
                var json = new JsonObject { ["id"] = id, ["key"] = key, ["fields"] = fields }.ToJsonString();
                var record = new RawRecord(s.OrganizationId, installation, "project:DEL", "issues", id);
                db.RawRecords.Add(record);
                record.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), $"{key} {summary}", $"https://acme.atlassian.net/browse/{key}", null, false, "jira", "1.0.0", Guid.NewGuid(), summary.ToLowerInvariant(), now);
            }
            await db.SaveChangesAsync();
        }
        await api.RunKnowledgeAsync(s.OrganizationId);
    }

    [Fact]
    public async Task Recommendations_are_decided_then_planned_approved_and_executed_in_Jira_with_verified_completion()
    {
        var s = await api.RegisterAsync();
        var jira = await JiraAsync(s);
        await SeedAsync(s, jira);

        // Nothing detected yet: no recommendations, and an empty list says so.
        var empty = await Json(await s.Client.GetAsync("/api/recommendations"));
        Assert.Empty(empty.GetProperty("items").EnumerateArray());

        await api.ScanEventsAsync(s.OrganizationId);
        var run = await api.RunDecisionsAsync(s.OrganizationId);
        Assert.True(run.Created >= 2);
        var again = await api.RunDecisionsAsync(s.OrganizationId);
        Assert.Equal(0, again.Created); // deduplicated by problem

        var list = (await Json(await s.Client.GetAsync("/api/recommendations"))).GetProperty("items").EnumerateArray().ToList();
        var unblock = list.Single(r => r.GetProperty("title").GetString()!.StartsWith("Unblock DEL-802"));
        Assert.Equal("event", unblock.GetProperty("source").GetString());
        Assert.Contains(list, r => r.GetProperty("title").GetString()!.Contains("deadline of DEL-803"));
        var id = unblock.GetProperty("id").GetGuid();

        var detail = await Json(await s.Client.GetAsync($"/api/recommendations/{id}"));
        var rec = detail.GetProperty("recommendation");
        Assert.Contains("DEL-801", rec.GetProperty("rootCause").GetString());
        Assert.Contains(rec.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("kind").GetString() == "event");
        Assert.Contains(rec.GetProperty("dependencies").EnumerateArray(), d => d.GetProperty("title").GetString()!.StartsWith("DEL-801"));
        var proposed = rec.GetProperty("proposedTasks").EnumerateArray().ToList();
        Assert.StartsWith("Resolve blocker: DEL-801", proposed[0].GetProperty("title").GetString());
        Assert.NotEmpty(rec.GetProperty("priorityFactors").EnumerateArray());
        Assert.NotEmpty(rec.GetProperty("consequences").EnumerateArray());
        Assert.NotEmpty(rec.GetProperty("alternatives").EnumerateArray());
        Assert.Equal("event_cleared_by", rec.GetProperty("expectedOutcome").GetProperty("kind").GetString());
        Assert.True(detail.GetProperty("can").GetProperty("decide").GetBoolean());

        // Analysts may comment but not decide; viewers may do neither.
        var analyst = await api.InviteAndAcceptAsync(s, "Analyst");
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsJsonAsync($"/api/recommendations/{id}/decision", new { action = "accept" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await analyst.Client.PostAsJsonAsync($"/api/recommendations/{id}/comments", new { text = "Payments team confirms the blocker." })).StatusCode);
        var viewer = await api.InviteAndAcceptAsync(s, "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.PostAsJsonAsync($"/api/recommendations/{id}/comments", new { text = "hi" })).StatusCode);

        // Rejecting needs a reason; deferring needs a future date.
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/decision", new { action = "reject" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/decision",
            new { action = "defer", reason = "Next sprint", deferUntil = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd") })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/plan", new { timeZone = "UTC" })).StatusCode); // not accepted yet

        var deadline = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(9).ToString("yyyy-MM-dd");
        var accepted = await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/decision", new { action = "modify", reason = "Payments first", changes = new { proposedDeadline = deadline } });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var history = (await Json(await s.Client.GetAsync($"/api/recommendations/{id}"))).GetProperty("activity").EnumerateArray().ToList();
        Assert.Contains(history, a => a.GetProperty("kind").GetString() == "modified" && a.GetProperty("changes").GetProperty("proposedDeadline").GetProperty("to").GetString() == deadline);
        Assert.Contains(history, a => a.GetProperty("kind").GetString() == "comment");
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/decision", new { action = "reject", reason = "too late" })).StatusCode);

        // A plan: tasks target the Jira project, with suggested deadlines that say their availability is assumed.
        var created = await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/plan", new { timeZone = "Europe/Berlin" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var planId = (await Json(created)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync($"/api/recommendations/{id}/plan", new { timeZone = "UTC" })).StatusCode);
        var plan = await Json(await s.Client.GetAsync($"/api/actions/plans/{planId}"));
        var tasks = plan.GetProperty("tasks").EnumerateArray().ToList();
        Assert.All(tasks, t =>
        {
            Assert.Equal("jira", t.GetProperty("targetConnector").GetString());
            Assert.Equal("DEL", t.GetProperty("targetContainer").GetString());
            Assert.Equal(JsonValueKind.String, t.GetProperty("due").ValueKind);
            Assert.Contains("assumed", t.GetProperty("dueExplanation").GetString());
        });
        var project = tasks[0].GetProperty("targetContainerId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null)).StatusCode);

        // One more task whose creation response gets lost on the way back.
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/tasks",
            new { title = "Verify retries [lose-response]", effortHours = 1, targetInstallationId = jira, targetContainerId = project })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/tasks",
            new { title = "Bad target", targetInstallationId = jira, targetContainerId = Guid.NewGuid() })).StatusCode);

        // Submit → approve; an edit afterwards withdraws the approval.
        Assert.Equal("pending_approval", (await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/submit", null))).GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { note = "ok" })).StatusCode);
        var approved = await Json(await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { note = "Go" }));
        Assert.Equal("approved", approved.GetProperty("plan").GetProperty("status").GetString());
        Assert.True(approved.GetProperty("plan").GetProperty("selfApproved").GetBoolean());
        var edited = await Json(await s.Client.PutAsJsonAsync($"/api/actions/plans/{planId}", new { hoursPerDay = 5 }));
        Assert.Equal("draft", edited.GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("plan").GetProperty("approvedBy").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null)).StatusCode);
        await s.Client.PostAsync($"/api/actions/plans/{planId}/submit", null);
        await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { note = "Go again" });
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync($"/api/actions/plans/{planId}/execute", null)).StatusCode);

        // Execute: tasks become Jira issues; the lost response leaves its task "creating", never duplicated.
        var before = api.Providers.JiraIssues.Count;
        var exec = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        var summary = exec.GetProperty("summary");
        Assert.Equal(tasks.Count, summary.GetProperty("created").GetInt32());
        Assert.Equal(1, summary.GetProperty("failed").GetInt32());
        Assert.Equal("attention", exec.GetProperty("plan").GetProperty("plan").GetProperty("status").GetString());
        var lost = exec.GetProperty("plan").GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("title").GetString()!.Contains("lose-response"));
        Assert.Equal("creating", lost.GetProperty("state").GetString());
        Assert.Contains("Outcome unknown", lost.GetProperty("lastError").GetString());
        Assert.Equal(before + tasks.Count + 1, api.Providers.JiraIssues.Count);
        var issue = api.Providers.JiraIssues.Values.First(i => i["fields"]!["summary"]!.GetValue<string>().StartsWith("Resolve blocker"));
        Assert.Contains("prudence", issue["fields"]!["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
        Assert.Equal(DateOnly.Parse(tasks[0].GetProperty("due").GetString()!).ToString("yyyy-MM-dd"), issue["fields"]!["duedate"]!.GetValue<string>());

        var retry = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        Assert.Equal(1, retry.GetProperty("summary").GetProperty("reused").GetInt32());
        Assert.Equal(before + tasks.Count + 1, api.Providers.JiraIssues.Count); // found by its marker, not created again
        var active = retry.GetProperty("plan");
        Assert.Equal("active", active.GetProperty("plan").GetProperty("status").GetString());
        Assert.All(active.GetProperty("tasks").EnumerateArray(), t => Assert.StartsWith("https://acme.atlassian.net/browse/DEL-", t.GetProperty("externalUrl").GetString()));
        Assert.Contains(active.GetProperty("executions").EnumerateArray(), e => e.GetProperty("status").GetString() == "reused");
        Assert.All(active.GetProperty("executions").EnumerateArray(), e => Assert.Equal(JsonValueKind.String, e.GetProperty("approvedBy").ValueKind));

        // Status comes from Jira: one done, then all done → plan and recommendation complete.
        var keys = active.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("externalKey").GetString()!).ToList();
        var ids = api.Providers.JiraIssues.Values.Where(i => keys.Contains(i["key"]!.GetValue<string>())).Select(i => i["id"]!.GetValue<string>()).ToList();
        api.Providers.SetJiraStatus(ids[0], "Done", "done");
        var partial = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/refresh", null));
        Assert.Equal(1, partial.GetProperty("summary").GetProperty("done").GetInt32());
        Assert.Equal("active", partial.GetProperty("plan").GetProperty("plan").GetProperty("status").GetString());
        foreach (var i in ids.Skip(1)) api.Providers.SetJiraStatus(i, "Done", "done");
        var done = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/refresh", null));
        Assert.True(done.GetProperty("summary").GetProperty("planCompleted").GetBoolean());
        Assert.All(done.GetProperty("plan").GetProperty("tasks").EnumerateArray(), t => Assert.Equal("provider", t.GetProperty("verifiedBy").GetString()));
        Assert.Equal("completed", (await Json(await s.Client.GetAsync($"/api/recommendations/{id}"))).GetProperty("recommendation").GetProperty("status").GetString());

        // Reopened in Jira → the plan is active again.
        api.Providers.SetJiraStatus(ids[0], "Reopened", "indeterminate");
        var reopened = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/refresh", null));
        Assert.Equal(1, reopened.GetProperty("summary").GetProperty("reopened").GetInt32());
        Assert.Equal("active", reopened.GetProperty("plan").GetProperty("plan").GetProperty("status").GetString());

        // Audit trail and tenant isolation.
        var audit = await Json(await s.Client.GetAsync("/api/audit?pageSize=200"));
        var actions = audit.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("recommendation.modified", actions);
        Assert.Contains("plan.approved", actions);
        Assert.Contains("plan.executed", actions);
        Assert.Contains("plan.retried", actions);
        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/actions/plans/{planId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/recommendations/{id}")).StatusCode);

        var overview = await Json(await s.Client.GetAsync("/api/overview"));
        Assert.Contains(overview.GetProperty("metrics").EnumerateArray(), m => m.GetProperty("key").GetString() == "pending_decisions" && m.GetProperty("kind").GetString() == "measured");
    }

    [Fact]
    public async Task Recommendations_that_lose_their_source_become_obsolete_and_rejections_stick()
    {
        var s = await api.RegisterAsync();
        var jira = await JiraAsync(s);
        await SeedAsync(s, jira);
        await api.ScanEventsAsync(s.OrganizationId);
        await api.RunDecisionsAsync(s.OrganizationId);
        var list = (await Json(await s.Client.GetAsync("/api/recommendations"))).GetProperty("items").EnumerateArray().ToList();
        var overdue = list.Single(r => r.GetProperty("title").GetString()!.Contains("deadline of DEL-803")).GetProperty("id").GetGuid();
        var unblock = list.Single(r => r.GetProperty("title").GetString()!.StartsWith("Unblock")).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsJsonAsync($"/api/recommendations/{overdue}/decision", new { action = "reject", reason = "Export is being dropped" })).StatusCode);

        // The blocked item finishes: its event clears, so the undecided recommendation becomes obsolete; the rejected one stays rejected.
        using (var scope = api.Services.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = s.OrganizationId; actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            foreach (var r in await db.RawRecords.Where(r => r.InstallationId == jira && (r.ExternalId == "8801" || r.ExternalId == "8802")).ToListAsync())
            {
                var o = JsonNode.Parse(r.Data)!.AsObject();
                o["fields"]!["status"] = Status("Done", "done");
                o["fields"]!["resolutiondate"] = Jira(DateTimeOffset.UtcNow);
                o["fields"]!["updated"] = Jira(DateTimeOffset.UtcNow);
                var json = o.ToJsonString();
                r.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), r.Title, r.SourceUrl, null, false, "jira", "1.0.0", Guid.NewGuid(), r.SearchText, DateTimeOffset.UtcNow);
            }
            await db.SaveChangesAsync();
        }
        await api.RunKnowledgeAsync(s.OrganizationId);
        await api.ScanEventsAsync(s.OrganizationId);
        var r2 = await api.RunDecisionsAsync(s.OrganizationId);
        Assert.True(r2.Obsolete >= 1);
        var u = (await Json(await s.Client.GetAsync($"/api/recommendations/{unblock}"))).GetProperty("recommendation");
        Assert.Equal("obsolete", u.GetProperty("status").GetString());
        Assert.Equal("rejected", (await Json(await s.Client.GetAsync($"/api/recommendations/{overdue}"))).GetProperty("recommendation").GetProperty("status").GetString());

        // Reopen and defer.
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsJsonAsync($"/api/recommendations/{overdue}/decision", new { action = "reopen", reason = "Scope back in" })).StatusCode);
        var defer = await s.Client.PostAsJsonAsync($"/api/recommendations/{overdue}/decision", new { action = "defer", reason = "After release", deferUntil = DateTimeOffset.UtcNow.AddDays(7).ToString("yyyy-MM-dd") });
        Assert.Equal("deferred", (await Json(defer)).GetProperty("status").GetString());

        // A manual recommendation, validated.
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync("/api/recommendations", new { title = "x", problem = "" })).StatusCode);
        var manual = await s.Client.PostAsJsonAsync("/api/recommendations", new { title = "Hire a QA contractor", problem = "Regression testing is the bottleneck.", urgency = "high", tasks = new[] { new { title = "Write the QA brief", effortHours = 3 } } });
        Assert.Equal(HttpStatusCode.Created, manual.StatusCode);
        // Manual recommendations are never made obsolete by the engine.
        await api.RunDecisionsAsync(s.OrganizationId);
        var mid = (await Json(manual)).GetProperty("id").GetGuid();
        Assert.Equal("proposed", (await Json(await s.Client.GetAsync($"/api/recommendations/{mid}"))).GetProperty("recommendation").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Calendar_events_need_separate_consent_respect_free_busy_and_never_complete_tasks()
    {
        var s = await api.RegisterAsync();
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "google-calendar" });
        var body = await Json(res);
        var cal = body.GetProperty("installationId").GetGuid();
        var query = HttpUtility.ParseQueryString(new Uri(body.GetProperty("authorizationUrl").GetString()!).Query);
        Assert.Contains("calendar.readonly", query["scope"]);
        Assert.DoesNotContain("calendar.events", query["scope"]);
        var browser = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        api.Providers.PkceChallenges["cal-code-1"] = query["code_challenge"]!;
        api.Providers.CodeScopes["cal-code-1"] = "openid email https://www.googleapis.com/auth/calendar.readonly";
        var cb = await browser.GetAsync($"/api/integrations/oauth/callback?state={Uri.EscapeDataString(query["state"]!)}&code=cal-code-1");
        Assert.Contains("oauth=connected", cb.Headers.Location!.ToString());
        Assert.Equal(1, (await Json(await s.Client.PostAsync($"/api/integrations/{cal}/discover", null))).GetProperty("found").GetInt32());

        var targets = await Json(await s.Client.GetAsync("/api/actions/targets"));
        var calTarget = targets.GetProperty("calendars").EnumerateArray().Single();
        Assert.False(calTarget.GetProperty("canWrite").GetBoolean());

        // Everything until the day after tomorrow is busy.
        var busyEnd = DateTimeOffset.UtcNow.Date.AddDays(2);
        api.Providers.Busy.Add((DateTimeOffset.UtcNow.AddDays(-1), new DateTimeOffset(busyEnd, TimeSpan.Zero)));

        var manual = await Json(await s.Client.PostAsJsonAsync("/api/recommendations", new { title = "Prepare the release review", problem = "The release needs a review.", tasks = new[] { new { title = "Write release notes", effortHours = 2 } } }));
        var rid = manual.GetProperty("id").GetGuid();
        await s.Client.PostAsJsonAsync($"/api/recommendations/{rid}/decision", new { action = "accept" });
        var planId = (await Json(await s.Client.PostAsJsonAsync($"/api/recommendations/{rid}/plan", new { timeZone = "UTC" }))).GetProperty("id").GetGuid();
        var plan = await Json(await s.Client.GetAsync($"/api/actions/plans/{planId}"));
        var checkpoint = plan.GetProperty("bookings").EnumerateArray().Single().GetProperty("booking");
        Assert.Equal("checkpoint", checkpoint.GetProperty("kind").GetString());
        Assert.Equal("measured", checkpoint.GetProperty("availability").GetString());
        Assert.True(checkpoint.GetProperty("start").GetDateTimeOffset() >= new DateTimeOffset(busyEnd, TimeSpan.Zero));
        Assert.Empty(checkpoint.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(3, checkpoint.GetProperty("alternatives").GetArrayLength());
        var bid = checkpoint.GetProperty("id").GetGuid();

        // Moving it into busy time shows the conflict; asking for the first free slot fixes it.
        var moved = await Json(await s.Client.PutAsJsonAsync($"/api/actions/plans/{planId}/bookings/{bid}", new { start = DateTimeOffset.UtcNow.AddHours(1) }));
        Assert.NotEmpty(moved.GetProperty("bookings").EnumerateArray().Single().GetProperty("booking").GetProperty("conflicts").EnumerateArray());
        await s.Client.PutAsJsonAsync($"/api/actions/plans/{planId}/bookings/{bid}", new { pickFirstFree = true, attendees = new[] { "lee@example.test" } });

        await s.Client.PostAsync($"/api/actions/plans/{planId}/submit", null);
        await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/approve", new { });
        var first = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        Assert.Equal(1, first.GetProperty("summary").GetProperty("eventsFailed").GetInt32());
        Assert.Equal(1, first.GetProperty("summary").GetProperty("tracked").GetInt32());
        var failed = first.GetProperty("plan").GetProperty("bookings").EnumerateArray().Single().GetProperty("booking");
        Assert.Contains("Scheduling access was not granted", failed.GetProperty("lastError").GetString());
        Assert.Empty(api.Providers.CalendarEvents.Keys.Where(k => k == failed.GetProperty("id").GetGuid().ToString("N")));

        // Grant scheduling access separately, then retry.
        var start = await Json(await s.Client.PostAsJsonAsync($"/api/integrations/{cal}/oauth/start", new { access = "scheduling" }));
        var q2 = HttpUtility.ParseQueryString(new Uri(start.GetProperty("authorizationUrl").GetString()!).Query);
        Assert.Contains("calendar.events", q2["scope"]);
        api.Providers.PkceChallenges["cal-code-2"] = q2["code_challenge"]!;
        api.Providers.CodeScopes["cal-code-2"] = "openid email https://www.googleapis.com/auth/calendar.readonly https://www.googleapis.com/auth/calendar.events";
        await browser.GetAsync($"/api/integrations/oauth/callback?state={Uri.EscapeDataString(q2["state"]!)}&code=cal-code-2");
        Assert.True((await Json(await s.Client.GetAsync("/api/actions/targets"))).GetProperty("calendars").EnumerateArray().Single().GetProperty("canWrite").GetBoolean());

        var second = await Json(await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null));
        Assert.Equal(1, second.GetProperty("summary").GetProperty("events").GetInt32());
        var scheduled = second.GetProperty("plan").GetProperty("bookings").EnumerateArray().Single().GetProperty("booking");
        Assert.Equal("scheduled", scheduled.GetProperty("state").GetString());
        var ev = api.Providers.CalendarEvents["prd" + bid.ToString("N")];
        Assert.Equal("lee@example.test", ev["attendees"]![0]!["email"]!.GetValue<string>());
        Assert.Equal(planId.ToString(), ev["extendedProperties"]!["private"]!["prudencePlan"]!.GetValue<string>());

        // A scheduled event never completes the task: the PRUDENCE-only task stays open until a person marks it done.
        var task = second.GetProperty("plan").GetProperty("tasks").EnumerateArray().Single();
        Assert.Equal("created", task.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsync($"/api/actions/plans/{planId}/execute", null)).StatusCode);

        // Rescheduling an existing event updates it in place (same id).
        var alt = scheduled.GetProperty("alternatives").EnumerateArray().First().GetProperty("start").GetDateTimeOffset();
        var re = await Json(await s.Client.PutAsJsonAsync($"/api/actions/plans/{planId}/bookings/{bid}", new { start = alt }));
        Assert.Equal("scheduled", re.GetProperty("bookings").EnumerateArray().Single().GetProperty("booking").GetProperty("state").GetString());
        Assert.Equal(1, api.Providers.CalendarEvents["prd" + bid.ToString("N")]["updatedCount"]!.GetValue<int>());

        var completed = await Json(await s.Client.PostAsJsonAsync($"/api/actions/plans/{planId}/tasks/{task.GetProperty("id").GetGuid()}/complete", new { note = "Published" }));
        Assert.Equal("manual", completed.GetProperty("tasks").EnumerateArray().Single().GetProperty("verifiedBy").GetString());
        Assert.Equal("completed", completed.GetProperty("plan").GetProperty("status").GetString());

        var calendar = await Json(await s.Client.GetAsync("/api/calendar"));
        Assert.Single(calendar.GetProperty("bookings").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await s.Client.DeleteAsync($"/api/actions/plans/{planId}/bookings/{bid}")).StatusCode);
        Assert.Equal("cancelled", api.Providers.CalendarEvents["prd" + bid.ToString("N")]["status"]!.GetValue<string>());
    }
}
