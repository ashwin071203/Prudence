using System.Text.Json.Serialization;

namespace Prudence.Connectors.Sdk;

/// <summary>
/// Declarative description of a connector. The manifest is the single source of truth the marketplace,
/// the installation form and the permission review are rendered from, so a connector can never advertise
/// something its manifest does not declare.
/// </summary>
public sealed record ConnectorManifest
{
    /// <summary>Stable, lowercase identifier, e.g. <c>github</c>. Never reused for another provider.</summary>
    public required string Key { get; init; }
    public required string Name { get; init; }
    /// <summary>Semantic version of the connector implementation (not the provider API).</summary>
    public required string Version { get; init; }
    public required string Category { get; init; }
    public required string Publisher { get; init; }
    /// <summary>One sentence for cards.</summary>
    public required string Summary { get; init; }
    /// <summary>What the connector reads, what it cannot read, and why.</summary>
    public required string Description { get; init; }
    public required AuthSpec Auth { get; init; }
    public IReadOnlyList<ResourceSpec> Resources { get; init; } = [];
    public required ConnectorCapabilities Capabilities { get; init; }
    /// <summary>Plain-language list of what access the organization is granting.</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];
    /// <summary>Ordered instructions shown before credentials are entered.</summary>
    public IReadOnlyList<string> SetupSteps { get; init; } = [];
    /// <summary>Known provider limitations surfaced before installation.</summary>
    public IReadOnlyList<string> Limitations { get; init; } = [];
    /// <summary>Non-secret configuration fields (e.g. a Jira site URL).</summary>
    public IReadOnlyList<ConfigField> Config { get; init; } = [];
    public string? DocumentationUrl { get; init; }
    public ConnectorAvailability Availability { get; init; } = ConnectorAvailability.Available;
    public string? AvailabilityNote { get; init; }
    /// <summary>Milestone in which a planned connector becomes installable.</summary>
    public int? PlannedMilestone { get; init; }
    /// <summary>Time allowed for a check or discovery; connectors that start containers need longer than HTTP APIs.</summary>
    public int? OperationTimeoutSeconds { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ConnectorAvailability>))]
public enum ConnectorAvailability
{
    /// <summary>Installable and testable now.</summary>
    [JsonStringEnumMemberName("available")] Available,
    /// <summary>Implemented, but the deployment must supply provider app credentials (e.g. OAuth client).</summary>
    [JsonStringEnumMemberName("requires_configuration")] RequiresConfiguration,
    /// <summary>Listed so organizations can plan; not installable.</summary>
    [JsonStringEnumMemberName("planned")] Planned,
}

public static class AuthKinds
{
    public const string None = "none";
    public const string Bearer = "bearer";
    public const string ApiKey = "api_key";
    public const string Basic = "basic";
    public const string OAuth2 = "oauth2";
    public static readonly string[] All = [None, Bearer, ApiKey, Basic, OAuth2];
}

public sealed record AuthSpec
{
    public required string Kind { get; init; }
    /// <summary>Credential inputs. Secret fields are encrypted at rest and never returned to clients.</summary>
    public IReadOnlyList<CredentialField> Fields { get; init; } = [];
    public OAuthSpec? OAuth { get; init; }
    /// <summary>Scopes the connector asks for; the granted set is recorded on every check.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = [];
}

public sealed record CredentialField(
    string Key,
    string Label,
    bool Secret = true,
    bool Required = true,
    string? Placeholder = null,
    string? Help = null,
    string? Pattern = null,
    /// <summary>Rendered as a multi-line input (e.g. a JSON document).</summary>
    bool Multiline = false);

public sealed record ConfigField(
    string Key,
    string Label,
    bool Required = false,
    string? Placeholder = null,
    string? Help = null,
    string? Pattern = null,
    /// <summary>text | url. URL fields are checked against the deployment's outbound network policy.</summary>
    string Type = "text");

public sealed record OAuthSpec
{
    public required string Provider { get; init; }
    public required string AuthorizeUrl { get; init; }
    public required string TokenUrl { get; init; }
    public bool UsePkce { get; init; } = true;
    /// <summary>Extra query parameters on the authorize request (e.g. access_type=offline).</summary>
    public IReadOnlyDictionary<string, string> ExtraAuthorizeParameters { get; init; } = new Dictionary<string, string>();
}

public sealed record ResourceSpec
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public IReadOnlyList<string> SyncModes { get; init; } = [SyncModesKnown.FullRefresh];
    public string? CursorField { get; init; }
    public IReadOnlyList<string> PrimaryKey { get; init; } = ["id"];
    public bool SupportsDeletes { get; init; }
    public IReadOnlyList<string> RequiredScopes { get; init; } = [];
}

public static class SyncModesKnown
{
    public const string FullRefresh = "full_refresh";
    public const string Incremental = "incremental";
}

public sealed record ConnectorCapabilities
{
    public bool Discovery { get; init; } = true;
    public bool FullRefresh { get; init; }
    public bool Incremental { get; init; }
    public bool Webhooks { get; init; }
    /// <summary>Whether the connector can perform external actions. Actions always require human approval (Milestone 7).</summary>
    public bool Write { get; init; }
}

/// <summary>
/// Implemented by connectors whose availability depends on how the deployment is configured (for example, whether
/// the server may start containers). Overrides <see cref="ConnectorManifest.Availability"/> when it reports a problem.
/// </summary>
public interface IAvailabilityAware
{
    (ConnectorAvailability Availability, string? Note) CurrentAvailability { get; }
}
