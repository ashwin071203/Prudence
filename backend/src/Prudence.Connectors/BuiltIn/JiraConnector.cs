using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

public sealed partial class JiraConnector : IConnector, ISyncSource, ITaskWriter
{
    private const int MaxProjects = 1000;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "jira",
        Name = "Jira Cloud",
        Version = "1.0.0",
        Category = "Project management",
        Publisher = "PRUDENCE",
        Summary = "Projects, issues, sprints and workflow transitions from Jira Cloud.",
        Description = "Reads projects and issues the account can browse, including status history for flow and delay analysis. " +
                      "Creating issues is an approved action: this connector never changes Jira on its own.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.Basic,
            Fields =
            [
                new CredentialField("email", "Atlassian account email", Secret: false, Placeholder: "you@company.com", Pattern: "^[^@\\s]+@[^@\\s]+$"),
                new CredentialField("apiToken", "API token", Help: "Created at id.atlassian.com → Security → API tokens."),
            ],
            Scopes = ["Browse projects (inherited from the account)"],
        },
        Config =
        [
            new ConfigField("siteUrl", "Jira site", Required: true, Placeholder: "https://your-company.atlassian.net",
                Help: "Your Jira Cloud address.", Pattern: "^https://[A-Za-z0-9-]+\\.atlassian\\.net/?$"),
        ],
        Resources =
        [
            new ResourceSpec { Key = "projects", Name = "Projects", Description = "Projects with lead, type and category." },
            new ResourceSpec { Key = "issues", Name = "Issues", Description = "Issues with all fields and their changelog (status history).", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "updated" },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true, Webhooks = true, Write = true },
        Permissions = ["Read projects and issues the account can browse", "Create and update issues — only to carry out an action plan a person approved"],
        SetupSteps =
        [
            "Use a dedicated Atlassian account where possible, with Browse access to the projects PRUDENCE should read.",
            "Create an API token at id.atlassian.com → Security → Create and manage API tokens.",
            "Enter your site address, the account email and the token below.",
        ],
        Limitations =
        [
            "API tokens inherit the account's permissions; projects the account cannot browse are invisible.",
            "Jira Data Center / Server is not supported by this connector.",
            "Sprints and boards are not read in this version.",
        ],
        DocumentationUrl = "https://support.atlassian.com/atlassian-account/docs/manage-api-tokens-for-your-atlassian-account/",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var me = await Get(context, "/rest/api/3/myself", ct);
        var name = me.Json.Str("displayName") ?? "unknown";
        var email = me.Json.Str("emailAddress");
        var warnings = new List<string>();
        if (me.Json.Bool("active") == false) warnings.Add("The Atlassian account is deactivated.");
        return ConnectionCheck.Success(email is null ? name : $"{name} <{email}>", ["account permissions"], warnings);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var samples = new List<JsonObject>();
        var limitations = new List<string>();
        var startAt = 0;
        var truncated = false;
        var site = SiteUrl(context);

        while (true)
        {
            var page = await Get(context, $"/rest/api/3/project/search?startAt={startAt}&maxResults=50&expand=insight", ct);
            var values = page.Json.Objects("values").ToList();
            foreach (var project in values)
            {
                if (resources.Count >= MaxProjects) { truncated = true; break; }
                if (samples.Count < 25) samples.Add(project);
                var key = project.Str("key")!;
                var insight = project["insight"] as JsonObject;
                resources.Add(new DiscoveredResource(
                    $"project:{key}", $"{project.Str("name")} ({key})", "project", ResourceAccess.Available,
                    ProviderId: project.Str("id"),
                    Url: $"{site}/browse/{key}",
                    EstimatedCount: insight.Long("totalIssueCount")));
            }
            if (truncated || page.Json.Bool("isLast") != false || values.Count == 0) break;
            startAt += values.Count;
        }

        if (resources.Count == 0) limitations.Add("The account can sign in but cannot browse any projects.");
        if (truncated) limitations.Add($"Discovery stopped at {MaxProjects} projects.");
        return new DiscoveryResult(resources, limitations, truncated,
            new Dictionary<string, IReadOnlyList<FieldSchema>> { ["project"] = SchemaInference.Infer(samples) });
    }


    // ---------- Sync ----------

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType == "project" ? ["project", "issues"] : [];

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!request.ResourceKey.StartsWith("project:", StringComparison.Ordinal))
            throw new ConnectorConfigurationException($"'{request.ResourceKey}' is not a Jira project.");
        var key = request.ResourceKey["project:".Length..];
        if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z][A-Za-z0-9_]{0,254}$"))
            throw new ConnectorConfigurationException($"'{key}' is not a valid project key.");
        var site = SiteUrl(context);

        var project = (await Get(context, $"/rest/api/3/project/{Uri.EscapeDataString(key)}", ct)).Object;
        yield return new RecordMessage(new SourceRecord("project", project.Str("id") ?? key, project,
            $"{project.Str("name")} ({key})", $"{site}/browse/{key}"));

        // JQL compares dates in the account's time zone at minute precision, so re-read from a day earlier;
        // unchanged issues are recognised by their content hash and do not create new versions.
        var cursor = request.Cursor("issues");
        var jql = $"project = \"{key}\"";
        if (cursor is not null && SyncHelpers.TryParse(cursor, out var since))
            jql += $" AND updated >= \"{since.UtcDateTime.AddDays(-1):yyyy-MM-dd}\"";
        jql += " ORDER BY updated ASC";

        string? token = null;
        var newest = cursor;
        do
        {
            var body = new JsonObject
            {
                ["jql"] = jql,
                ["maxResults"] = 100,
                ["fields"] = new JsonArray("*all"),
                ["expand"] = "changelog",
            };
            if (token is not null) body["nextPageToken"] = token;
            var page = await Post(context, "/rest/api/3/search/jql", body, ct);
            foreach (var issue in page.Json.Objects("issues"))
            {
                var fields = issue["fields"] as JsonObject;
                var updated = fields.Str("updated");
                newest = SyncHelpers.Later(newest, updated);
                var issueKey = issue.Str("key");
                yield return new RecordMessage(new SourceRecord("issues", issue.Str("id") ?? issueKey!, issue,
                    $"{issueKey} {fields.Str("summary")}", $"{site}/browse/{issueKey}", updated));
            }
            if (newest is not null) yield return new StateMessage("issues", newest);
            token = page.Json.Bool("isLast") == true ? null : page.Json.Str("nextPageToken");
        } while (token is not null);
        if (!request.Incremental) yield return new CompleteMessage("issues");
    }

    private static Task<ProviderResponse> Post(ConnectorContext context, string path, JsonObject body, CancellationToken ct)
    {
        var url = SiteUrl(context) + path;
        var authorize = ProviderHttp.Basic(context.RequireCredential("email"), context.RequireCredential("apiToken"));
        return ProviderHttp.SendAsync(context, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = System.Net.Http.Json.JsonContent.Create(body) };
            req.Headers.Accept.ParseAdd("application/json");
            authorize(req);
            return req;
        }, ct);
    }

    private static string SiteUrl(ConnectorContext context)
    {
        var site = context.RequireSetting("siteUrl").TrimEnd('/');
        // *.demo.invalid is the demo sandbox (an RFC 2606 reserved name that never resolves). People cannot configure it:
        // installation settings are validated against the manifest pattern, which allows only atlassian.net.
        if (!System.Text.RegularExpressions.Regex.IsMatch(site, "^https://[A-Za-z0-9-]+\\.(atlassian\\.net|demo\\.invalid)$"))
            throw new ConnectorConfigurationException("The Jira site must look like https://your-company.atlassian.net.");
        return site;
    }

    private static Task<ProviderResponse> Get(ConnectorContext context, string path, CancellationToken ct) =>
        ProviderHttp.GetAsync(context, SiteUrl(context) + path,
            ProviderHttp.Basic(context.RequireCredential("email"), context.RequireCredential("apiToken")), ct);
}
