using System.Text.Json.Nodes;

namespace Prudence.Connectors.Normalization;

/// <summary>
/// The canonical entity kinds of the organizational graph. Normalizers map provider records onto these; anything a
/// normalizer does not understand stays available as a generic <see cref="Record"/> and, always, as the raw record.
/// </summary>
public static class EntityKinds
{
    public const string Person = "person";
    public const string Team = "team";
    public const string Project = "project";
    public const string Repository = "repository";
    public const string WorkItem = "work_item";
    public const string PullRequest = "pull_request";
    public const string Commit = "commit";
    public const string Document = "document";
    public const string Database = "database";
    public const string Channel = "channel";
    public const string Meeting = "meeting";
    public const string Record = "record";

    public static readonly string[] All = [Person, Team, Project, Repository, WorkItem, PullRequest, Commit, Document, Database, Channel, Meeting, Record];
}

/// <summary>Relationship types, read as "from {type} to" (e.g. a work item <c>assigned_to</c> a person).</summary>
public static class RelationTypes
{
    public const string AssignedTo = "assigned_to";
    public const string ReportedBy = "reported_by";
    public const string AuthoredBy = "authored_by";
    public const string PartOf = "part_of";
    public const string ChildOf = "child_of";
    public const string Blocks = "blocks";
    public const string RelatesTo = "relates_to";
    public const string Duplicates = "duplicates";
    public const string References = "references";
    public const string Resolves = "resolves";
    public const string DiscussedIn = "discussed_in";
    public const string OwnedBy = "owned_by";
    public const string LastEditedBy = "last_edited_by";
    public const string OrganizedBy = "organized_by";
    public const string Invites = "invites";
    public const string LedBy = "led_by";
    public const string MemberOf = "member_of";

    public static readonly string[] All =
        [AssignedTo, ReportedBy, AuthoredBy, PartOf, ChildOf, Blocks, RelatesTo, Duplicates, References, Resolves, DiscussedIn, OwnedBy, LastEditedBy, OrganizedBy, Invites, LedBy, MemberOf];
}

/// <summary>Normalized lifecycle of work items, independent of each provider's own status names.</summary>
public static class StatusCategories
{
    public const string Open = "open";
    public const string InProgress = "in_progress";
    public const string Done = "done";
    public const string Cancelled = "cancelled";
    public const string Scheduled = "scheduled";
    public const string Unknown = "unknown";
}

/// <summary>How a relationship was established. Shown to users as the explanation of an edge.</summary>
public static class RelationMethods
{
    /// <summary>Read from a structured provider field (e.g. Jira's assignee).</summary>
    public const string Structured = "structured";
    /// <summary>Read from the provider's own change history (e.g. Jira's changelog).</summary>
    public const string History = "history";
    /// <summary>A reference found in text (e.g. "ABC-12" in a commit message); only kept when the target exists.</summary>
    public const string TextReference = "text_reference";
    /// <summary>Added or confirmed by a person.</summary>
    public const string Manual = "manual";
}

/// <summary>
/// One account in one system. <paramref name="Namespace"/> scopes <paramref name="ExternalId"/> (e.g. "github",
/// "atlassian", "slack:{installation}", "google", "email"). Identities are resolved to people by exact id and by email;
/// matching names only ever produce a suggestion for a person to confirm.
/// </summary>
public sealed record IdentityRef(string Namespace, string ExternalId, string? Email = null, string? DisplayName = null, string? Handle = null, bool IsBot = false)
{
    public string Key => $"{Namespace}|{ExternalId}";
}

/// <summary>A reference to an entity: by canonical key, by reference key (text references), or a person by identity.</summary>
public sealed record EntityRef
{
    private EntityRef() { }
    public string? Key { get; private init; }
    public string? RefKey { get; private init; }
    public IdentityRef? Identity { get; private init; }

    public static EntityRef Of(string key) => new() { Key = key };
    /// <summary>Resolves only to an existing entity with this reference key (e.g. "jira:ABC-12"); never creates one.</summary>
    public static EntityRef ByRef(string refKey) => new() { RefKey = refKey };
    public static EntityRef Person(IdentityRef identity) => new() { Identity = identity };

    public override string ToString() => Key ?? (RefKey is not null ? "ref " + RefKey : "identity " + Identity?.Key);
}

/// <summary>
/// An entity a record defines (<paramref name="Primary"/>) or merely mentions (a stub that a later record may fill in).
/// </summary>
public sealed record EntityDraft(
    string Kind,
    string Key,
    string Title,
    bool Primary = true,
    string? RefKey = null,
    string? Status = null,
    string? StatusCategory = null,
    JsonObject? Attributes = null,
    string? SourceUrl = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? UpdatedAt = null);

/// <summary>
/// A relationship asserted by a record. Without an explicit period it holds from when it is first observed until the
/// record stops asserting it; with <paramref name="ValidFrom"/>/<paramref name="ValidTo"/> it carries the provider's own
/// history (for example an assignment that ended).
/// </summary>
public sealed record RelationDraft(
    EntityRef From,
    string Type,
    EntityRef To,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidTo = null,
    string Method = RelationMethods.Structured,
    double Confidence = 1.0)
{
    public bool HasExplicitPeriod => ValidFrom is not null;
}

/// <summary>A dated fact for the organizational timeline. <paramref name="Key"/> makes it idempotent.</summary>
public sealed record EventDraft(string Key, EntityRef Subject, string Kind, DateTimeOffset OccurredAt, string Summary, EntityRef? Actor = null, JsonObject? Data = null);

/// <summary>Text worth remembering and searching, attached to the entity it is about.</summary>
public sealed record MemoryDraft(EntityRef? Subject, string Kind, string Title, string Text, DateTimeOffset? OccurredAt, EntityRef? Author = null, string? SourceUrl = null);

/// <summary>What a provider record means for the graph and memory. Normalizers are pure: same input, same output.</summary>
public sealed class NormalizationResult
{
    public List<EntityDraft> Entities { get; } = [];
    public List<IdentityRef> Identities { get; } = [];
    public List<RelationDraft> Relations { get; } = [];
    public List<EventDraft> Events { get; } = [];
    public List<MemoryDraft> Memory { get; } = [];

    /// <summary>Registers the identity (so it is resolved even without relations) and returns a reference to its person.</summary>
    public EntityRef? Person(IdentityRef? identity)
    {
        if (identity is null) return null;
        if (!Identities.Any(i => i.Key == identity.Key)) Identities.Add(identity);
        return EntityRef.Person(identity);
    }

    public void Relate(EntityRef? from, string type, EntityRef? to, DateTimeOffset? validFrom = null, DateTimeOffset? validTo = null,
        string method = RelationMethods.Structured, double confidence = 1.0)
    {
        if (from is null || to is null) return;
        Relations.Add(new RelationDraft(from, type, to, validFrom, validTo, method, confidence));
    }

    public void Event(string key, EntityRef subject, string kind, DateTimeOffset? at, string summary, EntityRef? actor = null, JsonObject? data = null)
    {
        if (at is { } when) Events.Add(new EventDraft(key, subject, kind, when, summary, actor, data));
    }

    public void Remember(EntityRef? subject, string kind, string title, string? text, DateTimeOffset? at, EntityRef? author = null, string? url = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Memory.Add(new MemoryDraft(subject, kind, title, text.Trim(), at, author, url));
    }
}

/// <summary>A preserved raw record plus the context a normalizer needs to interpret it.</summary>
public sealed record NormalizationInput(
    Guid RecordId,
    Guid InstallationId,
    string ConnectorKey,
    string ResourceKey,
    string? ResourceType,
    string? ResourceName,
    string Stream,
    string ExternalId,
    JsonObject Data,
    string? Title,
    string? SourceUrl,
    string? ProviderUpdatedAt,
    bool Deleted,
    IReadOnlyDictionary<string, string> Config);

/// <summary>
/// Maps one connector's raw records to the canonical model. Increase <see cref="Version"/> whenever the mapping
/// changes; every derived fact records the version that produced it.
/// </summary>
public interface INormalizer
{
    /// <summary>Connector keys this normalizer understands.</summary>
    bool Handles(string connectorKey);
    string Name { get; }
    string Version { get; }
    NormalizationResult Normalize(NormalizationInput input);
}
