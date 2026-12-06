using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

/// <summary>
/// Connects to a remote Model Context Protocol server over Streamable HTTP. In this milestone PRUDENCE only
/// negotiates and lists what the server offers; tools are never invoked here. Tool and resource descriptions are
/// provider-controlled text and are treated as untrusted data (they can contain prompt-injection attempts).
/// </summary>
public sealed class McpConnector : IConnector
{
    public const string ProtocolVersion = "2025-06-18";
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxPages = 20;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "mcp",
        Name = "MCP server",
        Version = "1.0.0",
        Category = "Developer",
        Publisher = "PRUDENCE",
        Summary = "Connect any Model Context Protocol server over Streamable HTTP and review the tools it offers.",
        Description = "Negotiates the MCP protocol with your server and lists its tools, resources and prompts with their input schemas. " +
                      "Nothing is executed: from Milestone 5, agents may call approved tools through PRUDENCE's permission checks.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.Bearer,
            Fields = [new CredentialField("token", "Bearer token", Required: false, Help: "Only if your MCP server requires an Authorization header.")],
        },
        Config =
        [
            new ConfigField("url", "Server URL", Required: true, Placeholder: "https://mcp.example.com/mcp",
                Help: "The Streamable HTTP endpoint of the server.", Type: "url"),
        ],
        Resources =
        [
            new ResourceSpec { Key = "tools", Name = "Tools", Description = "Callable tools with JSON input schemas." },
            new ResourceSpec { Key = "resources", Name = "Resources", Description = "Readable resources the server exposes." },
            new ResourceSpec { Key = "prompts", Name = "Prompts", Description = "Prompt templates the server offers." },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, Write = true },
        Permissions = ["List the server's tools, resources and prompts", "Call specific tools — only when an administrator enables them for agents (Milestone 5)"],
        SetupSteps =
        [
            "Run or choose an MCP server that supports the Streamable HTTP transport.",
            "Enter its endpoint URL, plus a bearer token if it requires one.",
            "Review the tools it offers before enabling any for agents.",
        ],
        Limitations =
        [
            "Streamable HTTP transport only; stdio servers are supported by the agent runtime in Milestone 5.",
            "Tool descriptions come from the server and are treated as untrusted text.",
            "Production deployments block private network addresses unless an administrator allows them.",
        ],
        DocumentationUrl = "https://modelcontextprotocol.io/specification/2025-06-18/basic/transports",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        await using var session = await McpSession.OpenAsync(context, ct);
        var warnings = new List<string>();
        if (session.ProtocolVersion != ProtocolVersion)
            warnings.Add($"The server negotiated protocol {session.ProtocolVersion}; PRUDENCE targets {ProtocolVersion}.");
        var caps = session.ServerCapabilities.Select(c => c).ToList();
        if (caps.Count == 0) warnings.Add("The server advertises no tools, resources or prompts.");
        return ConnectionCheck.Success(session.ServerName, caps, warnings,
            $"Connected to {session.ServerName} (MCP {session.ProtocolVersion}).");
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        await using var session = await McpSession.OpenAsync(context, ct);
        var resources = new List<DiscoveredResource>();
        var schemas = new Dictionary<string, IReadOnlyList<FieldSchema>>();
        var limitations = new List<string> { "Tools are listed, not executed. Descriptions are server-provided and untrusted." };
        var truncated = false;

        if (session.ServerCapabilities.Contains("tools"))
            truncated |= await ListAsync(session, "tools/list", "tools", item =>
            {
                var name = item.Str("name")!;
                var fields = ToolFields(item["inputSchema"] as JsonObject);
                resources.Add(new DiscoveredResource($"tool:{name}", item.Str("title") ?? name, "tool", ResourceAccess.Available,
                    Fields: fields, LimitationReason: Truncate(item.Str("description"))));
            }, ct);

        if (session.ServerCapabilities.Contains("resources"))
            truncated |= await ListAsync(session, "resources/list", "resources", item =>
                resources.Add(new DiscoveredResource($"resource:{item.Str("uri")}", item.Str("name") ?? item.Str("uri")!, "resource",
                    ResourceAccess.Available, Url: null, LimitationReason: Truncate(item.Str("description")))), ct);

        if (session.ServerCapabilities.Contains("prompts"))
            truncated |= await ListAsync(session, "prompts/list", "prompts", item =>
                resources.Add(new DiscoveredResource($"prompt:{item.Str("name")}", item.Str("name")!, "prompt",
                    ResourceAccess.Available, LimitationReason: Truncate(item.Str("description")))), ct);

        if (resources.Count == 0) limitations.Add("The server offers nothing to list.");
        if (truncated) limitations.Add($"Listing stopped after {MaxPages} pages.");
        return new DiscoveryResult(resources, limitations, truncated, schemas);
    }

    private static async Task<bool> ListAsync(McpSession session, string method, string property, Action<JsonObject> add, CancellationToken ct)
    {
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await session.RequestAsync(method, cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }, ct);
            foreach (var item in result.Objects(property)) add(item);
            cursor = result.Str("nextCursor");
            if (cursor is null) return false;
        }
        return true;
    }

    private static IReadOnlyList<FieldSchema> ToolFields(JsonObject? schema)
    {
        if (schema?["properties"] is not JsonObject props) return [];
        var required = (schema["required"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToHashSet() ?? [];
        return props.Select(p => new FieldSchema(p.Key, (p.Value as JsonObject).Str("type") ?? "any", !required.Contains(p.Key))).ToList();
    }

    /// <summary>Descriptions are untrusted; keep them short, single-line and display-only.</summary>
    private static string? Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var single = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return single.Length > 280 ? single[..280] + "…" : single;
    }

    private sealed class McpSession : IAsyncDisposable
    {
        private readonly ConnectorContext _context;
        private readonly Uri _url;
        private string? _sessionId;
        private int _nextId = 1;

        public string ServerName { get; private set; } = "MCP server";
        public string ProtocolVersion { get; private set; } = McpConnector.ProtocolVersion;
        public HashSet<string> ServerCapabilities { get; } = [];

        private McpSession(ConnectorContext context, Uri url) { _context = context; _url = url; }

        public static async Task<McpSession> OpenAsync(ConnectorContext context, CancellationToken ct)
        {
            var raw = context.RequireSetting("url");
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http"))
                throw new ConnectorConfigurationException("The server URL must be an absolute http(s) URL.");

            var session = new McpSession(context, url);
            var init = await session.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = McpConnector.ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "prudence", ["version"] = "1.0.0" },
            }, ct);

            var info = init["serverInfo"] as JsonObject;
            var name = info.Str("title") ?? info.Str("name") ?? "MCP server";
            session.ServerName = info.Str("version") is { } v ? $"{name} {v}" : name;
            session.ProtocolVersion = init.Str("protocolVersion") ?? McpConnector.ProtocolVersion;
            if (init["capabilities"] is JsonObject caps)
                foreach (var (key, _) in caps)
                    if (key is "tools" or "resources" or "prompts") session.ServerCapabilities.Add(key);

            await session.NotifyAsync("notifications/initialized", ct);
            return session;
        }

        public async Task<JsonObject> RequestAsync(string method, JsonObject @params, CancellationToken ct)
        {
            var id = _nextId++;
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params };
            using var response = await PostAsync(message, ct);
            var reply = await ReadReplyAsync(response, id, ct)
                ?? throw new ProviderException(CheckStatus.ProviderError, $"The server sent no response to {method}.");
            if (reply["error"] is JsonObject error)
                throw new ProviderException(CheckStatus.ProviderError, $"The server returned an error for {method}: {Truncate(error.Str("message")) ?? "unknown error"}");
            return reply["result"] as JsonObject ?? new JsonObject();
        }

        private async Task NotifyAsync(string method, CancellationToken ct)
        {
            using var _ = await PostAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, ct);
        }

        private async Task<HttpResponseMessage> PostAsync(JsonObject message, CancellationToken ct)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (_context.Credential("token") is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (_sessionId is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            if (message["method"]?.GetValue<string>() != "initialize") request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);

            HttpResponseMessage response;
            try
            {
                response = await _context.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (ex.InnerException is OutboundBlockedException blocked)
            {
                throw new ProviderException(CheckStatus.Misconfigured, blocked.Message);
            }
            catch (HttpRequestException)
            {
                throw new ProviderException(CheckStatus.Unreachable, $"Could not reach {_url.Host}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ProviderException(CheckStatus.Unreachable, $"{_url.Host} did not respond in time.");
            }
            finally
            {
                request.Dispose();
            }

            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sid)) _sessionId ??= sid.FirstOrDefault();
            if (response.IsSuccessStatusCode) return response;

            var status = response.StatusCode;
            response.Dispose();
            throw status switch
            {
                HttpStatusCode.Unauthorized => new ProviderException(CheckStatus.AuthFailed, "The MCP server requires valid credentials."),
                HttpStatusCode.Forbidden => new ProviderException(CheckStatus.Forbidden, "The MCP server refused access."),
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => new ProviderException(CheckStatus.Misconfigured,
                    "No Streamable HTTP MCP endpoint at this URL. Check the path (often /mcp)."),
                HttpStatusCode.TooManyRequests => new ProviderException(CheckStatus.RateLimited, "The MCP server is rate limiting requests."),
                _ => new ProviderException(CheckStatus.ProviderError, $"The MCP server returned {(int)status}."),
            };
        }

        /// <summary>Reads either a JSON body or an SSE stream until the response with <paramref name="id"/> arrives.</summary>
        private static async Task<JsonObject?> ReadReplyAsync(HttpResponseMessage response, int id, CancellationToken ct)
        {
            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            await using var stream = await response.Content.ReadAsStreamAsync(ct);

            if (!media.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                using var limited = new MemoryStream();
                await CopyLimitedAsync(stream, limited, ct);
                if (limited.Length == 0) return null;
                return Match(Parse(limited.ToArray()), id);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var data = new StringBuilder();
            var total = 0;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                total += line.Length;
                if (total > MaxBytes) throw new ProviderException(CheckStatus.ProviderError, "The MCP server response was too large.");
                if (line.Length == 0)
                {
                    if (data.Length > 0 && Match(Parse(Encoding.UTF8.GetBytes(data.ToString())), id) is { } found) return found;
                    data.Clear();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart(' '));
                }
            }
            return data.Length > 0 ? Match(Parse(Encoding.UTF8.GetBytes(data.ToString())), id) : null;
        }

        private static async Task CopyLimitedAsync(Stream source, Stream target, CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (target.Length + read > MaxBytes) throw new ProviderException(CheckStatus.ProviderError, "The MCP server response was too large.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }

        private static JsonNode? Parse(byte[] bytes)
        {
            try { return JsonNode.Parse(bytes); }
            catch (JsonException) { throw new ProviderException(CheckStatus.ProviderError, "The MCP server sent malformed JSON."); }
        }

        private static JsonObject? Match(JsonNode? node, int id) => node switch
        {
            JsonObject o when o["id"] is JsonValue v && v.TryGetValue<int>(out var got) && got == id => o,
            JsonArray batch => batch.OfType<JsonObject>().FirstOrDefault(o => o["id"] is JsonValue v && v.TryGetValue<int>(out var got) && got == id),
            _ => null,
        };

        public async ValueTask DisposeAsync()
        {
            if (_sessionId is null) return;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, _url);
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
                if (_context.Credential("token") is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var _ = await _context.Http.SendAsync(request, cts.Token);
            }
            catch (Exception) { /* best effort: servers may not support session termination */ }
        }
    }
}
