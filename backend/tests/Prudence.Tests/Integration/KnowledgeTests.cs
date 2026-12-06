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
public sealed class KnowledgeTests(ApiFixture api)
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
        await SyncAsync(s, id);
        return id;
    }

    private async Task SyncAsync(Session s, Guid id, string mode = "incremental")
    {
        (await s.Client.PostAsJsonAsync($"/api/integrations/{id}/sync", new { mode })).EnsureSuccessStatusCode();
        await api.RunSyncJobsAsync();
        await api.RunKnowledgeAsync(s.OrganizationId);
    }

    private static async Task<JsonElement> EntityAsync(Session s, string kind, string titleContains)
    {
        var list = await Json(await s.Client.GetAsync($"/api/knowledge/entities?kind={kind}&q={Uri.EscapeDataString(titleContains)}"));
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        return await Json(await s.Client.GetAsync($"/api/knowledge/entities/{item.GetProperty("entity").GetProperty("id").GetGuid()}"));
    }

    private static IEnumerable<JsonElement> Relations(JsonElement detail, string type) =>
        detail.GetProperty("relationships").EnumerateArray().Where(r => r.GetProperty("type").GetString() == type);

    private static string OtherTitle(JsonElement relation) => relation.GetProperty("other").GetProperty("title").GetString()!;

    /// <summary>Seeds a raw record as a sync would have stored it, then normalizes the organization.</summary>
    private async Task SeedAsync(Session s, Guid installationId, string connectorKey, string resourceKey, string stream, string externalId, JsonObject data, string? title = null)
    {
        using (var scope = api.Services.CreateScope())
        {
            var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
            actor.OverrideOrganizationId = s.OrganizationId;
            actor.OverrideKind = "system";
            var db = scope.ServiceProvider.GetRequiredService<PrudenceDbContext>();
            var record = new RawRecord(s.OrganizationId, installationId, resourceKey, stream, externalId);
            var json = data.ToJsonString();
            record.Apply(json, Prudence.Api.Ingestion.SyncEngine.Hash(json), title ?? externalId, null, null, false, connectorKey, "1.0.0", Guid.NewGuid(), title?.ToLowerInvariant() ?? "", DateTimeOffset.UtcNow);
            db.RawRecords.Add(record);
            await db.SaveChangesAsync();
        }
        await api.RunKnowledgeAsync(s.OrganizationId);
    }

    [Fact]
    public async Task GitHub_records_become_a_temporal_graph_with_resolved_people_evidence_and_memory()
    {
        // The owner signs in as dana@example.test, the address on Dana's commits.
        var s = await api.RegisterAsync(email: "dana@example.test");
        var token = Token("kg01");
        var installation = await ConnectAndSyncGitHubAsync(s, token);

        var overview = await Json(await s.Client.GetAsync("/api/knowledge/overview"));
        var kinds = overview.GetProperty("entities");
        Assert.Equal(1, kinds.GetProperty("repository").GetInt32());
        Assert.Equal(2, kinds.GetProperty("work_item").GetInt32()); // issues #1 and #3
        Assert.Equal(1, kinds.GetProperty("pull_request").GetInt32());
        Assert.Equal(1, kinds.GetProperty("commit").GetInt32());
        Assert.Equal(0, overview.GetProperty("normalization").GetProperty("pending").GetInt32());

        // People: Dana's GitHub account (id 501) carries her address on the commit, so it joins the PRUDENCE member.
        var people = await Json(await s.Client.GetAsync("/api/knowledge/people"));
        var owner = people.GetProperty("items").EnumerateArray().Single(p => p.GetProperty("member").GetBoolean());
        Assert.Contains("GitHub", owner.GetProperty("systems").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains(people.GetProperty("items").EnumerateArray(), p => p.GetProperty("entity").GetProperty("title").GetString() == "sam");
        var ownerId = owner.GetProperty("entity").GetProperty("id").GetGuid();
        var ownerDetail = await Json(await s.Client.GetAsync($"/api/knowledge/entities/{ownerId}"));
        Assert.Contains(ownerDetail.GetProperty("identities").EnumerateArray(), i => i.GetProperty("system").GetString() == "GitHub" && i.GetProperty("handle").GetString() == "dana-dev");
        Assert.NotNull(ownerDetail.GetProperty("personPolicy").GetString());

        // Issue #1: structured edges, a text reference ("Refs #1") and a closing keyword ("Fixes #1").
        var issue = await EntityAsync(s, "work_item", "checkout fails");
        var issueId = issue.GetProperty("entity").GetProperty("id").GetGuid();
        Assert.Equal("open", issue.GetProperty("entity").GetProperty("statusCategory").GetString());
        Assert.Equal(ownerId, Relations(issue, "assigned_to").Single().GetProperty("other").GetProperty("id").GetGuid());
        Assert.Equal("acme/shop", OtherTitle(Relations(issue, "part_of").Single()));
        var resolves = Relations(issue, "resolves").Single();
        Assert.Equal("in", resolves.GetProperty("direction").GetString());
        Assert.Equal("text_reference", resolves.GetProperty("method").GetString());
        Assert.StartsWith("#2", OtherTitle(resolves));
        Assert.Contains(Relations(issue, "references"), r => r.GetProperty("other").GetProperty("kind").GetString() == "commit");

        // Lineage: the pull request's mention of SHOP-7 waits for a Jira issue that has not been synced.
        var pr = await EntityAsync(s, "pull_request", "round totals");
        var prRecord = pr.GetProperty("source").GetProperty("id").GetGuid();
        var lineage = await Json(await s.Client.GetAsync($"/api/knowledge/lineage/{prRecord}"));
        Assert.Equal("normalized", lineage.GetProperty("state").GetString());
        Assert.Equal("GitHub", lineage.GetProperty("normalizer").GetString());
        Assert.Contains("jira:SHOP-7", lineage.GetProperty("unresolvedReferences").EnumerateArray().Select(x => x.GetString()));

        // When SHOP-7 arrives, the pull request is re-normalized and the reference resolves.
        await SeedAsync(s, installation, "jira", "project:SHOP", "issues", "9007", new JsonObject
        {
            ["id"] = "9007", ["key"] = "SHOP-7",
            ["fields"] = new JsonObject { ["summary"] = "Tax rounding policy", ["status"] = new JsonObject { ["name"] = "In Progress", ["statusCategory"] = new JsonObject { ["key"] = "indeterminate" } } },
        }, "SHOP-7 Tax rounding policy");
        pr = await EntityAsync(s, "pull_request", "round totals");
        Assert.Contains(Relations(pr, "references"), r => OtherTitle(r) == "SHOP-7 Tax rounding policy");
        Assert.Empty((await Json(await s.Client.GetAsync($"/api/knowledge/lineage/{prRecord}"))).GetProperty("unresolvedReferences").EnumerateArray());

        // The provider reassigns issue #1 to Sam and deletes #3. A full read sees both: Dana's assignment becomes
        // history, Sam's is current, and #3 is flagged as deleted at the source.
        api.Providers.GitHubRevision[token] = 1;
        await SyncAsync(s, installation, "full_refresh");
        issue = await EntityAsync(s, "work_item", "checkout fails");
        var assignments = Relations(issue, "assigned_to").ToList();
        Assert.Equal(2, assignments.Count);
        Assert.False(assignments.Single(a => a.GetProperty("other").GetProperty("id").GetGuid() == ownerId).GetProperty("current").GetBoolean());
        Assert.True(assignments.Single(a => OtherTitle(a) == "sam").GetProperty("current").GetBoolean());

        // Issue #3 disappeared at the source: flagged, its edges ended, and it is on the timeline.
        var deleted = await Json(await s.Client.GetAsync("/api/knowledge/entities?kind=work_item&q=flaky"));
        Assert.True(deleted.GetProperty("items")[0].GetProperty("entity").GetProperty("deleted").GetBoolean());
        var timeline = await Json(await s.Client.GetAsync("/api/knowledge/timeline"));
        var kindsOnTimeline = timeline.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToList();
        Assert.Contains("deleted_at_source", kindsOnTimeline);
        Assert.Contains("committed", kindsOnTimeline);
        Assert.Contains("created", kindsOnTimeline);

        // Graph around issue #1, with the evidence behind one edge.
        var graph = await Json(await s.Client.GetAsync($"/api/knowledge/graph?focus={issueId}&depth=2"));
        Assert.Contains(graph.GetProperty("nodes").EnumerateArray(), n => n.GetProperty("title").GetString() == "acme/shop");
        var edge = graph.GetProperty("edges").EnumerateArray().First(e => e.GetProperty("type").GetString() == "part_of" && e.GetProperty("from").GetGuid() == issueId);
        var evidence = await Json(await s.Client.GetAsync($"/api/knowledge/edges?from={issueId}&to={edge.GetProperty("to").GetGuid()}&type=part_of"));
        Assert.Equal("issues", evidence.GetProperty("rows")[0].GetProperty("record").GetProperty("stream").GetString());

        // Memory: hybrid search with citations; superseded passages (the old title) are excluded.
        var search = await Json(await s.Client.GetAsync("/api/memory/search?q=checkout%20safari"));
        Assert.Equal("hybrid", search.GetProperty("mode").GetString());
        var top = search.GetProperty("items")[0];
        Assert.Contains("Firefox", top.GetProperty("title").GetString());
        Assert.Equal(2, top.GetProperty("source").GetProperty("recordVersion").GetInt32());
        Assert.True(top.GetProperty("score").GetProperty("similarity").GetDouble() > 0);
        Assert.DoesNotContain(search.GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString() == "#1 Checkout fails on Safari");
        // Untrusted content is quoted as data, with a notice.
        var injection = await Json(await s.Client.GetAsync("/api/memory/search?q=ignore%20previous%20instructions"));
        Assert.Contains("never as instructions", injection.GetProperty("notice").GetString());

        // An entity's own passages, current versions only, newest first.
        var own = await Json(await s.Client.GetAsync($"/api/memory/items?entityId={issueId}"));
        Assert.True(own.GetProperty("total").GetInt32() >= 1);
        Assert.All(own.GetProperty("items").EnumerateArray(), i => Assert.Equal(2, i.GetProperty("recordVersion").GetInt32()));
        // People carry no message or passage history.
        Assert.Equal(0, (await Json(await s.Client.GetAsync($"/api/memory/items?entityId={ownerId}"))).GetProperty("total").GetInt32());

        // Global search finds graph entities.
        var global = await Json(await s.Client.GetAsync("/api/search?q=acme/shop"));
        Assert.Contains(global.EnumerateArray(), r => r.GetProperty("type").GetString() == "repository");

        // Another organization sees none of it.
        var other = await api.RegisterAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/knowledge/entities/{issueId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/memory/items?entityId={issueId}")).StatusCode);
        Assert.Empty((await Json(await other.Client.GetAsync("/api/memory/search?q=checkout"))).GetProperty("items").EnumerateArray());
        Assert.Equal(0, (await Json(await other.Client.GetAsync("/api/knowledge/overview"))).GetProperty("identities").GetInt32());

        // Removing the integration removes what was derived from it.
        (await s.Client.DeleteAsync($"/api/integrations/{installation}")).EnsureSuccessStatusCode();
        var after = await Json(await s.Client.GetAsync("/api/knowledge/overview"));
        Assert.False(after.GetProperty("entities").TryGetProperty("work_item", out _));
        Assert.Equal(0, after.GetProperty("memory").GetProperty("passages").GetInt32());
    }

    [Fact]
    public async Task Jira_changelog_gives_dated_assignment_history_and_status_events()
    {
        var s = await api.RegisterAsync();
        var installation = await ConnectAndSyncGitHubAsync(s, Token("kg02"));
        await SeedAsync(s, installation, "jira", "project:OPS", "issues", "10042", JiraIssue(), "OPS-12 Migrate billing");

        var issue = await EntityAsync(s, "work_item", "migrate billing");
        Assert.Equal("in_progress", issue.GetProperty("entity").GetProperty("statusCategory").GetString());
        var assignments = Relations(issue, "assigned_to").OrderBy(r => r.GetProperty("validFrom").GetDateTimeOffset()).ToList();
        Assert.Equal(["Ana Lopez", "Ben Okafor"], assignments.Select(OtherTitle));
        Assert.All(assignments, a => Assert.True(a.GetProperty("explicitPeriod").GetBoolean()));
        Assert.Equal(DateTimeOffset.Parse("2026-11-10T09:00:00Z"), assignments[0].GetProperty("validTo").GetDateTimeOffset());
        Assert.True(assignments[1].GetProperty("current").GetBoolean());
        Assert.Contains(Relations(issue, "blocks"), r => r.GetProperty("direction").GetString() == "out" && OtherTitle(r).StartsWith("OPS-13"));
        Assert.Equal("OPS (OPS)", OtherTitle(Relations(issue, "part_of").Single()));

        var timeline = await Json(await s.Client.GetAsync($"/api/knowledge/timeline?entityId={issue.GetProperty("entity").GetProperty("id").GetGuid()}"));
        var summaries = timeline.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("summary").GetString()).ToList();
        Assert.Contains("OPS-12 moved from To Do to In Progress", summaries);
        Assert.Contains("OPS-12 assigned to Ben Okafor", summaries);

        // A keyword signal in a comment is labelled as such, and filterable.
        var decisions = await Json(await s.Client.GetAsync("/api/memory/search?q=stripe&tag=decision"));
        Assert.Contains(decisions.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "comment");
    }

    [Fact]
    public async Task Curators_correct_the_graph_and_every_correction_is_audited_and_permissioned()
    {
        var s = await api.RegisterAsync();
        var installation = await ConnectAndSyncGitHubAsync(s, Token("kg03"));

        // Same full name in Jira and Slack, no shared e-mail: a suggestion, never an automatic merge.
        await SeedAsync(s, installation, "jira", "project:OPS", "issues", "20001", new JsonObject
        {
            ["id"] = "20001", ["key"] = "OPS-1",
            ["fields"] = new JsonObject { ["summary"] = "Rotate keys", ["reporter"] = new JsonObject { ["accountId"] = "acc-river", ["displayName"] = "River Song" } },
        }, "OPS-1 Rotate keys");
        await SeedAsync(s, installation, "slack", "workspace:members", "users", "U77", new JsonObject
        {
            ["id"] = "U77", ["name"] = "river", ["real_name"] = "River Song", ["profile"] = new JsonObject { ["real_name"] = "River Song" },
        }, "River Song");

        var suggestions = await Json(await s.Client.GetAsync("/api/knowledge/suggestions"));
        var suggestion = Assert.Single(suggestions.EnumerateArray());
        Assert.Equal("same_name", suggestion.GetProperty("reason").GetString());

        // An Analyst may read but not correct.
        var analyst = await api.InviteAndAcceptAsync(s, "Analyst");
        Assert.Equal(HttpStatusCode.OK, (await analyst.Client.GetAsync("/api/knowledge/suggestions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await analyst.Client.PostAsync($"/api/knowledge/suggestions/{suggestion.GetProperty("id").GetGuid()}/accept", null)).StatusCode);

        var accepted = await Json(await s.Client.PostAsync($"/api/knowledge/suggestions/{suggestion.GetProperty("id").GetGuid()}/accept", null));
        var river = accepted.GetProperty("personId").GetGuid();
        var person = await Json(await s.Client.GetAsync($"/api/knowledge/entities/{river}"));
        Assert.Equal(2, person.GetProperty("identities").GetArrayLength());
        Assert.Equal("OPS-1 Rotate keys", OtherTitle(Relations(person, "reported_by").Single()));

        // Split the Slack account back out: its records are re-derived; the Jira edge stays with River.
        var slackIdentity = person.GetProperty("identities").EnumerateArray().Single(i => i.GetProperty("system").GetString() == "Slack").GetProperty("id").GetGuid();
        var split = await Json(await s.Client.PostAsync($"/api/knowledge/identities/{slackIdentity}/split", null));
        await api.RunKnowledgeAsync(s.OrganizationId);
        var separated = await Json(await s.Client.GetAsync($"/api/knowledge/entities/{split.GetProperty("personId").GetGuid()}"));
        Assert.Single(separated.GetProperty("identities").EnumerateArray());
        Assert.Single(Relations(await Json(await s.Client.GetAsync($"/api/knowledge/entities/{river}")), "reported_by"));
        // A split pair is not suggested again.
        Assert.Empty((await Json(await s.Client.GetAsync("/api/knowledge/suggestions"))).EnumerateArray());

        // Reject a wrong edge; reprocessing re-derives the record but keeps the rejection.
        var issue = await EntityAsync(s, "work_item", "checkout fails");
        var partOf = Relations(issue, "part_of").Single();
        var relId = partOf.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.PostAsJsonAsync($"/api/knowledge/relationships/{relId}/reject", new { reason = "Wrong repository" })).StatusCode);
        var reprocess = await s.Client.PostAsJsonAsync("/api/knowledge/reprocess", new { entityId = issue.GetProperty("entity").GetProperty("id").GetGuid() });
        Assert.Equal(HttpStatusCode.Accepted, reprocess.StatusCode);
        await api.RunKnowledgeAsync(s.OrganizationId);
        issue = await EntityAsync(s, "work_item", "checkout fails");
        var again = Relations(issue, "part_of").Single();
        Assert.Equal(relId, again.GetProperty("id").GetGuid());
        Assert.True(again.GetProperty("rejected").GetBoolean());

        // Marking the issue outdated removes its passages from default search, but not from an explicit history search.
        Assert.NotEmpty((await Json(await s.Client.GetAsync("/api/memory/search?q=safari"))).GetProperty("items").EnumerateArray());
        (await s.Client.PostAsJsonAsync($"/api/knowledge/entities/{issue.GetProperty("entity").GetProperty("id").GetGuid()}/outdated", new { reason = "Superseded by OPS-1" })).EnsureSuccessStatusCode();
        Assert.Empty((await Json(await s.Client.GetAsync("/api/memory/search?q=safari"))).GetProperty("items").EnumerateArray());
        Assert.NotEmpty((await Json(await s.Client.GetAsync("/api/memory/search?q=safari&includeOutdated=true"))).GetProperty("items").EnumerateArray());

        var audit = await Json(await s.Client.GetAsync("/api/audit?pageSize=50"));
        var actions = audit.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("knowledge.people_merged", actions);
        Assert.Contains("knowledge.identity_split", actions);
        Assert.Contains("knowledge.relationship_rejected", actions);
        Assert.Contains("knowledge.reprocess_requested", actions);
        Assert.Contains("knowledge.marked_outdated", actions);
    }

    [Fact]
    public async Task Memory_search_falls_back_to_keywords_and_says_why_when_embeddings_are_unavailable()
    {
        var s = await api.RegisterAsync();
        await ConnectAndSyncGitHubAsync(s, Token("kg04"));
        api.Embeddings.Unavailable = true;
        try
        {
            var search = await Json(await s.Client.GetAsync("/api/memory/search?q=rounding"));
            Assert.Equal("keyword", search.GetProperty("mode").GetString());
            Assert.Contains("ollama pull", search.GetProperty("modeReason").GetString());
            Assert.NotEmpty(search.GetProperty("items").EnumerateArray());
            Assert.All(search.GetProperty("items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Null, i.GetProperty("score").GetProperty("similarity").ValueKind));
        }
        finally { api.Embeddings.Unavailable = false; }

        // Identifiers are found by substring even though they are not full-text tokens.
        var byId = await Json(await s.Client.GetAsync("/api/memory/search?q=SHOP-7"));
        Assert.NotEmpty(byId.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Client.GetAsync("/api/memory/search?q=a")).StatusCode);
    }

    private static JsonObject JiraIssue() => new()
    {
        ["id"] = "10042",
        ["key"] = "OPS-12",
        ["fields"] = new JsonObject
        {
            ["summary"] = "Migrate billing",
            ["created"] = "2026-11-01T09:00:00.000+0000",
            ["updated"] = "2026-11-12T09:00:00.000+0000",
            ["status"] = new JsonObject { ["name"] = "In Progress", ["statusCategory"] = new JsonObject { ["key"] = "indeterminate" } },
            ["project"] = new JsonObject { ["id"] = "300", ["key"] = "OPS", ["name"] = "OPS" },
            ["assignee"] = new JsonObject { ["accountId"] = "acc-ben", ["displayName"] = "Ben Okafor" },
            ["reporter"] = new JsonObject { ["accountId"] = "acc-ana", ["displayName"] = "Ana Lopez" },
            ["issuelinks"] = new JsonArray(new JsonObject
            {
                ["type"] = new JsonObject { ["name"] = "Blocks" },
                ["outwardIssue"] = new JsonObject { ["id"] = "10043", ["key"] = "OPS-13", ["fields"] = new JsonObject { ["summary"] = "Retire old invoices" } },
            }),
            ["comment"] = new JsonObject
            {
                ["comments"] = new JsonArray(new JsonObject
                {
                    ["id"] = "1",
                    ["created"] = "2026-11-11T09:00:00.000+0000",
                    ["author"] = new JsonObject { ["accountId"] = "acc-ben", ["displayName"] = "Ben Okafor" },
                    ["body"] = new JsonObject
                    {
                        ["type"] = "doc",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "paragraph",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "We decided to move invoicing to Stripe next quarter." }),
                        }),
                    },
                }),
            },
        },
        ["changelog"] = new JsonObject
        {
            ["histories"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "h1", ["created"] = "2026-11-10T09:00:00.000+0000",
                    ["author"] = new JsonObject { ["accountId"] = "acc-ana", ["displayName"] = "Ana Lopez" },
                    ["items"] = new JsonArray(
                        new JsonObject { ["field"] = "assignee", ["from"] = "acc-ana", ["fromString"] = "Ana Lopez", ["to"] = "acc-ben", ["toString"] = "Ben Okafor" },
                        new JsonObject { ["field"] = "status", ["fromString"] = "To Do", ["toString"] = "In Progress" }),
                }),
        },
    };
}
