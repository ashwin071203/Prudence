using System.Text.Json.Nodes;
using Prudence.Connectors.Normalization;

namespace Prudence.Tests.Unit;

public sealed class NormalizationTests
{
    private static NormalizationInput Input(string connector, string resourceKey, string stream, JsonObject data, string? resourceName = null,
        IReadOnlyDictionary<string, string>? config = null, bool deleted = false) =>
        new(Guid.NewGuid(), Guid.Parse("00000000-0000-0000-0000-0000000000aa"), connector, resourceKey, null, resourceName, stream, "x", data, null, null, null, deleted,
            config ?? new Dictionary<string, string>());

    [Fact]
    public void Text_references_find_jira_keys_github_issues_and_closing_keywords()
    {
        var refs = TextTools.References("Fixes #12, see ABC-7 and https://github.com/Acme/Shop/pull/3 and other/repo#9. UTF-8 is not a key? It is matched, then resolves to nothing.", "acme/shop");
        Assert.Contains("gh:acme/shop#12", refs);
        Assert.Contains("gh:acme/shop#3", refs);
        Assert.Contains("gh:other/repo#9", refs);
        Assert.Contains("jira:ABC-7", refs);
        Assert.Equal(["gh:acme/shop#12"], TextTools.ClosingReferences("Fixes #12, see #13", "acme/shop"));
        Assert.Empty(TextTools.References("Colour #ff0000 &#123;", null));
    }

    [Fact]
    public void Chunks_overlap_on_boundaries_and_signals_are_keyword_matches()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i} explains something about the checkout service in detail."));
        var chunks = TextTools.Chunk(text, 400, 60);
        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.True(c.Length <= 400));
        Assert.Contains("Paragraph 1 ", chunks[0]);
        Assert.Contains("Paragraph 40", chunks[^1]);

        Assert.Equal(["decision"], TextTools.Signals("After review we decided to keep Postgres."));
        Assert.Equal(["blocker", "risk"], TextTools.Signals("Release is blocked by legal and at risk."));
        Assert.Empty(TextTools.Signals("Lunch is at noon."));
        Assert.Equal("ana lopez", TextTools.NameKey("  Ána   LÓPEZ "));
        Assert.Null(TextTools.Email("not an address"));
    }

    [Fact]
    public void Atlassian_document_format_becomes_plain_text()
    {
        var adf = JsonNode.Parse("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Hello "},{"type":"mention","attrs":{"text":"@Ana"}}]},{"type":"paragraph","content":[{"type":"text","text":"Second"}]}]}""");
        Assert.Equal("Hello @Ana\nSecond", TextTools.AdfText(adf));
    }

    [Fact]
    public void GitHub_commit_author_resolves_through_noreply_address_when_no_account_is_linked()
    {
        var commit = new JsonObject
        {
            ["sha"] = "0123456789abcdef",
            ["commit"] = new JsonObject
            {
                ["message"] = "Fix crash\n\nCloses #4",
                ["author"] = new JsonObject { ["name"] = "Kim", ["email"] = "77+kim@users.noreply.github.com", ["date"] = "2026-11-01T00:00:00Z" },
            },
        };
        var r = new GitHubNormalizer().Normalize(Input("github", "repo:acme/shop", "commits", commit));
        var identity = Assert.Single(r.Identities);
        Assert.Equal(("github", "77", "kim"), (identity.Namespace, identity.ExternalId, identity.Handle));
        Assert.Contains(r.Relations, x => x.Type == RelationTypes.Resolves && x.To.RefKey == "gh:acme/shop#4");
        Assert.Contains(r.Relations, x => x.Type == RelationTypes.PartOf && x.To.Key == "github:repo:acme/shop");
        Assert.Single(r.Events, e => e.Kind == "committed");
    }

    [Fact]
    public void GitHub_pull_request_status_reflects_merge()
    {
        var pr = new JsonObject
        {
            ["id"] = 9, ["number"] = 5, ["title"] = "Add cache", ["state"] = "closed", ["closed_at"] = "2026-11-02T00:00:00Z",
            ["pull_request"] = new JsonObject { ["merged_at"] = "2026-11-02T00:00:00Z" },
        };
        var r = new GitHubNormalizer().Normalize(Input("github", "repo:acme/shop", "pull_requests", pr));
        var e = r.Entities.Single(x => x.Primary);
        Assert.Equal((EntityKinds.PullRequest, "merged", StatusCategories.Done), (e.Kind, e.Status, e.StatusCategory));
        Assert.Contains(r.Events, x => x.Kind == "merged");
    }

    [Fact]
    public void Jira_assignment_history_is_reconstructed_from_the_changelog()
    {
        var issue = new JsonObject
        {
            ["id"] = "1", ["key"] = "OPS-1",
            ["fields"] = new JsonObject
            {
                ["summary"] = "S", ["created"] = "2026-01-01T00:00:00Z",
                ["assignee"] = new JsonObject { ["accountId"] = "c", ["displayName"] = "Cy" },
            },
            ["changelog"] = new JsonObject
            {
                ["histories"] = new JsonArray(
                    new JsonObject { ["id"] = "2", ["created"] = "2026-03-01T00:00:00Z", ["items"] = new JsonArray(new JsonObject { ["field"] = "assignee", ["from"] = "b", ["fromString"] = "Bo", ["to"] = "c", ["toString"] = "Cy" }) },
                    new JsonObject { ["id"] = "1", ["created"] = "2026-02-01T00:00:00Z", ["items"] = new JsonArray(new JsonObject { ["field"] = "assignee", ["from"] = "a", ["fromString"] = "Al", ["to"] = "b", ["toString"] = "Bo" }) }),
            },
        };
        var r = new JiraNormalizer().Normalize(Input("jira", "project:OPS", "issues", issue, config: new Dictionary<string, string> { ["siteUrl"] = "https://acme.atlassian.net" }));
        var periods = r.Relations.Where(x => x.Type == RelationTypes.AssignedTo)
            .Select(x => (x.To.Identity!.ExternalId, x.ValidFrom?.Month, x.ValidTo?.Month)).ToList();
        Assert.Equal([("a", 1, 2), ("b", 2, 3), ("c", 3, (int?)null)], periods);
        Assert.Equal("jira:acme.atlassian.net:issue:1", r.Entities.Single(e => e.Primary).Key);
        Assert.Equal(2, r.Events.Count(e => e.Kind == "assigned"));
    }

    [Fact]
    public void Slack_markup_is_cleaned_and_mentions_of_work_link_the_channel()
    {
        Assert.Equal("see #general and Docs (https://x.test) @member", SlackNormalizer.Clean("see <#C1|general> and <https://x.test|Docs> <@U1>"));
        var r = new SlackNormalizer().Normalize(Input("slack", "channel:C1", "messages",
            new JsonObject { ["ts"] = "1767225600.000100", ["user"] = "U1", ["text"] = "OPS-12 is blocked by legal" }, "#ops"));
        Assert.Contains(r.Relations, x => x.Type == RelationTypes.DiscussedIn && x.From.RefKey == "jira:OPS-12");
        var memory = Assert.Single(r.Memory);
        Assert.Equal("message", memory.Kind);
        // Authors are resolved for citation, but people are not linked to individual messages in the graph.
        Assert.DoesNotContain(r.Relations, x => x.From.Identity is not null || x.To.Identity is not null);
    }

    [Fact]
    public void Slack_members_skip_bots_and_carry_email()
    {
        var r = new SlackNormalizer().Normalize(Input("slack", "workspace:members", "users",
            new JsonObject { ["id"] = "U1", ["name"] = "ana", ["profile"] = new JsonObject { ["real_name"] = "Ana Lopez", ["email"] = "Ana@Example.test" } }));
        var i = Assert.Single(r.Identities);
        Assert.Equal(("ana@example.test", "Ana Lopez"), (i.Email, i.DisplayName));
        Assert.Empty(new SlackNormalizer().Normalize(Input("slack", "workspace:members", "users", new JsonObject { ["id"] = "B1", ["is_bot"] = true })).Identities);
    }

    [Fact]
    public void Notion_rows_with_a_status_become_work_items()
    {
        var row = JsonNode.Parse("""
            {"id":"aa-bb","url":"https://notion.so/x","parent":{"database_id":"db-1"},
             "properties":{"Name":{"type":"title","title":[{"plain_text":"Ship pricing page"}]},
                           "Status":{"type":"status","status":{"name":"In progress"}},
                           "Owner":{"type":"people","people":[{"id":"u1","name":"Ana Lopez","person":{"email":"ana@example.test"}}]}}}
            """)!.AsObject();
        var r = new NotionNormalizer().Normalize(Input("notion", "database:db-1", "rows", row));
        var e = r.Entities.Single(x => x.Primary);
        Assert.Equal((EntityKinds.WorkItem, StatusCategories.InProgress), (e.Kind, e.StatusCategory));
        Assert.Contains(r.Relations, x => x.Type == RelationTypes.AssignedTo && x.To.Identity!.Email == "ana@example.test");
        Assert.Contains(r.Relations, x => x.Type == RelationTypes.PartOf && x.To.Key == NotionNormalizer.DatabaseKey("db-1"));
    }

    [Fact]
    public void Calendar_events_link_organizer_and_invitees_but_not_rooms()
    {
        var ev = JsonNode.Parse("""
            {"id":"e1","summary":"Planning","status":"confirmed","start":{"dateTime":"2026-12-01T10:00:00Z"},"end":{"dateTime":"2026-12-01T11:00:00Z"},
             "organizer":{"email":"ana@example.test"},
             "attendees":[{"email":"ana@example.test"},{"email":"ben@example.test","displayName":"Ben"},{"email":"room-1@resource.calendar.google.com","resource":true}]}
            """)!.AsObject();
        var r = new GoogleNormalizer().Normalize(Input("google-calendar", "calendar:primary", "events", ev));
        Assert.Single(r.Relations, x => x.Type == RelationTypes.OrganizedBy);
        Assert.Single(r.Relations, x => x.Type == RelationTypes.Invites);
        Assert.Contains(r.Events, x => x.Kind == "meeting");
    }

    [Fact]
    public void Unknown_connectors_get_the_generic_mapping_without_guessed_relationships()
    {
        var registry = NormalizerRegistry.Default();
        var n = registry.For("custom.orders");
        Assert.IsType<GenericNormalizer>(n);
        var r = n.Normalize(Input("custom.orders", "endpoint:orders", "records", new JsonObject { ["id"] = 1, ["customer"] = "Fabrikam", ["nested"] = new JsonObject() }));
        Assert.Equal(EntityKinds.Record, r.Entities.Single().Kind);
        Assert.Empty(r.Relations);
        Assert.Contains("customer: Fabrikam", r.Memory.Single().Text);
        // No conventional name field: the title says what it is rather than guessing that "customer" names the record.
        Assert.Equal("records #x", r.Entities.Single().Title);
        Assert.Equal("Fabrikam", r.Entities.Single().Attributes!["customer"]!.GetValue<string>());

        var named = n.Normalize(Input("custom.orders", "endpoint:orders", "records", new JsonObject { ["id"] = 2, ["name"] = "  Spring launch " }, "Orders"));
        Assert.Equal("Spring launch", named.Entities.Single().Title);
    }
}
