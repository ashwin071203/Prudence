using Prudence.Domain.Common;

namespace Prudence.Domain.Knowledge;

/// <summary>
/// A node of the organizational graph: a person, team, project, repository, work item, document, channel, meeting or
/// generic record. Built from raw records by normalizers; <see cref="Key"/> is the stable canonical identity
/// (e.g. "jira:acme.atlassian.net:issue:10042").
/// </summary>
public sealed class KnowledgeEntity : Entity, ITenantScoped
{
    private KnowledgeEntity() { }

    public KnowledgeEntity(Guid organizationId, string kind, string key, string title, DateTimeOffset now)
    {
        OrganizationId = organizationId;
        Kind = kind;
        Key = key;
        Title = title;
        FirstSeenAt = now;
        LastSeenAt = now;
        IsStub = true;
        SearchText = title.ToLowerInvariant();
    }

    public Guid OrganizationId { get; private set; }
    public string Kind { get; private set; } = "";
    public string Key { get; private set; } = "";
    /// <summary>Short key that text references resolve to (e.g. "jira:ABC-12", "gh:acme/shop#4").</summary>
    public string? RefKey { get; private set; }
    public string Title { get; private set; } = "";
    public string? Status { get; private set; }
    public string? StatusCategory { get; private set; }
    public string Attributes { get; private set; } = "{}";
    public string? SourceUrl { get; private set; }
    public Guid? InstallationId { get; private set; }
    public string? ConnectorKey { get; private set; }
    /// <summary>The raw record that defines this entity (null for people, teams and stubs).</summary>
    public Guid? PrimaryRecordId { get; private set; }
    public string? NormalizerVersion { get; private set; }
    public DateTimeOffset? SourceCreatedAt { get; private set; }
    public DateTimeOffset? SourceUpdatedAt { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; private set; }
    /// <summary>Known only because another record mentions it; its own record has not been read.</summary>
    public bool IsStub { get; private set; }
    public DateTimeOffset? DeletedAtSource { get; private set; }
    public DateTimeOffset? OutdatedAt { get; private set; }
    public string? OutdatedNote { get; private set; }
    public Guid? OutdatedByUserId { get; private set; }
    /// <summary>For people merged by a person's decision: the person this one now belongs to.</summary>
    public Guid? MergedIntoId { get; private set; }
    public string SearchText { get; private set; } = "";

    public void Define(string kind, string title, string? refKey, string? status, string? statusCategory, string attributes, string? sourceUrl,
        Guid? installationId, string? connectorKey, Guid? recordId, string normalizerVersion, DateTimeOffset? createdAt, DateTimeOffset? updatedAt,
        bool deleted, DateTimeOffset now)
    {
        Kind = kind;
        Title = Trim(title, 500);
        RefKey = refKey;
        Status = status;
        StatusCategory = statusCategory;
        Attributes = attributes;
        SourceUrl = sourceUrl;
        InstallationId = installationId;
        ConnectorKey = connectorKey;
        PrimaryRecordId = recordId;
        NormalizerVersion = normalizerVersion;
        SourceCreatedAt = createdAt;
        SourceUpdatedAt = updatedAt;
        IsStub = false;
        LastSeenAt = now;
        DeletedAtSource = deleted ? DeletedAtSource ?? now : null;
        SearchText = $"{Title} {RefKey}".ToLowerInvariant();
    }

    /// <summary>A mention; only fills in what a stub does not know yet.</summary>
    public void Mention(string? refKey, Guid? installationId, string? connectorKey, DateTimeOffset now)
    {
        RefKey ??= refKey;
        InstallationId ??= installationId;
        ConnectorKey ??= connectorKey;
        LastSeenAt = now;
        SearchText = $"{Title} {RefKey}".ToLowerInvariant();
    }

    public void Rename(string title)
    {
        Title = Trim(title, 500);
        SearchText = $"{Title} {RefKey}".ToLowerInvariant();
    }

    public void MarkDeletedAtSource(DateTimeOffset at) => DeletedAtSource ??= at;

    public void MarkOutdated(Guid userId, string? note, DateTimeOffset now)
    {
        OutdatedAt = now;
        OutdatedNote = note;
        OutdatedByUserId = userId;
    }

    public void ClearOutdated()
    {
        OutdatedAt = null;
        OutdatedNote = null;
        OutdatedByUserId = null;
    }

    public void MergeInto(Guid target) => MergedIntoId = target;

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// One account in one system (GitHub user, Jira account, Slack member, Google address, PRUDENCE member), resolved to a
/// person. Resolution is deterministic and explained by <see cref="Method"/>.
/// </summary>
public sealed class PersonIdentity : Entity, ITenantScoped
{
    private PersonIdentity() { }

    public PersonIdentity(Guid organizationId, string ns, string externalId, Guid personId, string method, DateTimeOffset now)
    {
        OrganizationId = organizationId;
        Namespace = ns;
        ExternalId = externalId;
        PersonId = personId;
        Method = method;
        FirstSeenAt = now;
        LastSeenAt = now;
    }

    public Guid OrganizationId { get; private set; }
    public string Namespace { get; private set; } = "";
    public string ExternalId { get; private set; } = "";
    public Guid PersonId { get; private set; }
    public string? Email { get; private set; }
    public string? DisplayName { get; private set; }
    public string? Handle { get; private set; }
    public bool IsBot { get; private set; }
    /// <summary>new · email · member_email · merged · split · directory.</summary>
    public string Method { get; private set; } = "new";
    public Guid? InstallationId { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; private set; }

    public void Observe(string? email, string? displayName, string? handle, bool isBot, Guid? installationId, DateTimeOffset now)
    {
        Email = email ?? Email;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? DisplayName : displayName.Trim();
        Handle = handle ?? Handle;
        IsBot = isBot;
        InstallationId ??= installationId;
        LastSeenAt = now;
    }

    public void MoveTo(Guid personId, string method)
    {
        PersonId = personId;
        Method = method;
    }
}

/// <summary>
/// A directed, time-bounded edge with evidence. Each row is owned by the raw record that asserts it (or by a person, for
/// manual edges); the graph aggregates rows that connect the same entities. <see cref="ValidTo"/> null means current.
/// </summary>
public sealed class Relationship : Entity, ITenantScoped
{
    private Relationship() { }

    public Relationship(Guid organizationId, Guid fromId, string type, Guid toId, Guid? sourceRecordId, int sourceRecordVersion,
        DateTimeOffset validFrom, DateTimeOffset? validTo, bool explicitPeriod, string method, double confidence, string? normalizerVersion,
        Guid? viaIdentityId, DateTimeOffset now)
    {
        OrganizationId = organizationId;
        FromId = fromId;
        Type = type;
        ToId = toId;
        SourceRecordId = sourceRecordId;
        SourceRecordVersion = sourceRecordVersion;
        ValidFrom = validFrom;
        ValidTo = validTo;
        ExplicitPeriod = explicitPeriod;
        Method = method;
        Confidence = confidence;
        NormalizerVersion = normalizerVersion;
        ViaIdentityId = viaIdentityId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid OrganizationId { get; private set; }
    public Guid FromId { get; private set; }
    public string Type { get; private set; } = "";
    public Guid ToId { get; private set; }
    public Guid? SourceRecordId { get; private set; }
    public int SourceRecordVersion { get; private set; }
    public DateTimeOffset ValidFrom { get; private set; }
    public DateTimeOffset? ValidTo { get; private set; }
    /// <summary>The period comes from the provider's own history rather than from when PRUDENCE observed it.</summary>
    public bool ExplicitPeriod { get; private set; }
    public string Method { get; private set; } = "structured";
    public double Confidence { get; private set; }
    public string? NormalizerVersion { get; private set; }
    /// <summary>The identity through which a person endpoint was resolved; used to re-derive edges after a split.</summary>
    public Guid? ViaIdentityId { get; private set; }
    public DateTimeOffset? RejectedAt { get; private set; }
    public Guid? RejectedByUserId { get; private set; }
    public string? RejectedReason { get; private set; }
    public Guid? CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsCurrent => ValidTo is null;

    public void Reassert(int recordVersion, DateTimeOffset? validTo, double confidence, string? normalizerVersion, Guid? viaIdentityId, DateTimeOffset now)
    {
        SourceRecordVersion = recordVersion;
        if (ExplicitPeriod) ValidTo = validTo;
        Confidence = confidence;
        NormalizerVersion = normalizerVersion;
        ViaIdentityId = viaIdentityId ?? ViaIdentityId;
        UpdatedAt = now;
    }

    /// <summary>The source no longer asserts this edge: it becomes history.</summary>
    public void End(DateTimeOffset at)
    {
        ValidTo ??= at < ValidFrom ? ValidFrom : at;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Reject(Guid userId, string? reason, DateTimeOffset now)
    {
        RejectedAt = now;
        RejectedByUserId = userId;
        RejectedReason = reason;
        UpdatedAt = now;
    }

    public void Restore(DateTimeOffset now)
    {
        RejectedAt = null;
        RejectedByUserId = null;
        RejectedReason = null;
        UpdatedAt = now;
    }

    public void Repoint(Guid from, Guid to)
    {
        if (FromId == from) FromId = to;
        if (ToId == from) ToId = to;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public static Relationship Manual(Guid organizationId, Guid fromId, string type, Guid toId, Guid userId, DateTimeOffset now)
    {
        var r = new Relationship(organizationId, fromId, type, toId, null, 0, now, null, false, "manual", 1.0, null, null, now);
        r.CreatedByUserId = userId;
        return r;
    }
}

/// <summary>A dated fact on the organizational timeline (created, moved to Done, merged, meeting held…). Idempotent by key.</summary>
public sealed class TimelineEvent : Entity, ITenantScoped
{
    private TimelineEvent() { }

    public TimelineEvent(Guid organizationId, string key, Guid entityId, string kind, DateTimeOffset occurredAt, string summary)
    {
        OrganizationId = organizationId;
        Key = key;
        EntityId = entityId;
        Kind = kind;
        OccurredAt = occurredAt;
        Summary = summary;
        RecordedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public string Key { get; private set; } = "";
    public Guid EntityId { get; private set; }
    public string Kind { get; private set; } = "";
    public DateTimeOffset OccurredAt { get; private set; }
    public string Summary { get; private set; } = "";
    public Guid? ActorId { get; private set; }
    public Guid? ViaIdentityId { get; private set; }
    public string? Data { get; private set; }
    public Guid? SourceRecordId { get; private set; }
    public string? NormalizerVersion { get; private set; }
    public DateTimeOffset RecordedAt { get; private set; }

    public void Set(Guid entityId, string kind, DateTimeOffset occurredAt, string summary, Guid? actorId, Guid? viaIdentityId, string? data, Guid? recordId, string? normalizerVersion)
    {
        EntityId = entityId;
        Kind = kind;
        OccurredAt = occurredAt;
        Summary = summary.Length > 500 ? summary[..500] : summary;
        ActorId = actorId;
        ViaIdentityId = viaIdentityId;
        Data = data;
        SourceRecordId = recordId;
        NormalizerVersion = normalizerVersion;
    }

    public void Repoint(Guid from, Guid to)
    {
        if (EntityId == from) EntityId = to;
        if (ActorId == from) ActorId = to;
    }
}

/// <summary>
/// A searchable passage of organizational memory, cited back to the raw record (and version) it came from.
/// The vector embedding lives in a pgvector column managed outside the ORM.
/// </summary>
public sealed class MemoryItem : Entity, ITenantScoped
{
    private MemoryItem() { }

    public MemoryItem(Guid organizationId, Guid recordId, int recordVersion, int chunk, Guid installationId)
    {
        OrganizationId = organizationId;
        RawRecordId = recordId;
        RecordVersion = recordVersion;
        ChunkIndex = chunk;
        InstallationId = installationId;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid RawRecordId { get; private set; }
    public int RecordVersion { get; private set; }
    public int ChunkIndex { get; private set; }
    public Guid InstallationId { get; private set; }
    public Guid? EntityId { get; private set; }
    public Guid? AuthorId { get; private set; }
    public Guid? ViaIdentityId { get; private set; }
    public string Kind { get; private set; } = "";
    public string Title { get; private set; } = "";
    public string Text { get; private set; } = "";
    public string ContentHash { get; private set; } = "";
    public string[] Tags { get; private set; } = [];
    public DateTimeOffset? OccurredAt { get; private set; }
    public string? SourceUrl { get; private set; }
    public string? NormalizerVersion { get; private set; }
    /// <summary>The source record changed and this passage no longer reflects it. Kept for history, excluded by default.</summary>
    public DateTimeOffset? SupersededAt { get; private set; }
    public DateTimeOffset? OutdatedAt { get; private set; }
    public string? OutdatedNote { get; private set; }
    public Guid? OutdatedByUserId { get; private set; }
    public string? EmbeddingModel { get; private set; }
    public DateTimeOffset? EmbeddedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Set(Guid? entityId, Guid? authorId, Guid? viaIdentityId, string kind, string title, string text, string hash, string[] tags,
        DateTimeOffset? occurredAt, string? sourceUrl, string normalizerVersion)
    {
        EntityId = entityId;
        AuthorId = authorId;
        ViaIdentityId = viaIdentityId;
        Kind = kind;
        Title = title.Length > 300 ? title[..300] : title;
        Text = text;
        ContentHash = hash;
        Tags = tags;
        OccurredAt = occurredAt;
        SourceUrl = sourceUrl;
        NormalizerVersion = normalizerVersion;
    }

    public void Supersede(DateTimeOffset now) => SupersededAt ??= now;

    /// <summary>The text changed in place; its vector no longer matches and is recomputed.</summary>
    public void ResetEmbedding()
    {
        EmbeddedAt = null;
        EmbeddingModel = null;
    }

    public void MarkEmbedded(string model, DateTimeOffset now)
    {
        EmbeddingModel = model;
        EmbeddedAt = now;
    }

    public void MarkOutdated(Guid userId, string? note, DateTimeOffset now)
    {
        OutdatedAt = now;
        OutdatedNote = note;
        OutdatedByUserId = userId;
    }

    public void ClearOutdated()
    {
        OutdatedAt = null;
        OutdatedNote = null;
        OutdatedByUserId = null;
    }

    public void Repoint(Guid from, Guid to)
    {
        if (EntityId == from) EntityId = to;
        if (AuthorId == from) AuthorId = to;
    }
}

/// <summary>
/// Two people who may be the same person (same name in different systems, or a handle matching an e-mail). Never
/// merged automatically: someone with <c>knowledge.curate</c> accepts or rejects it.
/// </summary>
public sealed class IdentitySuggestion : Entity, ITenantScoped
{
    private IdentitySuggestion() { }

    public IdentitySuggestion(Guid organizationId, Guid personA, Guid personB, string reason, string detail)
    {
        OrganizationId = organizationId;
        PersonAId = personA.CompareTo(personB) < 0 ? personA : personB;
        PersonBId = personA.CompareTo(personB) < 0 ? personB : personA;
        Reason = reason;
        Detail = detail;
        Status = "open";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid PersonAId { get; private set; }
    public Guid PersonBId { get; private set; }
    /// <summary>same_name · handle_matches_email.</summary>
    public string Reason { get; private set; } = "";
    public string Detail { get; private set; } = "";
    /// <summary>open · accepted · rejected · obsolete.</summary>
    public string Status { get; private set; } = "open";
    public Guid? DecidedByUserId { get; private set; }
    public DateTimeOffset? DecidedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Decide(string status, Guid? userId, DateTimeOffset now)
    {
        Status = status;
        DecidedByUserId = userId;
        DecidedAt = now;
    }
}

/// <summary>A text reference (e.g. "ABC-12" in a commit) whose target has not been synced yet. Resolved when it arrives.</summary>
public sealed class UnresolvedReference : Entity, ITenantScoped
{
    private UnresolvedReference() { }

    public UnresolvedReference(Guid organizationId, Guid sourceRecordId, string refKey)
    {
        OrganizationId = organizationId;
        SourceRecordId = sourceRecordId;
        RefKey = refKey;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid SourceRecordId { get; private set; }
    public string RefKey { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
}
