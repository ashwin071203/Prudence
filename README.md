# PRUDENCE — Autonomous Enterprise Intelligence & Decision Platform

PRUDENCE turns an organization's scattered information into a continuously evolving intelligence layer:
it **connects** the applications a company runs on, **understands** and **remembers** what happens,
**anticipates** what comes next, helps leaders **decide**, and **acts only with approval**.

> **Status: all 9 milestones complete; built for local verification, not yet deployed live.** PRUDENCE connects
> applications (GitHub, Jira, Slack, Notion, Google Drive/Calendar, MCP servers, custom REST/GraphQL APIs, Airbyte
> sources), preserves what it reads, builds a temporal knowledge graph and memory, detects and investigates business
> events with cited evidence, predicts delivery with validated models, simulates alternatives, recommends what to do,
> and executes **approved** plans in Jira, GitHub and Google Calendar, then monitors them and measures outcomes.
> Milestone 9 adds a **Shopping App demo** (a separate, clearly labelled organization with fictional data processed by
> the real pipeline, whose writes go to an in-process sandbox), an OpenAPI description of the API, and the full
> documentation set below. See [Roadmap](#roadmap).

**Documentation:** [**Handbook (start here)**](docs/HANDBOOK.md) · [Setup](docs/SETUP.md) · [User guide](docs/USER_GUIDE.md) · [End-to-end demo](docs/DEMO.md) ·
[Architecture & diagrams](docs/ARCHITECTURE.md) · [API](docs/API.md) · [Connector development](docs/CONNECTOR_GUIDE.md) ·
[Deployment & go-live checklist](docs/DEPLOYMENT.md)

---

## Quick start (local)

**Prerequisites:** Docker Desktop, .NET SDK 10+, Node.js 22+ (24 recommended). Ollama is optional: with it, memory search also matches by meaning (`ollama pull nomic-embed-text`) and investigations get an AI interpretation (`ollama pull llama3.2`, or another small model such as `qwen2.5:3b`); without it, search is keyword-only and investigations report measured findings only — both say so.

### Option A — production-like, single container (recommended for verifying)

```bash
cp .env.example .env              # then set AUTH_SIGNING_KEY and SECRETS_ENCRYPTION_KEY to long random values
docker compose --profile app up -d --build
```

Open **http://localhost:8080**. The API serves the built web app; PostgreSQL + pgvector runs alongside.
Migrations apply automatically on startup.

### Option B — development (hot reload)

```bash
docker compose up -d                                   # PostgreSQL + pgvector on localhost:5433
cd backend && dotnet run --project src/Prudence.Api    # API on http://localhost:5080
cd web && npm install && npm run dev                   # Web on http://localhost:5173 (proxies /api and /hubs)
```

In Development the API generates an ephemeral signing key, uses a development-only credential encryption key from `appsettings.Development.json`, allows connectors to reach `localhost`/private addresses (so you can test a local MCP server), and applies migrations automatically.

### First run

1. Open the site → **Create organization** (you become its Owner). To see everything working before connecting anything, open **Overview → Explore the demo** ([walkthrough](docs/DEMO.md)).
2. Complete the four-step setup (profile, focus areas, invite colleagues, applications).
3. Invitations produce a one-time link — **email delivery is not configured yet**, so copy the link to the invitee.
4. Open **Marketplace** and connect an application. GitHub, Jira, Slack and Notion need only a token you create in that product (each connector page lists the exact steps and the minimal permissions). Google Drive and Calendar need a Google OAuth app configured on the server first (see Configuration).
5. On the integration page: **Test connection**, **Discover resources**, and select the resources to synchronize, then **Sync now**.
6. Open **Organization Map** and **Memory**: entities, people and passages appear as records are normalized (seconds after a sync).
7. Open **Intelligence** for detected events (rules run after every sync and every five minutes, or press **Run rules now**), **Investigations** to ask a question, and **Agents** to see model status and run histories.
8. Explore **Administration** (members, roles, teams, invitations, audit log, platform health) and the **Overview** perspectives.

---

## Testing

| Suite | Command | Covers |
|---|---|---|
| Backend unit + integration (134) | `cd backend && dotnet test` | Domain rules, auth, refresh-token rotation & theft detection, tenant isolation, role escalation guards, audit, notifications; Connector SDK (retries, Retry-After, rate-limit mapping, pagination, schema inference), the SSRF network guard (incl. a real loopback connection attempt), AES-GCM credential encryption and key rotation, declarative spec validation, Slack/Notion/Jira/MCP connectors against scripted providers, and the full integration API (install, discovery, selection, rotation, health monitor, OAuth with state + PKCE, custom connector versioning) against fake provider APIs. Milestones 3–4: sync engine, checkpoints, versioning, normalizers for every connector, identity resolution, temporal relationships from Jira changelogs, curator corrections with audit and permissions, hybrid memory search and its keyword fallback, tenant isolation. Milestone 5: every event rule's detection, scoring, deduplication across scans, correlation, routing, dismissal, threshold validation and permissions; investigations with a scripted model — citation validation (invalid evidence ids removed), confidence caps, the no-model fallback, duplicate prevention, refusal to investigate people; the MCP server (initialize, tools/list, tools/call, errors, audit, tenant isolation, authentication). Milestone 6: feature engineering without look-ahead, training only above the data minimums (insufficient-data recorded, not guessed), history fallback, scoring, de-duplication, intake forecasts, outcome resolution with live error, interval coverage and Brier score, ML-service outage reporting; simulations (dependency ordering, capacity/scope/priority/unblock/delay scenarios, determinism, validation, cloning, markdown report, insufficient throughput and explicit assumptions), the prediction and simulation agent tools over MCP, permissions and tenant isolation. Milestone 7: the recommendation lifecycle (generation, de-duplication across sources, obsolete/reopen, deferral expiry, rejection with reason, manual recommendations), plan versioning that withdraws approvals on any change, approval and execute permissions, Jira issue creation through a scripted Jira (createmeta, labels, assignee, due date), a lost create response recovered by marker lookup without duplicates, completion read back from Jira (done, reopened, deleted), Google Calendar free/busy, conflicts and alternatives, the separate scheduling consent, idempotent event booking (409 → update), and that calendar events never complete tasks. Milestone 8: an executed plan whose task becomes overdue starts one monitoring investigation and one recovery recommendation (no duplicates on later passes) and writes plan history to the subject's timeline; recommendation effectiveness; analytics series (throughput, intake, cycle time, on-time rate, open and overdue work reconstructed per week) checked against seeded Jira data, drill-down, project filter, formula-safe CSV, the executive summary, KPI permissions; saved dashboards (private until shared, owner-only changes, tenant isolation); the operations view raising, de-duplicating and resolving a failing-sync alert with an admin notification, admin-only access; security headers and metrics not served on the public port. Milestone 9: the full demo lifecycle (creation, preparation through the real pipeline, events, recommendations, approved plan executed into the sandbox, simulated Jira change verified by monitoring) without a single outbound provider request; the calendar sandbox (free/busy, 409 → update, cancellation); demo integrations refusing sync, discovery and credential changes; the generated OpenAPI document. A contract test runs the real HTTP client against the running ML service when `PRUDENCE_ML_URL`/`PRUDENCE_ML_KEY` are set. Integration tests run against a real PostgreSQL via Testcontainers (Docker required). |
| ML service (13) | `docker build --target test -t prudence-ml-test ml && docker run --rm prudence-ml-test` | Shared-key auth, temporal (not shuffled) validation folds, regression that beats the baseline only when there is signal, measured interval coverage, classification Brier/AUC against the base rate, insufficient-data refusals, HMAC-signed models (tampered models are never deserialized), input validation, forecast backtesting and anomaly flags. |
| Frontend unit (19) | `cd web && npm test` | API client refresh/retry semantics, formatting (incl. KPI units), role rules, integration form validation and problem mapping. |
| Type-check | `cd web && npm run typecheck` | Strict TypeScript. |
| End-to-end (21 in production mode + 3 development-only, desktop + mobile) | `cd web && npm run test:e2e` | Full browser journeys incl. two-user invitation flow, live notifications, marketplace honesty, a failed connection check, a complete MCP install → discover → select → disable → remove journey against a real local MCP server (in production mode: proof that http and private addresses are refused), the developer area, sync and the Data Explorer, the organization map, entity profiles, curator corrections, memory search with citations and record lineage, a real failed sync becoming a scored event (acknowledge, rule configuration, subscriptions), a question investigated end to end with the real local model, agent run steps and feedback, honest empty states for predictions and simulations, real scikit-learn training from seeded work items (development database only), deadline-risk and completion estimates, an intake forecast chart read by keyboard, entity-level estimates, a simulation with an alternative scenario, comparison report download and cloning, accessibility (axe, WCAG 2 AA) and responsive layout. Needs the stack running; target a build with `E2E_BASE_URL=http://localhost:8080`. First run: `npx playwright install chromium`. Milestone 7: a recommendation entered by hand is accepted, planned, submitted, self-approved (flagged), executed and verified done until the plan and recommendation complete; empty states of Decisions, Action Center and Calendar; phone layouts without sideways scrolling. Milestone 8: Analytics with an honest no-data state, KPI lineage, range and KPI selection in the URL, saving a dashboard, CSV and summary downloads and week drill-down; the Operations panel with a manual check; analytics and platform pages on a phone. Milestone 9: the Shopping App demo opened from a real organization, labelled as fictional, prepared by the real pipeline (correlation and events appear by themselves), accessible, with demo integrations that cannot discover, and a simulated Jira change. |

---

## Project structure

```
backend/
  src/Prudence.Domain          Entities, roles & permissions, tenant marker (no framework dependencies)
  src/Prudence.Infrastructure  EF Core + PostgreSQL, tenant query filters & write guard, password/token hashing, audit writer, migrations
  src/Prudence.Connectors      Connector SDK (contracts, HTTP retry/rate limits, pagination, schema inference, SSRF guard, declarative specs), built-in connectors and normalizers
  src/Prudence.Api             ASP.NET Core 10 minimal APIs, JWT auth, SignalR hub, rate limits, health, OpenTelemetry
  tests/Prudence.Tests         xUnit unit + Testcontainers integration tests
web/
  src/landing                  Marketing site and the lazily loaded Three.js constellation
  src/auth                     Sign in, create organization, accept invitation
  src/app                      Application shell, navigation, pages (overview, onboarding, marketplace, integrations, developer, administration, settings)
  src/components, src/styles   Component library and design tokens (single CSS-variable system)
  e2e/                         Playwright journeys
docs/                          Setup, user, demo, architecture, API, connector and deployment guides
Dockerfile, docker-compose.yml Single-image build; local stack
```

More detail: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/API.md](docs/API.md) · [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)

---

## Configuration

| Setting (env var) | Purpose | Default |
|---|---|---|
| `ConnectionStrings__Prudence` | PostgreSQL connection | Development: local compose DB |
| `Auth__SigningKey` | HMAC key for access tokens (≥32 chars). **Required outside Development.** | — |
| `Auth__CookieSecure` | Secure flag on the refresh cookie. Must be `true` behind HTTPS. | `true` |
| `Auth__AccessTokenMinutes` / `Auth__RefreshTokenDays` | Token lifetimes | 15 / 14 |
| `App__PublicUrl` | Public URL used in invitation links | `http://localhost:5173` |
| `Database__MigrateOnStartup` | Apply EF migrations at boot | Dev/compose: `true` |
| `RateLimits__AuthPerMinute` / `RateLimits__SessionPerMinute` | Per-IP limits for credential endpoints / session refresh | 20 / 240 |
| `Ollama__BaseUrl` | Local LLM endpoint (probed on the platform health page) | `http://localhost:11434` |
| `Secrets__EncryptionKeys__<id>` + `Secrets__ActiveKeyId` | AES-256-GCM keys (32 bytes, base64) that encrypt connector credentials. **Required.** Add a new id and make it active to rotate; old credentials re-encrypt on use. Compose maps `SECRETS_ENCRYPTION_KEY` to id `k1`. Back it up: without it stored credentials cannot be read. | Development: a dev-only key |
| `Connectors__OAuth__google__ClientId` / `ClientSecret` | Google OAuth client (Web application) enabling Google Drive and Calendar. Redirect URI: `{App__PublicUrl}/api/integrations/oauth/callback`. | unset → "needs server setup" |
| `Connectors__AllowPrivateNetworks` / `Connectors__AllowInsecureHttp` | Let user-supplied connector URLs (MCP, custom) reach private/loopback addresses or plain http. Keep `false` in production. | Development: `true`; otherwise `false` |
| `Connectors__HealthCheckMinutes` | Interval of the background integration health monitor | `30` |
| `RateLimits__ConnectorPerMinute` | Per-user limit for operations that call providers (test, discover, install) | `30` |
| `Ingestion__WorkerEnabled` | Run the background sync worker and scheduler in this process | `true` |
| `Ingestion__WorkerConcurrency` | Sync jobs run in parallel (never more than one per integration) | `2` |
| `Ingestion__MaxRecordsPerJob` | Records one run may store; the run ends as *partial* and the next run continues from its checkpoint | `50000` |
| `Ingestion__MaxRecordBytes` | Larger records are skipped with a warning | `1000000` |
| `Airbyte__DockerEnabled` | Let the API start Airbyte source containers. Needs the Docker CLI and access to a Docker daemon — read the [security note](docs/DEPLOYMENT.md#5-airbyte-runner-optional) first. | Development: `true`; otherwise `false` |
| `Airbyte__AllowedImages__0`, `__1`, … | Allowlist, e.g. `airbyte/source-faker`. Empty allows any `airbyte/source-*` image. | empty |
| `Airbyte__Memory` / `Airbyte__Cpus` / `Airbyte__Network` | Limits and Docker network for each source container | `1g` / `1` / default bridge |
| `Knowledge__WorkerEnabled` | Run normalization (records → graph and memory) in this process | `true` |
| `Knowledge__BatchSize` / `Knowledge__PollInterval` | Records per normalization batch; idle poll interval | `200` / `00:00:05` |
| `Memory__EmbeddingsEnabled` | Embed memory passages with Ollama for meaning-based search. Off → keyword-only search. | `true` |
| `Memory__EmbeddingModel` | Ollama embedding model; must produce 768 dimensions (the database column is `vector(768)`) | `nomic-embed-text` |
| `Memory__MinSimilarity` | Cosine similarity below which a passage is not a meaning match | `0.5` |
| `Agents__WorkerEnabled` | Run event detection, schedules and investigations in this process | `true` |
| `Agents__LlmEnabled` | Let the Executive agent interpret evidence with the local model. Off → measured findings only, stated on each investigation. | `true` |
| `Agents__ChatModel` | Ollama chat model (CPU-friendly 3B class recommended; agents can override it) | `llama3.2` |
| `Agents__LlmTimeoutSeconds` / `Agents__LlmAttempts` | Time limit per model call; attempts before falling back | `240` / `2` |
| `Agents__MaxPromptChars` / `Agents__MaxOutputTokens` / `Agents__ContextTokens` | Evidence budget sent to the model; output and context limits | `9000` / `700` / `4096` |
| `Agents__EventInterval` | How often rules run when nothing changed | `00:05:00` |
| `Ml__BaseUrl` | Internal URL of the Python ML service. Empty → no model training; estimates fall back to measured history and the UI says why. | Compose: `http://ml:8000`; Development: `http://localhost:8001` |
| `Ml__ServiceKey` (`ML_SERVICE_KEY` in compose) | Shared key between the API and the ML service (≥16 chars). The service signs every model with it (HMAC-SHA256) and refuses unsigned or tampered ones. **Set your own outside local testing.** | compose default for local use only |
| `Predictions__WorkerEnabled` | Train, score, forecast and check outcomes in this process | `true` |
| `Predictions__Interval` | How often predictions run when nothing changed (syncs also trigger a run) | `06:00:00` |
| `Predictions__RetrainAfterNewExamples` / `Predictions__MaxModelAge` | Retrain when this many new labelled examples exist, or the model is older than this | `5` / `7.00:00:00` |
| `Predictions__RefreshAfter` | Re-estimate an unchanged item with the same model no more often than this | `7.00:00:00` |
| `Predictions__ForecastHorizonWeeks` | Weeks of intake forecast per project | `4` |
| `Decisions__WorkerEnabled` | Refresh recommendations and monitor executed plans in this process | `true` |
| `Decisions__Interval` | How often recommendations are refreshed and outcomes evaluated | `00:10:00` |
| `Decisions__PlanCheckInterval` | How often an executed plan's tasks are re-read from Jira and GitHub | `00:15:00` |
| `Decisions__InvestigateDeviations` | Start an investigation when an executed plan's task reopens or becomes overdue | `true` |
| `Operations__MonitorEnabled` / `Operations__Interval` | Evaluate operational alert conditions in this process, and how often | `true` / `00:05:00` |
| `Operations__BacklogAge` | Raise an alert when stored records wait longer than this to be processed | `00:30:00` |
| `Observability__MetricsPort` | Serve Prometheus metrics on this extra (internal) port only; `0` = not served (Development serves `/metrics` on the main port) | `0` (compose: `9464`) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Export traces and metrics to an OpenTelemetry collector (OTLP) | empty (off) |
| `Limits__MaxRequestBodyBytes` | Largest accepted request body | `4194304` |

Secrets never live in source control; `.env` is git-ignored and `.env.example` holds placeholders.

---

## What is real in Milestone 9

- **Shopping App demo:** *Overview → Explore the demo* (or the organization switcher) creates a separate organization, *Brightcart — Shopping App (demo)*, owned by you, with about 460 fictional records in five demo integrations (Jira, GitHub, Slack, Google Drive, Google Calendar): four teams, 190 finished issues of history, and a blocked payment integration (SHOP-205 → 210 → 214). The **real** pipeline processes them right away: knowledge graph, events, automatic investigations, model training in the ML service, deadline risk and recommendations. A walkthrough page derives nine steps from real state, never from a script. Approving and executing a plan runs the **real Jira and Google Calendar connector code** against an in-process sandbox (`.demo.invalid` hosts, stored in `demo_sandbox_items`). *Simulate a change in the demo Jira* stores a status change as a demo sync, so monitoring, completion and outcome checks run as they would with a real sync. Demo integrations cannot sync, discover, reconnect or change settings, a banner marks every page, and links to fictional hosts are intercepted. Details and limitations: [docs/DEMO.md](docs/DEMO.md).
- **API reference:** `/openapi/v1.json` is generated from the endpoints (177 operations, tagged by module). [docs/API.md](docs/API.md) covers authentication, errors, rate limits, SignalR and MCP.
- **Documentation:** setup (Windows, 16 GB), user guide, demo walkthrough, connector development, API, architecture with Mermaid diagrams, deployment with an integration matrix (which integrations need OAuth configuration) and a go-live checklist.
- **Honest catalogue:** connectors that are not built (and are not scheduled) say *Not built*, rather than naming a future milestone.

## What is real in Milestone 8

- **Plan monitoring and recovery:** every executed plan is re-checked (default every 15 minutes). A task past its due date, reopened in Jira or GitHub within 30 days, unchanged at the source for more than 7 days, failed to be created, or moved past the plan's deadline makes the plan *off track*. PRUDENCE then (1) notifies the plan's creator and approver, (2) starts **one** investigation of what the plan is about when a task newly becomes overdue or reopens (trigger “plan monitoring”; skipped if the plan has no subject in the organization map), and (3) proposes a **recovery recommendation** listing the deviating tasks as evidence. Accepting it drafts a new plan that again needs approval — nothing is changed automatically. Plan execution, task completion, reopening and plan completion are written to the subject's timeline as PRUDENCE events.
- **Outcome evaluation and track record:** each recommendation's expected outcome is checked (met, missed, unknown); recovery recommendations are met when the original plan completes by the date. For every rule (source + template) PRUDENCE measures acceptance, outcomes met, helpful/not-helpful feedback, time to decide and completed plans, and shows that track record on each recommendation. It reports these numbers; it does not silently re-weight its rules.
- **Analytics:** 18 KPIs in seven groups — delivery (throughput, intake, open work, median completion time, on-time completion, overdue open items), engineering (pull-request merge time), intelligence (events detected, investigations completed), forecasting (completion-forecast error, deadline-risk Brier score), decisions (decided, acceptance, outcomes met) and actions (tasks done, on time), plus operations (failed syncs, records ingested; `integrations.read` only). Each KPI states its definition, calculation, sources, whether it is **measured** or **estimated** (open and overdue work are reconstructed from dates), the age of its data and when it is better. Weekly series over 4, 12, 26 or 52 weeks, compared with the same length before; a project/repository filter for delivery KPIs; **click or press Enter on any week to list the records behind it**. Selections can be saved as dashboards (private, or shared read-only with the organization). Exports: CSV (formula-safe) and a markdown executive summary; both are audited. All KPIs are organization aggregates — none describes a person, and drill-down lists records, never people.
- **Operations (Administration → Platform, `audit.read`):** status of every background worker (healthy, working, stalled, failing — from heartbeats), queues (syncs, investigations, records awaiting processing, embeddings, executing plans), failures of the last 7 days with where to retry them (syncs, investigations, provider writes, record processing), operational alerts and API usage per endpoint for the last 24 hours. A monitor evaluates alert conditions every 5 minutes — sync failing 3 times in a row, connection check failing, processing backlog, failed provider writes, failed investigations, stalled or failing workers — notifies administrators once when an alert starts and resolves it when the condition clears. `/health/ready` reports *degraded* when a worker stalls.
- **Observability:** OpenTelemetry traces (incoming requests, outgoing HTTP calls to providers, Ollama and the ML service) and metrics (ASP.NET Core, HTTP client, runtime, plus PRUDENCE counters for worker runs and duration, sync jobs, records, provider writes, recommendation changes and alerts). Metrics are served in Prometheus format on an **internal port only** (compose: 9464, not published; checked by the socket's local port, not the Host header) and can be exported over OTLP. `docker compose --profile observability` adds Prometheus (with alert rules) and Grafana (with a provisioned dashboard), both bound to 127.0.0.1. Logs are structured JSON with correlation ids.
- **Security hardening:** Content-Security-Policy (`script-src 'self'`, no framing, no plugins), Cross-Origin-Opener/Resource-Policy, HSTS over HTTPS, nosniff, referrer and permissions policies; no `Server` header; request body limit (4 MB), header size and header timeout limits. Dependencies audited (`dotnet list package --vulnerable`, `npm audit --omit=dev`): no known vulnerabilities at release (OpenTelemetry packages were upgraded to 1.21.0 to clear an advisory).

## What is real in Milestone 7

- **Recommendations:** generated deterministically (no language model decides) every 10 minutes and on demand from four sources: open detected events (blocked work, review bottlenecks, overdue or ownerless items, reopened work, project intake, failing syncs), completed investigations (their follow-up and root-cause findings), deadline-risk estimates of 60 % or more, and simulations whose best scenario finishes at least a week earlier or is at least 15 points likelier to be on time. Candidates about the same thing from different sources merge into one, with all their evidence. Each carries the problem, likely cause, evidence links, affected entities, dependencies, alternatives, benefits and consequences, proposed tasks with effort, a proposed deadline and its basis, and an expected outcome. People can also enter recommendations by hand.
- **Priority and confidence:** priority (0–100) adds urgency points (critical 40, high 30, medium 20, low 10), confidence × 20 and listed source factors; every factor is shown. Confidence states its basis (measured rule, model estimate, investigation confidence).
- **Owners:** suggested only from source data — the item's current assignee, then its author, then the project lead — and labelled with that basis. Never inferred from activity levels; no individual scoring.
- **Lifecycle:** proposed → accepted (optionally with changes to title, urgency, deadline, owner and tasks, recorded as from → to), rejected (reason required), deferred (until a date, with a reason), investigating (starts a real investigation; returns to proposed when it finishes) and reopen. A recommendation whose condition disappears becomes *no longer detected* and reopens if it returns; decided ones keep the decision. Comments and helpful/not-helpful feedback are recorded. Deciding requires `decisions.approve`; each recommendation states the minimum role.
- **Action plans:** drafted from an accepted recommendation. Tasks have owner, effort, priority, dependencies, completion criteria, a due date and a target (a Jira project, a GitHub repository, or PRUDENCE only). *Suggest deadlines* orders tasks by dependencies and priority and fits effort into each owner's focus hours per working day, minus busy time from Google Calendar free/busy when the owner's calendar is visible (otherwise it says working hours were assumed).
- **Approval:** draft → awaiting approval → approved → executed. Any edit creates a new version and withdraws a pending request or approval; execution requires the approved version. Approvers are notified. Self-approval is allowed but recorded and shown. Executing requires `actions.execute`.
- **Execution:** Jira issues (type Task, ADF description, due date, assignee when the owner has a linked Jira account, labels `prudence` plus a unique marker) and GitHub issues (deadline and marker in the body, since GitHub issues have no due date). Before any retry PRUDENCE searches the target for the marker, so a lost response never creates a duplicate; creates are not retried blindly. Tasks without a target are tracked in PRUDENCE. Every provider call is stored as an execution record with who approved and who executed, plus an audit event. After execution, title, owner and due-date changes are pushed to the provider immediately.
- **Verification:** every 15 minutes (and on demand) executed tasks are re-read: Jira status category *Done*, or a GitHub issue closed as completed, marks a task done; reopening or deletion is detected. Tasks tracked in PRUDENCE are confirmed by a person. A plan completes when all tasks are done or cancelled; then the recommendation is completed and its expected outcome is evaluated (met, missed or unknown). Overdue tasks notify the plan's creator and approver once.
- **Calendar:** focus time and checkpoints are checked against free/busy for the organizer and attendees, with conflicts and three free alternatives within working hours. Events are booked only on execution, with a client-chosen id so a retry updates instead of duplicating; scheduled events can be moved or cancelled. Booking needs a **separate Google consent** (`calendar.events`) requested from the Calendar or integration page; the read-only connection is unchanged. Calendar events never mark tasks done.
- **Agents and overview:** the Action Coordinator agent is enabled with read-only tools (`get_recommendations`, `get_entity`); it cannot decide or execute. Three new measured KPIs: recommendations awaiting a decision, plans awaiting approval, overdue action tasks.

## What is real in Milestone 6

- **ML service:** a separate Python 3.12 FastAPI service (scikit-learn 1.6, numpy; MIT/BSD licences), internal only, authenticated by a shared key, running as a non-root container with a 1 GB limit. It never sees text, names or people — only numeric feature rows. Models are serialized with joblib and HMAC-signed; only signed models are ever loaded.
- **Completion time (regression):** days from creation to completion, learned from finished work items whose completion time is known (Jira `resolutiondate`, GitHub `closed_at`/`merged_at`, or a status change to a finished state). Cancelled items and finished items without a known completion time are excluded and counted. Features are computed **as of each item's creation** so the model never sees its own future: priority, bug or not, story points, labels, description length, source, open items in its project and organization at that moment, the project's median completion time before it, and blockers known at the start. No feature describes a person. Candidates (median baseline, ridge regression, gradient-boosted trees) are compared on time-ordered expanding-window folds; a model is used only if it beats the baseline's mean error by at least 5 %, otherwise the baseline is used and the UI says so. The 80 % range comes from held-out residuals, and its coverage is measured.
- **Deadline risk (classification):** the chance that an item with a due date finishes after it, learned from items whose outcome is known (finished, or open and already past due). Compared with always predicting the historical rate by Brier score (also AUC and log-loss). Only items whose due date is still ahead get an estimate; overdue items appear as rule-based indicators.
- **Weekly intake forecast:** new items per week for each project or repository with at least 8 weeks of history; the 4-week average, last week's value and a linear trend are backtested one step ahead and the best is kept only if it beats the average. Unusual weeks are flagged with a robust z-score.
- **Minimums and fallbacks:** at least 30 usable examples (and 5 of each outcome for deadline risk) to train. Below that, the model is recorded as *not enough data* with the reason, and items get a **measured-history** estimate instead: the spread of comparable completed items that were still open at the item's current age (needs 10). Rule-based indicators (overdue, open longer than 90 % of past items, blocked from the start) work with no history at all.
- **Accountability:** every estimate is stored as made, with its model version, inputs fingerprint and factors. When the item finishes (or the forecast week ends) it is resolved against the real outcome: absolute error, whether it fell inside the range, Brier score, a calibration table, and accuracy per model version. Cancelled or removed items void their estimates. Factors are permutation importances: they show what a model relies on, not causes — the UI says so.
- **Decision Simulation Lab:** per project or repository, a baseline (current plan) and up to 12 alternatives: target date, capacity change, scope removed or added, items done first, dependencies resolved now, delayed start, an explicitly assumed pace, and when outside blockers clear. Each runs 2,000 seeded Monte Carlo replays of the project's measured weekly completions (last 12 weeks), never finishing an item before what blocks it. All scenarios share the same random draws, so differences come from the decisions. Results: likely/safe/worst-case dates (P50/P85/P95), chance of meeting the target, per-item dates and change vs baseline, a remaining-work band over time, a finish-week distribution, capacity sensitivity (−40…+40 %), the dependency chain and the full list of assumptions. Results flag when the data changed since they were computed; simulations can be recomputed, cloned, compared side by side and downloaded as a markdown report. Without measured throughput a simulation refuses to guess until a pace is entered as an assumption.
- **Agents:** the Prediction and Simulation agents are enabled with two read-only tools (`get_predictions`, `simulate_delivery`), also exposed over MCP. Investigations of work items, projects and repositories now include an estimate step whose findings are labelled *Estimate*.
- **Overview:** a new KPI, *items likely to miss their due date*, labelled **estimated** and empty until estimates exist; a checklist step for the first simulation. Entity pages of work items, projects and repositories show their estimates and earlier outcomes.

## What is real in Milestone 5

- **Event intelligence:** seven deterministic rules over the graph and memory (blocked work, stale pull request, deadline at risk, high-priority work without an owner, work reopened, unusual intake increase, failing sync). Each event is classified (category), labelled **reported** (the source says so) or **inferred** (a rule derived it), and **confirmed** (structured data) or **potential** (a keyword signal). Its severity comes from a score whose factors are listed and add up. One active event exists per correlation key, so repeated scans update it ("seen 3×") instead of duplicating; events clear by themselves when the condition stops holding, and earlier occurrences form its history. Events about the same or directly linked items are shown as correlated.
- **Routing and escalation:** per rule, organizations choose thresholds, the severity and role to notify, automatic investigation and escalation after N unacknowledged hours (to Admins and Owners, audited). Each person can additionally subscribe to every event of a rule or mute it. Acknowledge, resolve, dismiss (with a required reason) and reopen are audited; a dismissed event is not raised again while its condition persists.
- **Investigations:** started from a question, an item on the map, an event, automatically by a rule, or on a daily/weekly schedule. A fixed plan runs read-only agents: the Research agent gathers the subject, links, history and passages; a specialist (project, engineering, operations or workforce) derives measured findings (status, blockers, impact, due dates, stale reviews, contradictions between sources); the Risk agent correlates events and history; the Executive agent asks the local model for root causes, alternatives, open questions and a conclusion. Evidence is numbered (E1…) with source, timestamp and link; the model may cite only those ids — invalid citations are removed, uncited statements are capped at 30 % confidence and flagged, AI confidence never exceeds 85 %. Without a model the investigation still completes from measured findings and says why. People are never the subject of an investigation, and team workload is aggregate only.
- **Agents:** twelve named agents with responsibilities, objectives, fixed tool lists, timeouts and tool-call budgets (Prediction, Simulation and Action Coordinator are listed and arrive in Milestones 6–7). Every run is recorded step by step — plan, each tool call with arguments and evidence, the exact model prompt and output, the citation validation, errors and retries — with duration, tokens and model time (there is no per-call charge: the model runs on this server). Agents are evaluated from their runs and reviewers' helpful/wrong feedback. Configuration (enable, guidance, model, limits) is audited and cannot grant tools or permissions.
- **MCP server:** `POST /mcp` speaks the Model Context Protocol (Streamable HTTP, JSON responses) and exposes the same eight read-only tools to MCP clients, authenticated as the calling user, inside their organization, with every call audited.
- **Overview:** two more measured KPIs (active events, unacknowledged high-severity events) and a checklist step for the first investigation. Live updates refresh events and investigations without reloading.

## What is real in Milestone 4

- **Normalization:** one normalizer per connector (GitHub, Jira, Slack, Notion, Google Drive/Calendar, and a generic mapping for custom and Airbyte sources) turns raw records into entities, accounts, relationships, timeline events and memory passages. Normalizers are pure functions of the stored record, so anything can be **re-derived** from preserved data — nothing is re-fetched. A pipeline version bump reprocesses everything automatically.
- **Temporal knowledge graph:** every relationship row is owned by the record that asserted it, with a validity period. Jira assignment history is reconstructed from the changelog with exact dates; elsewhere periods are *observed* (from when PRUDENCE first saw them) and labelled as such. When a record stops asserting a relationship, it ends and becomes history instead of disappearing. References in text ("Fixes #12", Jira keys, GitHub URLs) link to items once they are synchronized, and are marked as text references.
- **Identity resolution:** accounts are joined to people only by provider account id and identical e-mail address (including PRUDENCE members' sign-in addresses). Same names in different applications, or handles matching e-mails, become **suggestions** a curator accepts or rejects. Merges and splits move accounts, relationships and history and are reversible.
- **Organization Map:** an interactive graph (React Flow) centred on any entity, one or two steps deep, filtered by kind, optionally including ended relationships, with an accessible list view (used automatically on phones). Selecting a line shows its **evidence**: each asserting record, method, confidence, period and source link.
- **Entity profiles:** details from the source, provenance, current/historical relationships with explanations, timeline and memory. People pages show accounts and work relationships only — **no activity feeds, message histories or productivity scores**.
- **Organizational memory:** passages (descriptions, comments, messages, page blocks, commit messages) are chunked, versioned with their record and searched by full-text and, when Ollama is available, by meaning (pgvector HNSW). Results are fused by reciprocal rank with a mild recency weight; each shows how it matched, its score breakdown and a citation down to the record version. Keyword "signals" (decision, blocker, risk) are labelled as keyword matches, not conclusions. Passages are quoted as untrusted data.
- **Corrections:** curators (Manager and above, `knowledge.curate`) mark relationships incorrect (sticky across reprocessing) or restore them, mark entities or passages outdated (excluded from search by default), request reprocessing, merge people and separate accounts. Every correction is audited.
- **Lineage:** the Data Explorer shows what each record became (entities, relationships, events, passages, unresolved references). Global search (Ctrl/⌘ K) finds graph entities. The Overview adds two measured KPIs: mapped entities and resolved people.

## What is real in Milestone 3

- **Sync engine:** connectors stream Airbyte-style messages (record, state checkpoint, stream complete, log). Records are stored in batches of 200, and a checkpoint is committed **only together with the records before it**, so an interrupted run resumes without gaps. Full and incremental modes; incremental runs resume from each stream's cursor.
- **Raw data preservation:** every record is kept verbatim as JSON with provenance (integration, connector and version, resource, stream, provider id, source link, provider change time, first seen, last retrieved) and a SHA-256 content hash. A changed record archives its previous content as a numbered **version**. When a complete read no longer returns a record, it is **flagged as deleted at source**, never erased. Removing an integration removes its records, and the confirmation says how many.
- **Connectors read data:** GitHub (repository, issues, pull requests, commits), Jira Cloud (project, issues with changelog), Slack (channel messages), Notion (pages with top-level blocks; databases with rows), Google Drive (file metadata), Google Calendar (events, including cancellations), and custom REST/GraphQL connectors.
- **Airbyte runner (optional):** "Airbyte source (Docker)" runs a pinned `airbyte/source-*` image through the Airbyte protocol (`check`, `discover`, `read` with state). Containers get memory/CPU limits, `--cap-drop ALL` and `no-new-privileges`; the source configuration is copied into the container (never put on its command line or left on disk) and the container is always removed. `latest` tags and images outside the allowlist are refused. Off unless an administrator enables it. Verified here with `airbyte/source-faker:6.2.38`.
- **Jobs & scheduling:** a background worker claims queued jobs safely across instances (`FOR UPDATE SKIP LOCKED`), allows one active job per integration, recovers jobs left running by a crash, and runs schedules (manual only, every 15 minutes, hourly, every 6 hours, daily). Jobs can be cancelled. The per-run record cap ends a run as *partial*, not failed.
- **Sync monitoring:** live progress over SignalR, per-resource results, warnings, run history and failure reasons. An authentication failure marks the integration as needing attention and notifies its managers. The Overview adds two measured KPIs: records preserved and sync failures in the last 24 hours.
- **Data Explorer:** totals, streams, text search (trigram index), deleted-at-source filter, pagination, and a record view with provenance, the provider's JSON exactly as received and every earlier version. Provider content is labelled as untrusted data and rendered as plain text.
- **Governance:** sync requests, cancellations and schedule changes are audited, and every run is kept in run history. Every role can explore data (`data.read`); only integration managers can run, cancel or schedule syncs. All queries are tenant-scoped.

## What is real in Milestone 2

- **Connector SDK** (`backend/src/Prudence.Connectors`): manifest (auth, resources, capabilities, permissions, setup steps, limitations), `IConnector` (check + discovery), sync and webhook interfaces for Milestone 3, provider HTTP with retries for 429/5xx/network errors honouring `Retry-After` (and refusing to wait out long ones), GitHub-style quota detection, Link/cursor/page pagination, schema inference, and provenance types.
- **Connectors:** GitHub (token; repositories, orgs, scopes), Jira Cloud (site + email + API token; projects), Slack (bot token; channels with membership limits, DMs excluded by design), Notion (integration secret; shared pages and databases), Google Drive (OAuth, metadata-only scope) and Google Calendar (OAuth, read-only; free/busy calendars marked limited), MCP servers (Streamable HTTP; JSON and SSE; tools, resources, prompts with input schemas — listed, never executed), and **custom REST/GraphQL connectors** defined as data.
- **Marketplace:** search and categories; every connector shows exactly what is granted, its resources, limitations and setup steps; availability is honest (*Available*, *Needs server setup*, *Planned · Milestone N*). 19 planned entries are listed but cannot be installed.
- **Installation:** credentials are tested with the provider **before** anything is stored; a failed check stores nothing and explains why. OAuth uses the authorization-code flow with **PKCE** and a single-use, hashed, 10-minute state bound to organization, user and installation; tokens refresh automatically and are revoked at Google on removal.
- **Credential security:** AES-256-GCM with key ids; ciphertext is bound to its organization and installation (copying it elsewhere fails to decrypt); credentials never leave the server — the UI sees only hints like `•••• a1b2`. Rotation tests new credentials first and keeps the old ones if they fail.
- **Network guard (SSRF):** user-supplied URLs are checked, and the connection itself is refused after DNS resolution if it targets loopback, private, link-local (cloud metadata), CGNAT or reserved ranges — in production by default.
- **Discovery & selection:** what the credentials can reach is listed with access level (readable / limited / unavailable) and the provider's reason; inferred schemas per resource type; idempotent rediscovery marks vanished resources; resources can be selected for synchronization (used in Milestone 3).
- **Health:** a background monitor re-checks integrations every 30 minutes; health changes notify everyone who manages integrations (live, via SignalR) and are audited as system actions.
- **Developer area:** JSON definition editor with template, precise validation issues by JSON path, dry run with real credentials (nothing stored), create → draft → publish versioning (published versions immutable, higher versions required), explicit per-installation upgrade, organization-private.
- **Governance:** every install, check, discovery, selection, rotation, enable/disable, upgrade, OAuth event and removal is audited; Analysts can view, only Admins/Owners can change; tenants never see each other's integrations or custom connectors.

## What is real in Milestone 1

- **Identity:** registration, sign-in, PBKDF2 password hashing, lockout after 5 failures, password change (signs out other sessions).
- **Sessions:** 15-minute JWT access tokens held only in memory; rotating HttpOnly, SameSite=Strict refresh cookies with family-wide **reuse detection** and a short grace window for lost responses; anti-forgery header on refresh/logout.
- **Multi-tenancy:** every tenant-scoped table is filtered by organization in the data layer, and the DbContext refuses writes to another tenant. Membership and role are **re-verified on every request**, so removals and demotions take effect immediately.
- **RBAC:** Owner / Admin / Manager / Analyst / Viewer with 13 fine-grained permissions, enforced server-side; roles can only be granted downward; last-owner protection.
- **Organizations:** profile, time zone and working hours, focus areas, onboarding, multiple organizations per user with a workspace switcher.
- **People:** invitations (single-use, 7-day, hashed tokens), members, role changes, removal, teams.
- **Governance:** append-only audit log with actor, IP and correlation ID; filterable and paginated.
- **Real-time:** SignalR channel scoped to (organization, user); live notifications (e.g. role changes).
- **Overview:** measured KPIs with source, definition and freshness; checklist; activity; live dependency probes (PostgreSQL/pgvector, Ollama, Redis, Airbyte, ML service).
- **Platform:** `/health/live`, `/health/ready`, Prometheus `/metrics`, structured JSON logs, security headers, rate limiting, RFC 9457 problem responses.
- **Design:** PRUDENCE brand system (porcelain, wine/burgundy, ash/graphite; Fraunces, Instrument Sans, JetBrains Mono — all OFL), landing page with scroll-driven narrative and reduced-motion/mobile fallbacks, command palette (Ctrl/⌘ K), accessible primitives (Radix).

## Known limitations (honest list)

- No email delivery: invitation links are shown to the inviter to share manually.
- Organizations cannot be deleted yet (this includes demo organizations; each user can own one demo).
- Demo: deadline risk under-weights blocking, because the scenario's history is loaded all at once and blocking links are dated by when PRUDENCE first saw them. The value shown is the model's real output and was not tuned. Preparing the demo takes about 3–4 minutes on a CPU-only laptop (mostly model training), and the simulation step is left to the user.
- Everyone with `data.read` sees everything synchronized in their organization: PRUDENCE does not yet mirror per-resource permissions of the source applications (for example a private Slack channel the bot was invited to).
- Memory signals are keyword matches; the language model interprets evidence only inside investigations.
- Predictions need history: a new organization sees “not enough data” and measured-history estimates until about 30 work items have finished with known completion times. Estimates learn from the organization's own past, so a change in process makes them less reliable until new history accumulates.
- Completion-time models learn only from finished work, so the very longest-running items are under-represented (right-censoring); estimates for old open items lean on the measured-history fallback, which accounts for age.
- Simulations treat items as equal in size and assume throughput scales with capacity; they say so in every result. Size estimates and per-team capacity arrive later.
- Demand, churn, support-volume and cost forecasts need customer, support and finance data that no connector provides yet; only work-intake forecasting is implemented.
- Investigations run one at a time per server: a 3B model on a CPU typically needs one to several minutes for the interpretation step. Agents follow a fixed plan; the model does not choose tools.
- Event rules cover work items, pull requests and syncs. Rules for documents, meetings, customers and finance arrive with the data and predictions that support them.
- Notifications are in-app only (no e-mail or chat delivery yet).
- GitHub issue comments are not synchronized yet; Jira comments are. Notion authors are linked only when the API returns their name. Google Drive contributes metadata only.
- Repositories are keyed by name: renaming one at the source creates a new entity.
- The embedding column is fixed at 768 dimensions; switching to a model with another size needs a migration.
- Sync scope limits, also stated in each connector's manifest:
  - GitHub commits and Slack messages cover the last 90 days on the first run, capped at 5,000 commits and 10,000 messages per run; later runs continue incrementally.
  - Slack thread replies are not read.
  - Google Calendar reads the past year on the first run.
  - Notion pages include only top-level blocks, up to 1,000.
  - Google Drive stores file metadata, not file contents.
- Custom connectors declare no cursor, so they re-read every page on each run (up to 1,000 pages per resource).
- Webhooks are not received; changes arrive with the next scheduled or manual sync.
- The Airbyte runner supports sources configured with JSON (API keys, tokens). Sources that need an OAuth browser flow are not supported. It needs Docker access from the API and is off by default; read the [security note](docs/DEPLOYMENT.md#5-airbyte-runner-optional). Airbyte connectors carry their own licences (MIT or Elastic License 2.0); check the image you run.
- Analytics reads the 5,000 most recently created work items and pull requests; weeks are Monday–Sunday in UTC. Open and overdue work per week are reconstructed from dates (items closed without a known date are left out and the note says how many). Custom KPI formulas are not supported — the catalogue is fixed and documented.
- Worker health, API usage counts and the in-memory heartbeats are per API instance and reset on restart; worker alerts are shown to every organization's administrators on a shared instance. Prometheus alert rules are provided, but delivering them (Alertmanager, e-mail, chat) is left to your setup.
- Recommendations come from fixed rules and thresholds, not a learned ranking; feedback and each rule's track record are measured and shown, but do not tune them automatically. Outcome evaluation covers events clearing, items and projects finishing, and plans completing by a date.
- Task writes go to Jira Cloud and GitHub only (no Slack messages, Notion pages or Jira sub-tasks). GitHub issues have no due date field. Assigning needs the owner's account to be linked to the person in the organization map.
- Deadline suggestions treat effort estimates as given and do not model holidays or part-time schedules beyond working days and hours.
- Only Google Calendar is supported for scheduling, and booking events needs the extra `calendar.events` consent. Free/busy of attendees outside the organization is often not visible and is reported as such.
- Connectors were verified against scripted provider APIs and, end-to-end, a real local MCP server; GitHub, Jira, Slack, Notion and Google were **not** exercised with live accounts here — connect your own to verify against your data.
- Google Drive/Calendar require you to register a Google OAuth app; unverified Google apps are limited to test users you add in Google Cloud Console.
- Jira Data Center/Server, GitHub Enterprise Server and stdio MCP servers are not supported yet.
- Losing `SECRETS_ENCRYPTION_KEY` makes stored credentials unreadable (integrations then ask for credentials again); back it up.
- Email address changes and account deletion are not implemented yet.
- ASP.NET Data Protection keys are container-local; nothing in Milestone 1 depends on them, but they will need persistent storage before features that use them.
- The Three.js landing chunk is ~240 kB gzip; it loads only on desktop with WebGL and pauses off-screen.

## Roadmap

| Milestone | Scope |
|---|---|
| 1 ✓ | Architecture, design system, brand, navigation, onboarding, authentication, multi-tenancy |
| 2 ✓ | Marketplace, Connector SDK, built-in and custom connectors, integration configuration (tokens, OAuth + PKCE), encrypted credentials, discovery, health monitoring |
| 3 ✓ | Airbyte integration, ingestion, resource discovery, raw data preservation, sync monitoring, Data Explorer |
| 4 ✓ | Normalization, entity resolution, knowledge graph, organizational memory (pgvector) |
| 5 ✓ | Event intelligence, agent runtime (Ollama + MCP), investigations, evidence tracking |
| 6 ✓ | Prediction framework (Python/scikit-learn), model evaluation, decision simulation |
| 7 ✓ | Recommendations, approvals, action planning, Jira/GitHub tasks, Google Calendar |
| 8 ✓ | Monitoring & outcome evaluation, analytics, security hardening, observability stack |
| **9 ✓** | Shopping App demo scenario, comprehensive testing, documentation, deployment readiness |
