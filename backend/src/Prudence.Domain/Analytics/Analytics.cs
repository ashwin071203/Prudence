using Prudence.Domain.Common;

namespace Prudence.Domain.Analytics;

/// <summary>A saved analytics view: which KPIs, in which order, over which period and project.</summary>
public sealed class AnalyticsDashboard : Entity, ITenantScoped
{
    private AnalyticsDashboard() { }
    public AnalyticsDashboard(Guid organizationId, Guid ownerUserId, string name, DateTimeOffset now)
    { OrganizationId = organizationId; OwnerUserId = ownerUserId; Name = name; CreatedAt = now; UpdatedAt = now; }

    public Guid OrganizationId { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public string Name { get; set; } = "";
    /// <summary>Visible to everyone in the organization who can read analytics (only the owner can change it).</summary>
    public bool Shared { get; set; }
    /// <summary>JSON: { kpis: string[], weeks: int, containerId: string|null }.</summary>
    public string Config { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class AlertSeverities
{
    public const string Warning = "warning";
    public const string Critical = "critical";
}

/// <summary>An operational problem noticed by the operations monitor. One row per condition while it lasts.</summary>
public sealed class OperationalAlert : Entity, ITenantScoped
{
    private OperationalAlert() { }
    public OperationalAlert(Guid organizationId, string key, string severity, string title, string detail, string? link, DateTimeOffset now)
    { OrganizationId = organizationId; Key = key; Severity = severity; Title = title; Detail = detail; Link = link; FirstSeenAt = now; LastSeenAt = now; }

    public Guid OrganizationId { get; private set; }
    /// <summary>Identifies the condition, e.g. <c>sync_failing:{installationId}</c>.</summary>
    public string Key { get; private set; } = "";
    public string Severity { get; set; } = AlertSeverities.Warning;
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Link { get; set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public int Occurrences { get; set; } = 1;
}
