using Prudence.Domain.Common;

namespace Prudence.Domain.Integrations;

public enum InstallationStatus
{
    /// <summary>Created; waiting for OAuth consent or for credentials to pass a check.</summary>
    PendingAuthorization = 0,
    Connected = 1,
    /// <summary>The last check failed (credentials revoked, provider unreachable, …).</summary>
    Error = 2,
    /// <summary>Turned off by a person. Nothing runs against the provider.</summary>
    Disabled = 3,
}

/// <summary>One configured connection between an organization and a provider.</summary>
public sealed class IntegrationInstallation : Entity, ITenantScoped
{
    private IntegrationInstallation() { }

    public IntegrationInstallation(Guid organizationId, string connectorKey, string connectorVersion, string displayName,
        string configJson, Guid createdByUserId, Guid? customConnectorId = null)
    {
        OrganizationId = organizationId;
        ConnectorKey = connectorKey;
        ConnectorVersion = connectorVersion;
        DisplayName = displayName.Trim();
        ConfigJson = configJson;
        CreatedByUserId = createdByUserId;
        CustomConnectorId = customConnectorId;
        Status = InstallationStatus.PendingAuthorization;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public string ConnectorKey { get; private set; } = "";
    public string ConnectorVersion { get; private set; } = "";
    public Guid? CustomConnectorId { get; private set; }
    public string DisplayName { get; private set; } = "";
    public InstallationStatus Status { get; private set; }
    /// <summary>Non-secret configuration as JSON.</summary>
    public string ConfigJson { get; private set; } = "{}";

    /// <summary>Encrypted credential envelope. Never leaves the server.</summary>
    public string? EncryptedCredentials { get; private set; }
    /// <summary>Non-secret hints per credential field (e.g. "…a1b2"), safe to display.</summary>
    public Dictionary<string, string> CredentialHints { get; private set; } = new();
    public DateTimeOffset? CredentialsUpdatedAt { get; private set; }
    public DateTimeOffset? CredentialsExpireAt { get; private set; }

    public string? Identity { get; private set; }
    public List<string> GrantedScopes { get; private set; } = [];
    public List<string> Warnings { get; private set; } = [];
    public string? LastCheckStatus { get; private set; }
    public string? LastCheckMessage { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public DateTimeOffset? LastSuccessAt { get; private set; }
    public int ConsecutiveFailures { get; private set; }

    public DateTimeOffset? LastDiscoveredAt { get; private set; }
    public List<string> DiscoveryLimitations { get; private set; } = [];
    public string? SchemasJson { get; private set; }

    /// <summary>Minutes between scheduled syncs; null means manual only.</summary>
    public int? SyncIntervalMinutes { get; private set; }
    public DateTimeOffset? LastSyncAt { get; private set; }
    public string? LastSyncStatus { get; private set; }
    /// <summary>Finish time of the last run that stored data without failing (succeeded or partial).</summary>
    public DateTimeOffset? LastSyncSucceededAt { get; private set; }

    /// <summary>
    /// A demo-scenario integration: its data is fictional and it never contacts the provider. Writes go to an
    /// in-process sandbox and connection checks report the sandbox, so nothing can be mistaken for a real connection.
    /// </summary>
    public bool IsDemo { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? DisabledAt { get; private set; }

    public void MarkDemo() { IsDemo = true; Touch(); }

    public void Rename(string displayName) { DisplayName = displayName.Trim(); Touch(); }

    public void UpdateConfig(string configJson) { ConfigJson = configJson; Touch(); }

    /// <summary>Moves a custom-connector installation to another published version of its definition.</summary>
    public void PinVersion(string version) { ConnectorVersion = version; Touch(); }

    public void SetCredentials(string envelope, Dictionary<string, string> hints, DateTimeOffset? expiresAt = null)
    {
        EncryptedCredentials = envelope;
        CredentialHints = hints;
        CredentialsUpdatedAt = DateTimeOffset.UtcNow;
        CredentialsExpireAt = expiresAt;
        Touch();
    }

    /// <summary>Re-encryption under a new key, or a refreshed OAuth access token. Not a user-visible rotation.</summary>
    public void ReplaceCredentialEnvelope(string envelope, DateTimeOffset? expiresAt)
    {
        EncryptedCredentials = envelope;
        CredentialsExpireAt = expiresAt;
    }

    /// <summary>Applies the result of a connection check and returns whether the health state changed.</summary>
    public bool RecordCheck(bool ok, string status, string message, string? identity, IEnumerable<string>? scopes, IEnumerable<string>? warnings)
    {
        var before = Status;
        LastCheckStatus = status;
        LastCheckMessage = message;
        LastCheckedAt = DateTimeOffset.UtcNow;
        Warnings = warnings?.ToList() ?? [];
        if (ok)
        {
            Identity = identity;
            GrantedScopes = scopes?.ToList() ?? [];
            LastSuccessAt = LastCheckedAt;
            ConsecutiveFailures = 0;
            if (Status != InstallationStatus.Disabled) Status = InstallationStatus.Connected;
        }
        else
        {
            ConsecutiveFailures++;
            if (Status != InstallationStatus.Disabled)
                Status = EncryptedCredentials is null && LastSuccessAt is null ? InstallationStatus.PendingAuthorization : InstallationStatus.Error;
        }
        Touch();
        return before != Status;
    }

    public void RecordDiscovery(IEnumerable<string> limitations, string schemasJson)
    {
        LastDiscoveredAt = DateTimeOffset.UtcNow;
        DiscoveryLimitations = limitations.ToList();
        SchemasJson = schemasJson;
        Touch();
    }

    public void SetSchedule(int? minutes) { SyncIntervalMinutes = minutes; Touch(); }

    public void RecordSync(string status, DateTimeOffset finishedAt, bool storedData)
    {
        LastSyncAt = finishedAt;
        LastSyncStatus = status;
        if (storedData) LastSyncSucceededAt = finishedAt;
    }

    public void Disable()
    {
        if (Status == InstallationStatus.Disabled) return;
        Status = InstallationStatus.Disabled;
        DisabledAt = DateTimeOffset.UtcNow;
        Touch();
    }

    /// <summary>Re-enables; the health is unknown until the next check, so the status reflects the last known result.</summary>
    public void Enable()
    {
        if (Status != InstallationStatus.Disabled) return;
        DisabledAt = null;
        Status = LastSuccessAt is not null && LastCheckStatus == "ok" ? InstallationStatus.Connected
            : EncryptedCredentials is null ? InstallationStatus.PendingAuthorization
            : InstallationStatus.Error;
        Touch();
    }

    private void Touch() => UpdatedAt = DateTimeOffset.UtcNow;
}

/// <summary>A resource found by discovery. Selection records which resources the organization wants synchronized.</summary>
public sealed class DiscoveredResource : Entity, ITenantScoped
{
    private DiscoveredResource() { }

    public DiscoveredResource(Guid organizationId, Guid installationId, string key)
    {
        OrganizationId = organizationId;
        InstallationId = installationId;
        Key = key;
        FirstSeenAt = LastSeenAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid InstallationId { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Type { get; private set; } = "";
    public string Access { get; private set; } = "available";
    public string? ParentKey { get; private set; }
    public string? ProviderId { get; private set; }
    public string? Url { get; private set; }
    public long? EstimatedCount { get; private set; }
    public string? LimitationReason { get; private set; }
    public string? FieldsJson { get; private set; }
    public bool Selected { get; private set; }
    /// <summary>False when the last discovery no longer returned this resource (deleted or access revoked).</summary>
    public bool Present { get; private set; } = true;
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; private set; }

    public void Update(string name, string type, string access, string? parentKey, string? providerId, string? url,
        long? estimatedCount, string? limitationReason, string? fieldsJson)
    {
        Name = name;
        Type = type;
        Access = access;
        ParentKey = parentKey;
        ProviderId = providerId;
        Url = url;
        EstimatedCount = estimatedCount;
        LimitationReason = limitationReason;
        FieldsJson = fieldsJson;
        Present = true;
        LastSeenAt = DateTimeOffset.UtcNow;
    }

    public void MarkMissing() => Present = false;

    public void Select(bool selected) => Selected = selected && Access != "unavailable" && Present;
}

/// <summary>
/// Pending OAuth authorization. Not tenant-filtered because the provider redirect arrives without a session;
/// it is bound to its organization and user and is single-use, short-lived and looked up by hash only.
/// </summary>
public sealed class OAuthAuthorization : Entity
{
    private OAuthAuthorization() { }

    public OAuthAuthorization(Guid organizationId, Guid userId, Guid installationId, string stateHash, string protectedVerifier, TimeSpan lifetime)
    {
        OrganizationId = organizationId;
        UserId = userId;
        InstallationId = installationId;
        StateHash = stateHash;
        ProtectedVerifier = protectedVerifier;
        CreatedAt = DateTimeOffset.UtcNow;
        ExpiresAt = CreatedAt + lifetime;
    }

    public Guid OrganizationId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid InstallationId { get; private set; }
    public string StateHash { get; private set; } = "";
    public string ProtectedVerifier { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? ConsumedAt { get; private set; }

    public bool IsUsable(DateTimeOffset now) => ConsumedAt is null && now < ExpiresAt;
    public void Consume() => ConsumedAt = DateTimeOffset.UtcNow;
}
