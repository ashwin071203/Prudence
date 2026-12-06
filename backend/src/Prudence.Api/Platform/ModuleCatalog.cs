namespace Prudence.Api.Platform;

/// <summary>
/// Single source of truth for what is actually implemented. The UI renders module availability from this list,
/// so it never shows a control for a capability that does not exist yet.
/// </summary>
public static class ModuleCatalog
{
    public sealed record ModuleInfo(string Key, string Name, string Group, int Milestone, string Status, string Summary);

    public const int CurrentMilestone = 9;

    public static readonly IReadOnlyList<ModuleInfo> All =
    [
        new("overview", "Overview", "Command", 1, "available", "Organization command center. Grows as each intelligence module comes online."),
        new("intelligence", "Intelligence", "Command", 5, "available", "Business event intelligence: detection, correlation, severity and routing."),
        new("investigations", "Investigations", "Command", 5, "available", "Evidence-backed investigations with timelines, hypotheses and findings."),
        new("agents", "Agents", "Command", 5, "available", "Specialised agents with bounded tools, run histories and human escalation."),
        new("organization-map", "Organization Map", "Understand", 4, "available", "Temporal knowledge graph of people, work, documents and meetings, with evidence for every edge."),
        new("memory", "Memory", "Understand", 4, "available", "Searchable organizational memory and timeline, cited to source records, with correction."),
        new("predictions", "Predictions", "Anticipate", 6, "available", "Statistical forecasts with measured accuracy and stated uncertainty."),
        new("simulations", "Simulations", "Anticipate", 6, "available", "Compare alternative decisions against an explicit baseline."),
        new("decisions", "Decisions", "Act", 7, "available", "Prioritised recommendations with evidence, trade-offs and approval."),
        new("action-center", "Action Center", "Act", 7, "available", "Approved plans become tasks in Jira or GitHub, with owners and deadlines."),
        new("calendar", "Calendar", "Act", 7, "available", "Google Calendar scheduling with conflict detection and approval."),
        new("analytics", "Analytics", "Measure", 8, "available", "Organization KPIs with definitions, lineage, freshness, drill-down, saved dashboards and exports."),
        new("data-explorer", "Data Explorer", "Connect", 3, "available", "Raw records exactly as received, with provenance, version history and sync activity."),
        new("integrations", "Integrations", "Connect", 2, "available", "Installed connectors, authorization, scopes and sync health."),
        new("marketplace", "Marketplace", "Connect", 2, "available", "Discover connectors, MCP servers and custom API integrations."),
        new("administration", "Administration", "Govern", 1, "available", "Members, roles, teams, invitations, audit log and platform health."),
    ];
}
