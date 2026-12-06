# PRUDENCE Architecture

## Shape: a modular monolith

PRUDENCE starts as one deployable ASP.NET Core application with strict internal boundaries, PostgreSQL as the
system of record, and a React single-page app served by the same process. This keeps local development light
(a 16 GB laptop runs the whole stack in ~120 MB of RAM today) while leaving clean seams to extract services later.

```
            ┌──────────────────────────── Browser ────────────────────────────┐
            │ React 19 + TypeScript · TanStack Query · Radix · Motion · R3F   │
            │ access token in memory · refresh token in HttpOnly cookie       │
            └───────────────┬───────────────────────────────┬─────────────────┘
                    HTTPS /api (JSON, RFC 9457)        WSS /hubs/live (SignalR)
            ┌───────────────┴───────────────────────────────┴─────────────────┐
            │ Prudence.Api  (ASP.NET Core 10)                                 │
            │  correlation IDs · security headers · rate limits · JWT bearer  │
            │  membership re-check per request · permission endpoint filters  │
            │  modules: Auth · Me · Organizations · Audit · Notifications ·   │
            │           Integrations · Marketplace · Developer ·              │
            │           health monitor (background service)                   │
            │           Platform (status, overview, search)                   │
            ├─────────────────────────────────────────────────────────────────┤
            │ Prudence.Connectors  SDK · retries · pagination · SSRF guard ·  │
            │  GitHub · Jira · Slack · Notion · Google · MCP · declarative    │
            ├─────────────────────────────────────────────────────────────────┤
            │ Prudence.Infrastructure  EF Core · tenant query filters ·       │
            │  tenant write guard · audit writer · hashing · AES-GCM secrets  │
            ├─────────────────────────────────────────────────────────────────┤
            │ Prudence.Domain  entities · roles → permissions · ITenantScoped │
            └───────────────┬─────────────────────────────────────────────────┘
                            │
                 PostgreSQL 17 + pgvector (+ pg_trgm)
```

Planned additions slot in beside, not on top of, this core: a Python ML service (Milestone 6), Ollama for local
models and an MCP runtime (Milestone 5), Airbyte for ingestion (Milestone 3), Redis only when a measured need
appears, and Neo4j only if PostgreSQL graph queries stop being sufficient.

## Tenant isolation (defence in depth)

1. **Every tenant-owned entity implements `ITenantScoped`.** `PrudenceDbContext` installs a global query filter
   `OrganizationId == CurrentOrganizationId` on all of them automatically. With no active tenant, the filter
   matches nothing.
2. **Writes are guarded.** `SaveChanges` throws `TenantIsolationException` if a tracked tenant-scoped row belongs to
   another organization than the active tenant.
3. **The active tenant comes from the token, and the token is re-validated against the database on every request.**
   If the membership was removed or the role changed, the request sees the current truth immediately.
4. **Cross-tenant references behave as "not found".** Integration tests prove that IDs from another organization
   cannot be read, deleted, or smuggled into relationships (e.g. team membership).
5. `IgnoreQueryFilters()` is used only in identity flows that are inherently cross-tenant (listing a user's
   memberships, accepting an invitation), each reviewed explicitly.

## Authentication & sessions

| Concern | Design |
|---|---|
| Passwords | ASP.NET Core Identity v3 hasher (PBKDF2-HMAC-SHA512, 100k iterations); policy: ≥10 chars, 3 of 4 character classes; lockout after 5 failures for 15 minutes; constant-time path for unknown emails. |
| Access token | HS256 JWT, 15 minutes, claims: `sub`, `org`, `role`, `name`, `email`. Held only in JS memory. |
| Refresh token | 256-bit random, stored as SHA-256 hash, HttpOnly + SameSite=Strict + Path=/api/auth cookie, 14 days, rotated on every use. |
| Theft detection | Presenting a revoked token revokes its whole family — except within a short grace window (default 20 s) after a normal rotation, which absorbs responses lost to navigation. |
| CSRF | SameSite=Strict, plus a required `X-Requested-With: prudence` header on refresh/logout (forces a CORS preflight). |
| Workspace switching | Refresh with `organizationId`; requires a membership in that organization. |
| Rate limits | Credential endpoints 20/min/IP; session upkeep 240/min/IP; global 600/min per user or IP. |

## Authorization

Roles map to permissions in code (`Domain/Organizations/Role.cs`). Endpoints declare the permission they need via
`RequirePermission(...)`. Rules that cannot be expressed as a single permission (grant only below your own role,
cannot change your own role, keep at least one owner) live next to the endpoint and are covered by tests. Agents
(Milestone 5) run inside the same tenant scope with fixed read-only tools; a model never sees or decides permissions.
Milestone 5 adds `events.manage` (Manager+: rules, scans, acknowledge/resolve/dismiss, schedules) and
`investigations.run` (Analyst+: start, cancel, rerun, rate findings).

## Data model

`users`, `refresh_tokens`, `organizations`, `memberships`, `teams`, `team_members`, `invitations`,
`audit_events` (jsonb details), `notifications`; Milestone 2 adds `integration_installations` (encrypted credential envelope, health, scopes, jsonb config and schemas), `discovered_resources`, `oauth_authorizations` (hashed state, encrypted PKCE verifier; not tenant-filtered because the provider redirect has no session, bound to org + user + installation instead), `custom_connectors` and `custom_connector_versions`. Milestone 3 adds `sync_jobs` (status, mode, counts, jsonb per-resource results and warnings; a partial unique index allows one queued/running job per installation), `sync_states` (one cursor per installation + resource + stream), `raw_records` (verbatim jsonb, content hash, provenance, deleted-at-source flag; unique on installation + resource + stream + provider id; trigram index on `search_text`) and `raw_record_versions` (earlier content, numbered). All cascade from the installation. Milestone 4 adds `entities` (kind, key, reference key, status, jsonb attributes, stub/deleted/outdated/merged flags), `person_identities` (namespace + external id, e-mail, handle, how it was matched), `relationships` (from, type, to, owning raw record and version, validity period, method, confidence, rejection), `timeline_events`, `memory_items` (passage text, content hash, tags, `embedding vector(768)` with an HNSW index, a generated `search_vector` tsvector with a GIN index, superseded/outdated flags), `identity_suggestions` and `unresolved_references`; `raw_records` gains normalization state. Milestone 5 adds `business_events` (rule, correlation key with a partial unique index while not cleared, kind, certainty, severity, score with jsonb factors and evidence, status and lifecycle timestamps), `event_rule_settings` and `event_subscriptions`, `agents` (per organization: tools, model, limits, guidance), `agent_runs` and `agent_steps` (full run trace), `investigations` (plan, impact, conclusion, dedup key), `evidence_items` (E-numbered, with record and source links), `findings` (kind, basis, cited refs, assumptions, missing evidence, feedback) and `investigation_schedules`. Milestone 6 adds `prediction_models` (kind, version, algorithm, status — active, retired or insufficient data — training window, row counts, jsonb metrics, importances and exclusions, the signed model blob and its HMAC), `predictions` (immutable: subject, kind, basis model/history, model version, value, range or probability, factors, inputs hash, and once known the outcome, error and voided flag), `simulations` (container, data hash) and `simulation_scenarios` (jsonb parameters and result, computed-at, data hash for staleness). Milestone 7 adds `recommendations` (source, dedup key unique per organization, status, urgency, priority with jsonb factors, confidence and basis, jsonb evidence, affected, alternatives, dependencies, proposed tasks, suggested owner and expected outcome, decision fields and outcome status), `recommendation_activities` (every decision, comment and feedback with jsonb changes), `action_plans` (version and approved version, working calendar, approval and execution stamps), `action_tasks` (unique marker, owner, due date with its basis, target installation and container, external key/url/status), `calendar_bookings` (client-chosen external id, availability, jsonb conflicts and alternatives) and `action_executions` (one row per provider call: operation, idempotency key, request, result, error, who approved and who executed). Milestone 8 adds `analytics_dashboards` (owner, shared flag, jsonb KPI list, range and project), `operational_alerts` (condition key unique per organization while unresolved, severity, first/last seen, occurrences, resolved at) and, on `action_tasks`, reopen count, last reopen and the provider's last-change time. IDs are UUIDv7 (time-ordered). Naming is snake_case.
Migrations live in `backend/src/Prudence.Infrastructure/Persistence/Migrations`.

Create a migration:

```bash
cd backend
dotnet tool restore
dotnet ef migrations add <Name> -p src/Prudence.Infrastructure -s src/Prudence.Infrastructure -o Persistence/Migrations
```

## Honesty rules built into the product

- Every KPI carries `kind` (measured / estimated / interpreted), `source`, `definition` and `asOf`.
  Unavailable values are `null` with an explanation — never zero, never invented.
- Module availability is served by the API (`/api/platform/modules`) and drives both the landing page and the app
  navigation, so the UI cannot advertise a capability the backend does not have.
- Platform dependencies are probed live; "not configured" and "unreachable" are reported as such.
- Demo data (Milestone 9) is flagged at the organization level (`origin = Demo`) and visibly badged.

## Frontend

- Route-level code splitting: landing, auth and app load independently; Three.js only on desktop with WebGL,
  paused when off-screen, static SVG fallback on mobile and while loading, single frame under reduced motion.
- One styling system: CSS variables in `src/styles/tokens.css` consumed by plain CSS. No CSS framework.
- Accessibility: Radix primitives, visible focus, skip links, labelled controls, WCAG AA contrast verified by axe in E2E.
- State: server state via TanStack Query; session via a tiny Zustand store; forms via React Hook Form + Zod with
  server field errors mapped back onto inputs.

## Connectors and integrations (Milestone 2)

**Contract.** A connector implements `IConnector` (`Manifest`, `CheckAsync`, `DiscoverAsync`) and, to read data,
`ISyncSource` (see Milestone 3 below). `IWebhookHandler` is declared but not used yet. Connectors are stateless; credentials, non-secret config, an
`HttpClient` and a retry policy arrive in a `ConnectorContext`. The manifest is the single source for the marketplace
card, the install form, the permission review and validation, so the UI cannot offer a field or claim a capability the
connector does not declare.

**Provider HTTP.** `ProviderHttp` retries 429, 502–504 and network failures with jittered exponential backoff,
honours `Retry-After` and `X-RateLimit-Reset`, and fails fast as *rate limited* when the wait exceeds 10 s instead
of tying up a request. Failures map to `auth_failed`, `forbidden`, `rate_limited`, `unreachable`, `misconfigured` or
`provider_error` with a short, display-only provider message.

**Honest discovery.** Discovery reports what the credentials can reach and, explicitly, what they cannot
(`limited` / `unavailable` with a reason: archived repositories, Slack channels the bot is not in, free/busy-only
calendars, Notion pages not shared). Results are reconciled idempotently; vanished resources are marked, not deleted.

**Untrusted content.** Everything a provider returns is data. MCP tool descriptions (a known prompt-injection
vector) are flattened, truncated and displayed only; tools are never executed in this milestone. Agents (Milestone 5)
will call tools only through deterministic permission checks and human approval.

**Credentials.** `SecretProtector` (AES-256-GCM, 96-bit random nonce, key id in the envelope) encrypts a credential
dictionary with associated data `org:{id}/installation:{id}`, so ciphertext moved to another row or tenant fails
authentication. Key rotation: configure a new key id as active; old envelopes still decrypt and are re-encrypted on
next use. The API returns only hints. New credentials are tested before they replace working ones.

**Network guard.** Organizations can point MCP and custom connectors at arbitrary URLs, so the connector HTTP client
uses a `SocketsHttpHandler.ConnectCallback` that resolves DNS itself and refuses loopback, RFC 1918/4193, link-local
(incl. 169.254.169.254), CGNAT, multicast and reserved addresses — checked at connect time, which defeats DNS
rebinding. Redirects are not followed. URLs with embedded credentials and (in production) plain http are rejected
up front. Built-in connectors with fixed hosts (e.g. Jira's `*.atlassian.net` pattern) validate their own targets.

**OAuth.** Authorization-code flow with PKCE (S256). The `state` is 256-bit random, stored hashed, single-use,
10-minute, and bound to organization, user and installation; the callback re-checks that the user still holds
`integrations.manage`. Access tokens are refreshed two minutes before expiry; removal revokes the token at the provider.

**Custom connectors.** A `DeclarativeSpec` (REST or GraphQL) is validated by path (`$.resources[0].path`), may only
use paths relative to its base URL, cannot contain GraphQL mutations, and runs through the same HTTP layer and guard.
Versions follow semver; published versions are immutable; installations pin a version and upgrade explicitly.

**Health.** `IntegrationHealthMonitor` (hosted service) lists due installations across tenants (ids only), then
checks each inside its own tenant-scoped unit of work with a `system` actor; transitions are audited and notify
everyone holding `integrations.manage` over SignalR.

## Ingestion and raw data preservation (Milestone 3)

**Protocol.** `ISyncSource.ReadAsync(context, SyncRequest)` returns an `IAsyncEnumerable<SyncMessage>` modelled on
the Airbyte protocol: `RecordMessage(SourceRecord)`, `StateMessage(key, cursor)`, `CompleteMessage(stream)` and
`LogMessage`. `StreamsFor(resourceType)` names the streams a resource produces (a GitHub repository yields
`repository`, `issues`, `pull_requests` and `commits`). A source emits `CompleteMessage` only after a **full** read
of a stream; that is the only signal that lets the engine flag records it did not see as deleted at source.
Incremental reads resume from `SyncRequest.Cursor(stream)`.

**Engine** (`Prudence.Api/Ingestion/SyncEngine.cs`). For each selected resource the engine builds a fresh
`ConnectorContext` (OAuth tokens refreshed first), then consumes messages:

- Records are buffered and written in batches of 200. A pending checkpoint is committed **in the same transaction**
  as the records before it, so a crash can repeat work but never skip it.
- Each record is sanitised for jsonb (`\u0000` → `�`), size-checked (over 1 MB → skipped with a warning) and
  hashed (SHA-256 of the canonical JSON). `RawRecord.Apply` touches unchanged records, and for changed ones copies
  the previous content to `raw_record_versions` before updating.
- `CompleteMessage` flags every unseen, not-yet-deleted record in that stream as deleted (timestamped). Nothing is erased.
- The per-job record cap ends the job as `partial` with its checkpoint saved, so the next run continues.
- Provider auth failures end the job, mark the installation as needing attention and notify its managers.
- A watcher polls for cancellation every 2 s and refreshes the job heartbeat.

Progress events (counts only, never record content) go to the SignalR group `org:{id}`.

**Worker** (`SyncWorker`). A hosted service claims jobs with
`UPDATE … WHERE id = (SELECT … FOR UPDATE SKIP LOCKED) RETURNING id, organization_id`, safe across instances, then
runs each in its own tenant-scoped scope with a `system` actor. At startup and periodically it fails jobs whose
heartbeat went stale (crash recovery) and enqueues installations whose schedule is due. Manual requests wake it
immediately through an in-process signal. The partial unique index enforces one active job per installation at the
database level.

**Airbyte runner** (`Prudence.Connectors/Airbyte`). `AirbyteDockerConnector` is a regular connector whose
configuration is an image, a pinned tag and a JSON source configuration (stored encrypted like any credential).
For `spec`/`check`/`discover`/`read` it runs:

```text
docker create --memory 1g --cpus 1 --security-opt no-new-privileges --cap-drop ALL <image>:<tag> <cmd> --config /secrets/config.json …
docker cp <temp dir>/. <container>:/secrets      # temp dir deleted immediately
docker start -a <container>                        # stdout parsed line by line as Airbyte messages
docker rm -f <container>                           # always
```

`RECORD` → `RecordMessage` (records without a primary key get an id derived from their content hash), `STATE` →
the stored `airbyte_state` checkpoint, `TRACE` errors and WARN/ERROR/FATAL `LOG` lines → job warnings (logs capped
at 20 per resource); a non-zero exit fails the resource with the tail of the source's error output. Full reads end with
a `CompleteMessage`; a read with saved state does not, so it never flags deletions.
Images must match `airbyte/source-*`, `latest` is refused and an optional allowlist applies. The connector reports
*Needs server setup* until `Airbyte__DockerEnabled=true`.

**Data access.** `/api/data/overview`, `/api/data/records` and `/api/data/records/{id}` require `data.read` and
are tenant-filtered like everything else. Responses carry an untrusted-content notice; the UI renders provider JSON
as text only. Later milestones (normalization, memory, agents) read from `raw_records`, never from providers directly
at question time.

## Knowledge graph and memory (Milestone 4)

**Pipeline.** `KnowledgeWorker` polls for raw records whose `normalized_version` differs from their `version` (partial
index), per organization, under a transaction-scoped advisory lock so instances never normalize the same organization at
once. It first syncs the PRUDENCE directory (members become people, teams become entities, membership becomes
`member_of`) when it has changed, then runs batches of 200 records through `NormalizationEngine`. Each connector has a
pure `INormalizer` (`Prudence.Connectors/Normalization`) returning drafts: entities, identities, relationships, events
and memory passages. Bumping `KnowledgePipeline.Version` requeues every record at startup.

**Entities and references.** Entities are keyed by connector-specific keys (`github:issue:{id}`). A reference key
(`gh:acme/shop#12`, `jira:OPS-7`) lets text references resolve. A structured reference to something not yet read
creates a *stub* (shown as "mentioned only"); a text reference resolves only to a real, unambiguous entity, otherwise it
waits in `unresolved_references` and the citing record is requeued when exactly one match appears.

**Identity.** Order: exact (namespace, external id) → same e-mail as an existing account → a member's sign-in e-mail.
An account that later reveals an e-mail belonging to another person triggers a merge. Similar names and handle/e-mail
matches only create `identity_suggestions` (set-based SQL). Merges move accounts, relationships, events and passages;
splits move one account to a new person and requeue the records that named it.

**Time.** Relationships carry `valid_from`/`valid_to`. Explicit periods come from provider history (Jira changelog);
otherwise the period is observed. Every row is owned by one source record: when a new version of the record no longer
asserts it, the row ends (history); when the same version is reprocessed, rows are re-derived. Curator rejections are
matched by (from, type, to) and survive re-derivation. The graph view aggregates rows by (from, type, to) and the
evidence endpoint lists the underlying rows with their records.

**Memory.** Passages are chunked (~1,200 characters, 150 overlap) and versioned with their record; a changed record
supersedes its old passages. `EmbeddingWorker` embeds pending passages with Ollama (`/api/embed`, `nomic-embed-text`,
768 dimensions, task prefixes), writing only if the content hash still matches. Search runs full-text (`websearch_to_tsquery`,
with an ILIKE fallback for identifiers) and, when embeddings are available, cosine similarity on the HNSW index; results are
fused by reciprocal rank (k = 60), weighted by recency (at most 20%, half-life 180 days) and deduplicated by content. If
Ollama is unreachable, search continues by keyword and the response says why. Superseded, outdated and deleted-at-source
passages are excluded by default.

**Safety.** Passages are untrusted data: they are rendered as plain text with a notice and never used as instructions.
People profiles deliberately have no activity feed, message history or counts; Slack messages are not linked to people in
the graph (authors are resolved only for citations). Corrections require `knowledge.curate` and are audited.

## Event intelligence, agents and investigations (Milestone 5)

**Detection.** `EventEngine` runs every enabled rule (`Intelligence/EventEngine.cs`) for one organization inside a
transaction holding the advisory lock `events:{org}`; each rule runs under a savepoint so one failing rule cannot abort
the pass. Rules are SQL over entities, relationships and memory — no model. A detection carries a correlation key
(`rule:subject`), score factors, evidence references and data. Reconciliation creates, updates or clears events: one
active event per key (partial unique index on `cleared_at IS NULL`), so detections are idempotent. Severity is a
function of the summed score (80/60/40/20). Dismissed and resolved events stay closed while their key stays active.

**Routing.** New events, and events whose severity rose above what was last notified, notify members at or above the
rule's role when at or above its severity; personal subscriptions add (`all`) or remove (`muted`) a person. Open
events past the rule's escalation window notify Admins/Owners once and are audited. The `IntelligenceWorker` runs a
pass after every sync or normalization batch (`IntelligenceSignal`), every `Agents__EventInterval`, and on demand, then
starts automatic investigations for rules that request them and due schedules, and pushes an `events` SignalR message.

**Investigations.** Created through `InvestigationService` (validation, refusal of people as subjects, deduplication
by event, subject + question, schedule or question while one is active). The worker claims one queued investigation
with `UPDATE … FOR UPDATE SKIP LOCKED` (safe across instances) and runs `InvestigationRunner`: a deterministic plan
(research → specialist by subject kind → risk → executive). Each agent runs with its own timeout and tool budget;
`CallAsync` refuses tools not on the agent's list. Tools (`Agents/AgentTools.cs`) are read-only EF queries under the
tenant filter and return content plus evidence, which is registered once and numbered E1…. Specialists add measured
findings. The executive makes one `/api/chat` call to Ollama with a JSON schema (`format`), the evidence wrapped as
quoted data, and retries once; its output is validated: unknown evidence ids are dropped, statements without valid
citations are capped at 0.3, all AI confidence at 0.85, and the conclusion at the best supported root cause. On any
model failure the conclusion is built from measured findings and the reason is stored. Steps, prompts, outputs, tokens
and timings are persisted per run; progress is pushed as an `investigation` SignalR message (status only).
Interrupted investigations are requeued at startup.

**MCP.** `Intelligence/McpServer.cs` implements JSON-RPC over `POST /mcp` (initialize, ping, tools/list, tools/call;
notifications get 202). It requires a signed-in user with `data.read`, runs tools in that user's organization and
audits each call.

## Predictions and decision simulation (Milestone 6)

**ML service.** `ml/` is a separate FastAPI process (Python 3.12, scikit-learn, numpy) reachable only on the internal
network and authenticated by a shared key. It receives numeric feature rows and labels — never text, names or people —
and returns models as joblib blobs signed with HMAC-SHA256 over the shared key; `/predict` verifies the signature
before deserializing. Training uses time-ordered expanding-window folds (rows are sorted by the time value the API
sends), compares candidates against a baseline (median for regression, base rate for classification), keeps a model
only if it beats the baseline by a margin (5 % MAE, 2 % Brier), and derives 80 % ranges by split-conformal residuals.
Below 30 rows (or 5 per class) it answers 422 *insufficient data*. `/forecast` backtests simple weekly forecasters and
flags anomalies with a MAD z-score.

**Features without look-ahead.** `Predictions/PredictionData.cs` loads work items (≤ 5,000) with completion times from
attributes or timeline events, then computes each item's features as of its creation date: open items in its container
and the organization at that time, the container's median completion time among items finished before it, blockers
known at the start. Per-person features are excluded by design.

**Lifecycle.** `PredictionEngine.RunAsync` (per organization, under the advisory lock `predictions:{org}`) trains when
forced, when the active model is older than `MaxModelAge`, or when `RetrainAfterNewExamples` new labelled rows exist;
each training creates a new version and retires the previous one. Open items are scored with the active model or, if
none, with measured history (survival-style: completed items still open at the item's current age, ≥ 10). Unchanged
estimates (same model, basis and inputs hash within `RefreshAfter`) are not re-recorded. Weekly intake forecasts run
for the 20 busiest containers with ≥ 8 weeks of history. Resolution compares stored predictions with outcomes and
voids those whose item was cancelled or removed. The `PredictionWorker` runs every `Predictions__Interval` and two
minutes after a sync settles, then pushes a `predictions` SignalR message.

**Simulation.** `SimulationEngine` loads a container's open items, `blocks` relationships (cycles are ignored and
reported), external blockers and 12 weeks of measured completions, and fingerprints them (data hash). `Run` is pure:
2,000 Monte Carlo replays drawing weekly throughput from the measured weeks (scaled by capacity, fractional carry),
completing ready items in queue order (prioritized, then priority, then age). The random seed depends only on the data
hash, so every scenario of a simulation uses the same draws (common random numbers) and differences come from the
parameters. Results include percentiles, on-time probability, per-item estimates, a burndown band, a histogram,
capacity sensitivity (500 replays per step), the dependency graph and the list of assumptions. Results are stored with
the data hash and flagged stale when it changes.

**Agents.** The Prediction and Simulation agents call `get_predictions` and `simulate_delivery` (read-only, also over
MCP). Investigation findings from them carry the basis `estimated`.

## Decisions, approvals and actions (Milestone 7)

**Recommendation engine.** `RecommendationEngine` is deterministic: it reads open events, completed investigations,
deadline-risk predictions (≥ 0.6) and simulations, and produces candidates keyed by what they are about
(`item:{id}:blocked`, `container:{id}:intake`, `investigation:{id}`, `simulation:{id}` …). Candidates with the same key merge,
so one problem seen by several sources is one recommendation with all the evidence. A run upserts by
`(organization, dedup_key)`: undecided recommendations whose source disappeared become obsolete, obsolete ones reopen
when seen again, expired deferrals and finished investigations return to proposed, and decided ones are never
overwritten. Expected outcomes (`event_cleared_by`, `item_done_by`, `container_done_by`, `plan_completed_by`) are evaluated
on each run. Runs are serialised per organization with a PostgreSQL advisory lock, so the worker and the refresh
button cannot race. The language model is not involved; the Action Coordinator agent can only read recommendations.

**Approval.** An `ActionPlan` is versioned; every edit increments `Version` and withdraws a pending request or approval.
Execution is allowed only when `ApprovedVersion == Version` (or to retry failed items of an executed plan) and needs the
separate `actions.execute` permission. Approval, return, execution, rescheduling and cancellation are audited with the
plan as target, and the plan page shows that audit trail as its history.

**Connector write SDK.** Writes go through two narrow interfaces in `Prudence.Connectors.Sdk`: `ITaskWriter`
(create, find by marker, read, update) implemented by the Jira and GitHub connectors, and `ICalendarWriter` (free/busy,
upsert, read, cancel) implemented by Google Calendar. They reuse the connector's SSRF guard, rate-limit handling and
credentials. Non-idempotent creates run without automatic retries; instead every task carries a marker (a Jira label or
an HTML comment in the GitHub body) and the executor looks it up before any retry, so a lost response is recovered
rather than duplicated. A create whose outcome is unknown stays `creating` until that lookup settles it. Calendar events
use a client-chosen id, so a repeated insert becomes an update.

**Verification.** `DecisionWorker` re-reads executed tasks (Jira status category, GitHub `state_reason`), records
reopen/delete, notifies once about overdue tasks and completes the plan — and then the recommendation — only from those
source-system facts or a person's explicit confirmation. Calendar events never complete tasks.

**Scheduling.** `DeadlinePlanner` performs a topological walk of task dependencies and consumes each owner's daily
capacity (`min(focus hours, working day − busy time)`) from free/busy when visible. `SchedulingService` searches
30-minute steps within working hours for at least two weeks and returns conflicts and free alternatives. Booking needs
the `calendar.events` scope, requested through a separate incremental OAuth consent.


## Monitoring, analytics and operations (Milestone 8)

**Feedback loop.** `DecisionWorker` re-reads executed plans (`ActionExecutor.RefreshAsync`) and, per plan, records
newly overdue and newly reopened tasks. Those start one investigation (trigger `monitoring`, deduplicated by the
investigation service) about the recommendation's subject. `RecommendationEngine.FromPlan` turns any deviation
(overdue, reopened within 30 days, stalled > 7 days at the source, failed, or due after the plan deadline) into a
`monitoring` / `plan_recovery` candidate keyed `plan:{id}:recovery`, so it follows the normal lifecycle: it becomes
obsolete when the plan is back on track, and accepting it only drafts a new plan that needs approval.
`ActionTimeline` writes `prudence_*` timeline events (keyed for idempotency) to the subject entity, so the
organization map and memory show what PRUDENCE did and when. `Effectiveness.ComputeAsync` aggregates decisions,
outcomes and feedback per source + template; it is displayed, never fed back into scoring.

**Analytics.** `AnalyticsService` holds a fixed KPI catalogue (definition, calculation, sources, basis, permission,
freshness source). For a request it computes contributors per ISO week for twice the requested range, so every series
has a comparison period; a week's value aggregates its contributors (sum, rate, median, mean or end-of-week level) and
the drill-down returns those same contributors — the number and its evidence cannot disagree. Delivery KPIs reuse
`PredictionData.LoadAsync` (the same completion-date logic as the models). Dashboards store only configuration.
Exports are generated server-side and audited; CSV cells are neutralised against formula injection.

**Operations.** `Telemetry` defines the `Prudence` meter and activity source. Every background service registers
with `WorkerRegistry` and reports busy / ok / fail; a worker is *stalled* when it has not reported within twice its
expected interval. `WorkersHealthCheck` makes `/health/ready` degraded (not unhealthy) so orchestrators do not restart
a healthy API because, say, the knowledge worker is slow. `ApiUsage` counts requests per organization, hour, route
template and status class in memory (no paths with ids, no query strings). `OperationsMonitor` evaluates conditions
per organization, upserts `operational_alerts` and notifies `audit.read` holders once per alert.

**Hardening.** `CorrelationMiddleware` sets CSP, COOP, CORP, HSTS (HTTPS only) and the other security headers;
Kestrel has body, header-size and header-timeout limits. The metrics endpoint is attached with `UseWhen` on the
connection's local port, so a forged Host header on the public port cannot reach it.

## Diagrams

### Components

```mermaid
flowchart LR
  subgraph Browser
    SPA["React SPA<br/>(served by the API)"]
  end
  subgraph API["Prudence.Api (one process)"]
    HTTP["Minimal APIs · auth · permissions · rate limits"]
    HUB["SignalR /hubs/live"]
    MCPS["MCP server /mcp (read-only tools)"]
    W1["SyncWorker"]
    W2["KnowledgeWorker"]
    W3["IntelligenceWorker<br/>(events + investigations)"]
    W4["PredictionRunner"]
    W5["DecisionWorker<br/>(recommendations, plan monitoring)"]
    W6["OperationsMonitor"]
    CON["Prudence.Connectors<br/>SDK · built-ins · declarative · MCP client · SSRF guard"]
  end
  PG[("PostgreSQL 17<br/>pgvector · pg_trgm")]
  ML["ML service<br/>(Python, scikit-learn)"]
  OL["Ollama (optional)<br/>embeddings + chat"]
  AB["Airbyte source containers<br/>(optional)"]
  EXT["GitHub · Jira · Slack · Notion<br/>Google Drive/Calendar · MCP · custom APIs"]

  SPA -- "HTTPS /api" --> HTTP
  SPA -- "WSS" --> HUB
  HTTP --> PG
  W1 --> CON --> EXT
  W1 -. "docker run" .-> AB
  W1 & W2 & W3 & W4 & W5 & W6 --> PG
  W2 & W3 --> OL
  W4 --> ML
  W5 --> CON
```

### Data flow: from a record to an approved action

```mermaid
flowchart TD
  A["Sync (scheduled / manual / demo load)"] --> B["raw_records<br/>exact provider JSON, versioned"]
  B --> C["Normalizers → entities, relationships,<br/>identities, timeline, memory passages"]
  C --> D["Event rules → scored events<br/>with evidence"]
  D -->|high severity or on request| E["Investigation<br/>agents with read-only tools, cited findings"]
  C --> F["Feature engineering → ML service<br/>completion time, deadline risk, intake"]
  D & E & F & S["Simulations (user)"] --> G["Recommendation engine<br/>deterministic, de-duplicated"]
  G -->|person accepts| H["Action plan (versioned)"]
  H -->|Manager approves| I["ActionExecutor → Jira / GitHub issues,<br/>Google Calendar events (idempotent, logged)"]
  I --> J["Plan monitoring → status read back,<br/>deviations → investigation + recovery recommendation"]
  J --> G
```

### Demo sandbox

```mermaid
sequenceDiagram
  participant U as Manager
  participant API as Prudence.Api
  participant X as ActionExecutor
  participant J as JiraConnector (unchanged)
  participant S as DemoSandboxHandler
  participant DB as PostgreSQL
  U->>API: approve + execute plan (demo organization)
  API->>X: execute
  X->>J: CreateTaskAsync(context)
  Note over API,J: IntegrationService.ContextForAsync gives demo installations<br/>an HttpClient whose transport is the sandbox
  J->>S: POST https://brightcart.demo.invalid/rest/api/3/issue
  S->>DB: insert demo_sandbox_items (SHOP-301)
  S-->>J: 201 {"key":"SHOP-301"}
  J-->>X: task created
  X->>DB: provider call log, plan status
```

## Demo scenario, API reference and readiness (Milestone 9)

**Demo organization.** `POST /api/demo` creates (or reopens) an organization with `DataOrigin.Demo` that the caller
owns, then `DemoScenario` writes about 460 provider-shaped records through the normal `RawRecord` path, under five
integration installations flagged `IsDemo`. The generator is seeded (`Random(1207)`), and its dates are relative to
the time of creation, so the story is always current. The records use the providers' real JSON shapes, so the
production normalizers process them unchanged.

**Preparation.** `DemoPreparer` (a hosted service with a channel) runs the same steps the workers would run later anyway:
`KnowledgeWorker.ProcessOrganizationAsync` → `IntelligenceWorker.ProcessEventsAsync` → `PredictionRunner.RunAsync`
(forced) → `DecisionRunner.RunAsync`. It does this immediately, so the walkthrough does not wait for schedules. It
exposes the current phase to `GET /api/demo/status`, which also derives the nine walkthrough steps from real state
(records, relationships, events, investigations, models, simulations, decisions, plans, sandbox items). No step is
marked done unless the data shows it.

**Isolation.** Demo installations never reach a network:

- `SyncWorker.EnqueueAsync` rejects them.
- Discovery, credential, settings, upgrade, OAuth and schedule endpoints return `409`.
- `IntegrationService.ContextForAsync` hands every connector call an `HttpClient` built on `DemoSandboxHandler`.

The handler emulates the Jira (myself, createmeta, issue create/read/update/search, comments), GitHub issues and
Google Calendar (freeBusy, events CRUD with 409 on an existing id) endpoints that the writers use. It stores what is
created in `demo_sandbox_items` and returns 404 for anything else. Fictional hosts use the reserved `.demo.invalid`
TLD. The web app intercepts clicks on such links and explains them. `POST /api/demo/jira/{key}/status` lets the user
play the team: the change is written as a new record version under a demo `SyncJob`, so the knowledge, event and plan
monitoring paths see it exactly as they would see a sync.

**API reference.** `Microsoft.AspNetCore.OpenApi` generates `/openapi/v1.json` from the endpoint metadata (route
groups are tagged by module). [API.md](API.md) documents the conventions, and its endpoint list was generated from
that document.
