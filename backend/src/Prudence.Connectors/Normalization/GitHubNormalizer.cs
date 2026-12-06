using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Normalization;

/// <summary>GitHub repositories, issues, pull requests and commits.</summary>
public sealed partial class GitHubNormalizer : INormalizer
{
    public string Name => "GitHub";
    public string Version => "github-1";
    public bool Handles(string connectorKey) => connectorKey == "github";

    public static string RepoKey(string fullName) => $"github:repo:{fullName.ToLowerInvariant()}";
    public static string IssueKey(string id) => $"github:issue:{id}";

    public NormalizationResult Normalize(NormalizationInput input)
    {
        var r = new NormalizationResult();
        var d = input.Data;
        var fullName = input.ResourceKey.StartsWith("repo:", StringComparison.Ordinal) ? input.ResourceKey[5..] : null;
        var repoRef = input.Stream == "repository" ? null : RepoRef(input, fullName, r);

        switch (input.Stream)
        {
            case "repository":
            {
                var id = d.Long("id")?.ToString() ?? input.ExternalId;
                var name = d.Str("full_name") ?? fullName ?? input.Title ?? id;
                var attrs = new JsonObject
                {
                    ["description"] = d.Str("description"),
                    ["language"] = d.Str("language"),
                    ["visibility"] = d.Str("visibility") ?? (d.Bool("private") == true ? "private" : "public"),
                    ["default_branch"] = d.Str("default_branch"),
                    ["archived"] = d.Bool("archived") ?? false,
                    ["topics"] = d["topics"]?.DeepClone(),
                    ["pushed_at"] = d.Str("pushed_at"),
                };
                r.Entities.Add(new EntityDraft(EntityKinds.Repository, RepoKey(name), name, RefKey: $"gh:{name.ToLowerInvariant()}",
                    Status: d.Bool("archived") == true ? "archived" : "active", Attributes: attrs, SourceUrl: d.Str("html_url"),
                    CreatedAt: TextTools.Time(d, "created_at"), UpdatedAt: TextTools.Time(d, "updated_at")));
                r.Remember(EntityRef.Of(RepoKey(name)), "repository", name, d.Str("description"), TextTools.Time(d, "updated_at"), url: d.Str("html_url"));
                break;
            }
            case "issues":
            case "pull_requests":
                Issue(input, d, fullName, repoRef, r);
                break;
            case "commits":
                Commit(input, d, fullName, repoRef, r);
                break;
        }
        return r;
    }

    private static EntityRef? RepoRef(NormalizationInput input, string? fullName, NormalizationResult r)
    {
        // Issues carry the repository only as a URL; the resource key ("repo:owner/name") names it reliably.
        // Mentioned as a stub, so issues synced before their repository record still attach to it.
        if (fullName is null) return null;
        r.Entities.Add(new EntityDraft(EntityKinds.Repository, RepoKey(fullName), fullName, Primary: false, RefKey: $"gh:{fullName.ToLowerInvariant()}"));
        return EntityRef.Of(RepoKey(fullName));
    }

    private static void Issue(NormalizationInput input, JsonObject d, string? repo, EntityRef? repoRef, NormalizationResult r)
    {
        var id = d.Long("id")?.ToString() ?? input.ExternalId;
        var number = d.Long("number");
        var isPull = d["pull_request"] is JsonObject;
        var pr = d["pull_request"] as JsonObject;
        var title = d.Str("title") ?? input.Title ?? $"#{number}";
        var state = d.Str("state") ?? "open";
        var mergedAt = TextTools.Time(pr, "merged_at");
        var closedAt = TextTools.Time(d, "closed_at");
        var category = state == "open" ? StatusCategories.Open
            : isPull ? (mergedAt is not null ? StatusCategories.Done : StatusCategories.Cancelled)
            : d.Str("state_reason") == "not_planned" ? StatusCategories.Cancelled : StatusCategories.Done;
        var status = isPull && mergedAt is not null ? "merged" : state;
        var self = EntityRef.Of(IssueKey(id));
        var labels = d["labels"] is JsonArray ls ? new JsonArray(ls.OfType<JsonObject>().Select(l => (JsonNode?)JsonValue.Create(l.Str("name"))).ToArray()) : new JsonArray();

        r.Entities.Add(new EntityDraft(isPull ? EntityKinds.PullRequest : EntityKinds.WorkItem, IssueKey(id), $"#{number} {title}",
            RefKey: repo is null ? null : $"gh:{repo.ToLowerInvariant()}#{number}",
            Status: status, StatusCategory: category,
            Attributes: new JsonObject
            {
                ["number"] = number,
                ["type"] = isPull ? "pull request" : "issue",
                ["repository"] = repo,
                ["labels"] = labels,
                ["milestone"] = (d["milestone"] as JsonObject).Str("title"),
                ["comments"] = d.Long("comments"),
                ["closed_at"] = d.Str("closed_at"),
                ["merged_at"] = pr.Str("merged_at"),
            },
            SourceUrl: d.Str("html_url"), CreatedAt: TextTools.Time(d, "created_at"), UpdatedAt: TextTools.Time(d, "updated_at")));

        r.Relate(self, RelationTypes.PartOf, repoRef);
        var author = r.Person(User(d["user"]));
        r.Relate(self, isPull ? RelationTypes.AuthoredBy : RelationTypes.ReportedBy, author);
        if (d["assignees"] is JsonArray assignees)
            foreach (var a in assignees) r.Relate(self, RelationTypes.AssignedTo, r.Person(User(a)));

        var kind = isPull ? "pull request" : "issue";
        r.Event($"github:{id}:created", self, "created", TextTools.Time(d, "created_at"), $"{(isPull ? "Pull request" : "Issue")} #{number} opened: {TextTools.Clip(title, 120)}", author);
        if (mergedAt is not null)
            r.Event($"github:{id}:merged", self, "merged", mergedAt, $"Pull request #{number} merged: {TextTools.Clip(title, 120)}");
        else if (closedAt is not null)
            r.Event($"github:{id}:closed:{d.Str("closed_at")}", self, "closed", closedAt,
                $"{(isPull ? "Pull request" : "Issue")} #{number} closed{(category == StatusCategories.Cancelled ? " without completion" : "")}: {TextTools.Clip(title, 120)}");

        var body = d.Str("body");
        r.Remember(self, kind, $"#{number} {title}", $"{title}\n\n{body}".Trim(), TextTools.Time(d, "updated_at"), author, d.Str("html_url"));
        Link(r, self, $"{title}\n{body}", repo, isPull);
    }

    private static void Commit(NormalizationInput input, JsonObject d, string? repo, EntityRef? repoRef, NormalizationResult r)
    {
        var sha = d.Str("sha") ?? input.ExternalId;
        var meta = d["commit"] as JsonObject;
        var message = meta.Str("message") ?? "";
        var firstLine = message.Split('\n', 2)[0];
        var at = TextTools.Time(meta?["author"], "date") ?? TextTools.Time(meta?["committer"], "date");
        var key = $"github:commit:{input.InstallationId}:{repo?.ToLowerInvariant()}:{sha}";
        var self = EntityRef.Of(key);
        r.Entities.Add(new EntityDraft(EntityKinds.Commit, key, $"{sha[..Math.Min(7, sha.Length)]} {TextTools.Clip(firstLine, 120)}",
            RefKey: repo is null ? null : $"gh:{repo.ToLowerInvariant()}@{sha}",
            Attributes: new JsonObject { ["sha"] = sha, ["repository"] = repo, ["parents"] = (d["parents"] as JsonArray)?.Count },
            SourceUrl: d.Str("html_url"), CreatedAt: at, UpdatedAt: at));
        r.Relate(self, RelationTypes.PartOf, repoRef);

        // Prefer the linked GitHub account; fall back to the commit's e-mail address.
        var author = User(d["author"]);
        var gitAuthor = meta?["author"] as JsonObject;
        var email = TextTools.Email(gitAuthor.Str("email"));
        if (author is not null && email is not null && !IsNoReply(email)) author = author with { Email = email };
        author ??= NoReply(email, gitAuthor.Str("name"))
                   ?? (email is not null ? new IdentityRef("email", email, email, gitAuthor.Str("name")) : null);
        var person = r.Person(author);
        r.Relate(self, RelationTypes.AuthoredBy, person);
        r.Event($"github:commit:{sha}", self, "committed", at, $"Commit {sha[..Math.Min(7, sha.Length)]} on {repo}: {TextTools.Clip(firstLine, 120)}", person);
        r.Remember(self, "commit", TextTools.Clip(firstLine, 160), message, at, person, d.Str("html_url"));
        Link(r, self, message, repo, isPull: false);
    }

    /// <summary>Text references: "fixes #12" resolves an issue; other mentions reference issues, pull requests or Jira keys.</summary>
    private static void Link(NormalizationResult r, EntityRef self, string text, string? repo, bool isPull)
    {
        var closing = TextTools.ClosingReferences(text, repo);
        var own = r.Entities.FirstOrDefault(e => e.Key == self.Key)?.RefKey;
        foreach (var refKey in TextTools.References(text, repo))
        {
            if (refKey == own) continue;
            var type = closing.Contains(refKey) && (isPull || self.Key!.StartsWith("github:commit:")) ? RelationTypes.Resolves : RelationTypes.References;
            r.Relate(self, type, EntityRef.ByRef(refKey), method: RelationMethods.TextReference, confidence: 0.9);
        }
    }

    public static IdentityRef? User(JsonNode? user)
    {
        if (user is not JsonObject u) return null;
        var id = u.Long("id")?.ToString();
        var login = u.Str("login");
        if (id is null && login is null) return null;
        return new IdentityRef("github", id ?? login!, TextTools.Email(u.Str("email")), u.Str("name") ?? login, login, u.Str("type") == "Bot" || login?.EndsWith("[bot]") == true);
    }

    private static bool IsNoReply(string email) => email.EndsWith("@users.noreply.github.com", StringComparison.Ordinal);

    /// <summary>"12345+login@users.noreply.github.com" is GitHub account 12345.</summary>
    private static IdentityRef? NoReply(string? email, string? name)
    {
        if (email is null) return null;
        var m = NoReplyShape().Match(email);
        return m.Success ? new IdentityRef("github", m.Groups[1].Value, null, name ?? m.Groups[2].Value, m.Groups[2].Value) : null;
    }

    [GeneratedRegex(@"^(\d+)\+([^@]+)@users\.noreply\.github\.com$")]
    private static partial Regex NoReplyShape();
}
