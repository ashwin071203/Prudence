using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.Airbyte;

public sealed record AirbyteOptions
{
    /// <summary>Off by default: starting containers requires access to a Docker engine, which is host-level access.</summary>
    public bool DockerEnabled { get; init; }
    public string DockerPath { get; init; } = "docker";
    /// <summary>Images that may be run, e.g. <c>airbyte/source-faker</c>. Empty allows any <c>airbyte/source-*</c> image.</summary>
    public List<string> AllowedImages { get; init; } = [];
    public string Memory { get; init; } = "1g";
    public string Cpus { get; init; } = "1";
    /// <summary>Docker network for source containers; null uses Docker's default bridge.</summary>
    public string? Network { get; init; }
}

/// <summary>
/// Runs an official Airbyte source connector image with Docker and reads its Airbyte protocol output. This gives
/// access to Airbyte's open connector catalogue without running the full Airbyte platform. Each operation runs in a
/// fresh, resource-limited container that is removed afterwards; the source configuration (which usually holds
/// credentials) is copied into the container and never written to the image, the command line or the logs.
/// </summary>
public sealed partial class AirbyteDockerConnector(AirbyteOptions options, IProcessRunner runner) : IConnector, ISyncSource, IAvailabilityAware
{
    public const string Key = "airbyte-source";
    private const string StateKey = "airbyte_state";
    private const int MaxConfigBytes = 64 * 1024;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = Key,
        Name = "Airbyte source (Docker)",
        Version = "1.0.0",
        Category = "Any source",
        Publisher = "PRUDENCE · runs Airbyte connectors",
        Summary = "Run an official Airbyte source connector image to read from hundreds of other applications.",
        Description = "PRUDENCE starts the Airbyte source image you choose in an isolated, resource-limited container, checks the connection, " +
                      "discovers its streams and reads records using the open Airbyte protocol. Each Airbyte connector supports " +
                      "different streams and sync modes; what discovery reports is exactly what that image provides. " +
                      "Airbyte connectors are licensed by Airbyte under MIT or the Elastic License 2.0 (ELv2), depending on the connector; " +
                      "both allow self-hosted internal use. Check the connector's license before relying on it.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.ApiKey,
            Fields =
            [
                new CredentialField("config", "Source configuration (JSON)", Placeholder: "{ \"count\": 100 }",
                    Help: "The configuration object documented for this source on docs.airbyte.com. It usually contains credentials, so it is encrypted at rest and never shown again.",
                    Multiline: true),
            ],
            Scopes = ["Whatever the source configuration grants"],
        },
        Config =
        [
            new ConfigField("image", "Source image", Required: true, Placeholder: "airbyte/source-faker",
                Help: "An official Airbyte source image, e.g. airbyte/source-gitlab.", Pattern: "^airbyte/source-[a-z0-9-]+$"),
            new ConfigField("tag", "Image version", Required: true, Placeholder: "6.2.38",
                Help: "Pin an exact version so results are reproducible; 'latest' is not accepted.", Pattern: "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$"),
        ],
        Resources =
        [
            new ResourceSpec { Key = "streams", Name = "Streams", Description = "Whatever streams the chosen source reports during discovery.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental] },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true },
        Permissions = ["Whatever the source configuration you provide allows the Airbyte connector to read"],
        SetupSteps =
        [
            "Find the source on docs.airbyte.com/integrations and note its image name (airbyte/source-…) and a released version.",
            "Prepare its configuration JSON as documented there, using read-only credentials where the provider allows it.",
            "The first check downloads the image, which can take several minutes.",
        ],
        Limitations =
        [
            "Requires a server administrator to allow PRUDENCE to start Docker containers.",
            "Each sync starts a container: allow a few seconds of overhead per selected stream.",
            "Streams without a primary key are identified by content, so an edited record appears as a new record.",
            "OAuth-only Airbyte sources need tokens obtained outside PRUDENCE in this version.",
        ],
        DocumentationUrl = "https://docs.airbyte.com/understanding-airbyte/airbyte-protocol",
        OperationTimeoutSeconds = 600,
    };

    public (ConnectorAvailability Availability, string? Note) CurrentAvailability => options.DockerEnabled
        ? (ConnectorAvailability.Available, null)
        : (ConnectorAvailability.RequiresConfiguration,
            "A server administrator must enable the Airbyte runner (Airbyte__DockerEnabled=true) and give PRUDENCE access to a Docker engine. See docs/DEPLOYMENT.md.");

    // ---------- Check & discovery ----------

    public async Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct)
    {
        try
        {
            string? status = null, message = null, lastError = null;
            await foreach (var m in RunAsync(context, "check", null, null, ct))
            {
                if (m.Type == "CONNECTION_STATUS" && m.Body["connectionStatus"] is JsonObject cs)
                {
                    status = cs.Str("status");
                    message = cs.Str("message");
                }
                lastError = AirbyteProtocol.ErrorMessage(m) ?? lastError;
            }
            var (image, tag) = Image(context);
            if (status == "SUCCEEDED")
                return ConnectionCheck.Success($"{image}:{tag}", [],
                    [$"Runs in a container limited to {options.Memory} memory and {options.Cpus} CPU."]);
            return ConnectionCheck.Fail(CheckStatus.AuthFailed, Clip(message ?? lastError ?? "The source reported that the connection failed."));
        }
        catch (ProviderException ex) { return ConnectionCheck.Fail(ex.Status, ex.Message); }
        catch (ConnectorConfigurationException ex) { return ConnectionCheck.Fail(CheckStatus.Misconfigured, ex.Message); }
    }

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var streams = await CatalogAsync(context, ct);
        var resources = new List<DiscoveredResource>();
        var schemas = new Dictionary<string, IReadOnlyList<FieldSchema>>();
        foreach (var stream in streams)
        {
            var name = stream.Str("name")!;
            var key = AirbyteProtocol.StreamKey(name, stream.Str("namespace"));
            var fields = AirbyteProtocol.Fields(stream["json_schema"] as JsonObject);
            schemas[key] = fields;
            var hasKey = stream["source_defined_primary_key"] is JsonArray { Count: > 0 };
            resources.Add(new DiscoveredResource($"stream:{key}", key, "airbyte_stream",
                hasKey ? ResourceAccess.Available : ResourceAccess.Limited,
                ProviderId: key,
                LimitationReason: hasKey ? null : "No primary key: records are identified by content, so an edited record appears as a new one.",
                Fields: fields));
        }
        var limitations = new List<string>();
        if (resources.Count == 0) limitations.Add("The source reported no streams for this configuration.");
        return new DiscoveryResult(resources, limitations, false, schemas);
    }

    // ---------- Sync ----------

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType == "airbyte_stream" ? ["records"] : [];

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = request.ProviderId ?? request.ResourceKey["stream:".Length..];
        var stream = (await CatalogAsync(context, ct)).FirstOrDefault(s => AirbyteProtocol.StreamKey(s.Str("name")!, s.Str("namespace")) == key)
                     ?? throw new ConnectorConfigurationException($"The source no longer reports a stream named '{key}'. Run discovery again.");

        var modes = (stream["supported_sync_modes"] as JsonArray)?.Select(x => x?.GetValue<string>()).ToList() ?? [];
        var incremental = request.Incremental && modes.Contains("incremental");
        var primaryKey = (stream["source_defined_primary_key"] as JsonArray)?.OfType<JsonArray>()
            .Select(path => path.Select(p => p!.GetValue<string>()).ToArray()).ToList() ?? [];
        var cursorField = (stream["default_cursor_field"] as JsonArray)?.Select(p => p!.GetValue<string>()).ToArray() ?? [];

        var catalog = new JsonObject
        {
            ["streams"] = new JsonArray(new JsonObject
            {
                ["stream"] = stream.DeepClone(),
                ["sync_mode"] = incremental ? "incremental" : "full_refresh",
                ["destination_sync_mode"] = "append",
                ["cursor_field"] = new JsonArray(cursorField.Select(c => (JsonNode)c).ToArray()),
                ["primary_key"] = stream["source_defined_primary_key"]?.DeepClone() ?? new JsonArray(),
            }),
        };

        JsonNode? state = null;
        if (incremental && request.Cursor(StateKey) is { } saved && JsonNode.Parse(saved) is JsonObject savedState)
            state = savedState.Str("type") is "STREAM" or "GLOBAL" ? new JsonArray(savedState) : savedState["data"]?.DeepClone();

        if (!incremental && request.Incremental)
            yield return new LogMessage("info", $"{key} supports full refresh only; every record is read and compared by content.");

        var logs = 0;
        await foreach (var m in RunAsync(context, "read", catalog, state, ct))
        {
            switch (m.Type)
            {
                case "RECORD" when m.Body["record"] is JsonObject record && record["data"] is JsonObject data:
                    if (AirbyteProtocol.StreamKey(record.Str("stream") ?? "", record.Str("namespace")) != key) break;
                    var id = ExternalId(data, primaryKey);
                    var updated = cursorField.Length == 1 && data[cursorField[0]] is JsonValue cv ? cv.ToString() : null;
                    var title = new[] { "name", "title", "subject", "summary", "email" }.Select(f => data.Str(f)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                    yield return new RecordMessage(new SourceRecord("records", id, data, title ?? id, null, updated));
                    break;
                case "STATE" when m.Body["state"] is JsonObject s:
                    yield return new StateMessage(StateKey, s.ToJsonString());
                    break;
                case "LOG" when m.Body["log"] is JsonObject log:
                    var level = log.Str("level") ?? "INFO";
                    if (level is "WARN" or "ERROR" or "FATAL" && logs++ < 20)
                        yield return new LogMessage("warn", Clip(log.Str("message") ?? ""));
                    break;
                case "TRACE" when AirbyteProtocol.ErrorMessage(m) is { } error:
                    yield return new LogMessage("warn", Clip(error));
                    break;
            }
        }
        if (!incremental) yield return new CompleteMessage("records");
    }

    // ---------- Container execution ----------

    private async Task<List<JsonObject>> CatalogAsync(ConnectorContext context, CancellationToken ct)
    {
        await foreach (var m in RunAsync(context, "discover", null, null, ct))
            if (m.Type == "CATALOG" && (m.Body["catalog"] as JsonObject)?["streams"] is JsonArray streams)
                return streams.OfType<JsonObject>().Where(s => s.Str("name") is not null).ToList();
        throw new ProviderException(CheckStatus.ProviderError, "The source did not return a catalog.");
    }

    private async IAsyncEnumerable<AirbyteMessage> RunAsync(ConnectorContext context, string command, JsonObject? catalog, JsonNode? state,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!options.DockerEnabled) throw new ConnectorConfigurationException(CurrentAvailability.Note!);
        var (image, tag) = Image(context);
        var config = SourceConfig(context);

        var name = $"prudence-airbyte-{Guid.NewGuid():N}";
        var dir = Directory.CreateTempSubdirectory("prudence-airbyte-");
        string? lastError = null;
        try
        {
            var args = new List<string> { "create", "--name", name, "--memory", options.Memory, "--cpus", options.Cpus,
                "--security-opt", "no-new-privileges", "--cap-drop", "ALL", "--label", "prudence.role=airbyte-source" };
            if (options.Network is { Length: > 0 } network) args.AddRange(["--network", network]);
            args.AddRange([$"{image}:{tag}", command]);

            Write(dir, "config.json", config);
            if (command != "spec") args.AddRange(["--config", "/secrets/config.json"]);
            if (catalog is not null) { Write(dir, "catalog.json", catalog.ToJsonString()); args.AddRange(["--catalog", "/secrets/catalog.json"]); }
            if (state is not null) { Write(dir, "state.json", state.ToJsonString()); args.AddRange(["--state", "/secrets/state.json"]); }

            await Docker(args, image, tag, ct);
            await Docker(["cp", Path.Combine(dir.FullName, "."), $"{name}:/secrets"], image, tag, ct);
            dir.Delete(recursive: true); // the configuration now exists only inside the container

            await using var lines = runner.RunAsync(options.DockerPath, ["start", "-a", name], ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try
                {
                    if (!await lines.MoveNextAsync()) break;
                }
                catch (ProcessFailedException ex)
                {
                    throw Translate(ex, image, tag, lastError);
                }
                if (AirbyteProtocol.Parse(lines.Current) is not { } message) continue;
                lastError = AirbyteProtocol.ErrorMessage(message) ?? lastError;
                yield return message;
            }
        }
        finally
        {
            try { if (dir.Exists) dir.Delete(recursive: true); } catch (IOException) { }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await runner.RunToEndAsync(options.DockerPath, ["rm", "-f", name], cleanup.Token); }
            catch (Exception ex) when (ex is ProcessFailedException or OperationCanceledException)
            {
                context.Logger.LogWarningMessage($"Could not remove container {name}: {ex.Message}");
            }
        }
    }

    private async Task Docker(IReadOnlyList<string> args, string image, string tag, CancellationToken ct)
    {
        try { await runner.RunToEndAsync(options.DockerPath, args, ct); }
        catch (ProcessFailedException ex) { throw Translate(ex, image, tag, null); }
    }

    private static ProviderException Translate(ProcessFailedException ex, string image, string tag, string? lastError)
    {
        var err = ex.StandardErrorTail;
        if (ex.ExitCode == -1)
            return new ProviderException(CheckStatus.Unreachable, "Docker is not available to the PRUDENCE server. " + Clip(err));
        if (err.Contains("Cannot connect to the Docker daemon", StringComparison.OrdinalIgnoreCase) || err.Contains("error during connect", StringComparison.OrdinalIgnoreCase))
            return new ProviderException(CheckStatus.Unreachable, "The Docker engine is not running or not reachable from the PRUDENCE server.");
        if (err.Contains("pull access denied", StringComparison.OrdinalIgnoreCase) || err.Contains("manifest unknown", StringComparison.OrdinalIgnoreCase)
            || err.Contains("not found", StringComparison.OrdinalIgnoreCase) && err.Contains("manifest", StringComparison.OrdinalIgnoreCase))
            return new ProviderException(CheckStatus.Misconfigured, $"The image {image}{(tag.Length > 0 ? ":" + tag : "")} could not be downloaded. Check the name and version.");
        return new ProviderException(CheckStatus.ProviderError,
            lastError is not null ? $"The source failed: {Clip(lastError)}" : $"The source exited with code {ex.ExitCode}. {Clip(err)}".Trim());
    }

    private (string Image, string Tag) Image(ConnectorContext context)
    {
        var image = context.RequireSetting("image");
        var tag = context.RequireSetting("tag");
        if (!ImagePattern().IsMatch(image)) throw new ConnectorConfigurationException("Only official Airbyte source images (airbyte/source-…) can be run.");
        if (!TagPattern().IsMatch(tag) || tag.Equals("latest", StringComparison.OrdinalIgnoreCase))
            throw new ConnectorConfigurationException("Pin an exact image version (for example 6.2.38); 'latest' is not accepted.");
        if (options.AllowedImages.Count > 0 && !options.AllowedImages.Contains(image, StringComparer.Ordinal))
            throw new ConnectorConfigurationException($"This deployment only allows these Airbyte images: {string.Join(", ", options.AllowedImages)}.");
        return (image, tag);
    }

    private static string SourceConfig(ConnectorContext context)
    {
        var raw = context.RequireCredential("config");
        if (Encoding.UTF8.GetByteCount(raw) > MaxConfigBytes) throw new ConnectorConfigurationException("The source configuration is larger than 64 KB.");
        try
        {
            return JsonNode.Parse(raw) is JsonObject obj ? obj.ToJsonString()
                : throw new ConnectorConfigurationException("The source configuration must be a JSON object.");
        }
        catch (JsonException)
        {
            throw new ConnectorConfigurationException("The source configuration is not valid JSON.");
        }
    }

    private static string ExternalId(JsonObject data, List<string[]> primaryKey)
    {
        if (primaryKey.Count > 0)
        {
            var parts = primaryKey.Select(path =>
            {
                JsonNode? node = data;
                foreach (var p in path) node = (node as JsonObject)?[p];
                return node is JsonValue v ? v.ToString() : node?.ToJsonString();
            }).ToList();
            if (parts.All(p => p is not null)) return string.Join("/", parts);
        }
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToJsonString())))[..32];
    }

    private static void Write(DirectoryInfo dir, string file, string content)
    {
        var path = Path.Combine(dir.FullName, file);
        File.WriteAllText(path, content);
        // Readable by the non-root user inside Airbyte images; the directory itself is private to the server process.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private static string Clip(string s) => s.Length <= 400 ? s : s[..400] + "…";

    [GeneratedRegex("^airbyte/source-[a-z0-9-]+$")]
    private static partial Regex ImagePattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex TagPattern();
}

internal static class LoggerExtensions
{
    public static void LogWarningMessage(this Microsoft.Extensions.Logging.ILogger logger, string message) =>
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, "{Message}", message);
}
