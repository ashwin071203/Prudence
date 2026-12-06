using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Prudence.Connectors.Sdk;

/// <summary>
/// A connector talks to exactly one provider. Implementations must be stateless; everything they need arrives
/// in the <see cref="ConnectorContext"/>. Content returned by a provider is untrusted data: connectors never
/// interpret it as instructions, and downstream consumers treat it the same way.
/// </summary>
public interface IConnector
{
    ConnectorManifest Manifest { get; }

    /// <summary>Verifies credentials and reports the identity and scopes the provider actually granted.</summary>
    Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct);

    /// <summary>
    /// Lists the resources this installation can see. Anything the credentials cannot reach is reported with
    /// <see cref="ResourceAccess.Unavailable"/> or <see cref="ResourceAccess.Limited"/> and a reason — never omitted
    /// silently and never claimed.
    /// </summary>
    Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct);
}

/// <summary>
/// Reads records from one discovered resource. Messages follow the Airbyte protocol's shape: records, then a state
/// checkpoint once everything before it is safe to persist. The engine commits a checkpoint only after the records
/// that precede it are stored, so an interrupted run resumes without gaps.
/// </summary>
public interface ISyncSource
{
    /// <summary>Streams produced for a resource of the given discovered type; empty when the type is not syncable.</summary>
    IReadOnlyList<string> StreamsFor(string resourceType);

    IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, CancellationToken ct);
}

/// <summary>Verifies and parses provider webhooks. Declared for later milestones; no connector implements it yet.</summary>
public interface IWebhookHandler
{
    bool Verify(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, string secret);
    IReadOnlyList<SourceRecord> Parse(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body);
}

/// <param name="ResourceKey">Discovered resource key, e.g. <c>repo:acme/api</c>.</param>
/// <param name="ResourceType">Discovered resource type, e.g. <c>repository</c>.</param>
/// <param name="ProviderId">Provider identifier of the resource, if discovery returned one.</param>
/// <param name="Mode"><see cref="SyncModesKnown.Incremental"/> or <see cref="SyncModesKnown.FullRefresh"/>.</param>
/// <param name="State">Last committed checkpoint per state key. Empty for a full refresh.</param>
public sealed record SyncRequest(
    string ResourceKey,
    string ResourceType,
    string? ProviderId,
    string Mode,
    IReadOnlyDictionary<string, string> State)
{
    public bool Incremental => Mode == SyncModesKnown.Incremental;
    public string? Cursor(string key) => Incremental && State.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;
}

public abstract record SyncMessage;

/// <summary>A record exactly as the provider returned it.</summary>
public sealed record RecordMessage(SourceRecord Record) : SyncMessage;

/// <summary>Checkpoint: every record for <paramref name="Key"/> up to <paramref name="Cursor"/> has been emitted.</summary>
public sealed record StateMessage(string Key, string Cursor) : SyncMessage;

/// <summary>
/// Every record that currently exists in <paramref name="Stream"/> has been emitted. Sent only by full reads that cover the
/// whole stream (not by time-windowed reads), so the engine may flag records that were not seen as deleted at the source.
/// </summary>
public sealed record CompleteMessage(string Stream) : SyncMessage;

/// <summary>Diagnostic from the connector; <c>warn</c> messages are surfaced on the job.</summary>
public sealed record LogMessage(string Level, string Message) : SyncMessage;

/// <summary>A raw record exactly as the provider returned it. Provenance is completed by the engine.</summary>
public sealed record SourceRecord(
    string Stream,
    string ExternalId,
    JsonObject Data,
    string? Title = null,
    string? SourceUrl = null,
    string? ProviderUpdatedAt = null,
    bool Deleted = false);


/// <summary>Where a piece of data came from. Every derived fact in PRUDENCE must be traceable to one of these.</summary>
public sealed record SourceProvenance(
    string ConnectorKey,
    string ConnectorVersion,
    string ResourceKey,
    string? SourceUrl,
    DateTimeOffset RetrievedAt,
    string? ProviderUpdatedAt);

public sealed class ConnectorContext
{
    public required IReadOnlyDictionary<string, string> Credentials { get; init; }
    public required JsonObject Config { get; init; }
    public required HttpClient Http { get; init; }
    public required ILogger Logger { get; init; }
    public RetryPolicy Retry { get; init; } = RetryPolicy.Default;

    public string? Credential(string key) => Credentials.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
    public string RequireCredential(string key) => Credential(key) ?? throw new ConnectorConfigurationException($"Credential '{key}' is missing.");
    public string? Setting(string key) => Config.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
    public string RequireSetting(string key) => Setting(key) ?? throw new ConnectorConfigurationException($"Setting '{key}' is missing.");
}

public sealed class ConnectorConfigurationException(string message) : Exception(message);

[JsonConverter(typeof(JsonStringEnumConverter<CheckStatus>))]
public enum CheckStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("auth_failed")] AuthFailed,
    [JsonStringEnumMemberName("forbidden")] Forbidden,
    [JsonStringEnumMemberName("rate_limited")] RateLimited,
    [JsonStringEnumMemberName("unreachable")] Unreachable,
    [JsonStringEnumMemberName("misconfigured")] Misconfigured,
    [JsonStringEnumMemberName("provider_error")] ProviderError,
}

public sealed record ConnectionCheck(
    CheckStatus Status,
    string Message,
    string? Identity = null,
    IReadOnlyList<string>? GrantedScopes = null,
    IReadOnlyList<string>? Warnings = null)
{
    public bool Ok => Status == CheckStatus.Ok;
    public static ConnectionCheck Success(string identity, IReadOnlyList<string>? scopes = null, IReadOnlyList<string>? warnings = null, string? message = null)
        => new(CheckStatus.Ok, message ?? $"Connected as {identity}.", identity, scopes ?? [], warnings ?? []);
    public static ConnectionCheck Fail(CheckStatus status, string message) => new(status, message, null, [], []);
}

[JsonConverter(typeof(JsonStringEnumConverter<ResourceAccess>))]
public enum ResourceAccess
{
    [JsonStringEnumMemberName("available")] Available,
    [JsonStringEnumMemberName("limited")] Limited,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
}

public sealed record DiscoveredResource(
    string Key,
    string Name,
    string Type,
    ResourceAccess Access,
    string? ParentKey = null,
    string? ProviderId = null,
    string? Url = null,
    long? EstimatedCount = null,
    string? LimitationReason = null,
    IReadOnlyList<FieldSchema>? Fields = null);

public sealed record FieldSchema(string Name, string Type, bool Nullable);

public sealed record DiscoveryResult(
    IReadOnlyList<DiscoveredResource> Resources,
    IReadOnlyList<string> Limitations,
    bool Truncated = false,
    /// <summary>Inferred field schema per resource type (e.g. "repository"), from sampled provider records.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<FieldSchema>>? Schemas = null);
