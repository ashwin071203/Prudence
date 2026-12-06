using Prudence.Domain.Common;

namespace Prudence.Domain.Ingestion;

public static class SyncJobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    /// <summary>Finished, but some resources failed or the per-run record cap was reached.</summary>
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly string[] Active = [Queued, Running];
    public static bool IsFinished(string status) => status is Succeeded or Partial or Failed or Cancelled;
}

/// <summary>Outcome of one resource within a job.</summary>
public sealed record SyncResourceResult(
    string ResourceKey,
    string Name,
    string Status,
    long Read,
    long Created,
    long Updated,
    long Deleted,
    string? Error);

/// <summary>One synchronization run for an installation.</summary>
public sealed class SyncJob : Entity, ITenantScoped
{
    private SyncJob() { }

    public SyncJob(Guid organizationId, Guid installationId, string mode, string trigger, Guid? requestedByUserId, IEnumerable<string>? resourceKeys)
    {
        OrganizationId = organizationId;
        InstallationId = installationId;
        Mode = mode;
        Trigger = trigger;
        RequestedByUserId = requestedByUserId;
        ResourceKeys = resourceKeys?.Distinct().ToList() ?? [];
        Status = SyncJobStatus.Queued;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InstallationId { get; private set; }
    public string Mode { get; private set; } = "";
    /// <summary>manual | schedule</summary>
    public string Trigger { get; private set; } = "";
    public Guid? RequestedByUserId { get; private set; }
    /// <summary>Restricts the job to these resources; empty means every selected resource.</summary>
    public List<string> ResourceKeys { get; private set; } = [];
    public string Status { get; private set; } = SyncJobStatus.Queued;
    public bool CancelRequested { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? HeartbeatAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }

    public int ResourcesTotal { get; private set; }
    public int ResourcesDone { get; private set; }
    public int ResourcesFailed { get; private set; }
    public long RecordsRead { get; private set; }
    public long RecordsCreated { get; private set; }
    public long RecordsUpdated { get; private set; }
    public long RecordsUnchanged { get; private set; }
    public long RecordsDeleted { get; private set; }
    public bool CapReached { get; private set; }
    public string? Message { get; private set; }
    public List<string> Warnings { get; private set; } = [];
    public List<SyncResourceResult> Results { get; private set; } = [];

    public void Begin(int resources)
    {
        ResourcesTotal = resources;
        StartedAt ??= DateTimeOffset.UtcNow;
        HeartbeatAt = DateTimeOffset.UtcNow;
    }

    public void Beat() => HeartbeatAt = DateTimeOffset.UtcNow;

    public void Count(long read, long created, long updated, long unchanged, long deleted)
    {
        RecordsRead += read;
        RecordsCreated += created;
        RecordsUpdated += updated;
        RecordsUnchanged += unchanged;
        RecordsDeleted += deleted;
        Beat();
    }

    public void Warn(string warning)
    {
        if (Warnings.Count < 50 && !Warnings.Contains(warning)) Warnings = [.. Warnings, warning];
    }

    public void MarkCapReached() => CapReached = true;

    public void CompleteResource(SyncResourceResult result)
    {
        Results = [.. Results, result];
        ResourcesDone++;
        if (result.Status == "failed") ResourcesFailed++;
        Beat();
    }

    public void RequestCancel()
    {
        if (SyncJobStatus.IsFinished(Status)) return;
        CancelRequested = true;
        if (Status == SyncJobStatus.Queued) Finish(SyncJobStatus.Cancelled, "Cancelled before it started.");
    }

    public void Finish(string status, string? message)
    {
        Status = status;
        Message = message;
        FinishedAt = DateTimeOffset.UtcNow;
        HeartbeatAt = FinishedAt;
    }
}

/// <summary>Last committed checkpoint for one resource of an installation. Written only after the records before it are stored.</summary>
public sealed class SyncState : Entity, ITenantScoped
{
    private SyncState() { }

    public SyncState(Guid organizationId, Guid installationId, string resourceKey, string stateKey)
    {
        OrganizationId = organizationId;
        InstallationId = installationId;
        ResourceKey = resourceKey;
        StateKey = stateKey;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InstallationId { get; private set; }
    public string ResourceKey { get; private set; } = "";
    public string StateKey { get; private set; } = "";
    public string Cursor { get; private set; } = "";
    public Guid? JobId { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Advance(string cursor, Guid jobId)
    {
        Cursor = cursor;
        JobId = jobId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

/// <summary>
/// A provider record preserved exactly as received, with provenance. When the provider's copy changes the previous
/// content moves to <see cref="RawRecordVersion"/>; records that disappear at the source are flagged, never erased.
/// Content is untrusted data and is never interpreted as instructions.
/// </summary>
public sealed class RawRecord : Entity, ITenantScoped
{
    private RawRecord() { }

    public RawRecord(Guid organizationId, Guid installationId, string resourceKey, string stream, string externalId)
    {
        OrganizationId = organizationId;
        InstallationId = installationId;
        ResourceKey = resourceKey;
        Stream = stream;
        ExternalId = externalId;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InstallationId { get; private set; }
    public string ResourceKey { get; private set; } = "";
    public string Stream { get; private set; } = "";
    public string ExternalId { get; private set; } = "";
    public string Data { get; private set; } = "{}";
    public string ContentHash { get; private set; } = "";
    public string? Title { get; private set; }
    public string? SourceUrl { get; private set; }
    public string? ProviderUpdatedAt { get; private set; }
    public string ConnectorKey { get; private set; } = "";
    public string ConnectorVersion { get; private set; } = "";
    public int Version { get; private set; }
    public bool Deleted { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    /// <summary>When the provider last returned this record.</summary>
    public DateTimeOffset RetrievedAt { get; private set; }
    /// <summary>When the stored content last changed.</summary>
    public DateTimeOffset ChangedAt { get; private set; }
    public Guid? LastJobId { get; private set; }
    /// <summary>Lower-cased title and leading text, for search only.</summary>
    public string SearchText { get; private set; } = "";

    /// <summary>The record version last normalized into the graph and memory (0 = never, or reprocessing requested).</summary>
    public int NormalizedVersion { get; private set; }
    /// <summary>The knowledge pipeline version that normalized it; a newer pipeline re-normalizes everything.</summary>
    public int NormalizedPipeline { get; private set; }
    public DateTimeOffset? NormalizedAt { get; private set; }
    public string? NormalizationError { get; private set; }

    public void MarkNormalized(int pipeline, DateTimeOffset now, string? error = null)
    {
        NormalizedVersion = Version;
        NormalizedPipeline = pipeline;
        NormalizedAt = now;
        NormalizationError = error;
    }

    /// <summary>
    /// Applies a freshly retrieved copy. Returns the previous version to archive when the content changed, or null.
    /// </summary>
    public RawRecordVersion? Apply(string data, string hash, string? title, string? sourceUrl, string? providerUpdatedAt,
        bool deleted, string connectorKey, string connectorVersion, Guid jobId, string searchText, DateTimeOffset now)
    {
        RawRecordVersion? previous = null;
        var isNew = Version == 0;
        var changed = isNew || hash != ContentHash || deleted != Deleted;
        if (!isNew && changed)
            previous = new RawRecordVersion(OrganizationId, Id, Version, Data, ContentHash, RetrievedAt, LastJobId, Deleted);

        if (changed)
        {
            Data = data;
            ContentHash = hash;
            Version++;
            ChangedAt = now;
            SearchText = searchText;
        }
        if (isNew) FirstSeenAt = now;
        if (deleted && !Deleted) DeletedAt = now;
        if (!deleted) DeletedAt = null;
        Deleted = deleted;
        Title = title;
        SourceUrl = sourceUrl;
        ProviderUpdatedAt = providerUpdatedAt;
        ConnectorKey = connectorKey;
        ConnectorVersion = connectorVersion;
        RetrievedAt = now;
        LastJobId = jobId;
        return previous;
    }
}

/// <summary>An earlier content of a <see cref="RawRecord"/>. Append-only.</summary>
public sealed class RawRecordVersion : Entity, ITenantScoped
{
    private RawRecordVersion() { }

    public RawRecordVersion(Guid organizationId, Guid recordId, int version, string data, string contentHash,
        DateTimeOffset retrievedAt, Guid? jobId, bool deleted)
    {
        OrganizationId = organizationId;
        RecordId = recordId;
        Version = version;
        Data = data;
        ContentHash = contentHash;
        RetrievedAt = retrievedAt;
        JobId = jobId;
        Deleted = deleted;
        ArchivedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid RecordId { get; private set; }
    public int Version { get; private set; }
    public string Data { get; private set; } = "{}";
    public string ContentHash { get; private set; } = "";
    public bool Deleted { get; private set; }
    public DateTimeOffset RetrievedAt { get; private set; }
    public Guid? JobId { get; private set; }
    public DateTimeOffset ArchivedAt { get; private set; }
}
