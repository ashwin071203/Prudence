using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

public sealed partial class GitHubConnector : IConnector, ISyncSource, ITaskWriter
{
    public const string ApiBase = "https://api.github.com";
    private const int MaxRepositories = 1000;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "github",
        Name = "GitHub",
        Version = "1.0.0",
        Category = "Engineering",
        Publisher = "PRUDENCE",
        Summary = "Repositories, issues, pull requests and commits from GitHub.",
        Description = "Reads repository metadata, issues, pull requests and commit history that the token can access. " +
                      "It does not read code contents in this version and never pushes, comments or merges on its own.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.Bearer,
            Fields = [new CredentialField("token", "Personal access token", Placeholder: "github_pat_… or ghp_…",
                Help: "Fine-grained token with read-only access to Metadata, Issues and Pull requests on the repositories you choose.",
                Pattern: "^(gh[pousr]_|github_pat_)[A-Za-z0-9_]{20,}$")],
            Scopes = ["repo (classic) or fine-grained: Metadata, Issues, Pull requests — read-only"],
        },
        Resources =
        [
            new ResourceSpec { Key = "repositories", Name = "Repositories", Description = "Repository metadata, topics, visibility, activity timestamps.", SyncModes = [SyncModesKnown.FullRefresh] },
            new ResourceSpec { Key = "issues", Name = "Issues", Description = "Issues with labels, assignees and state changes.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "updated_at" },
            new ResourceSpec { Key = "pull_requests", Name = "Pull requests", Description = "Pull requests with review state and merge timing.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "updated_at" },
            new ResourceSpec { Key = "commits", Name = "Commits", Description = "Commit metadata on the default branch (author, time, message); the first sync reads the last 90 days.", SyncModes = [SyncModesKnown.Incremental], CursorField = "committed_at" },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true, Webhooks = true, Write = true },
        Permissions = ["Read repository metadata, issues, pull requests and commits the token can see", "Create and update issues — only to carry out an action plan a person approved"],
        SetupSteps =
        [
            "GitHub → Settings → Developer settings → Fine-grained personal access tokens → Generate new token.",
            "Choose the resource owner and the repositories PRUDENCE may read.",
            "Repository permissions: Metadata (read), Issues (read), Pull requests (read). Leave everything else at No access.",
            "Paste the token below. It is encrypted at rest and never shown again.",
        ],
        Limitations =
        [
            "Only repositories the token can access are visible; private repositories need explicit grant.",
            "Fine-grained tokens do not report scopes, so PRUDENCE shows what discovery could actually reach instead.",
            "GitHub allows 5,000 API requests per hour per token; large organizations sync gradually.",
            "Commit history before the first sync reaches back 90 days; earlier commits are not read in this version.",
        ],
        DocumentationUrl = "https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var response = await Get(context, $"{ApiBase}/user", ct);
        var login = response.Json.Str("login") ?? "unknown";
        var name = response.Json.Str("name");
        var scopesHeader = response.Header("X-OAuth-Scopes");
        var warnings = new List<string>();
        IReadOnlyList<string> scopes;
        if (scopesHeader is null)
        {
            scopes = [];
            warnings.Add("This is a fine-grained token: GitHub does not report its permissions. Discovery shows exactly what it can reach.");
        }
        else
        {
            scopes = scopesHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!scopes.Contains("repo")) warnings.Add("The token has no 'repo' scope, so private repositories are not visible.");
            var writeScopes = scopes.Where(s => s is "delete_repo" or "admin:org" or "admin:repo_hook" or "workflow" or "write:packages").ToList();
            if (writeScopes.Count > 0) warnings.Add($"The token has broader scopes than PRUDENCE needs ({string.Join(", ", writeScopes)}). Consider a read-only token.");
        }
        return ConnectionCheck.Success(name is null ? login : $"{name} (@{login})", scopes, warnings);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var limitations = new List<string>();
        var samples = new List<JsonObject>();
        var truncated = false;

        try
        {
            var orgs = await Get(context, $"{ApiBase}/user/orgs?per_page=100", ct);
            foreach (var org in orgs.Json.Objects())
            {
                var login = org.Str("login")!;
                resources.Add(new DiscoveredResource($"org:{login}", login, "organization", ResourceAccess.Available,
                    ProviderId: org.Long("id")?.ToString(), Url: $"https://github.com/{login}"));
            }
        }
        catch (ProviderException ex) when (ex.Status == CheckStatus.Forbidden)
        {
            limitations.Add("Organization membership is not visible to this token; repositories are still listed.");
        }

        string? url = $"{ApiBase}/user/repos?per_page=100&sort=updated&affiliation=owner,collaborator,organization_member";
        var count = 0;
        while (url is not null)
        {
            var page = await Get(context, url, ct);
            foreach (var repo in page.Json.Objects())
            {
                if (count++ >= MaxRepositories) { truncated = true; break; }
                if (samples.Count < 25) samples.Add(repo);
                var fullName = repo.Str("full_name")!;
                var owner = (repo["owner"] as JsonObject).Str("login");
                var archived = repo.Bool("archived") == true;
                resources.Add(new DiscoveredResource(
                    $"repo:{fullName}", fullName, "repository",
                    archived ? ResourceAccess.Limited : ResourceAccess.Available,
                    ParentKey: owner is null || !resources.Any(r => r.Key == $"org:{owner}") ? null : $"org:{owner}",
                    ProviderId: repo.Long("id")?.ToString(),
                    Url: repo.Str("html_url"),
                    EstimatedCount: repo.Long("open_issues_count"),
                    LimitationReason: archived ? "Archived: read-only on GitHub, history is still readable." : null));
            }
            url = truncated ? null : Pagination.NextLink(page);
        }

        if (count == 0) limitations.Add("The token can authenticate but cannot see any repositories. Grant it repository access on GitHub.");
        if (truncated) limitations.Add($"Discovery stopped at {MaxRepositories} repositories. All repositories remain syncable once selected by name.");

        return new DiscoveryResult(resources, limitations, truncated,
            new Dictionary<string, IReadOnlyList<FieldSchema>> { ["repository"] = SchemaInference.Infer(samples) });
    }


    // ---------- Sync ----------

    /// <summary>First sync of commit history reaches back this far; older history is not read in this version.</summary>
    public static readonly TimeSpan CommitWindow = TimeSpan.FromDays(90);
    private const int MaxCommitsPerRun = 5000;

    public IReadOnlyList<string> StreamsFor(string resourceType) =>
        resourceType == "repository" ? ["repository", "issues", "pull_requests", "commits"] : [];

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!request.ResourceKey.StartsWith("repo:", StringComparison.Ordinal))
            throw new ConnectorConfigurationException($"'{request.ResourceKey}' is not a repository.");
        var fullName = request.ResourceKey["repo:".Length..];
        var parts = fullName.Split('/');
        if (parts.Length != 2) throw new ConnectorConfigurationException($"'{fullName}' is not an owner/name pair.");
        var repoUrl = $"{ApiBase}/repos/{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}";

        var repo = (await Get(context, repoUrl, ct)).Object;
        yield return new RecordMessage(new SourceRecord("repository", repo.Long("id")?.ToString() ?? fullName, repo,
            fullName, repo.Str("html_url"), repo.Str("updated_at")));

        // The issues endpoint returns issues and pull requests together, oldest change first, so each page is a safe checkpoint.
        var since = request.Cursor("issues");
        string? url = $"{repoUrl}/issues?state=all&sort=updated&direction=asc&per_page=100" + (since is null ? "" : $"&since={Uri.EscapeDataString(since)}");
        var newest = since;
        while (url is not null)
        {
            var page = await Get(context, url, ct);
            foreach (var item in page.Json.Objects())
            {
                var isPull = item["pull_request"] is JsonObject;
                var number = item.Long("number");
                newest = SyncHelpers.Later(newest, item.Str("updated_at"));
                yield return new RecordMessage(new SourceRecord(isPull ? "pull_requests" : "issues", item.Long("id")?.ToString() ?? $"{number}",
                    item, $"#{number} {item.Str("title")}", item.Str("html_url"), item.Str("updated_at")));
            }
            if (newest is not null) yield return new StateMessage("issues", newest);
            url = Pagination.NextLink(page);
        }
        if (!request.Incremental)
        {
            yield return new CompleteMessage("issues");
            yield return new CompleteMessage("pull_requests");
        }

        // Commits arrive newest first; the checkpoint is written once the window has been read.
        var commitSince = request.Cursor("commits") ?? SyncHelpers.Iso(DateTimeOffset.UtcNow - CommitWindow);
        url = $"{repoUrl}/commits?per_page=100&since={Uri.EscapeDataString(commitSince)}";
        string? newestCommit = null;
        var read = 0;
        while (url is not null)
        {
            var page = await TryGetCommits(context, url, ct);
            if (page is null)
            {
                yield return new LogMessage("info", $"{fullName} has no commits yet.");
                break;
            }
            foreach (var commit in page.Json.Objects())
            {
                var meta = commit["commit"] as JsonObject;
                var at = (meta?["committer"] as JsonObject).Str("date");
                newestCommit = SyncHelpers.Later(newestCommit, at);
                var message = meta.Str("message") ?? "";
                var firstLine = message.Split('\n', 2)[0];
                yield return new RecordMessage(new SourceRecord("commits", commit.Str("sha")!, commit,
                    firstLine.Length > 120 ? firstLine[..120] + "…" : firstLine, commit.Str("html_url"), at));
                read++;
            }
            if (read >= MaxCommitsPerRun)
            {
                yield return new LogMessage("warn", $"{fullName}: more than {MaxCommitsPerRun} new commits since {commitSince}; older commits in that range were skipped in this run.");
                break;
            }
            url = Pagination.NextLink(page);
        }
        if (newestCommit is not null) yield return new StateMessage("commits", newestCommit);
    }

    /// <summary>GitHub answers 409 for an empty repository.</summary>
    private static async Task<ProviderResponse?> TryGetCommits(ConnectorContext context, string url, CancellationToken ct)
    {
        try { return await Get(context, url, ct); }
        catch (ProviderException ex) when (ex.HttpStatus == 409) { return null; }
    }

    private static Task<ProviderResponse> Get(ConnectorContext context, string url, CancellationToken ct)
    {
        var token = context.RequireCredential("token");
        return ProviderHttp.GetAsync(context, url, r =>
        {
            ProviderHttp.Bearer(token)(r);
            r.Headers.Accept.Clear();
            r.Headers.Accept.ParseAdd("application/vnd.github+json");
            r.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }, ct);
    }
}
