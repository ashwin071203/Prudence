# PRUDENCE Handbook

**The complete guide to what PRUDENCE is, how it is built, and how every part of it works.**

This handbook is the single place to start. It explains the whole application from top to bottom: the idea, the
architecture, each module, the data model, the background workers, security, the AI and machine-learning parts, how to
run and operate it, and what data it needs to be useful. Where a topic has its own detailed guide, this handbook
summarizes it and links to it.

| If you want to… | Read |
|---|---|
| Understand the whole system | This handbook |
| Install and run it on your machine | [SETUP.md](SETUP.md) |
| Use it as an end user | [USER_GUIDE.md](USER_GUIDE.md) |
| See every feature on sample data | [DEMO.md](DEMO.md) |
| Call the HTTP API | [API.md](API.md) |
| Build a new connector | [CONNECTOR_GUIDE.md](CONNECTOR_GUIDE.md) |
| Go deeper on internals | [ARCHITECTURE.md](ARCHITECTURE.md) |
| Deploy to production | [DEPLOYMENT.md](DEPLOYMENT.md) |
| Look up every setting | [CONFIGURATION.md](CONFIGURATION.md) |
| See what each milestone delivered, test coverage, limitations | [MILESTONES.md](MILESTONES.md) |

---

## Contents

1. [What PRUDENCE is](#1-what-prudence-is)
2. [The core idea: one pipeline, eight stages](#2-the-core-idea-one-pipeline-eight-stages)
3. [System architecture](#3-system-architecture)
4. [Technology stack](#4-technology-stack)
5. [Codebase map](#5-codebase-map)
6. [Identity, tenancy and permissions](#6-identity-tenancy-and-permissions)
7. [Module deep dive](#7-module-deep-dive)
8. [Background workers](#8-background-workers)
9. [Data model](#9-data-model)
10. [AI and machine learning](#10-ai-and-machine-learning)
11. [The frontend](#11-the-frontend)
12. [Real-time updates](#12-real-time-updates)
13. [The Shopping App demo](#13-the-shopping-app-demo)
14. [What data PRUDENCE needs](#14-what-data-prudence-needs)
15. [Running PRUDENCE](#15-running-prudence)
16. [Configuration](#16-configuration)
17. [Testing](#17-testing)
18. [Operations and observability](#18-operations-and-observability)
19. [Security model](#19-security-model)
20. [Design principles](#20-design-principles)
21. [Known limitations](#21-known-limitations)
22. [Troubleshooting](#22-troubleshooting)
23. [Glossary](#23-glossary)

---

## 1. What PRUDENCE is

PRUDENCE is an **enterprise intelligence and decision platform**. A company's work is scattered across many
applications: tickets in Jira, code in GitHub, conversations in Slack, documents in Notion and Google Drive, meetings
in Google Calendar. No single place shows how it all fits together, what is going wrong, or what to do about it.

PRUDENCE connects to those applications and:

1. **Reads** what happens in them and keeps an exact copy.
2. **Understands** it by building a knowledge graph of people, projects, work items, pull requests, documents and
   meetings, and a searchable memory of everything written.
3. **Notices** problems (blocked work, overdue items, unowned high-priority work, stale reviews) and **explains**
   them with cited evidence.
4. **Anticipates** what comes next with validated statistical models and "what if" simulations.
5. **Recommends** what to do, with the reasoning, alternatives and expected outcome.
6. **Acts only after a person approves**: it creates Jira or GitHub issues and books calendar time, then watches
   whether the plan works.
7. **Measures** results with organization-level KPIs.

Two promises shape every design decision:

- **Nothing changes in your applications without an approved plan.** Reading is automatic; writing needs a Manager's
  approval of a specific plan version.
- **Nothing is invented.** When data is missing, a page says so. Every number carries its source, definition and age,
  and is labelled *measured*, *estimated* or *interpreted*.

And one firm boundary: **PRUDENCE never scores or monitors individual employees.** It analyzes work, not people.

---

## 2. The core idea: one pipeline, eight stages

Everything in PRUDENCE is one pipeline. Each stage reads only what the previous stage stored, so every conclusion can
be traced back to the exact record it came from.

```mermaid
flowchart LR
  C["1 Connect<br/>Marketplace,<br/>Integrations"] --> P["2 Preserve<br/>raw records,<br/>versions"]
  P --> U["3 Understand<br/>knowledge graph,<br/>memory"]
  U --> N["4 Notice<br/>events,<br/>investigations"]
  U --> A["5 Anticipate<br/>predictions,<br/>simulations"]
  N --> D["6 Decide<br/>recommendations,<br/>approvals"]
  A --> D
  D --> X["7 Act<br/>Jira, GitHub,<br/>Calendar"]
  X --> M["8 Measure<br/>monitoring,<br/>analytics"]
  M -->|deviation| D
```

| Stage | Question it answers | Where you see it | Main code |
|---|---|---|---|
| 1. Connect | Which applications can we read? | Marketplace, Integrations | `Prudence.Connectors`, `Api/Integrations` |
| 2. Preserve | What exactly did they say, and when? | Data Explorer | `Api/Ingestion` |
| 3. Understand | How does it all relate? | Organization Map, Memory | `Api/Knowledge` |
| 4. Notice | What needs attention, and why? | Intelligence, Investigations, Agents | `Api/Intelligence`, `Api/Agents` |
| 5. Anticipate | What is likely to happen? | Predictions, Simulations | `Api/Predictions`, `ml/` |
| 6. Decide | What should we do? | Decisions | `Api/Decisions` |
| 7. Act | Do it, with approval | Action Center, Calendar | `Api/Actions` |
| 8. Measure | Did it work? How are we doing? | Analytics, Administration → Platform | `Api/Analytics`, `Api/Observability` |

### A worked example

1. A sync reads Jira issue **SHOP-210** and stores its JSON in `raw_records`.
2. The Jira normalizer turns it into a *work item* entity, links it to its project and assignee, and records that
   **SHOP-205 blocks SHOP-210** as a relationship.
3. The *blocked work* rule finds SHOP-210 blocked by an unfinished item and raises a scored event with evidence.
4. The event is high severity, so an investigation starts automatically. Agents gather evidence (the issue, its links,
   Slack messages mentioning it) and write findings that cite it.
5. The ML service estimates the deadline risk of SHOP-214, which depends on SHOP-210.
6. The recommendation engine combines the event, the investigation and the risk estimate into one recommendation:
   *Unblock SHOP-210*.
7. A Manager accepts it, edits the action plan and approves it. Executing it creates a Jira task and books a working
   session in Google Calendar.
8. Plan monitoring reads the task back from Jira every 15 minutes. When it is Done, the plan completes, the
   recommendation's expected outcome is checked, and Analytics counts it.

---

## 3. System architecture

### 3.1 Shape: a modular monolith

PRUDENCE is **one deployable ASP.NET Core application** with strict internal module boundaries. The same process
serves the API, the built React web app, the real-time hub, the MCP server and all background workers. PostgreSQL is
the single system of record. Two optional helpers sit beside it: a Python ML service for model training and Ollama
for local language models.

This keeps the whole stack small enough to run on a 16 GB laptop, while each module has clean seams for being split
into its own service later if needed.

```mermaid
flowchart LR
  subgraph Browser
    SPA["React SPA"]
  end
  subgraph API["Prudence.Api (one process, port 8080)"]
    HTTP["HTTP API /api<br/>auth · permissions · rate limits"]
    HUB["SignalR /hubs/live"]
    MCPS["MCP server /mcp"]
    W["Background workers<br/>sync · knowledge · intelligence ·<br/>predictions · decisions · operations"]
    CON["Prudence.Connectors<br/>SDK · built-ins · SSRF guard"]
  end
  PG[("PostgreSQL 17<br/>pgvector · pg_trgm")]
  ML["ML service<br/>Python · scikit-learn"]
  OL["Ollama (optional)<br/>embeddings + chat"]
  EXT["GitHub · Jira · Slack · Notion ·<br/>Google · MCP · custom APIs"]

  SPA -- "HTTPS /api" --> HTTP
  SPA -- "WebSocket" --> HUB
  HTTP --> PG
  W --> PG
  W --> CON --> EXT
  W --> ML
  W --> OL
```

### 3.2 Layers inside the API

```
┌──────────────────────────────────────────────────────────────────┐
│ Prudence.Api            HTTP endpoints, workers, SignalR, MCP     │  ← application layer
├──────────────────────────────────────────────────────────────────┤
│ Prudence.Connectors     Connector SDK, built-in connectors,       │  ← talks to the outside world
│                         normalizers, writers, SSRF guard          │
├──────────────────────────────────────────────────────────────────┤
│ Prudence.Infrastructure EF Core, migrations, tenant filters,      │  ← persistence & crypto
│                         audit writer, hashing, AES-GCM secrets    │
├──────────────────────────────────────────────────────────────────┤
│ Prudence.Domain         Entities, roles, permissions              │  ← pure model, no frameworks
└──────────────────────────────────────────────────────────────────┘
```

Dependencies point **downward only**. The domain knows nothing about the database or HTTP; connectors know nothing
about the API.

### 3.3 Runtime topology (Docker Compose)

| Container | Image / build | Port | Purpose | Memory limit |
|---|---|---|---|---|
| `api` | `Dockerfile` (profile `app`) | `8080` public; `9464` internal metrics | API + web app + workers | — |
| `postgres` | `pgvector/pgvector:pg17` | `5433` on the host → `5432` | Database | 1 GB |
| `ml` | `ml/` (target `runtime`) | `127.0.0.1:8001` → `8000` | Model training and scoring | 1 GB |
| `ollama` | `ollama/ollama` (profile `ai`, optional) | `11434` | Local LLM; usually run on the host instead | 6 GB |
| `prometheus` | profile `observability` | `127.0.0.1:9090` | Metrics and alert rules | 512 MB |
| `grafana` | profile `observability` | `127.0.0.1:3000` | Dashboards | 512 MB |

The `Dockerfile` builds a **single image** in three stages: Node builds the React app into the API's `wwwroot`, the
.NET SDK publishes the API, and a slim ASP.NET runtime image runs it as a non-root user.

### 3.4 How a request flows

```mermaid
sequenceDiagram
  participant B as Browser
  participant M as Middleware
  participant E as Endpoint
  participant DB as PostgreSQL
  B->>M: GET /api/events (Bearer access token)
  M->>M: correlation id, security headers, rate limit
  M->>M: validate JWT (signature, expiry)
  M->>DB: re-check membership and role for this organization
  M->>E: permission filter (e.g. data.read)
  E->>DB: EF Core query, automatically filtered to the organization
  DB-->>E: rows
  E-->>B: JSON (or RFC 9457 problem on error)
```

---

## 4. Technology stack

| Area | Technology | Why |
|---|---|---|
| Backend | **.NET 10 / ASP.NET Core 10**, minimal APIs | Fast, typed, one process for API and workers |
| ORM | **Entity Framework Core** (+ Npgsql) | Migrations, global query filters for tenancy |
| Database | **PostgreSQL 17** with **pgvector** (meaning search) and **pg_trgm** (text search) | One store for relational, JSON, vector and full-text data |
| Real-time | **SignalR** | Live notifications, sync progress, event updates |
| Auth | JWT access tokens + rotating refresh cookies; ASP.NET Identity password hasher | Short-lived tokens, theft detection |
| Frontend | **React 19**, TypeScript, **Vite** | Modern SPA with code splitting |
| UI state | **TanStack Query** (server state), **Zustand** (session), **React Hook Form + Zod** (forms) | Small, explicit state |
| UI parts | **Radix** primitives, **React Flow** (`@xyflow/react`) for the graph, **Three.js** on the landing page | Accessible components; interactive graph |
| Styling | Plain CSS with design tokens (`web/src/styles/tokens.css`) | One system, no CSS framework |
| ML service | **Python 3.12, FastAPI, scikit-learn, numpy** | Proven, CPU-friendly models |
| Local AI | **Ollama** with `nomic-embed-text` (embeddings) and `llama3.2` (chat) | Runs on the same machine; no data leaves it |
| Agent protocol | **MCP** (Model Context Protocol), as client and server | Connect to MCP servers; expose PRUDENCE tools to MCP clients |
| Ingestion (optional) | **Airbyte** source containers | Hundreds of extra sources |
| Observability | **OpenTelemetry**, Prometheus, Grafana, structured JSON logs | Traces, metrics, dashboards |
| Tests | xUnit + **Testcontainers**, pytest, Vitest, **Playwright** + axe | Real database, real browser, accessibility |

---

## 5. Codebase map

```
PRUDENCE/
├── backend/
│   ├── Prudence.slnx
│   ├── src/
│   │   ├── Prudence.Domain/            Entities, Role + Permissions, ITenantScoped
│   │   ├── Prudence.Infrastructure/    PrudenceDbContext, Persistence/Migrations, audit, hashing, SecretProtector
│   │   ├── Prudence.Connectors/        Sdk/, built-in connectors, Normalization/, Airbyte/, writers
│   │   │     GitHubConnector.cs  JiraConnector.cs  SlackConnector.cs  NotionConnector.cs
│   │   │     GoogleConnectors.cs  McpConnector.cs  DeclarativeConnector.cs  Writers.cs
│   │   └── Prudence.Api/               Program.cs + one folder per module (below)
│   └── tests/Prudence.Tests/           xUnit unit + integration tests (Testcontainers)
├── web/
│   ├── src/landing/                    Public landing page (Three.js constellation)
│   ├── src/auth/                       Sign in, create organization, accept invitation
│   ├── src/app/                        App shell, navigation.ts, pages/
│   │   └── pages/                      overview, intelligence, knowledge, predictions, decisions,
│   │                                   actions, analytics, ingestion, integrations, admin, demo, settings
│   ├── src/components/, src/styles/    Component library and design tokens
│   └── e2e/                            Playwright journeys
├── ml/
│   └── app/main.py, modeling.py        FastAPI: /health, /v1/train, /v1/predict, /v1/forecast
├── ops/                                Prometheus config + alert rules, Grafana provisioning + dashboards
├── docs/                               This handbook and the other guides
├── Dockerfile                          Single image: web build → API publish → runtime
├── docker-compose.yml                  Local stack with profiles app / ai / observability
└── .env.example                        Configuration template (copy to .env, never commit .env)
```

### API modules (`backend/src/Prudence.Api/`)

| Folder | Responsibility | Key files |
|---|---|---|
| `Auth` | Sign up, sign in, tokens, refresh, the current user | `AuthEndpoints`, `TokenService`, `MeEndpoints` |
| `Organizations` | Organizations, members, roles, teams, invitations | `OrganizationEndpoints` |
| `Audit` | Read the audit log | `AuditEndpoints` |
| `Notifications` | In-app notifications, pushed over SignalR | `NotificationPublisher` |
| `Integrations` | Install, test, discover, OAuth, health, custom connectors | `IntegrationService`, `OAuthClients`, `IntegrationHealthMonitor`, `DeveloperEndpoints` |
| `Ingestion` | Sync jobs, scheduling, the sync engine | `SyncEngine`, `SyncWorker` |
| `Knowledge` | Normalization, graph, memory, embeddings, curation | `NormalizationEngine`, `KnowledgeWorker`, `MemorySearch`, `Embeddings`, `KnowledgeCurator` |
| `Intelligence` | Event rules, the MCP server | `EventEngine`, `McpServer` |
| `Agents` | Agent catalogue, tools, investigations, LLM client | `AgentTools`, `InvestigationRunner`, `IntelligenceWorker`, `ChatModel` |
| `Predictions` | Features, training, scoring, forecasts, simulations | `PredictionData`, `PredictionEngine`, `MlClient`, `SimulationEngine` |
| `Decisions` | Recommendations, monitoring, effectiveness | `RecommendationEngine`, `DecisionWorker`, `Effectiveness` |
| `Actions` | Action plans, approvals, execution, calendar | `ActionServices`, `ActionExecutor`, `ActionTimeline` |
| `Analytics` | KPI catalogue, series, drill-down, dashboards, exports | `AnalyticsService` |
| `Observability` | Telemetry, operational alerts, platform view | `Telemetry`, `OperationsMonitor` |
| `Platform` | Module catalogue, overview KPIs, search, health | `ModuleCatalog`, `PlatformEndpoints` |
| `Demo` | Shopping App demo scenario and sandbox | `DemoScenario`, `DemoService`, `DemoSandboxHandler` |
| `Common` | Middleware, current actor, permission filter, validation | `CorrelationMiddleware`, `PermissionFilter` |

---

## 6. Identity, tenancy and permissions

### 6.1 Organizations (tenants)

Every piece of business data belongs to exactly one **organization**. A user can belong to several organizations and
switch between them; each membership has its own role.

Tenant isolation is enforced in layers, so a single bug cannot leak data between organizations:

1. Every tenant-owned entity implements `ITenantScoped`. `PrudenceDbContext` adds a global filter
   `OrganizationId == CurrentOrganizationId` to every query. With no active organization, queries return nothing.
2. `SaveChanges` refuses to write a row that belongs to a different organization.
3. The active organization comes from the access token, and the membership is **re-checked against the database on
   every request**. Removing someone or changing their role takes effect immediately.
4. An id from another organization behaves exactly like an id that does not exist ("not found").

### 6.2 Sign-in and sessions

| Piece | How it works |
|---|---|
| Passwords | PBKDF2-HMAC-SHA512 (100k iterations). At least 10 characters and 3 of 4 character classes. Locked for 15 minutes after 5 failures. |
| Access token | JWT, valid 15 minutes, kept **only in browser memory** (never in local storage). |
| Refresh token | Random 256-bit value in an HttpOnly, SameSite=Strict cookie, valid 14 days, **rotated on every use**, stored only as a hash. |
| Theft detection | Re-using an already-rotated refresh token revokes the whole session family. A 20-second grace window absorbs normal browser races. |
| CSRF | SameSite=Strict cookie plus a required `X-Requested-With: prudence` header on refresh and logout. |
| Rate limits | Sign-in and sign-up 20/min per IP; session refresh 240/min; everything else 600/min per user. |

### 6.3 Roles and permissions

Roles are ordered; each includes everything below it.

| Permission | Viewer | Analyst | Manager | Admin | Owner |
|---|:-:|:-:|:-:|:-:|:-:|
| `organization.read`, `members.read`, `data.read` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `integrations.read`, `investigations.run`, `simulations.run` | | ✓ | ✓ | ✓ | ✓ |
| `members.invite`, `teams.manage` | | | ✓ | ✓ | ✓ |
| `decisions.approve`, `actions.execute` | | | ✓ | ✓ | ✓ |
| `knowledge.curate`, `events.manage`, `predictions.manage` | | | ✓ | ✓ | ✓ |
| `organization.manage`, `members.manage`, `audit.read` | | | | ✓ | ✓ |
| `integrations.manage`, `agents.configure` | | | | ✓ | ✓ |

Rules enforced in code (`backend/src/Prudence.Domain/Organizations/Role.cs` and next to the endpoints):

- You can only grant roles **below** your own (Owners can grant any role).
- You cannot change your own role.
- An organization always keeps at least one Owner.
- AI agents run inside the same permission system with **fixed read-only tools**. A model never sees or decides
  permissions.

### 6.4 Audit log

Every consequential action (sign-ins, role changes, integration installs, credential rotations, syncs, curator
corrections, decisions, approvals, executions, exports) is written to the append-only `audit_events` table with the
actor, IP address, correlation id and details. Admins read it under **Administration → Audit log**.

---

## 7. Module deep dive

Each subsection explains what the module does, how it works inside, what it stores and where it appears in the app.

### 7.1 Marketplace and integrations (Connect)

**Purpose:** let an organization connect its applications safely.

**Available connectors**

| Connector | Authentication | What it reads | Can write (after approval) |
|---|---|---|---|
| GitHub | Personal access token | Repositories, issues, pull requests, commits | Issues |
| Jira Cloud | Site URL + email + API token | Projects, issues with full change history, comments | Issues (tasks) |
| Slack | Bot token | Messages in channels the bot was added to (no DMs) | — |
| Notion | Integration secret | Pages (top-level blocks) and databases shared with it | — |
| Google Drive | Google OAuth (metadata-only scope) | File metadata | — |
| Google Calendar | Google OAuth (read-only; separate consent for booking) | Events, free/busy | Events |
| MCP server | URL + optional token | Lists tools, resources and prompts (never executes them) | — |
| Custom REST / GraphQL | Defined as JSON in the Developer area | Any endpoint you describe | — |
| Airbyte source (optional) | Docker image + JSON config | Any Airbyte source | — |

**How installation works**

1. The **manifest** of each connector (auth fields, resources, permissions, setup steps, limitations) drives the
   Marketplace card, the install form and validation. The UI cannot offer anything the connector does not declare.
2. Credentials are **tested with the provider before anything is stored**. A failed test stores nothing and explains
   why (`auth_failed`, `forbidden`, `rate_limited`, `unreachable`, `misconfigured`, `provider_error`).
3. Credentials are encrypted with **AES-256-GCM**, bound to the organization and installation (copying the ciphertext
   elsewhere makes it undecryptable). The UI only ever sees a hint like `•••• a1b2`.
4. **Discovery** lists what the credentials can reach and, honestly, what they cannot (archived repos, channels the
   bot is not in, unshared Notion pages).
5. You **select** which resources to synchronize.
6. A **health monitor** re-checks each integration every 30 minutes and notifies managers when health changes.

**OAuth (Google):** authorization-code flow with PKCE. The `state` is random, single-use, valid 10 minutes, stored
hashed and bound to the organization, user and installation. Tokens refresh automatically and are revoked at Google
when the integration is removed.

**Network guard (SSRF protection):** because users can type arbitrary URLs (MCP, custom connectors), the connector HTTP
client resolves DNS itself and refuses connections to loopback, private, link-local (including cloud metadata
`169.254.169.254`), CGNAT and reserved addresses, checked at connect time so DNS rebinding cannot bypass it. Redirects
are not followed. In production plain `http` is refused.

**Provider HTTP:** retries 429 and 5xx responses with jittered backoff, honours `Retry-After`, and fails fast instead
of waiting more than 10 seconds.

**Developer area:** Admins write custom connectors as JSON, validated with precise error paths, dry-run them with real
credentials (nothing stored), and publish immutable semver versions. Installations pin a version and upgrade
explicitly.

**Tables:** `integration_installations`, `discovered_resources`, `oauth_authorizations`, `custom_connectors`,
`custom_connector_versions`.
**Pages:** Marketplace, Integrations, Developer.

### 7.2 Ingestion and raw data preservation (Preserve)

**Purpose:** copy what applications contain, exactly, and keep its history.

**Protocol.** Every connector streams Airbyte-style messages: *record*, *state checkpoint*, *stream complete*, *log*.

**The sync engine** (`Ingestion/SyncEngine.cs`):

- Writes records in batches of 200. A checkpoint is saved **in the same database transaction** as the records before
  it, so a crash can repeat work but never skip it.
- Stores each record **verbatim as JSON** with provenance: integration, connector version, resource, stream, provider
  id, source link, provider change time, first seen, last retrieved, and a SHA-256 hash of the content.
- When a record changes, the previous content is archived as a numbered **version** in `raw_record_versions`.
- When a full read no longer returns a record, it is **flagged as deleted at source**, never erased.
- Records over 1 MB are skipped with a warning. A run that hits the record cap (50,000) ends as *partial* and the next
  run continues from the checkpoint.
- An authentication failure marks the integration as needing attention and notifies its managers.

**The sync worker** claims jobs with `FOR UPDATE SKIP LOCKED` (safe with several API instances), allows only one active
job per integration (enforced by a unique index), recovers jobs left running by a crash, and runs schedules: manual,
every 15 minutes, hourly, every 6 hours, or daily.

**Data Explorer** shows totals, streams, text search (trigram index), a deleted-at-source filter, and each record's
provenance, raw JSON, all earlier versions, and **lineage** (what the record became in the graph and memory).
Provider content is always rendered as plain text and labelled as untrusted.

**Tables:** `sync_jobs`, `sync_states`, `raw_records`, `raw_record_versions`.
**Pages:** Integrations → Sync tab, Data Explorer.

### 7.3 Knowledge graph and memory (Understand)

**Purpose:** turn raw records into a connected, searchable picture of the work.

**Normalization.** The `KnowledgeWorker` picks up raw records whose content changed and runs them through one
**normalizer per connector** (`Prudence.Connectors/Normalization`). A normalizer is a pure function of the stored record
and produces:

- **Entities:** person, team, project, repository, work item, pull request, commit, document, channel, meeting…
- **Identities:** accounts in each application, linked to people.
- **Relationships:** `blocks`, `assigned_to`, `member_of`, `mentions`, `implements`, `part_of`… each with a
  validity period.
- **Timeline events:** what happened to an entity and when.
- **Memory passages:** descriptions, comments, messages and page text, split into chunks.

Because normalizers only read stored records, **everything can be re-derived without contacting a provider**. Bumping
the pipeline version reprocesses everything automatically.

**A temporal graph.** Every relationship is owned by the record that asserted it and has `valid_from` / `valid_to`.
Jira's change history gives exact dates (for example, who was assigned when). Elsewhere the period is *observed* (from
when PRUDENCE first saw it) and labelled as such. When a record stops asserting a relationship, the relationship ends
and becomes history instead of disappearing.

**References in text** ("Fixes #12", `SHOP-210`, GitHub URLs) link to items once those items are synchronized. A
reference to something not yet read waits in `unresolved_references` and resolves later.

**Identity resolution** joins accounts to people **only** by provider account id or identical email address. Similar
names or handles become **suggestions** that a curator accepts or rejects. Merges and splits are reversible.

**Memory search** combines:

- full-text search (PostgreSQL `tsvector`, with a fallback for identifiers), and
- meaning-based search (pgvector cosine similarity on 768-dimension `nomic-embed-text` embeddings, HNSW index) when
  Ollama is available.

Results are fused by reciprocal rank, given a mild recency boost (at most 20%, half-life 180 days), de-duplicated, and
each cites the exact record version it came from. Without Ollama, search continues by keyword and says so.

**Curation** (Manager and above): mark a relationship wrong (stays rejected across reprocessing), mark entities or
passages outdated, merge people, split accounts, request reprocessing. Every correction is audited.

**Privacy by design:** people pages show accounts and work relationships only: **no activity feeds, message histories
or productivity numbers**. Slack messages are not linked to people in the graph.

**Tables:** `entities`, `person_identities`, `relationships`, `timeline_events`, `memory_items`,
`identity_suggestions`, `unresolved_references`.
**Pages:** Organization Map (interactive graph with evidence on every line; list view on phones), entity profiles,
Memory, global search (Ctrl/⌘ K).

### 7.4 Event intelligence (Notice)

**Purpose:** detect what needs attention, score it and show why.

**Seven deterministic rules** (SQL over the graph and memory; no AI model decides):

| Rule | Fires when | Default threshold |
|---|---|---|
| Blocked work | An item is blocked by an unfinished item, or blocker keywords are mentioned | Keyword mentions within 14 days |
| Stale pull request | A PR has had no change | More than 7 days |
| Deadline risk | An open item is due soon or overdue | Due within 3 days |
| Missing owner | High-priority work has no assignee | — |
| Work reopened | An item moved from finished back to open | Within the last 7 days |
| Intake spike | New items per week rise unusually | Compared with the last 5 weeks |
| Sync failing | An integration's syncs keep failing | — |

**Each event has:**

- a **score** (0–100) made of listed factors that add up, mapped to a **severity** (critical 80+, high 60+, medium
  40+, low 20+);
- **evidence** (the records it is based on);
- a **kind**: *reported* (the source says so) or *inferred* (a rule derived it), and *confirmed* (structured data) or
  *potential* (keyword signal).

**One active event per problem.** A correlation key (`rule:subject`) means repeated scans update the same event
("seen 3×") instead of creating duplicates. Events clear by themselves when the condition stops. Events about the same
or directly linked items are shown as correlated.

**Routing:** per rule, an organization chooses thresholds, which severity and role to notify, whether to investigate
automatically, and escalation to Admins after N unacknowledged hours. Each person can subscribe to or mute a rule.
Acknowledge, resolve, dismiss (with a reason) and reopen are audited.

**When rules run:** after every sync or normalization batch, every 5 minutes, and on **Run rules now**.

**Tables:** `business_events`, `event_rule_settings`, `event_subscriptions`.
**Page:** Intelligence.

### 7.5 Agents and investigations (Explain)

**Purpose:** answer "why is this happening?" with evidence, not guesses.

**Twelve named agents**, each with a fixed list of read-only tools, a timeout and a tool-call budget:

| Agent | Role |
|---|---|
| Research | Gathers the subject, its links, history and what was written about it |
| Project | Delivery health and dependencies of projects and work items |
| Engineering | Repositories, pull requests, commits, technical blockers |
| Operations | Workflows, documents, channels, meetings, integration health |
| Workforce | Aggregate team capacity and workload, **never individuals** |
| Risk | Open events, their history and how they relate |
| Executive | Writes the conclusion from the evidence the others gathered (uses the local LLM) |
| Prediction | Completion time, deadline risk and intake estimates |
| Simulation | Delivery dates under alternative plans |
| Action Coordinator | Reports recommendations, approvals and plan progress for a subject |
| Financial, Customer | Listed for when financial and customer data sources exist |

**An investigation** starts from a question, an item on the map, an event, a rule (automatically for high-severity
events) or a daily/weekly schedule. It follows a **fixed plan**:

```mermaid
flowchart LR
  R["Research<br/>gather evidence"] --> S["Specialist<br/>project / engineering /<br/>operations / workforce"]
  S --> K["Risk<br/>correlate events"]
  K --> P["Prediction<br/>estimates"]
  P --> X["Executive<br/>LLM interpretation"]
```

- Evidence is numbered **E1, E2, …** with source, timestamp and link.
- Specialists add **measured findings** (status, blockers, impact, due dates, stale reviews, contradictions between
  sources).
- The Executive agent makes one call to Ollama with a strict JSON schema. Its output is **validated**: unknown evidence
  ids are removed, statements without a valid citation are capped at 30% confidence and flagged, and AI confidence never
  exceeds 85%.
- Without a model (or if it fails), the investigation still completes from measured findings and says why.
- **People are never the subject of an investigation.**

Every run is recorded step by step: the plan, each tool call with its arguments, the exact prompt and output, citation
validation, errors, duration and tokens. Reviewers mark findings helpful or wrong.

**MCP server.** `POST /mcp` exposes the same read-only tools to external MCP clients (for example Claude Desktop),
authenticated as the calling user inside their organization, with every call audited.

**Tables:** `agents`, `agent_runs`, `agent_steps`, `investigations`, `evidence_items`, `findings`,
`investigation_schedules`.
**Pages:** Investigations, Agents.

### 7.6 Predictions (Anticipate)

**Purpose:** estimate what is likely to happen, with honest accuracy.

| Model | Predicts | Learns from | Compared against |
|---|---|---|---|
| Completion time (regression) | Days from creation to done, with an 80% range | Finished items with a known completion time | Median baseline (must beat it by 5% mean error) |
| Deadline risk (classification) | Chance an item finishes after its due date | Items whose on-time/late outcome is known | Historical late rate (must beat it by 2% Brier score) |
| Weekly intake forecast | New items per week per project, 4 weeks ahead | 8+ weeks of creation history | 4-week average (backtested) |

**No look-ahead.** Features are computed **as of each item's creation date**: priority, bug or not, story points,
labels, description length, source, how many items were open in its project and organization at that moment, the
project's median completion time before it, and blockers known at the start. **No feature describes a person.**

**Honest validation.** Training uses time-ordered folds (never shuffled). A learned model is used only if it beats the
simple baseline; otherwise the baseline is used and the UI says so.

**Minimums.** 30 usable examples to train (and 5 of each outcome for deadline risk). Below that, the model is recorded
as *not enough data* and items get a **measured-history** estimate instead (needs 10 comparable finished items).

**Accountability.** Every estimate is stored as made, with its model version. When the item finishes, it is compared
with reality: error, whether it fell in the range, Brier score, calibration. The page shows each model's real track
record.

**When it runs:** two minutes after a sync settles, every 6 hours, and on **Retrain** (Manager). Retraining happens when
5 new labelled examples exist or the model is older than 7 days.

**Tables:** `prediction_models` (with the HMAC-signed model blob), `predictions`.
**Page:** Predictions; estimates also appear on entity profiles.

### 7.7 Simulations (Anticipate)

**Purpose:** compare "what if" plans before committing to one.

For a project or repository you create a **baseline** and up to 12 **alternatives**: target date, capacity change,
scope removed or added, items done first, dependencies resolved now, delayed start, an assumed pace, or when outside
blockers clear.

Each scenario runs **2,000 Monte Carlo replays** of the project's measured weekly completions over the last 12 weeks,
never finishing an item before what blocks it. All scenarios share the same random draws, so differences come only from
the decisions.

Results: likely / safe / worst-case finish dates (P50 / P85 / P95), chance of meeting the target, per-item dates,
remaining-work band over time, finish-week distribution, capacity sensitivity (−40% to +40%), the dependency chain and
the full list of assumptions. Results are flagged stale when the data changes. You can recompute, clone, compare and
download a markdown report. **A simulation never changes anything.**

**Tables:** `simulations`, `simulation_scenarios`.
**Page:** Simulations.

### 7.8 Recommendations and decisions (Decide)

**Purpose:** turn what PRUDENCE noticed into concrete, reviewable proposals.

The **recommendation engine** is deterministic (no language model decides). Every 10 minutes it reads four sources:

1. open events (blocked work, review bottlenecks, overdue or ownerless items, reopened work, intake, failing syncs);
2. completed investigations (their root causes and follow-ups);
3. deadline-risk estimates of 60% or more;
4. simulations whose best scenario finishes at least a week earlier or is 15+ points likelier to be on time.

Candidates about the same thing from different sources **merge into one** recommendation with all the evidence.

**Each recommendation contains:** the problem, likely cause, evidence links, affected items, dependencies,
alternatives, benefits and consequences, proposed tasks with effort, a proposed deadline and its basis, a suggested
owner (taken only from source data: assignee, then author, then project lead), and an **expected outcome** that is
checked later.

**Priority (0–100)** = urgency points (critical 40, high 30, medium 20, low 10) + confidence × 20 + source factors;
every factor is shown.

**Lifecycle:**

```mermaid
stateDiagram-v2
  [*] --> Proposed
  Proposed --> Accepted: accept (optionally modified)
  Proposed --> Rejected: reject (reason required)
  Proposed --> Deferred: defer until a date
  Proposed --> Investigating: investigate
  Investigating --> Proposed: investigation finishes
  Deferred --> Proposed: date passes
  Proposed --> NoLongerDetected: condition disappears
  NoLongerDetected --> Proposed: condition returns
  Accepted --> Completed: plan completes
```

Deciding requires `decisions.approve` (Manager and above). Comments and helpful/not-helpful feedback are recorded, and
each rule's **track record** (acceptance, outcomes met, feedback) is shown. It is displayed, never used to silently
re-weight rules.

**Tables:** `recommendations`, `recommendation_activities`.
**Page:** Decisions.

### 7.9 Action plans, approval and execution (Act)

**Purpose:** carry out an accepted recommendation safely.

1. **Plan.** An accepted recommendation drafts an action plan: tasks with owner, effort, priority, dependencies,
   completion criteria, due date and target (a Jira project, a GitHub repository, or tracked in PRUDENCE only).
2. **Suggest deadlines.** Tasks are ordered by dependencies and priority, and effort is fitted into each owner's focus
   hours per working day, minus busy time from Google Calendar free/busy when visible.
3. **Approve.** Draft → awaiting approval → approved. **Any edit creates a new version and withdraws the approval.**
   Self-approval is allowed but flagged.
4. **Execute** (requires `actions.execute` and the approved version):
   - **Jira:** creates a Task with description, due date, assignee (if the owner's Jira account is linked), and labels
     `prudence` plus a unique marker.
   - **GitHub:** creates an issue with the deadline and marker in the body.
   - **Google Calendar:** books focus time and checkpoints (needs a separate `calendar.events` consent).
5. **No duplicates.** Creates are never retried blindly. Before any retry, PRUDENCE searches the target for the task's
   marker, so a lost response is recovered rather than duplicated. Calendar events use a client-chosen id, so a repeat
   becomes an update.
6. **Every provider call is logged** in `action_executions` with who approved and who executed.

**Monitoring and recovery.** Every 15 minutes executed tasks are read back:

- Jira status *Done* or a GitHub issue closed as completed → task done.
- Overdue, reopened, unchanged for 7+ days, failed, or past the plan deadline → plan is **off track**. PRUDENCE
  notifies the creator and approver, starts **one** investigation, and proposes a **recovery recommendation**, which
  again needs approval.
- When all tasks are done, the plan completes, the recommendation completes, and its expected outcome is evaluated
  (met / missed / unknown).
- Calendar events never mark tasks done.

**Tables:** `action_plans`, `action_tasks`, `action_executions`, `calendar_bookings`.
**Pages:** Action Center, Calendar.

### 7.10 Analytics (Measure)

**18 organization-level KPIs** in seven groups:

| Group | KPIs |
|---|---|
| Delivery | Throughput, intake, open work, median completion time, on-time completion, overdue open items |
| Engineering | Pull-request merge time |
| Intelligence | Events detected, investigations completed |
| Forecasting | Completion-forecast error, deadline-risk Brier score |
| Decisions | Decided, acceptance rate, outcomes met |
| Actions | Tasks done, done on time |
| Operations | Failed syncs, records ingested (requires `integrations.read`) |

Each KPI shows its **definition, calculation, sources, whether it is measured or estimated, and data age**. Weekly
series over 4, 12, 26 or 52 weeks are compared with the previous period. **Click any week to see the records behind
it.** The number and its drill-down come from the same calculation, so they cannot disagree.

Save views as dashboards (private or shared read-only), export CSV (protected against spreadsheet formula injection)
or a markdown executive summary. Exports are audited. **No KPI describes an individual person.**

**Table:** `analytics_dashboards`.
**Page:** Analytics.

### 7.11 Administration and operations (Govern)

- **Members, roles, teams, invitations.** Invitations are single-use, valid 7 days and stored hashed. Email is not sent
  yet, so the inviter copies the link.
- **Audit log.** Filterable, paginated, every consequential action.
- **Platform tab** (`audit.read`): the status of every background worker (healthy, working, stalled, failing), queues,
  failures of the last 7 days with where to retry, operational alerts and API usage per endpoint.
- **Operational alerts** are raised automatically for: a sync failing 3 times in a row, a failing connection check, a
  processing backlog over 30 minutes, failed provider writes, failed investigations, stalled or failing workers.
  Administrators are notified once; the alert resolves itself when the condition clears.

**Table:** `operational_alerts`.
**Page:** Administration.

### 7.12 Overview

The home page of the app. It shows measured KPIs (records preserved, sync failures, mapped entities, active events,
items likely to miss their due date, recommendations awaiting a decision, plans awaiting approval, overdue tasks…),
a setup checklist, recent activity, and live probes of every dependency (PostgreSQL/pgvector, Ollama, ML service,
Airbyte). The entry point to the demo is here.

---

## 8. Background workers

All workers run inside the API process (each can be switched off with `<Area>__WorkerEnabled=false`, for example to run
them on a separate instance). Workers that touch one organization at a time take a PostgreSQL **advisory lock** so two
instances never process the same organization concurrently.

| Worker | Does | Runs |
|---|---|---|
| `SyncWorker` | Claims and runs sync jobs; enqueues scheduled syncs; recovers crashed jobs | Continuously; woken by manual syncs |
| `IntegrationHealthMonitor` | Re-checks integration credentials | Every 30 min |
| `KnowledgeWorker` | Normalizes changed raw records into graph + memory | Polls every 5 s |
| `EmbeddingWorker` | Embeds memory passages with Ollama | Continuously while passages are pending |
| `IntelligenceWorker` | Runs event rules, starts automatic and scheduled investigations, runs queued investigations one at a time | After each sync/normalization batch; every 5 min |
| `PredictionWorker` | Trains, scores, forecasts, resolves past estimates | 2 min after a sync settles; every 6 h |
| `DecisionWorker` | Refreshes recommendations, evaluates outcomes, monitors executed plans | Every 10 min; plan checks every 15 min |
| `OperationsMonitor` | Raises and resolves operational alerts | Every 5 min |
| `DemoPreparer` | Runs the whole pipeline immediately for a new demo organization | On demand |

The event chain is **signal-driven**: a finished sync signals the knowledge worker, a finished normalization batch
signals the intelligence worker, and predictions follow once syncs settle. Data usually flows from a sync to events in
seconds.

---

## 9. Data model

All ids are **UUIDv7** (time-ordered). Table and column names are `snake_case`. Migrations live in
`backend/src/Prudence.Infrastructure/Persistence/Migrations` and apply automatically on startup
(`Database__MigrateOnStartup=true`).

```mermaid
erDiagram
  organizations ||--o{ memberships : has
  users ||--o{ memberships : has
  organizations ||--o{ integration_installations : connects
  integration_installations ||--o{ sync_jobs : runs
  integration_installations ||--o{ raw_records : stores
  raw_records ||--o{ raw_record_versions : "earlier versions"
  raw_records ||--o{ relationships : asserts
  raw_records ||--o{ memory_items : yields
  entities ||--o{ relationships : "from / to"
  entities ||--o{ timeline_events : has
  entities ||--o{ business_events : "subject of"
  business_events ||--o{ investigations : triggers
  investigations ||--o{ evidence_items : cites
  investigations ||--o{ findings : produces
  entities ||--o{ predictions : "estimated for"
  recommendations ||--o{ action_plans : "becomes"
  action_plans ||--o{ action_tasks : contains
  action_tasks ||--o{ action_executions : "provider calls"
```

| Group | Tables |
|---|---|
| Identity & organization | `users`, `refresh_tokens`, `organizations`, `memberships`, `teams`, `team_members`, `invitations` |
| Governance | `audit_events`, `notifications`, `operational_alerts` |
| Integrations | `integration_installations`, `discovered_resources`, `oauth_authorizations`, `custom_connectors`, `custom_connector_versions` |
| Ingestion | `sync_jobs`, `sync_states`, `raw_records`, `raw_record_versions` |
| Knowledge | `entities`, `person_identities`, `relationships`, `timeline_events`, `memory_items`, `identity_suggestions`, `unresolved_references` |
| Intelligence | `business_events`, `event_rule_settings`, `event_subscriptions` |
| Agents | `agents`, `agent_runs`, `agent_steps`, `investigations`, `evidence_items`, `findings`, `investigation_schedules` |
| Predictions | `prediction_models`, `predictions`, `simulations`, `simulation_scenarios` |
| Decisions & actions | `recommendations`, `recommendation_activities`, `action_plans`, `action_tasks`, `action_executions`, `calendar_bookings` |
| Analytics | `analytics_dashboards` |
| Demo | `demo_sandbox_items` |

**Notable storage choices**

- Provider data and flexible fields are `jsonb` (raw records, attributes, score factors, evidence, results).
- `memory_items.embedding` is `vector(768)` with an HNSW index; `search_vector` is a generated `tsvector` with a GIN
  index.
- `raw_records.search_text` has a trigram index for the Data Explorer.
- Partial unique indexes enforce invariants in the database itself: one active sync job per integration, one active
  event per correlation key, one unresolved alert per condition.

**Looking at the database:** connect any PostgreSQL tool to `localhost:5433`, database `prudence`, user `prudence`,
password `POSTGRES_PASSWORD` from `.env`; or run `docker compose exec postgres psql -U prudence -d prudence`. Treat it
as read-only. Connector credentials are encrypted and unreadable by design.

---

## 10. AI and machine learning

PRUDENCE uses AI in three narrow, clearly labelled places. **No model decides anything**: rules, recommendations,
permissions and approvals are deterministic code.

| Use | Technology | What it does | Without it |
|---|---|---|---|
| Meaning-based memory search | Ollama `nomic-embed-text` (768 dims) | Finds passages by meaning, not just keywords | Keyword-only search, stated in results |
| Investigation interpretation | Ollama chat model (default `llama3.2`) | Suggests root causes, alternatives, open questions and a conclusion, citing evidence ids | Measured findings only, stated on the investigation |
| Predictions | Python ML service (scikit-learn) | Completion time, deadline risk, intake forecast | Measured-history estimates, stated on the page |

### 10.1 Guardrails on the language model

- Evidence is passed as **quoted data**, never as instructions (protection against prompt injection from synced
  content).
- The output must match a JSON schema. Invalid citations are removed; uncited claims are capped at 30% confidence;
  all AI confidence is capped at 85%.
- AI output is always labelled *interpretation*.
- The model runs **locally**; no business data is sent to an external AI service.
- Agents follow a fixed plan; the model does not choose tools or see permissions.

### 10.2 The ML service (`ml/`)

A separate FastAPI process, reachable only inside the Docker network (and on `127.0.0.1` for development).

| Endpoint | Purpose |
|---|---|
| `GET /health` | Liveness |
| `POST /v1/train` | Train regression or classification on numeric feature rows; returns metrics and a signed model |
| `POST /v1/predict` | Verify the model signature, then score rows |
| `POST /v1/forecast` | Backtest simple weekly forecasters and flag anomalies |

Security properties:

- Authenticated with a shared key (`ML_SERVICE_KEY`, at least 16 characters).
- It **never receives text, names or people**: only numeric features and labels.
- Models are serialized with joblib and **signed with HMAC-SHA256**. Unsigned or tampered models are never
  deserialized.
- Runs as a non-root container with a 1 GB memory limit.
- Answers `422 insufficient_data` with the exact reason when there is not enough history.

---

## 11. The frontend

The React app is built by Vite into the API's `wwwroot` and served by the same process, so there is one origin and no
CORS setup in production.

| Part | Path | Notes |
|---|---|---|
| Landing page | `web/src/landing` | Scroll-driven story; Three.js constellation loads only on desktop with WebGL, pauses off-screen, static fallback on mobile and with reduced motion |
| Auth | `web/src/auth` | Sign in, create organization, accept invitation |
| App shell | `web/src/app/AppShell.tsx`, `navigation.ts` | Sidebar grouped as Command, Understand, Anticipate, Act, Measure, Connect, Govern; organization switcher; command palette (Ctrl/⌘ K) |
| Pages | `web/src/app/pages/*` | One folder per module |
| Components & styles | `web/src/components`, `web/src/styles/tokens.css` | Radix-based primitives; one CSS-variable design system |

**Navigation**

| Group | Pages |
|---|---|
| Command | Overview, Intelligence, Investigations, Agents |
| Understand | Organization Map, Memory |
| Anticipate | Predictions, Simulations |
| Act | Decisions, Action Center, Calendar |
| Measure | Analytics |
| Connect | Data Explorer, Integrations, Marketplace |
| Govern | Administration |

**Conventions**

- Server state through TanStack Query; the session in a small Zustand store; forms with React Hook Form + Zod, with
  server field errors mapped back onto inputs.
- The access token lives in memory only. On a 401 the client refreshes once and retries.
- Which modules exist is served by the API (`/api/platform/modules`), so the UI cannot advertise a capability the
  backend lacks.
- A control you cannot use explains why (which role is needed) instead of failing.
- Accessibility: visible focus, skip links, labelled controls, WCAG 2 AA contrast checked by axe in end-to-end tests;
  phone layouts without sideways scrolling.
- Brand: porcelain, wine/burgundy and graphite; fonts Fraunces, Instrument Sans and JetBrains Mono (all OFL).

---

## 12. Real-time updates

The browser keeps a SignalR connection to `/hubs/live`. Groups are scoped to the organization and the user, so nobody
receives another organization's messages. Messages carry **status only, never record content**:

| Message | Sent when |
|---|---|
| Notification | A notification is created for you (role change, health change, event, approval request…) |
| Sync progress | A sync job's counts change |
| `events` | An event pass finishes |
| `investigation` | An investigation's status changes |
| `predictions` | A prediction run finishes |

Pages invalidate their cached queries on these messages, so they refresh without a reload.

---

## 13. The Shopping App demo

The demo shows every module working without connecting a real application. Open it from **Overview → Explore the
demo**. Full walkthrough: [DEMO.md](DEMO.md).

- It creates a **separate organization**, *Brightcart — Shopping App (demo)*, that you own. Your real organization
  never receives demo data.
- It writes about **460 fictional records** in the real provider JSON shapes: 248 Jira issues (190 finished, so models
  can train), ~85 GitHub PRs and issues, 18 Slack messages, 8 Drive files and calendar events.
- The story: SHOP-205 is overdue → it blocks SHOP-210 → which blocks SHOP-214, due before a release review.
  SHOP-218 is high priority with no owner; SHOP-221 was reopened; a payments pull request is waiting for review.
- The data goes through the **real pipeline**: normalizers, graph, rules, investigations, ML training,
  recommendations. Nothing downstream is scripted.
- Executing a plan runs the **real Jira and Calendar connector code**, but its HTTP client is wired to an in-process
  **sandbox** (`DemoSandboxHandler`) that stores created items in `demo_sandbox_items`. Hosts use the reserved
  `.demo.invalid` domain, so nothing can reach the internet.
- *Simulate a change in the demo Jira* writes a status change as a new record version, so monitoring sees it exactly
  like a real sync.
- Preparation takes about 3–4 minutes on a CPU-only laptop, mostly model training.

---

## 14. What data PRUDENCE needs

Pages fill in from data; when it is missing they say so. **Jira is the most important source**: most intelligence,
prediction and decision features are built on work items.

### 14.1 What to connect, by impact

| Priority | Application | Fills in |
|---|---|---|
| 1 | Jira Cloud | Organization Map, Intelligence, Predictions, Simulations, Decisions, Action Center, Analytics |
| 2 | GitHub | Pull requests, issues, commits; stale-review events; engineering KPIs |
| 3 | Slack | Memory search; blocker keyword signals |
| 4 | Google Calendar / Drive | Free/busy for scheduling; document metadata |
| 5 | Notion | Documents in memory and the map |

### 14.2 What the data needs per feature

| Feature | Needs |
|---|---|
| Blocked work events | "is blocked by" links, or blocker words in comments or Slack |
| Deadline risk events | Due dates near or past |
| Missing owner events | High-priority issues without an assignee |
| Reopened work events | Issues moved from Done back to open |
| Stale PR events | Open pull requests unchanged for 7+ days |
| Intake spike events | About 5 weeks of creation history |
| Completion-time model | **30+ finished items** with created and resolved dates |
| Deadline-risk model | 30+ items with a known outcome, **at least 5 on time and 5 late** (needs due dates) |
| Intake forecast | **8+ weeks** of history in a project |
| Measured-history fallback | 10 comparable finished items |
| Simulations | A project with open items, ideally with "blocks" links, and recent weekly completions |
| Executing plans | A Jira or GitHub token allowed to create issues; owners' accounts linked to people for assignment |
| Analytics | A few weeks of issues with status changes and resolution dates |

**Tip:** connect a Jira project with a few months of real history. A new, empty project leaves most pages showing
"not enough data", which is correct, not a fault.

---

## 15. Running PRUDENCE

Prerequisites: Docker Desktop (give it 6 GB+), and for development the .NET 10 SDK and Node.js 22+. Ollama is
optional. Full steps: [SETUP.md](SETUP.md).

### 15.1 Production-like (recommended for verifying)

```bash
cp .env.example .env     # set AUTH_SIGNING_KEY, SECRETS_ENCRYPTION_KEY (32 bytes, base64), ML_SERVICE_KEY
docker compose --profile app up -d --build
```

Open **http://localhost:8080**. Health: `http://localhost:8080/health/ready`.

### 15.2 Development (hot reload)

```bash
docker compose up -d                                    # PostgreSQL :5433 and ML service :8001
cd backend && dotnet run --project src/Prudence.Api     # API on :5080
cd web && npm install && npm run dev                    # Web on :5173 (proxies /api and /hubs)
```

In Development the API generates an ephemeral signing key, uses a development-only encryption key, and allows
connectors to reach `localhost` (so you can test a local MCP server).

### 15.3 Optional extras

```bash
ollama pull nomic-embed-text      # meaning-based memory search
ollama pull llama3.2              # investigation interpretation
docker compose --profile app --profile observability up -d   # adds Prometheus and Grafana
```

### 15.4 Stopping and resetting

```bash
docker compose --profile app down        # stop; data is kept
docker compose --profile app down -v     # stop AND delete all data (irreversible)
```

### 15.5 Useful URLs

| URL | What |
|---|---|
| `http://localhost:8080` | The application |
| `/health/live`, `/health/ready` | Liveness and readiness |
| `/openapi/v1.json` | Generated OpenAPI description (177 operations) |
| `/mcp` | MCP server (authenticated) |
| `/hubs/live` | SignalR hub |
| `http://127.0.0.1:3000` | Grafana (observability profile) |

---

## 16. Configuration

All settings are environment variables (`Section__Key`). The full table is in the [configuration reference](CONFIGURATION.md).
The most important ones:

| Setting | Purpose |
|---|---|
| `AUTH_SIGNING_KEY` → `Auth__SigningKey` | Signs access tokens (32+ chars). **Required in production.** |
| `SECRETS_ENCRYPTION_KEY` → `Secrets__EncryptionKeys__k1` | Encrypts connector credentials (exactly 32 bytes, base64). **Required. Back it up**: losing it makes stored credentials unreadable. |
| `ML_SERVICE_KEY` | Shared key between API and ML service; also signs models |
| `POSTGRES_PASSWORD`, `POSTGRES_PORT` | Database password and host port (default 5433) |
| `APP_PUBLIC_URL` | Public URL used in invitation links and the OAuth redirect |
| `AUTH_COOKIE_SECURE` | `true` behind HTTPS; `false` only for plain-http testing |
| `OLLAMA_BASE_URL`, `AGENTS_CHAT_MODEL`, `AGENTS_LLM_ENABLED` | Local AI |
| `GOOGLE_OAUTH_CLIENT_ID` / `_SECRET` | Enables Google Drive and Calendar |
| `Connectors__AllowPrivateNetworks`, `Connectors__AllowInsecureHttp` | Keep `false` in production |
| `Ingestion__*`, `Knowledge__*`, `Agents__*`, `Predictions__*`, `Decisions__*`, `Operations__*` | Worker switches, intervals and limits |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Send traces and metrics to an OpenTelemetry collector |

`.env` is git-ignored. `.env.example` holds placeholders only.

**Key rotation:** add a new key id (`Secrets__EncryptionKeys__k2`), make it active (`Secrets__ActiveKeyId=k2`), keep the
old one configured. Old credentials still decrypt and are re-encrypted on next use.

---

## 17. Testing

| Suite | Command | Count |
|---|---|---|
| Backend unit + integration | `cd backend && dotnet test` (needs Docker; stop any running dev API first) | 134 |
| ML service | `docker build --target test -t prudence-ml-test ml && docker run --rm prudence-ml-test` | 13 |
| Frontend unit | `cd web && npm test` | 19 |
| Type-check | `cd web && npm run typecheck` | strict |
| End-to-end (Playwright, desktop + mobile, axe) | `cd web && E2E_BASE_URL=http://localhost:8080 npm run test:e2e` | 21 + 3 dev-only |

Integration tests run against a **real PostgreSQL** in Testcontainers and **scripted fake provider APIs**, so they cover
the real SQL, tenant filters and connector code. Against the production container, run the browser suite a few spec
files at a time: the sign-in rate limit (20/min per IP) makes one big run flaky.

The [Milestones page](MILESTONES.md#detailed-test-coverage) lists exactly what each suite covers.

---

## 18. Operations and observability

| Signal | Where |
|---|---|
| Health | `/health/live` (process up), `/health/ready` (database reachable; *degraded* when a worker stalls) |
| Logs | Structured JSON on stdout with correlation ids (`docker compose logs api`) |
| Metrics | Prometheus format on internal port 9464 only (not published); ASP.NET, HTTP client, runtime and PRUDENCE counters (worker runs, sync jobs, records, provider writes, recommendations, alerts) |
| Traces | OpenTelemetry: incoming requests and outgoing calls to providers, Ollama and the ML service; exported over OTLP when configured |
| Dashboards | `--profile observability`: Prometheus with alert rules (`ops/prometheus`) and a provisioned Grafana dashboard (`ops/grafana`) |
| In-app | Administration → Platform: workers, queues, failures, alerts, API usage |

Metrics are attached by the connection's **local port**, so a forged `Host` header on the public port cannot reach
them.

---

## 19. Security model

| Threat | Defence |
|---|---|
| One organization seeing another's data | Global query filters, write guard, per-request membership check, "not found" for foreign ids, integration tests |
| Stolen session | 15-min in-memory access tokens; rotating HttpOnly refresh cookies with family-wide reuse detection |
| CSRF | SameSite=Strict cookies + required custom header |
| Brute-force sign-in | Lockout after 5 failures; per-IP rate limits |
| Privilege escalation | Permissions in code; grant only below your own role; last-owner protection |
| Leaked connector credentials | AES-256-GCM bound to organization + installation; never returned to the browser; key rotation |
| SSRF via user-supplied URLs | Connect-time IP checks after DNS resolution; no redirects; no plain http in production |
| Prompt injection from synced content | Content passed as quoted data; strict output schema; citation validation; model has no tools or permissions |
| Tampered ML models | HMAC-signed models; signature verified before deserialization |
| AI acting on its own | All writes require an approved plan version and `actions.execute`; every provider call logged |
| Duplicate writes on retry | Marker lookup before retry; client-chosen calendar ids |
| XSS / clickjacking | CSP `script-src 'self'`, no framing, provider content rendered as text, nosniff, COOP/CORP, HSTS over HTTPS |
| Oversized requests | 4 MB body limit, header size and timeout limits |
| Spreadsheet formula injection | CSV cells neutralized on export |
| Unaccountable changes | Append-only audit log with actor, IP and correlation id |

Before going live, follow the checklist in [DEPLOYMENT.md](DEPLOYMENT.md#10-go-live-readiness-checklist).

---

## 20. Design principles

1. **Preserve first, derive later.** Raw records are kept exactly; everything else can be re-derived from them
   without contacting a provider.
2. **Every claim has evidence.** Events, findings, recommendations and KPIs link to the records behind them.
3. **Honesty over polish.** Missing data shows as missing, never as zero or a guess. Every number is labelled
   *measured*, *estimated* or *interpreted*, with its source and age.
4. **Deterministic where it matters.** Rules, recommendations, permissions and approvals are code. AI only
   interprets, and is labelled as such.
5. **Humans approve every change.** PRUDENCE reads freely and writes only through approved, versioned plans.
6. **Work, not people.** No individual scoring, activity feeds or productivity metrics. Workforce views are aggregate.
7. **Idempotent everything.** Syncs, normalization, event detection, recommendations and provider writes can safely
   run again.
8. **Small footprint.** One process, one database, optional helpers; runs on a 16 GB laptop.

---

## 21. Known limitations

The complete list is in the [milestones page](MILESTONES.md#known-limitations-honest-list). The most important:

- No email delivery: invitation links are copied manually; notifications are in-app only.
- Organizations (including demo organizations) cannot be deleted yet.
- Everyone with `data.read` sees everything synchronized in their organization; per-resource permissions of the source
  apps are not mirrored yet.
- Predictions need about 30 finished items with known completion times.
- Simulations treat items as equal in size.
- Writes go to Jira Cloud, GitHub issues and Google Calendar only. Jira Data Center, GitHub Enterprise Server and stdio
  MCP servers are not supported.
- Webhooks are not received; changes arrive with the next sync.
- Sync scope limits: GitHub commits and Slack messages cover the last 90 days on the first run; Slack thread replies are
  not read; Drive stores metadata only; Notion top-level blocks only.
- Investigations run one at a time per server; a 3B model on a CPU takes minutes.
- The connectors were verified against scripted provider APIs and a real local MCP server, **not yet against live
  GitHub, Jira, Slack, Notion or Google accounts**.

---

## 22. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `docker` says it cannot find `dockerDesktopLinuxEngine` | Docker Desktop is not running. Start it. |
| API container exits mentioning `Secrets:EncryptionKeys` | `SECRETS_ENCRYPTION_KEY` missing, not base64, or not exactly 32 bytes |
| Signed out on every reload over plain http (not localhost) | Set `AUTH_COOKIE_SECURE=false` for testing; use `true` behind HTTPS |
| Predictions say "ML service unavailable" | `docker compose ps ml`; make sure `ML_SERVICE_KEY` matches for both services |
| Predictions say "not enough data" | Expected below 30 finished items; see [§14](#14-what-data-prudence-needs) |
| Memory search is keyword-only | Ollama not reachable or `nomic-embed-text` not pulled |
| Investigations take minutes | Normal for a 3B model on CPU; set `AGENTS_LLM_ENABLED=false` for measured findings only |
| Google Drive/Calendar show "Needs server setup" | Configure a Google OAuth client ([DEPLOYMENT.md §4](DEPLOYMENT.md#4-connector-credentials-and-oauth)) |
| Integration shows "needs attention" | The provider rejected the credentials; rotate them on the integration page |
| `dotnet test` fails with "file is locked" | Stop the running dev API first |
| Port 5433 in use | Set `POSTGRES_PORT` in `.env` |
| Nothing appears after a sync | Check the sync's run history, then Data Explorer; press **Run rules now** in Intelligence |

---

## 23. Glossary

| Term | Meaning |
|---|---|
| **Organization** | A tenant. All business data belongs to exactly one. |
| **Integration / installation** | A connected application inside an organization, with its encrypted credentials. |
| **Connector** | The code (or JSON definition) that knows how to talk to one kind of application. |
| **Manifest** | A connector's self-description: auth fields, resources, permissions, limitations. |
| **Resource** | Something a connector can read: a Jira project, a GitHub repository, a Slack channel. |
| **Raw record** | One provider object stored exactly as received, with provenance and versions. |
| **Normalizer** | A pure function turning a raw record into entities, relationships, timeline events and passages. |
| **Entity** | A node in the knowledge graph: person, team, project, work item, pull request, document… |
| **Relationship** | A typed, time-bounded link between entities, owned by the record that asserted it. |
| **Stub** | An entity mentioned by a record but not yet read itself ("mentioned only"). |
| **Passage** | A chunk of text in organizational memory, cited down to its record version. |
| **Event** | A scored, evidence-backed detection by a rule (for example, blocked work). |
| **Correlation key** | The identity of an event (`rule:subject`) that prevents duplicates. |
| **Investigation** | A fixed sequence of agents gathering evidence and producing cited findings. |
| **Finding** | A statement in an investigation, labelled measured, estimated or interpretation, citing evidence (E1…). |
| **Baseline** | The simple predictor a model must beat to be used (median or historical rate). |
| **Measured history** | The fallback estimate from comparable finished items when no model is trained. |
| **Scenario** | One alternative in a simulation (capacity, scope, unblock, delay…). |
| **Recommendation** | A proposed response to a problem, with evidence, alternatives and an expected outcome. |
| **Action plan** | A versioned set of tasks drafted from an accepted recommendation; needs approval to execute. |
| **Marker** | A unique label on every created task that prevents duplicates on retry. |
| **Sandbox** | The in-process fake Jira/GitHub/Calendar that receives the demo's writes. |
| **MCP** | Model Context Protocol: PRUDENCE connects to MCP servers and exposes its own read-only tools at `/mcp`. |
