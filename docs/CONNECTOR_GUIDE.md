# Connector development guide

A connector lets PRUDENCE read from one application, and optionally write to it after a person approves. There are four ways to add one. Pick the first one that fits:

| Way | When to use it | Code? | Where |
|---|---|---|---|
| **Declarative connector** | A REST or GraphQL API with token, API-key or basic auth and standard pagination | No. You write a JSON spec | *Marketplace → Developer* in the app |
| **MCP server** | The application already has a Model Context Protocol server | No | Install the built-in *MCP server* connector |
| **Airbyte source** | An Airbyte connector image exists for it | No | *Airbyte source (Docker)* connector, if the administrator has enabled the runner ([DEPLOYMENT.md §5](DEPLOYMENT.md)) |
| **Built-in connector** | You need OAuth, incremental sync with provider-specific cursors, writes, or a dedicated normalizer | C# | `backend/src/Prudence.Connectors/BuiltIn/` |

All four use the same HTTP layer. That means the same retries and `Retry-After` handling, the same outbound network guard (no private addresses in production), the same credential encryption and the same provenance rules.

## 1. Declarative connectors (no code)

An Admin or Owner opens **Marketplace → Developer**, creates a connector, and edits its spec. Each saved version is validated and versioned. Publishing makes it installable for the organization only. Existing installations stay on their version until someone upgrades them.

```json
{
  "key": "acme-tickets",
  "name": "Acme Tickets",
  "version": "1.0.0",
  "summary": "Tickets from Acme's internal tracker.",
  "protocol": "rest",
  "baseUrl": "https://tickets.acme.example/api",
  "auth": { "kind": "api_key", "headerName": "X-Api-Key" },
  "check": { "path": "/me", "identityField": "user.email" },
  "resources": [
    {
      "key": "tickets",
      "name": "Tickets",
      "path": "/tickets",
      "itemsPath": "data",
      "primaryKey": ["id"],
      "cursorField": "updated_at",
      "pagination": { "type": "cursor", "cursorParam": "after", "nextCursorPath": "meta.next" }
    }
  ],
  "limitations": ["Attachments are not read."]
}
```

- `auth.kind`: `none`, `bearer`, `api_key` or `basic`. OAuth needs a built-in connector.
- `pagination.type`: `none`, `link` (RFC 8288 `Link` header), `cursor` or `page` (`pageParam`, `sizeParam`, `pageSize`).
- GraphQL: set `"protocol": "graphql"`, and use `query` instead of `path`. A query may declare `$after: String` for cursor pagination.
- `baseUrl` must be `https` and must resolve to a public address. Validation lists every problem with its JSON path.

Records from declarative connectors go through the **generic normalizer**: each record becomes an entity with its scalar fields, its text becomes searchable, and no relationships are guessed.

## 2. Built-in connectors (C#)

### The contracts

All of these are in `Prudence.Connectors.Sdk`:

```csharp
public interface IConnector                       // required
{
    ConnectorManifest Manifest { get; }
    Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct);
    Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct);
}

public interface ISyncSource                      // to read records
{
    IReadOnlyList<string> StreamsFor(string resourceType);
    IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, CancellationToken ct);
}

public interface ITaskWriter { ... }              // to create and update tasks (Jira, GitHub)
public interface ICalendarWriter { ... }          // to read free/busy and book events (Google Calendar)
```

- **`ConnectorContext`** gives you decrypted `Credentials`, non-secret `Config`, an `HttpClient` and a logger. Never create your own `HttpClient`. The supplied one carries the network guard, and in demo organizations it is replaced by the sandbox.
- **`CheckAsync`** verifies the credentials with the cheapest call available, and reports the identity, the granted scopes and any warnings. Wrap the call in `ProviderHttp.CheckAsync(...)` so that HTTP failures map to `auth_failed`, `forbidden`, `rate_limited` or `unreachable`.
- **`DiscoverAsync`** lists the resources the credentials can reach (projects, repositories, channels…) and marks the ones it cannot reach as `limited` or `unavailable`, with a reason. Discovery copies no data.
- **`ReadAsync`** yields these messages:
  - `RecordMessage(SourceRecord)`, with the provider's JSON stored exactly as received;
  - `StateMessage(key, cursor)`, a checkpoint that is committed only after the records before it are stored;
  - `CompleteMessage(stream)`, which allows deletions to be detected after a full refresh;
  - `LogMessage`.

  For incremental syncs, use `request.Cursor(stream)`.

### The manifest is the UI

The marketplace page, the install form and the permission list are all rendered from `ConnectorManifest`. Fill in each of these honestly:

- `Auth`: kind, credential fields (marked secret where needed) and scopes;
- `Config`: fields, with a `Pattern` that the server validates;
- `Permissions`: in plain words, what PRUDENCE can do with access;
- `SetupSteps`: how to create the token, with the minimal permissions;
- `Limitations`: what is not read;
- `Capabilities`: whether the connector supports discovery, full and incremental sync, webhooks and writes.

### Writes are approved actions only

`ITaskWriter` and `ICalendarWriter` are called **only** by `ActionExecutor` while it executes a plan that a person approved. A connector never decides to write. Each writer must:

- **be idempotent**:
  - store the plan's marker with the task (a Jira label, a hidden comment in a GitHub body) and implement `FindByMarkerAsync`, so a retry after a lost response finds the task instead of duplicating it;
  - for calendar events, create with a client-chosen id and treat `409` as "update";
- **create tasks on a context `WithoutRetries()`**, because a retried POST can duplicate;
- **report what the provider cannot represent** in `WriteLimitations` (for example, GitHub issues have no due date).

### Normalizers

A normalizer (`INormalizer` in `Prudence.Connectors.Normalization`) turns stored records into graph entities, relationships, identities, timeline events and memory passages. It must be deterministic: the same record always produces the same output, so records can be reprocessed. Text references (Jira keys, `owner/repo#12`) become relationships only when their target exists. Register the normalizer in `NormalizerRegistry.Default()`, and give it a new `Version` whenever its output changes. PRUDENCE then re-normalizes the stored records.

### Registering

1. Add the connector to `ConnectorCatalog.Default()` and to the catalog registration in `Program.cs`.
2. If it uses OAuth, add the provider to `OAuthClients` and document the `Connectors__OAuth__<provider>__ClientId/ClientSecret` settings. A connector whose OAuth app is not configured shows **Needs server setup** and cannot be installed.

### Testing

Use the scripted provider in `tests/Prudence.Tests/Integration/FakeProviders.cs`. It routes the `connectors` HTTP client to an in-memory fake, so the tests exercise your real request code. The existing connector tests cover the expected cases: install, check (good and bad credentials), discovery with limited resources, sync with pagination and checkpoints, rate limiting, and for writers, a lost create response that is then recovered by marker.

## 3. MCP servers

Install **MCP server** from the marketplace, then give it the server URL and an optional bearer token. PRUDENCE runs `initialize` and `tools/list`, shows the tools and resources the server offers, and syncs readable resources as records. In production, `http` and private addresses are refused.

## 4. Demo sandbox (for contributors)

Demo organizations use the same connector code. `IntegrationService.ContextForAsync` swaps the HTTP transport for `DemoSandboxHandler`, which answers the Jira, GitHub and Google Calendar write endpoints from the database. If a new writer should work in the demo, emulate its endpoints in `DemoSandboxHandler`. Anything that handler does not emulate returns 404.
