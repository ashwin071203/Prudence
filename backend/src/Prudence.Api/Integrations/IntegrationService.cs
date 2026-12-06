using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Prudence.Connectors;
using Prudence.Connectors.BuiltIn;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Integrations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;
using DiscoveredResourceRow = Prudence.Domain.Integrations.DiscoveredResource;

namespace Prudence.Api.Integrations;

public sealed record DiscoveryOutcome(bool Ok, ConnectionCheck? Failure, int Found, int Added, int Missing, bool Truncated, IReadOnlyList<string> Limitations);

/// <summary>Connects installations to connectors: resolves the implementation, decrypts credentials, refreshes OAuth tokens, runs checks and discovery.</summary>
public sealed class IntegrationService(
    PrudenceDbContext db,
    ConnectorCatalog catalog,
    SecretProtector secrets,
    OutboundPolicy policy,
    OAuthClients oauth,
    IHttpClientFactory httpFactory,
    IServiceScopeFactory scopes,
    ILoggerFactory loggers)
{
    public const string HttpClientName = "connectors";
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(60);
    private readonly ILogger _log = loggers.CreateLogger<IntegrationService>();

    private static TimeSpan TimeoutFor(IConnector connector) =>
        connector.Manifest.OperationTimeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : OperationTimeout;

    public static string SecretContext(Guid organizationId, Guid installationId) => $"org:{organizationId}/installation:{installationId}";

    public static bool IsOAuth(ConnectorManifest m) => m.Auth.Kind == AuthKinds.OAuth2 && m.Auth.OAuth is not null;

    /// <summary>Effective availability: OAuth connectors need the deployment's provider app credentials.</summary>
    public (ConnectorAvailability Availability, string? Note) AvailabilityOf(ConnectorManifest m)
    {
        if (m.Availability != ConnectorAvailability.Available) return (m.Availability, m.AvailabilityNote);
        if (catalog.Find(m.Key) is IAvailabilityAware aware && aware.CurrentAvailability.Availability != ConnectorAvailability.Available)
            return aware.CurrentAvailability;
        if (IsOAuth(m) && !oauth.IsConfigured(m.Auth.OAuth!.Provider))
            return (ConnectorAvailability.RequiresConfiguration,
                $"A server administrator must register a {char.ToUpperInvariant(m.Auth.OAuth.Provider[0])}{m.Auth.OAuth.Provider[1..]} OAuth app and set Connectors__OAuth__{m.Auth.OAuth.Provider}__ClientId / ClientSecret.");
        return (ConnectorAvailability.Available, null);
    }

    /// <summary>Finds an installable connector by marketplace key: built-in, or this organization's published custom connector.</summary>
    public async Task<(IConnector? Connector, CustomConnector? Custom)> FindInstallableAsync(string key, CancellationToken ct)
    {
        if (catalog.Find(key) is { } builtIn) return (builtIn, null);
        if (!key.StartsWith(DeclarativeConnector.KeyPrefix, StringComparison.Ordinal)) return (null, null);
        var customKey = key[DeclarativeConnector.KeyPrefix.Length..];
        var custom = await db.CustomConnectors.Include(c => c.Versions).SingleOrDefaultAsync(c => c.Key == customKey, ct);
        if (custom?.Published is not { } published) return (null, custom);
        var (spec, _) = DeclarativeSpecs.Parse(published.SpecJson, policy);
        return (spec is null ? null : new DeclarativeConnector(spec), custom);
    }

    public async Task<IConnector?> ResolveAsync(IntegrationInstallation installation, CancellationToken ct)
    {
        if (installation.CustomConnectorId is not { } customId) return catalog.Find(installation.ConnectorKey);
        var version = await db.CustomConnectorVersions.AsNoTracking()
            .SingleOrDefaultAsync(v => v.CustomConnectorId == customId && v.Version == installation.ConnectorVersion, ct);
        if (version is null) return null;
        var (spec, _) = DeclarativeSpecs.Parse(version.SpecJson, policy);
        return spec is null ? null : new DeclarativeConnector(spec);
    }

    public ConnectorContext CreateContext(IReadOnlyDictionary<string, string> credentials, JsonObject config) => new()
    {
        Credentials = credentials,
        Config = config,
        Http = httpFactory.CreateClient(HttpClientName),
        Logger = loggers.CreateLogger("Prudence.Connectors"),
    };

    public static JsonObject ParseConfig(string json) => JsonNode.Parse(json) as JsonObject ?? new JsonObject();

    /// <summary>Builds the runtime context for an installation, refreshing OAuth tokens and re-encrypting under the active key as needed.</summary>
    public async Task<(ConnectorContext? Context, ConnectionCheck? Failure)> ContextForAsync(IntegrationInstallation installation, IConnector connector, CancellationToken ct)
    {
        var manifest = connector.Manifest;
        if (installation.IsDemo) return (DemoContext(installation), null);
        if (installation.EncryptedCredentials is null)
            return (null, ConnectionCheck.Fail(CheckStatus.Misconfigured,
                IsOAuth(manifest) ? "Authorization has not been completed. Select Connect to continue." : "No credentials are stored."));

        var secretContext = SecretContext(installation.OrganizationId, installation.Id);
        Dictionary<string, string> credentials;
        try
        {
            credentials = secrets.UnprotectDictionary(installation.EncryptedCredentials, secretContext);
        }
        catch (SecretDecryptionException ex)
        {
            return (null, ConnectionCheck.Fail(CheckStatus.Misconfigured, ex.Message));
        }

        var envelopeChanged = secrets.NeedsRotation(installation.EncryptedCredentials);
        if (IsOAuth(manifest) && installation.CredentialsExpireAt is { } expires && expires <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            if (credentials.GetValueOrDefault("refresh_token") is not { Length: > 0 } refresh)
                return (null, ConnectionCheck.Fail(CheckStatus.AuthFailed, "The access token expired and no refresh token was granted. Reconnect the integration."));
            try
            {
                var tokens = await oauth.RefreshAsync(manifest.Auth.OAuth!, refresh, ct);
                credentials = OAuthCredentials(tokens, credentials.GetValueOrDefault("scope"));
                installation.ReplaceCredentialEnvelope(secrets.ProtectDictionary(credentials, secretContext), tokens.ExpiresAt);
                envelopeChanged = false;
            }
            catch (ProviderException ex)
            {
                return (null, ConnectionCheck.Fail(ex.Status, ex.Message));
            }
        }
        if (envelopeChanged)
            installation.ReplaceCredentialEnvelope(secrets.ProtectDictionary(credentials, secretContext), installation.CredentialsExpireAt);

        return (CreateContext(credentials, ParseConfig(installation.ConfigJson)), null);
    }

    public const string DemoCheckMessage = "Demo sandbox: fictional data. Nothing is sent to or read from the real provider.";
    public const string DemoNotAvailable = "This is a demo integration with fixed, fictional data. It has no provider to discover, sync or authorize. To do that, connect a real integration in a non-demo organization.";

    /// <summary>
    /// A demo integration talks to the in-process sandbox instead of the network. The real connector code runs; only
    /// the transport differs, and the placeholder credentials below are never sent anywhere.
    /// </summary>
    private ConnectorContext DemoContext(IntegrationInstallation installation) => new()
    {
        Credentials = new Dictionary<string, string>
        {
            ["email"] = "sandbox@demo.invalid", ["apiToken"] = "demo-sandbox", ["token"] = "demo-sandbox", ["access_token"] = "demo-sandbox",
            ["scope"] = string.Join(' ', installation.GrantedScopes),
        },
        Config = ParseConfig(installation.ConfigJson),
        Http = new HttpClient(new Demo.DemoSandboxHandler(scopes, installation.OrganizationId, installation.Id, installation.ConnectorKey)) { Timeout = TimeSpan.FromSeconds(30) },
        Logger = loggers.CreateLogger("Prudence.Connectors.Demo"),
    };

    public static Dictionary<string, string> OAuthCredentials(OAuthTokens tokens, string? previousScope)
    {
        var creds = new Dictionary<string, string> { ["access_token"] = tokens.AccessToken };
        if (tokens.RefreshToken is not null) creds["refresh_token"] = tokens.RefreshToken;
        if ((tokens.Scope ?? previousScope) is { } scope) creds["scope"] = scope;
        return creds;
    }

    /// <summary>Runs a connection check and records it on the installation (caller saves). Returns the check and whether the health state changed.</summary>
    public async Task<(ConnectionCheck Check, bool StatusChanged)> CheckAsync(IntegrationInstallation installation, CancellationToken ct)
    {
        var check = await RunCheckAsync(installation, ct);
        var changed = installation.RecordCheck(check.Ok, StatusName(check.Status), check.Message, check.Identity, check.GrantedScopes, check.Warnings);
        return (check, changed);
    }

    private async Task<ConnectionCheck> RunCheckAsync(IntegrationInstallation installation, CancellationToken ct)
    {
        var connector = await ResolveAsync(installation, ct);
        if (connector is null) return ConnectionCheck.Fail(CheckStatus.Misconfigured, "The connector version this integration uses is no longer available.");
        if (installation.IsDemo)
            return ConnectionCheck.Success(Demo.DemoSandboxHandler.SandboxIdentity, installation.GrantedScopes,
                ["Demo integration: its data is fictional and approved writes go to the PRUDENCE demo sandbox."], DemoCheckMessage);
        var (context, failure) = await ContextForAsync(installation, connector, ct);
        if (context is null) return failure!;
        return await GuardedCheckAsync(connector, context, ct);
    }

    /// <summary>Runs a check with a timeout and converts unexpected failures into a provider error instead of a 500.</summary>
    public async Task<ConnectionCheck> GuardedCheckAsync(IConnector connector, ConnectorContext context, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeoutFor(connector));
        try
        {
            return await connector.CheckAsync(context, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ConnectionCheck.Fail(CheckStatus.Unreachable, "The provider did not respond in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Connector {Connector} check failed unexpectedly", connector.Manifest.Key);
            return ConnectionCheck.Fail(CheckStatus.ProviderError, "The provider returned a response the connector could not interpret.");
        }
    }

    public async Task<(DiscoveryResult? Result, ConnectionCheck? Failure)> GuardedDiscoverAsync(IConnector connector, ConnectorContext context, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeoutFor(connector) * 2);
        try
        {
            return (await connector.DiscoverAsync(context, cts.Token), null);
        }
        catch (ProviderException ex) { return (null, ConnectionCheck.Fail(ex.Status, ex.Message)); }
        catch (ConnectorConfigurationException ex) { return (null, ConnectionCheck.Fail(CheckStatus.Misconfigured, ex.Message)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, ConnectionCheck.Fail(CheckStatus.Unreachable, "Discovery took too long and was stopped."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Connector {Connector} discovery failed unexpectedly", connector.Manifest.Key);
            return (null, ConnectionCheck.Fail(CheckStatus.ProviderError, "The provider returned a response the connector could not interpret."));
        }
    }

    /// <summary>Discovers resources and reconciles them with stored ones (caller saves).</summary>
    public async Task<DiscoveryOutcome> DiscoverAsync(IntegrationInstallation installation, CancellationToken ct)
    {
        var connector = await ResolveAsync(installation, ct);
        if (connector is null) return Failed(ConnectionCheck.Fail(CheckStatus.Misconfigured, "The connector version this integration uses is no longer available."));
        if (installation.IsDemo) return Failed(ConnectionCheck.Fail(CheckStatus.Misconfigured, DemoNotAvailable));
        var (context, failure) = await ContextForAsync(installation, connector, ct);
        if (context is null) return Failed(failure!);

        var (result, discoveryFailure) = await GuardedDiscoverAsync(connector, context, ct);
        if (result is null)
        {
            if (discoveryFailure!.Status is CheckStatus.AuthFailed or CheckStatus.Forbidden)
                installation.RecordCheck(false, StatusName(discoveryFailure.Status), discoveryFailure.Message, null, null, null);
            return Failed(discoveryFailure);
        }

        var limitations = result.Limitations.ToList();
        var existing = await db.DiscoveredResources.Where(r => r.InstallationId == installation.Id).ToDictionaryAsync(r => r.Key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        var skipped = 0;
        foreach (var r in result.Resources)
        {
            if (r.Key.Length > 600 || !seen.Add(r.Key)) { skipped++; continue; }
            if (!existing.TryGetValue(r.Key, out var row))
            {
                row = new DiscoveredResourceRow(installation.OrganizationId, installation.Id, r.Key);
                db.DiscoveredResources.Add(row);
                added++;
            }
            row.Update(Clip(r.Name, 400)!, Clip(r.Type, 48)!, StatusName(r.Access), r.ParentKey is { Length: <= 600 } p ? p : null,
                Clip(r.ProviderId, 200), r.Url is { Length: <= 1000 } u && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? u : null,
                r.EstimatedCount, Clip(r.LimitationReason, 600),
                r.Fields is { Count: > 0 } f ? JsonSerializer.Serialize(f, JsonSerializerOptions.Web) : null);
        }
        var missing = 0;
        foreach (var (key, row) in existing)
        {
            if (seen.Contains(key) || !row.Present) continue;
            row.MarkMissing();
            missing++;
        }
        if (skipped > 0) limitations.Add($"{skipped} resource(s) were skipped because their identifiers were duplicated or too long.");

        installation.RecordDiscovery(limitations, JsonSerializer.Serialize(result.Schemas ?? new Dictionary<string, IReadOnlyList<FieldSchema>>(), JsonSerializerOptions.Web));
        _log.LogInformation("Discovery for installation {Installation} found {Count} resources ({Added} new, {Missing} missing)", installation.Id, seen.Count, added, missing);
        return new DiscoveryOutcome(true, null, seen.Count, added, missing, result.Truncated, limitations);

        static DiscoveryOutcome Failed(ConnectionCheck failure) => new(false, failure, 0, 0, 0, false, []);
    }

    // ---------- Validation of user input against the manifest ----------

    public (Dictionary<string, string> Errors, JsonObject Config) ValidateConfig(ConnectorManifest manifest, Dictionary<string, string?>? input)
    {
        var errors = new Dictionary<string, string>();
        var config = new JsonObject();
        input ??= new();
        foreach (var key in input.Keys.Where(k => manifest.Config.All(f => f.Key != k)))
            errors[$"config.{key}"] = "This connector has no such setting.";
        foreach (var field in manifest.Config)
        {
            var value = input.GetValueOrDefault(field.Key)?.Trim();
            var at = $"config.{field.Key}";
            if (string.IsNullOrEmpty(value))
            {
                if (field.Required) errors[at] = $"{field.Label} is required.";
                continue;
            }
            if (value.Length > 1000) { errors[at] = "Use at most 1,000 characters."; continue; }
            if (field.Pattern is not null && !Matches(field.Pattern, value)) { errors[at] = field.Help ?? $"{field.Label} has an unexpected format."; continue; }
            if (field.Type == "url")
            {
                var (_, urlError) = policy.ValidateUserUrl(value);
                if (urlError is not null) { errors[at] = urlError; continue; }
            }
            config[field.Key] = value;
        }
        return (errors, config);
    }

    public static (Dictionary<string, string> Errors, Dictionary<string, string> Credentials) ValidateCredentials(ConnectorManifest manifest, Dictionary<string, string?>? input)
    {
        var errors = new Dictionary<string, string>();
        var creds = new Dictionary<string, string>();
        input ??= new();
        foreach (var key in input.Keys.Where(k => manifest.Auth.Fields.All(f => f.Key != k)))
            errors[$"credentials.{key}"] = "This connector has no such credential.";
        foreach (var field in manifest.Auth.Fields)
        {
            var value = input.GetValueOrDefault(field.Key)?.Trim();
            var at = $"credentials.{field.Key}";
            if (string.IsNullOrEmpty(value))
            {
                if (field.Required) errors[at] = $"{field.Label} is required.";
                continue;
            }
            if (value.Length > 4000) { errors[at] = "That value is too long."; continue; }
            if (field.Pattern is not null && !Matches(field.Pattern, value)) { errors[at] = $"This does not look like a valid {field.Label.ToLowerInvariant()}."; continue; }
            creds[field.Key] = value;
        }
        return (errors, creds);
    }

    /// <summary>Display hints that reveal nothing useful about a secret.</summary>
    public static Dictionary<string, string> Hints(ConnectorManifest manifest, IReadOnlyDictionary<string, string> credentials)
    {
        var hints = new Dictionary<string, string>();
        foreach (var field in manifest.Auth.Fields)
        {
            if (!credentials.TryGetValue(field.Key, out var value)) continue;
            hints[field.Key] = !field.Secret ? value : value.Length >= 16 ? $"•••• {value[^4..]}" : "••••";
        }
        return hints;
    }

    private static bool Matches(string pattern, string value)
    {
        try { return Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string? Clip(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    public static string StatusName<T>(T value) where T : struct, Enum =>
        JsonSerializer.Serialize(value, JsonSerializerOptions.Web).Trim('"');

    public static string StatusName(InstallationStatus status) => status switch
    {
        InstallationStatus.PendingAuthorization => "pending_authorization",
        InstallationStatus.Connected => "connected",
        InstallationStatus.Error => "error",
        InstallationStatus.Disabled => "disabled",
        _ => status.ToString().ToLower(CultureInfo.InvariantCulture),
    };
}
