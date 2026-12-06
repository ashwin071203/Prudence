using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prudence.Api.Common;
using Prudence.Domain.Ingestion;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Tests.Integration;

[Collection("api")]
public sealed class PredictionTests(ApiFixture api)
{
    private static async Task<JsonElement> Json(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
    private static List<JsonElement> Items(JsonElement page) => page.GetProperty("items").EnumerateArray().ToList();
    private static string Jira(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'");

    private async Task<Guid> InstallationAsync(Session s, string suffix)
    {
        var res = await s.Client.PostAsJsonAsync("/api/integrations", new { connectorKey = "github", displayName = "GitHub", credentials = new { token = "ghp_goodgoodgoodgood" + suffix.PadLeft(12, '0') } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Json(res)).GetProperty("installationId").GetGuid();
    }

    /// <summary>Writes Jira issue records (as a sync would) and normalizes them.</summary>
    private async Task SeedAsync(Session s, Guid installation, IEnumerable<(string Id, string Key, string Summary, JsonObject Fields)> issues)
    {
        using (var scope = api.Services.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = s.OrganizationId;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            foreach (var (id, key, summary, fields) in issues)
            {
                fields["summary"] = summary;
                fields["updated"] ??= Jira(DateTimeOffset.UtcNow.AddDays(-1));
                fields["project"] ??= new JsonObject { ["id"] = "500", ["key"] = "DEL", ["name"] = "Delivery" };
                var json = new JsonObject { ["id"] = id, ["key"] = key, ["fields"] = fields }.ToJsonString();
                var title = $"{key} {summary}";
                var record = await db.RawRecords.SingleOrDefaultAsync(r => r.InstallationId == installation && r.ExternalId == id);
                if (record is null) { record = new RawRecord(s.OrganizationId, installation, "project:DEL", "issues", id); db.RawRecords.Add(record); }
                record.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), title, null, null, false, "jira", "1.0.0", Guid.NewGuid(), title.ToLowerInvariant(), DateTimeOffset.UtcNow);
            }
            await db.SaveChangesAsync();
        }
        await api.RunKnowledgeAsync(s.OrganizationId);
    }

    private static JsonObject Status(string name, string category) => new() { ["name"] = name, ["statusCategory"] = new JsonObject { ["key"] = category } };

    /// <summary>
    /// Completed issues spread over the last ~20 weeks: durations 2–14 days, due 8 days after creation (so about 3 in 7
    /// were late), and the newest completions inside the last 12 weeks so throughput is measurable.
    /// </summary>
    private static IEnumerable<(string, string, string, JsonObject)> Done(int from, int count)
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = from; i < from + count; i++)
        {
            var created = now.AddDays(-140 + i * 3);
            var duration = 2 + i % 7 * 2;
            yield return ($"{9000 + i}", $"DEL-{i}", $"Delivered change {i}", new JsonObject
            {
                ["status"] = Status("Done", "done"),
                ["created"] = Jira(created),
                ["resolutiondate"] = Jira(created.AddDays(duration)),
                ["duedate"] = created.AddDays(8).ToString("yyyy-MM-dd"),
                ["priority"] = new JsonObject { ["name"] = (i % 3) switch { 0 => "High", 1 => "Medium", _ => "Low" } },
                ["issuetype"] = new JsonObject { ["name"] = i % 4 == 0 ? "Bug" : "Story" },
            });
        }
    }

    private static IEnumerable<(string, string, string, JsonObject)> Open()
    {
        var now = DateTimeOffset.UtcNow;
        yield return ("9901", "DEL-901", "Open: payment retries", new JsonObject
        {
            ["status"] = Status("In Progress", "indeterminate"), ["created"] = Jira(now.AddDays(-3)), ["duedate"] = now.AddDays(10).ToString("yyyy-MM-dd"),
            ["priority"] = new JsonObject { ["name"] = "High" },
        });
        yield return ("9902", "DEL-902", "Open: refund flow", new JsonObject
        {
            ["status"] = Status("To Do", "new"), ["created"] = Jira(now.AddDays(-2)),
            ["issuelinks"] = new JsonArray(new JsonObject { ["type"] = new JsonObject { ["name"] = "Blocks" }, ["inwardIssue"] = new JsonObject { ["id"] = "9901", ["key"] = "DEL-901" } }),
        });
        yield return ("9903", "DEL-903", "Open: invoice export", new JsonObject
        {
            ["status"] = Status("To Do", "new"), ["created"] = Jira(now.AddDays(-1)), ["duedate"] = now.AddDays(-1).ToString("yyyy-MM-dd"),
        });
    }

    [Fact]
    public async Task Predictions_fall_back_to_history_then_train_score_forecast_and_track_outcomes()
    {
        var s = await api.RegisterAsync();
        var installation = await InstallationAsync(s, "pr01");

        // Nothing synchronized: no models, no predictions, and the overview says so.
        var empty = await Json(await s.Client.GetAsync("/api/predictions/overview"));
        Assert.Equal(0, empty.GetProperty("workItems").GetProperty("total").GetInt32());
        Assert.All(empty.GetProperty("kinds").EnumerateArray(), k => Assert.Equal(JsonValueKind.Null, k.GetProperty("active").ValueKind));
        Assert.True(empty.GetProperty("ml").GetProperty("reachable").GetBoolean());

        // 14 completed items: too few to train (the service needs 30), enough for measured history.
        await SeedAsync(s, installation, Done(0, 14).Concat(Open()));
        var first = await Json(await s.Client.PostAsJsonAsync("/api/predictions/run", new { retrain = true }));
        Assert.Contains(first.GetProperty("trained").EnumerateArray(), t => t.GetString() == "completion_time v1: insufficient_data");
        var models = (await Json(await s.Client.GetAsync("/api/predictions/models"))).EnumerateArray().ToList();
        var insufficient = models.Single(m => m.GetProperty("kind").GetString() == "completion_time");
        Assert.Equal("insufficient_data", insufficient.GetProperty("status").GetString());
        Assert.Contains("at least 30", insufficient.GetProperty("reason").GetString());
        Assert.False(insufficient.GetProperty("active").GetBoolean());
        Assert.Equal(14, insufficient.GetProperty("dataSummary").GetProperty("examples").GetInt32());

        var history = Items(await Json(await s.Client.GetAsync("/api/predictions?kind=completion_time")));
        Assert.Equal(3, history.Count);
        Assert.All(history, p =>
        {
            Assert.Equal("history", p.GetProperty("basis").GetString());
            Assert.Contains("not a model", p.GetProperty("note").GetString());
            Assert.True(p.GetProperty("lower").GetDouble() <= p.GetProperty("value").GetDouble());
        });
        // Re-running with unchanged data adds no duplicate predictions or model versions.
        var again = await api.RunPredictionsAsync(s.OrganizationId);
        Assert.Equal(0, again.Scored);
        Assert.Empty(again.Trained);

        // Enough history: both models train; training rows use creation-time features in time order.
        api.Ml.Trains.Clear();
        await SeedAsync(s, installation, Done(14, 26));
        var run = await Json(await s.Client.PostAsJsonAsync("/api/predictions/run", new { retrain = true }));
        Assert.Contains(run.GetProperty("trained").EnumerateArray(), t => t.GetString() == "completion_time v2: ready");
        Assert.Contains(run.GetProperty("trained").EnumerateArray(), t => t.GetString() == "deadline_risk v2: ready");
        var regression = api.Ml.Trains.Single(t => t.Task == "regression");
        Assert.Equal(40, regression.Rows.Count);
        Assert.Equal(10, regression.Names.Count);
        Assert.Equal(regression.Timestamps.OrderBy(t => t), regression.Timestamps);
        Assert.All(regression.Labels, l => Assert.InRange(l, 1.9, 14.1));
        // The first item had no earlier completions in its project, so its "median before" feature is missing, not invented.
        Assert.Null(regression.Rows[0][7]);
        var classification = api.Ml.Trains.Single(t => t.Task == "classification");
        Assert.Equal(12, classification.Names.Count);
        Assert.Equal(40 + 1, classification.Rows.Count); // completed items with due dates + the open overdue DEL-903 (known miss)
        Assert.Equal(1.0, classification.Labels[^1]);

        var completion = Items(await Json(await s.Client.GetAsync("/api/predictions?kind=completion_time")));
        Assert.Equal(3, completion.Count);
        Assert.All(completion, p => { Assert.Equal("model", p.GetProperty("basis").GetString()); Assert.Equal(10, p.GetProperty("value").GetDouble()); });
        Assert.Equal(2, completion[0].GetProperty("modelVersion").GetInt32());
        // Only items whose due date is still ahead get a deadline-risk estimate.
        var risk = Assert.Single(Items(await Json(await s.Client.GetAsync("/api/predictions?kind=deadline_risk"))));
        Assert.Equal("DEL-901 Open: payment retries", risk.GetProperty("subject").GetProperty("title").GetString());
        Assert.Equal(0.7, risk.GetProperty("probability").GetDouble());
        Assert.NotEmpty(risk.GetProperty("factors").EnumerateArray());

        // Weekly intake forecast for the project, with its measured history beside it.
        var forecast = Assert.Single(Items(await Json(await s.Client.GetAsync("/api/predictions/forecasts"))));
        Assert.Equal(4, forecast.GetProperty("points").GetArrayLength());
        Assert.True(forecast.GetProperty("history").GetArrayLength() >= 8);
        Assert.Equal("baseline_mean_4_weeks", forecast.GetProperty("factors").GetProperty("algorithm").GetString());

        // Entity view and overview.
        var subjectId = risk.GetProperty("subject").GetProperty("id").GetGuid();
        var entity = await Json(await s.Client.GetAsync($"/api/predictions/entity/{subjectId}"));
        Assert.Equal(2, entity.GetProperty("latest").GetArrayLength());
        var overview = await Json(await s.Client.GetAsync("/api/predictions/overview"));
        var overdue = overview.GetProperty("indicators").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "overdue");
        Assert.Equal(1, overdue.GetProperty("count").GetInt32());
        var platform = await Json(await s.Client.GetAsync("/api/overview"));
        var metric = platform.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("key").GetString() == "deadline_risk_items");
        Assert.Equal(1, metric.GetProperty("value").GetDouble());
        Assert.Equal("estimated", metric.GetProperty("kind").GetString());

        // DEL-901 finishes after 4 days: its predictions are compared with what happened.
        var created = DateTimeOffset.UtcNow.AddDays(-5);
        await SeedAsync(s, installation, [("9901", "DEL-901", "Open: payment retries", new JsonObject
        {
            ["status"] = Status("Done", "done"), ["created"] = Jira(created), ["resolutiondate"] = Jira(created.AddDays(4)), ["duedate"] = DateTimeOffset.UtcNow.AddDays(10).ToString("yyyy-MM-dd"),
            ["priority"] = new JsonObject { ["name"] = "High" },
        })]);
        var resolved = await api.RunPredictionsAsync(s.OrganizationId);
        Assert.True(resolved.Resolved >= 3); // completion (history + model) and deadline risk
        var accuracy = await Json(await s.Client.GetAsync("/api/predictions/accuracy"));
        var byKind = accuracy.GetProperty("byKind").EnumerateArray().ToList();
        var modelCompletion = byKind.Single(a => a.GetProperty("kind").GetString() == "completion_time" && a.GetProperty("basis").GetString() == "model");
        Assert.Equal(1, modelCompletion.GetProperty("resolved").GetInt32());
        Assert.Equal(6, modelCompletion.GetProperty("mae").GetDouble(), 1);   // predicted 10, took 4
        Assert.Equal(0, modelCompletion.GetProperty("coverage").GetDouble()); // 4 is outside 5–20
        var deadline = byKind.Single(a => a.GetProperty("kind").GetString() == "deadline_risk" && a.GetProperty("basis").GetString() == "model");
        Assert.Equal(0.49, deadline.GetProperty("brier").GetDouble(), 2);     // said 70% late; it was on time
        Assert.DoesNotContain(Items(await Json(await s.Client.GetAsync("/api/predictions?kind=completion_time"))), p => p.GetProperty("subject").GetProperty("title").GetString() == "DEL-901 Open: payment retries");

        // The ML service being down is reported, not hidden; existing predictions remain.
        api.Ml.Unavailable = true;
        try
        {
            var down = await Json(await s.Client.PostAsJsonAsync("/api/predictions/run", new { retrain = true }));
            Assert.Contains(down.GetProperty("messages").EnumerateArray(), m => m.GetString()!.Contains("not reachable"));
            Assert.False((await Json(await s.Client.GetAsync("/api/predictions/overview"))).GetProperty("ml").GetProperty("reachable").GetBoolean());
        }
        finally { api.Ml.Unavailable = false; }

        // Permissions and tenancy.
        var viewer = await api.InviteAndAcceptAsync(s, "Viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.Client.GetAsync("/api/predictions/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.PostAsJsonAsync("/api/predictions/run", new { retrain = true })).StatusCode);
        var other = await api.RegisterAsync();
        Assert.Empty(Items(await Json(await other.Client.GetAsync("/api/predictions?kind=completion_time"))));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/predictions/entity/{subjectId}")).StatusCode);
    }

    [Fact]
    public async Task Simulations_compare_scenarios_deterministically_with_stated_assumptions()
    {
        var s = await api.RegisterAsync();
        var installation = await InstallationAsync(s, "sim1");
        await SeedAsync(s, installation, Done(0, 40).Concat(Open()));

        var container = Assert.Single((await Json(await s.Client.GetAsync("/api/simulations/containers"))).EnumerateArray());
        Assert.Equal(3, container.GetProperty("open").GetInt32());
        var containerId = container.GetProperty("id").GetGuid();
        var deadline = DateTimeOffset.UtcNow.AddDays(21).ToString("yyyy-MM-dd");

        var created = await s.Client.PostAsJsonAsync("/api/simulations", new { name = "Q1 delivery", containerId, deadline });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetGuid();
        var sim = await Json(await s.Client.GetAsync($"/api/simulations/{id}"));
        var baseline = Assert.Single(sim.GetProperty("scenarios").EnumerateArray());
        Assert.True(baseline.GetProperty("isBaseline").GetBoolean());
        Assert.False(baseline.GetProperty("stale").GetBoolean());
        var r = baseline.GetProperty("result");
        Assert.Equal("ok", r.GetProperty("status").GetString());
        Assert.Equal("Estimate", r.GetProperty("label").GetString());
        Assert.True(r.GetProperty("p50Weeks").GetDouble() <= r.GetProperty("p85Weeks").GetDouble());
        Assert.True(r.GetProperty("p85Weeks").GetDouble() <= r.GetProperty("p95Weeks").GetDouble());
        Assert.InRange(r.GetProperty("onTimeProbability").GetDouble(), 0, 1);
        Assert.Equal("measured", r.GetProperty("throughput").GetProperty("source").GetString());
        Assert.Equal(12, r.GetProperty("throughput").GetProperty("samples").GetArrayLength());
        Assert.Contains(r.GetProperty("assumptions").EnumerateArray(), a => a.GetString()!.Contains("not a commitment"));
        // DEL-902 waits for DEL-901: never estimated to finish before it.
        var items = r.GetProperty("items").EnumerateArray().ToList();
        var blocker = items.Single(i => i.GetProperty("title").GetString()!.StartsWith("DEL-901"));
        var blocked = items.Single(i => i.GetProperty("title").GetString()!.StartsWith("DEL-902"));
        Assert.True(blocked.GetProperty("p50Week").GetDouble() > blocker.GetProperty("p50Week").GetDouble());
        Assert.Single(r.GetProperty("graph").GetProperty("edges").EnumerateArray());
        Assert.Equal(5, r.GetProperty("sensitivity").GetArrayLength());

        // Alternatives: more capacity cannot be slower; descoping shrinks the work; unblocking removes the wait.
        var blockedId = sim.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("title").GetString()!.StartsWith("DEL-902")).GetProperty("id").GetGuid();
        async Task<JsonElement> Add(string name, object parameters)
        {
            var res = await s.Client.PostAsJsonAsync($"/api/simulations/{id}/scenarios", new { name, parameters });
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return (await Json(res)).GetProperty("result");
        }
        var doubled = await Add("Double capacity", new { deadline, capacityChangePct = 100 });
        Assert.True(doubled.GetProperty("p85Weeks").GetDouble() <= r.GetProperty("p85Weeks").GetDouble());
        Assert.True(doubled.GetProperty("onTimeProbability").GetDouble() >= r.GetProperty("onTimeProbability").GetDouble());
        var descoped = await Add("Drop refund flow", new { removeItems = new[] { blockedId } });
        Assert.Equal(2, descoped.GetProperty("scope").GetProperty("total").GetInt32());
        var unblocked = await Add("Unblock refund flow", new { resolveDependencies = new[] { blockedId }, prioritize = new[] { blockedId } });
        var first = unblocked.GetProperty("items")[0];
        Assert.StartsWith("DEL-902", first.GetProperty("title").GetString());
        Assert.True(first.GetProperty("prioritized").GetBoolean());
        Assert.Empty(unblocked.GetProperty("graph").GetProperty("edges").EnumerateArray());
        var added = await Add("Extra scope", new { addItems = 6, delayWeeks = 1 });
        Assert.Equal(9, added.GetProperty("scope").GetProperty("total").GetInt32());
        Assert.True(added.GetProperty("p50Weeks").GetDouble() >= r.GetProperty("p50Weeks").GetDouble());

        // Validation: the baseline is the current plan; parameters are bounded; items must belong to the project.
        var baselineId = baseline.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PutAsJsonAsync($"/api/simulations/{id}/scenarios/{baselineId}", new { name = "Baseline", parameters = new { capacityChangePct = 50 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/simulations/{id}/scenarios", new { name = "x", parameters = new { capacityChangePct = 500 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.PostAsJsonAsync($"/api/simulations/{id}/scenarios", new { name = "x", parameters = new { removeItems = new[] { Guid.NewGuid() } } })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.DeleteAsync($"/api/simulations/{id}/scenarios/{baselineId}")).StatusCode);

        // Deterministic: recomputing on unchanged data gives the same answer.
        Assert.Equal(HttpStatusCode.OK, (await s.Client.PostAsync($"/api/simulations/{id}/recompute", null)).StatusCode);
        var again = (await Json(await s.Client.GetAsync($"/api/simulations/{id}"))).GetProperty("scenarios").EnumerateArray().ToList();
        Assert.Equal(5, again.Count);
        Assert.Equal(r.GetProperty("p85Weeks").GetDouble(), again[0].GetProperty("result").GetProperty("p85Weeks").GetDouble());
        Assert.Equal(r.GetProperty("seed").GetInt32(), again[0].GetProperty("result").GetProperty("seed").GetInt32());

        // Clone, report, list.
        var clone = await s.Client.PostAsJsonAsync($"/api/simulations/{id}/clone", new { name = "Q1 delivery — what if" });
        Assert.Equal(HttpStatusCode.Created, clone.StatusCode);
        var cloneId = (await Json(clone)).GetProperty("id").GetGuid();
        var cloned = await Json(await s.Client.GetAsync($"/api/simulations/{cloneId}"));
        Assert.Equal(5, cloned.GetProperty("scenarios").GetArrayLength());
        Assert.Equal(id, cloned.GetProperty("clonedFromId").GetGuid());
        var report = await s.Client.GetAsync($"/api/simulations/{id}/report");
        Assert.Equal("text/markdown", report.Content.Headers.ContentType!.MediaType);
        var md = await report.Content.ReadAsStringAsync();
        Assert.Contains("Estimates, not commitments", md);
        Assert.Contains("| Double capacity |", md);
        Assert.Contains("Change vs baseline", md);
        Assert.Equal(2, (await Json(await s.Client.GetAsync("/api/simulations"))).GetArrayLength());

        // No measured throughput: the simulation says so, unless an explicit assumption is entered.
        await SeedAsync(s, installation, [("9950", "NEW-1", "Fresh project work", new JsonObject
        {
            ["status"] = Status("To Do", "new"), ["created"] = Jira(DateTimeOffset.UtcNow.AddDays(-1)),
            ["project"] = new JsonObject { ["id"] = "501", ["key"] = "NEW", ["name"] = "New" },
        })]);
        var fresh = (await Json(await s.Client.GetAsync("/api/simulations/containers"))).EnumerateArray().Single(c => c.GetProperty("title").GetString()!.Contains("NEW"));
        var freshSim = (await Json(await s.Client.PostAsJsonAsync("/api/simulations", new { containerId = fresh.GetProperty("id").GetGuid() }))).GetProperty("id").GetGuid();
        var freshBase = (await Json(await s.Client.GetAsync($"/api/simulations/{freshSim}"))).GetProperty("scenarios")[0].GetProperty("result");
        Assert.Equal("insufficient_data", freshBase.GetProperty("status").GetString());
        Assert.Contains("assumed weekly throughput", freshBase.GetProperty("reason").GetString());
        var assumed = await Json(await s.Client.PostAsJsonAsync($"/api/simulations/{freshSim}/scenarios", new { name = "Assume 2/week", parameters = new { assumedThroughput = 2 } }));
        Assert.Equal("assumed", assumed.GetProperty("result").GetProperty("throughput").GetProperty("source").GetString());

        // Agents and MCP can use the simulation and prediction tools; viewers and other organizations cannot change anything.
        var agents = (await Json(await s.Client.GetAsync("/api/agents"))).GetProperty("agents").EnumerateArray().ToList();
        var simAgent = agents.Single(a => a.GetProperty("key").GetString() == "simulation");
        Assert.True(simAgent.GetProperty("enabled").GetBoolean());
        Assert.Contains(simAgent.GetProperty("tools").EnumerateArray(), t => t.GetString() == "simulate_delivery");
        var call = await Json(await s.Client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "simulate_delivery", arguments = new { id = containerId.ToString(), deadline } } }));
        var content = call.GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(3, content.GetProperty("openItems").GetInt32());
        Assert.Contains("not a commitment", content.GetProperty("label").GetString());

        var viewer = await api.InviteAndAcceptAsync(s, "Viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.Client.GetAsync($"/api/simulations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.PostAsJsonAsync($"/api/simulations/{id}/scenarios", new { name = "x" })).StatusCode);
        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/simulations/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsJsonAsync("/api/simulations", new { containerId })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.DeleteAsync($"/api/simulations/{cloneId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync($"/api/simulations/{cloneId}")).StatusCode);
    }
}
