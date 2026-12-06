using Prudence.Domain.Common;

namespace Prudence.Domain.Integrations;

/// <summary>
/// An object created in the demo sandbox that stands in for a provider (a Jira issue, a GitHub issue, a calendar event)
/// when an approved action targets a demo integration. Stored as the provider-shaped JSON the real API would return.
/// </summary>
public sealed class DemoSandboxItem : Entity, ITenantScoped
{
    private DemoSandboxItem() { }

    public DemoSandboxItem(Guid organizationId, Guid installationId, string kind, string container, string externalId, string? key, string json)
    {
        OrganizationId = organizationId;
        InstallationId = installationId;
        Kind = kind;
        Container = container;
        ExternalId = externalId;
        Key = key;
        Json = json;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InstallationId { get; private set; }
    /// <summary><c>jira_issue</c>, <c>github_issue</c> or <c>calendar_event</c>.</summary>
    public string Kind { get; private set; } = "";
    /// <summary>Jira project key, GitHub <c>owner/repo</c> or calendar id.</summary>
    public string Container { get; private set; } = "";
    public string ExternalId { get; private set; } = "";
    public string? Key { get; private set; }
    public string Json { get; private set; } = "{}";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Replace(string json) { Json = json; UpdatedAt = DateTimeOffset.UtcNow; }
}

public static class DemoSandboxKinds
{
    public const string JiraIssue = "jira_issue";
    public const string GitHubIssue = "github_issue";
    public const string CalendarEvent = "calendar_event";
}
