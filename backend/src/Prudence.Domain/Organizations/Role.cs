namespace Prudence.Domain.Organizations;

/// <summary>Organization-level roles, ordered from most to least privileged.</summary>
public enum Role
{
    Owner = 0,
    Admin = 1,
    Manager = 2,
    Analyst = 3,
    Viewer = 4,
}

/// <summary>
/// Fine-grained permissions. Authorization is deterministic and lives here, in code, never in a model prompt.
/// Agents (later milestones) receive a subset of these and are checked by the same evaluator.
/// </summary>
public static class Permissions
{
    public const string OrganizationRead = "organization.read";
    public const string OrganizationManage = "organization.manage";
    public const string MembersRead = "members.read";
    public const string MembersInvite = "members.invite";
    public const string MembersManage = "members.manage";
    public const string TeamsManage = "teams.manage";
    public const string AuditRead = "audit.read";
    public const string IntegrationsRead = "integrations.read";
    public const string IntegrationsManage = "integrations.manage";
    public const string DecisionsApprove = "decisions.approve";
    public const string ActionsExecute = "actions.execute";
    public const string AgentsConfigure = "agents.configure";
    public const string DataRead = "data.read";
    /// <summary>Correct the graph and memory: merge or split people, reject edges, mark facts outdated, reprocess.</summary>
    public const string KnowledgeCurate = "knowledge.curate";
    /// <summary>Acknowledge, resolve and dismiss events; configure event rules and alert routing.</summary>
    public const string EventsManage = "events.manage";
    /// <summary>Start investigations and give feedback on findings. Agents only read; they never act.</summary>
    public const string InvestigationsRun = "investigations.run";
    /// <summary>Run decision simulations (create, change, clone and delete scenarios). Simulations only estimate; they change nothing.</summary>
    public const string SimulationsRun = "simulations.run";
    /// <summary>Retrain prediction models on demand.</summary>
    public const string PredictionsManage = "predictions.manage";

    private static readonly string[] Viewer = [OrganizationRead, MembersRead, DataRead];
    private static readonly string[] Analyst = [.. Viewer, IntegrationsRead, InvestigationsRun, SimulationsRun];
    private static readonly string[] Manager = [.. Analyst, MembersInvite, TeamsManage, DecisionsApprove, ActionsExecute, KnowledgeCurate, EventsManage, PredictionsManage];
    private static readonly string[] Admin = [.. Manager, OrganizationManage, MembersManage, AuditRead, IntegrationsManage, AgentsConfigure];
    private static readonly string[] Owner = Admin;

    public static IReadOnlyList<string> For(Role role) => role switch
    {
        Role.Owner => Owner,
        Role.Admin => Admin,
        Role.Manager => Manager,
        Role.Analyst => Analyst,
        Role.Viewer => Viewer,
        _ => [],
    };

    public static bool Has(Role role, string permission) => For(role).Contains(permission);

    /// <summary>An actor may only grant roles strictly below their own, except Owners, who may grant any role.</summary>
    public static bool CanAssign(Role actor, Role target) => actor == Role.Owner || actor < target;
}
