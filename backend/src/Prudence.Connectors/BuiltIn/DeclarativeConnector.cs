using System.Runtime.CompilerServices;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

/// <summary>Executes an organization-defined <see cref="DeclarativeSpec"/> for REST or GraphQL APIs.</summary>
public sealed class DeclarativeConnector : IConnector, ISyncSource
{
    public const string KeyPrefix = "custom.";
    private readonly DeclarativeSpec _spec;

    public DeclarativeConnector(DeclarativeSpec spec)
    {
        _spec = spec;
        Manifest = new ConnectorManifest
        {
            Key = KeyPrefix + spec.Key,
            Name = spec.Name,
            Version = spec.Version,
            Category = spec.Category ?? "Custom",
            Publisher = "Your organization",
            Summary = spec.Summary,
            Description = spec.Description ?? spec.Summary,
            Auth = new AuthSpec { Kind = spec.Auth.Kind, Fields = Fields(spec.Auth) },
            Resources = spec.Resources.Select(r => new ResourceSpec
            {
                Key = r.Key,
                Name = r.Name,
                Description = r.Description ?? (spec.Protocol == "graphql" ? "GraphQL query" : $"GET {r.Path}"),
                PrimaryKey = r.PrimaryKey,
                CursorField = r.CursorField,
                SyncModes = r.CursorField is null ? [SyncModesKnown.FullRefresh] : [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental],
            }).ToList(),
            Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = spec.Resources.Any(r => r.CursorField is not null) },
            Permissions = [$"Read the configured {(spec.Protocol == "graphql" ? "GraphQL queries" : "endpoints")} on {new Uri(spec.BaseUrl).Host}"],
            SetupSteps = ["Enter the credentials for the API. They are encrypted at rest and never shown again."],
            Limitations = spec.Limitations,
            DocumentationUrl = spec.DocumentationUrl,
        };
    }

    public ConnectorManifest Manifest { get; }

    private static IReadOnlyList<CredentialField> Fields(DeclarativeAuth auth) => auth.Kind switch
    {
        "bearer" => [new CredentialField("token", "Bearer token")],
        "api_key" => [new CredentialField("apiKey", $"API key ({auth.HeaderName})")],
        "basic" => [new CredentialField("username", "Username", Secret: false), new CredentialField("password", "Password")],
        _ => [],
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var response = _spec.Protocol == "graphql"
            ? await GraphQl(context, _spec.Check.Query!, null, ct)
            : await Get(context, _spec.Check.Path!, ct);
        var identity = DeclarativeSpecs.Select(response.Json, _spec.Check.IdentityField) is JsonValue v ? v.ToString() : null;
        return ConnectionCheck.Success(identity ?? new Uri(_spec.BaseUrl).Host, [],
            identity is null && _spec.Check.IdentityField is not null ? [$"\"{_spec.Check.IdentityField}\" was not found in the check response."] : null,
            identity is null ? $"Connected to {new Uri(_spec.BaseUrl).Host}." : null);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var schemas = new Dictionary<string, IReadOnlyList<FieldSchema>>();
        var limitations = new List<string>(_spec.Limitations);

        foreach (var r in _spec.Resources)
        {
            try
            {
                var response = _spec.Protocol == "graphql"
                    ? await GraphQl(context, r.Query!, new JsonObject { ["after"] = null }, ct)
                    : await Get(context, PagePath(r, 1, null), ct);
                var items = DeclarativeSpecs.Select(response.Json, r.ItemsPath) as JsonArray;
                if (items is null)
                {
                    resources.Add(new DiscoveredResource(r.Key, r.Name, "endpoint", ResourceAccess.Unavailable,
                        LimitationReason: $"No array found at \"{r.ItemsPath ?? "$"}\" in the response."));
                    continue;
                }
                var objects = items.OfType<JsonObject>().Take(25).ToList();
                schemas[r.Key] = SchemaInference.Infer(objects);
                var missingKey = objects.Count > 0 && r.PrimaryKey.Any(k => objects.Any(o => o[k] is null));
                long? total = DeclarativeSpecs.Select(response.Json, r.TotalPath) is JsonValue tv && tv.TryGetValue<long>(out var t) ? t : null;
                resources.Add(new DiscoveredResource(r.Key, r.Name, "endpoint",
                    missingKey ? ResourceAccess.Limited : ResourceAccess.Available,
                    EstimatedCount: total,
                    LimitationReason: missingKey ? $"Some records lack the primary key ({string.Join(", ", r.PrimaryKey)}); they cannot be deduplicated." : null,
                    Fields: schemas[r.Key]));
            }
            catch (ProviderException ex) when (ex.Status is CheckStatus.Forbidden or CheckStatus.ProviderError)
            {
                resources.Add(new DiscoveredResource(r.Key, r.Name, "endpoint", ResourceAccess.Unavailable, LimitationReason: ex.Message));
            }
        }

        if (_spec.Protocol == "graphql")
        {
            try
            {
                var introspection = await GraphQl(context, "{ __schema { queryType { fields { name description } } } }", null, ct);
                var mapped = _spec.Resources.Select(r => r.Key).ToHashSet();
                foreach (var field in DeclarativeSpecs.Select(introspection.Json, "data.__schema.queryType.fields") is JsonArray fields ? fields.OfType<JsonObject>() : [])
                {
                    var name = field.Str("name")!;
                    if (mapped.Contains(name)) continue;
                    resources.Add(new DiscoveredResource($"query:{name}", name, "query_field", ResourceAccess.Limited,
                        LimitationReason: "Available in the schema but not mapped to a resource in this definition."));
                }
            }
            catch (ProviderException)
            {
                limitations.Add("The server does not allow schema introspection; only defined resources are listed.");
            }
        }

        return new DiscoveryResult(resources, limitations, false, schemas);
    }


    // ---------- Sync ----------

    private const int MaxPages = 1000;

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType == "endpoint" ? ["records"] : [];

    /// <summary>
    /// Reads every page of a defined resource. Generic APIs have no standard "changed since" filter, so incremental runs
    /// still read all pages; the cursor field only records the newest change seen, and unchanged records are recognised
    /// by their content hash.
    /// </summary>
    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var r = _spec.Resources.FirstOrDefault(x => x.Key == request.ResourceKey)
                ?? throw new ConnectorConfigurationException($"'{request.ResourceKey}' is not defined in version {_spec.Version} of this connector.");
        var origin = new Uri(_spec.BaseUrl).GetLeftPart(UriPartial.Authority);
        string? newest = request.State.TryGetValue("cursor", out var c) ? c : null;
        string? cursor = null;
        string? nextUrl = null;
        var pageNumber = 1;
        var missingKey = 0;
        var complete = false;

        for (var pages = 0; pages < MaxPages; pages++)
        {
            ProviderResponse response;
            if (_spec.Protocol == "graphql")
                response = await GraphQl(context, r.Query!, new JsonObject { ["after"] = cursor }, ct);
            else if (nextUrl is not null)
                response = await ProviderHttp.GetAsync(context, nextUrl, Authorize(context), ct);
            else
                response = await Get(context, PagePath(r, pageNumber, cursor), ct);

            var items = DeclarativeSpecs.Select(response.Json, r.ItemsPath) as JsonArray
                        ?? throw new ProviderException(CheckStatus.ProviderError, $"No array found at \"{r.ItemsPath ?? "$"}\" in the response.");
            var objects = items.OfType<JsonObject>().ToList();
            foreach (var item in objects)
            {
                var keyParts = r.PrimaryKey.Select(k => DeclarativeSpecs.Select(item, k) is JsonValue v ? v.ToString() : null).ToList();
                if (keyParts.Any(p => p is null)) { missingKey++; continue; }
                var changed = r.CursorField is null ? null : DeclarativeSpecs.Select(item, r.CursorField) is JsonValue cv ? cv.ToString() : null;
                if (changed is not null) newest = SyncHelpers.Later(newest, changed) ?? newest;
                var title = new[] { "name", "title", "summary", "subject" }.Select(f => item.Str(f)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                yield return new RecordMessage(new SourceRecord("records", string.Join("/", keyParts), item, title, null, changed));
            }

            if (objects.Count == 0) { complete = true; break; }
            switch (r.Pagination.Type)
            {
                case "cursor":
                    cursor = DeclarativeSpecs.Select(response.Json, r.Pagination.NextCursorPath) is JsonValue nv ? nv.ToString() : null;
                    if (string.IsNullOrEmpty(cursor)) { complete = true; goto done; }
                    break;
                case "link":
                    nextUrl = Pagination.NextLink(response);
                    if (nextUrl is null) { complete = true; goto done; }
                    // Never follow a next link to another host: credentials would go with it.
                    if (!Uri.TryCreate(nextUrl, UriKind.Absolute, out var next) || next.GetLeftPart(UriPartial.Authority) != origin)
                    {
                        yield return new LogMessage("warn", $"Stopped: the next-page link points outside {origin}.");
                        goto done;
                    }
                    break;
                case "page":
                    if (r.Pagination.PageSize is { } size && objects.Count < size) { complete = true; goto done; }
                    pageNumber++;
                    break;
                default:
                    complete = true;
                    goto done;
            }
            if (pages == MaxPages - 1) yield return new LogMessage("warn", $"Stopped after {MaxPages} pages.");
        }
        done:
        if (missingKey > 0)
            yield return new LogMessage("warn", $"{missingKey} record(s) had no primary key ({string.Join(", ", r.PrimaryKey)}) and were skipped.");
        if (newest is not null) yield return new StateMessage("cursor", newest);
        if (complete && !request.Incremental) yield return new CompleteMessage("records");
    }

    private static string PagePath(DeclarativeResource r, int page, string? cursor)
    {
        var query = new List<string>();
        if (r.Pagination.PageSize is { } size && r.Pagination.SizeParam is { } sp) query.Add($"{Uri.EscapeDataString(sp)}={size}");
        if (r.Pagination.Type == "page" && r.Pagination.PageParam is { } pp) query.Add($"{Uri.EscapeDataString(pp)}={page}");
        if (r.Pagination.Type == "cursor" && cursor is not null && r.Pagination.CursorParam is { } cp) query.Add($"{Uri.EscapeDataString(cp)}={Uri.EscapeDataString(cursor)}");
        if (query.Count == 0) return r.Path!;
        return r.Path + (r.Path!.Contains('?') ? "&" : "?") + string.Join('&', query);
    }

    private Task<ProviderResponse> Get(ConnectorContext context, string path, CancellationToken ct) =>
        ProviderHttp.GetAsync(context, _spec.BaseUrl.TrimEnd('/') + path, Authorize(context), ct);

    private async Task<ProviderResponse> GraphQl(ConnectorContext context, string query, JsonObject? variables, CancellationToken ct)
    {
        var authorize = Authorize(context);
        var response = await ProviderHttp.SendAsync(context, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _spec.BaseUrl)
            {
                Content = JsonContent.Create(new JsonObject { ["query"] = query, ["variables"] = variables?.DeepClone() }),
            };
            req.Headers.Accept.ParseAdd("application/json");
            authorize(req);
            return req;
        }, ct);
        if (response.Json?["errors"] is JsonArray { Count: > 0 } errors && response.Json["data"] is null or JsonValue)
            throw new ProviderException(CheckStatus.ProviderError, $"GraphQL error: {(errors[0] as JsonObject).Str("message") ?? "unknown"}");
        return response;
    }

    private Action<HttpRequestMessage> Authorize(ConnectorContext context) => _spec.Auth.Kind switch
    {
        "bearer" => ProviderHttp.Bearer(context.RequireCredential("token")),
        "api_key" => r => r.Headers.TryAddWithoutValidation(_spec.Auth.HeaderName!, context.RequireCredential("apiKey")),
        "basic" => ProviderHttp.Basic(context.RequireCredential("username"), context.RequireCredential("password")),
        _ => _ => { },
    };
}
