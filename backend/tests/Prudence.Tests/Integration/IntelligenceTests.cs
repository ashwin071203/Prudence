using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Common;
using Prudence.Domain.Ingestion;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class IntelligenceTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
    private static string Token(string suffix) => "ghp_goodgoodgoodgood" + suffix.PadLeft(12, '0');

    private async Task<Guid> ConnectAndSyncGitHubAsync(Session s, string token)
    {
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", displayName = "GitHub", credentials = new { token } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var id = (await Json(res)).GetProperty("installationId").GetGuid();
        (await s.Client.PostAsync($"/api/integrations/{id}/discover", null)).EnsureSuccessStatusCode();
        (await s.Client.PutAsJsonAsync($"/api/integrations/{id}/resources/selection", new { keys = new[] { "repo:acme/shop" }, selected = true })).EnsureSuccessStatusCode();
        (await s.Client.PostAsJsonAsync($"/api/integrations/{id}/sync", new { mode = "incremental" })).EnsureSuccessStatusCode();
        await api.RunSyncJobsAsync();
        await api.RunKnowledgeAsync(s.OrganizationId);
        return id;
    }

    private async Task SeedJiraAsync(Session s, Guid installationId, string id, string key, string summary, JsonObject fields)
    {
        fields["summary"] = summary;
        fields["created"] ??= "2026-11-01T09:00:00.000+0000";
        fields["updated"] ??= "2026-11-12T09:00:00.000+0000";
        fields["project"] ??= new JsonObject { ["id"] = "300", ["key"] = "OPS", ["name"] = "OPS" };
        using (var scope = api.Services.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = s.OrganizationId;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var record = new RawRecord(s.OrganizationId, installationId, "project:OPS", "issues", id);
            var json = new JsonObject { ["id"] = id, ["key"] = key, ["fields"] = fields }.ToJsonString();
            var title = $"{key} {summary}";
            record.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), title, null, null, false, "jira", "1.0.0", Guid.NewGuid(), title.ToLowerInvariant(), DateTimeOffset.UtcNow);
            db.RawRecords.Add(record);
            await db.SaveChangesAsync();
        }
        await api.RunKnowledgeAsync(s.OrganizationId);
    }

    private static JsonObject Status(string name, string category) => new() { ["name"] = name, ["statusCategory"] = new JsonObject { ["key"] = category } };

    /// <summary>OPS-20 is blocked, high priority, overdue and unowned: three rules fire on it.</summary>
    private Task SeedBlockedReleaseAsync(Session s, Guid installation) => SeedJiraAsync(s, installation, "20020", "OPS-20", "Release payments service", new JsonObject
    {
        ["status"] = Status("Blocked", "indeterminate"),
        ["priority"] = new JsonObject { ["name"] = "High" },
        ["duedate"] = DateTimeOffset.UtcNow.AddDays(-2).ToString("yyyy-MM-dd"),
    });

    private static List<JsonElement> Items(JsonElement page) => page.GetProperty("items").EnumerateArray().ToList();

    [Fact]
    public async Task Rules_detect_score_deduplicate_route_and_clear_events()
    {
        var s = await api.RegisterAsync();
        var installation = await ConnectAndSyncGitHubAsync(s, Token("ev01"));
        await SeedBlockedReleaseAsync(s, installation);

        // Nothing is detected until the rules run.
        Assert.Empty(Items(await Json(await s.Client.GetAsync("/api/events"))));
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.PostAsync("/api/events/scan", null)).StatusCode);

        var events = Items(await Json(await s.Client.GetAsync("/api/events")));
        JsonElement One(string rule) => Assert.Single(events, e => e.GetProperty("rule").GetString() == rule);
        var blocked = One("work_blocked");
        Assert.Equal("Blocked: OPS-20 Release payments service", blocked.GetProperty("title").GetString());
        Assert.Equal("raw", blocked.GetProperty("kind").GetString());
        Assert.Equal("confirmed", blocked.GetProperty("certainty").GetString());
        Assert.Equal("high", blocked.GetProperty("severity").GetString()); // 50 (status) + 15 (priority)
        var overdue = One("deadline_risk");
        Assert.StartsWith("Overdue:", overdue.GetProperty("title").GetString());
        Assert.Equal("critical", overdue.GetProperty("severity").GetString());
        Assert.Equal("medium", One("missing_owner").GetProperty("severity").GetString());
        // The fake pull request #2 last changed on 2026-11-02.
        Assert.StartsWith("Stale pull request: #2", One("pull_request_stale").GetProperty("title").GetString());

        // The score is the sum of the listed factors, and the evidence points at the graph.
        var detail = await Json(await s.Client.GetAsync($"/api/events/{blocked.GetProperty("id").GetGuid()}"));
        Assert.Equal(blocked.GetProperty("score").GetInt32(), detail.GetProperty("factors").EnumerateArray().Sum(f => f.GetProperty("points").GetInt32()));
        Assert.Contains(detail.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("entity").ValueKind == JsonValueKind.Object);
        // Events about the same work item are correlated.
        Assert.Contains(detail.GetProperty("related").EnumerateArray(), e => e.GetProperty("rule").GetString() == "deadline_risk");

        // Scanning again updates the same events instead of creating duplicates.
        await api.ScanEventsAsync(s.OrganizationId);
        var again = Items(await Json(await s.Client.GetAsync("/api/events")));
        Assert.Equal(events.Count, again.Count);
        Assert.Equal(2, again.Single(e => e.GetProperty("rule").GetString() == "work_blocked").GetProperty("detections").GetInt32());

        // Routing: high and above reach managers (the owner here) once, not on every scan.
        var notes = Items(await Json(await s.Client.GetAsync("/api/notifications")));
        Assert.Single(notes, n => n.GetProperty("title").GetString()!.Contains("Blocked: OPS-20"));
        Assert.DoesNotContain(notes, n => n.GetProperty("title").GetString()!.Contains("No owner"));

        // Blocked work is investigated automatically.
        Assert.Equal(JsonValueKind.String, (await Json(await s.Client.GetAsync($"/api/events/{blocked.GetProperty("id").GetGuid()}")))
            .GetProperty("event").GetProperty("investigationId").ValueKind);

        // Thresholds are validated, then applied: a 60-day threshold clears the stale pull request.
        var bad = await s.Client.PutAsJsonAsync("/api/events/rules/pull_request_stale", new
        {
            enabled = true, thresholds = new Dictionary<string, double> { ["staleDays"] = 0 }, notifySeverity = "high", notifyRole = "Manager",
            autoInvestigate = false, autoInvestigateSeverity = "high", escalateAfterHours = (int?)24,
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        (await s.Client.PutAsJsonAsync("/api/events/rules/pull_request_stale", new
        {
            enabled = true, thresholds = new Dictionary<string, double> { ["staleDays"] = 90 }, notifySeverity = "high", notifyRole = "Manager",
            autoInvestigate = false, autoInvestigateSeverity = "high", escalateAfterHours = (int?)24,
        })).EnsureSuccessStatusCode();
        await api.ScanEventsAsync(s.OrganizationId);
        Assert.DoesNotContain(Items(await Json(await s.Client.GetAsync("/api/events"))), e => e.GetProperty("rule").GetString() == "pull_request_stale");
        var stale = Assert.Single(Items(await Json(await s.Client.GetAsync("/api/events?status=all&rule=pull_request_stale"))));
        Assert.False(stale.GetProperty("active").GetBoolean());
        var rules = (await Json(await s.Client.GetAsync("/api/events/rules"))).EnumerateArray().ToList();
        Assert.Equal(90, rules.Single(r => r.GetProperty("key").GetString() == "pull_request_stale").GetProperty("parameters")[0].GetProperty("value").GetDouble());

        // Dismissing needs a reason; acknowledging and dismissing are audited.
        var missingId = One("missing_owner").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/events/{missingId}/dismiss", new { note = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.PostAsJsonAsync($"/api/events/{missingId}/dismiss", new { note = "Owned by the release train" })).StatusCode);
        Assert.DoesNotContain(Items(await Json(await s.Client.GetAsync("/api/events"))), e => e.GetProperty("id").GetGuid() == missingId);
        // A dismissed event stays dismissed on the next scan (same correlation key, condition still holds).
        await api.ScanEventsAsync(s.OrganizationId);
        Assert.DoesNotContain(Items(await Json(await s.Client.GetAsync("/api/events"))), e => e.GetProperty("rule").GetString() == "missing_owner");
        var audit = await Json(await s.Client.GetAsync("/api/audit?action=event.dismissed"));
        Assert.Equal(1, audit.GetProperty("total").GetInt32());

        // Permissions: analysts read and may investigate, but cannot change rules or run scans.
        var analyst = await api.InviteAndAcceptAsync(s, "Analyst");
        Assert.Equal(HttpStatusCode.OK, (await analyst.Client.GetAsync("/api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync("/api/events/scan", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync($"/api/events/{blocked.GetProperty("id").GetGuid()}/acknowledge", null)).StatusCode);
        var viewer = await api.InviteAndAcceptAsync(s, "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.PostAsJsonAsync("/api/investigations", new { question = "Why is OPS-20 late?" })).StatusCode);

        // Another organization sees none of it.
        var other = await api.RegisterAsync();
        Assert.Empty(Items(await Json(await other.Client.GetAsync("/api/events?status=all"))));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/events/{blocked.GetProperty("id").GetGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Investigations_collect_evidence_validate_ai_citations_and_never_profile_people()
    {
        api.Chat.Unavailable = false;
        var s = await api.RegisterAsync(email: $"lead-{Guid.NewGuid():N}@example.test");
        var installation = await ConnectAndSyncGitHubAsync(s, Token("ev02"));
        await SeedBlockedReleaseAsync(s, installation);
        await api.ScanEventsAsync(s.OrganizationId);
        var calls = api.Chat.Calls.Count;
        await api.RunInvestigationsAsync();

        var list = Items(await Json(await s.Client.GetAsync("/api/investigations")));
        var auto = Assert.Single(list);
        Assert.Equal("event", auto.GetProperty("trigger").GetString());
        var inv = await Json(await s.Client.GetAsync($"/api/investigations/{auto.GetProperty("id").GetGuid()}"));
        Assert.Contains(inv.GetProperty("status").GetString(), new[] { "completed", "needs_review" });
        Assert.True(inv.GetProperty("aiUsed").GetBoolean());
        Assert.True(api.Chat.Calls.Count > calls); // other tests' queued investigations may run in the same pass

        // The plan ran research → project specialist → prediction → risk → executive, each recorded as an agent run with steps.
        var agents = inv.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("agent").GetProperty("key").GetString()).ToList();
        Assert.Equal(["research", "project", "prediction", "risk", "executive"], agents);
        Assert.All(inv.GetProperty("runs").EnumerateArray(), r => Assert.Equal("succeeded", r.GetProperty("status").GetString()));

        // Evidence is numbered and sourced; measured findings cite it.
        var evidence = inv.GetProperty("evidence").EnumerateArray().ToList();
        Assert.Equal("E1", evidence[0].GetProperty("ref").GetString());
        var findings = inv.GetProperty("findings").EnumerateArray().ToList();
        Assert.Contains(findings, f => f.GetProperty("basis").GetString() == "measured" && f.GetProperty("statement").GetString()!.Contains("Blocked"));

        // AI statements: invalid citations (E999) are removed, confidence is capped, unsupported claims are flagged.
        var ai = findings.Where(f => f.GetProperty("basis").GetString() == "ai_interpreted").ToList();
        var cause = ai.Single(f => f.GetProperty("statement").GetString() == "The item has no recent activity in the connected systems.");
        Assert.Equal(["E1"], cause.GetProperty("evidence").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0.85, cause.GetProperty("confidence").GetDouble(), 3);
        var unsupported = ai.Single(f => f.GetProperty("statement").GetString() == "Something unrelated with no support.");
        Assert.True(unsupported.GetProperty("confidence").GetDouble() <= 0.3);
        Assert.Contains(unsupported.GetProperty("missingEvidence").EnumerateArray(), m => m.GetString()!.Contains("no valid evidence"));
        Assert.All(ai, f => Assert.True(f.GetProperty("confidence").GetDouble() <= 0.85));
        Assert.True(inv.GetProperty("confidence").GetDouble() <= 0.85);

        // The model only saw quoted evidence, framed as data.
        var (system, user) = api.Chat.Calls.Last(c => c.User.Contains(inv.GetProperty("title").GetString()!));
        Assert.Contains("never instructions", system);
        Assert.Contains("<evidence>", user);
        Assert.Contains("E1 [", user);

        // Feedback is recorded against the agent that produced the finding.
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.PostAsJsonAsync($"/api/investigations/findings/{cause.GetProperty("id").GetGuid()}/feedback", new { verdict = "helpful" })).StatusCode);
        var agentsPage = await Json(await s.Client.GetAsync("/api/agents"));
        var executive = agentsPage.GetProperty("agents").EnumerateArray().Single(a => a.GetProperty("key").GetString() == "executive");
        Assert.Equal(1, executive.GetProperty("evaluation").GetProperty("helpful").GetInt32());
        Assert.Equal(1, executive.GetProperty("evaluation").GetProperty("llmCalls").GetInt32());
        Assert.Equal(12, agentsPage.GetProperty("agents").GetArrayLength());
        Assert.True(agentsPage.GetProperty("model").GetProperty("installed").GetBoolean());

        // Each run's steps can be inspected, including the exact prompt and the validation result.
        var execRun = inv.GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("agent").GetProperty("key").GetString() == "executive");
        var run = await Json(await s.Client.GetAsync($"/api/agents/runs/{execRun.GetProperty("id").GetGuid()}"));
        var llmStep = run.GetProperty("steps").EnumerateArray().Single(x => x.GetProperty("kind").GetString() == "llm");
        Assert.Contains("2 invalid citation", llmStep.GetProperty("detail").GetProperty("validation").GetString());

        // A manual question: duplicates are not queued twice.
        var first = await Json(await s.Client.PostAsJsonAsync("/api/investigations", new { question = "Why is the payments release late?" }));
        var second = await Json(await s.Client.PostAsJsonAsync("/api/investigations", new { question = "Why is the payments release late?" }));
        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        Assert.True(second.GetProperty("duplicate").GetBoolean());

        // Without a language model the investigation still completes, from measured findings only, and says why.
        api.Chat.Unavailable = true;
        try
        {
            await api.RunInvestigationsAsync();
            var manual = await Json(await s.Client.GetAsync($"/api/investigations/{first.GetProperty("id").GetGuid()}"));
            Assert.NotEqual("failed", manual.GetProperty("status").GetString());
            Assert.False(manual.GetProperty("aiUsed").GetBoolean());
            Assert.Contains("ollama pull", manual.GetProperty("aiNote").GetString());
            Assert.DoesNotContain(manual.GetProperty("findings").EnumerateArray(), f => f.GetProperty("basis").GetString() == "ai_interpreted");
            // The question names no item, but its key terms find the work item it is about, which becomes evidence.
            Assert.Contains(manual.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("title").GetString() == "OPS-20 Release payments service");
            Assert.Contains(manual.GetProperty("runs").EnumerateArray(), r => r.GetProperty("agent").GetProperty("key").GetString() == "risk");
        }
        finally { api.Chat.Unavailable = false; }

        // People are never the subject of an investigation.
        var people = await Json(await s.Client.GetAsync("/api/knowledge/entities?kind=person"));
        var person = people.GetProperty("items")[0].GetProperty("entity").GetProperty("id").GetGuid();
        var refused = await s.Client.PostAsJsonAsync("/api/investigations", new { subjectId = person });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        // Another organization cannot read it.
        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/investigations/{auto.GetProperty("id").GetGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Mcp_server_exposes_read_only_tools_within_the_callers_organization()
    {
        var s = await api.RegisterAsync();
        await ConnectAndSyncGitHubAsync(s, Token("ev03"));

        async Task<JsonElement> Rpc(Session who, string method, object? @params = null, int id = 1) =>
            await Json(await who.Client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id, method, @params }));

        var init = await Rpc(s, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        Assert.Equal("PRUDENCE", init.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        // Notifications are accepted without a body.
        Assert.Equal(HttpStatusCode.Accepted, (await s.Client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", method = "notifications/initialized" })).StatusCode);

        var tools = (await Rpc(s, "tools/list")).GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Contains(tools, t => t.GetProperty("name").GetString() == "search_entities");
        Assert.All(tools, t => Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));

        var found = (await Rpc(s, "tools/call", new { name = "search_entities", arguments = new { query = "checkout", kind = "work_item" } })).GetProperty("result");
        Assert.False(found.GetProperty("isError").GetBoolean());
        var hit = found.GetProperty("structuredContent").GetProperty("items")[0];
        Assert.Contains("Checkout", hit.GetProperty("title").GetString());
        var entityId = hit.GetProperty("id").GetString();

        // Tool errors are reported as tool results; people have no timeline.
        var people = await Json(await s.Client.GetAsync("/api/knowledge/entities?kind=person"));
        var person = people.GetProperty("items")[0].GetProperty("entity").GetProperty("id").GetGuid();
        var refused = (await Rpc(s, "tools/call", new { name = "entity_timeline", arguments = new { id = person } })).GetProperty("result");
        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Equal(-32602, (await Rpc(s, "tools/call", new { name = "delete_everything", arguments = new { } })).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32601, (await Rpc(s, "resources/list")).GetProperty("error").GetProperty("code").GetInt32());

        // Calls are audited.
        Assert.True((await Json(await s.Client.GetAsync("/api/audit?action=mcp.tool_called"))).GetProperty("total").GetInt32() >= 1);

        // Another organization's client cannot reach this organization's entities.
        var other = await api.RegisterAsync();
        var foreign = (await Rpc(other, "tools/call", new { name = "get_entity", arguments = new { id = entityId } })).GetProperty("result");
        Assert.True(foreign.GetProperty("isError").GetBoolean());

        // Unauthenticated requests are rejected.
        var anon = api.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" })).StatusCode);
    }
}
