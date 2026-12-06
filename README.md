# PRUDENCE

**An AI-assisted command center that helps teams spot problems early, understand why they happen, and fix them, with a
human approving every change.**

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4) ![React 19](https://img.shields.io/badge/React-19-61DAFB)
![TypeScript](https://img.shields.io/badge/TypeScript-strict-3178C6) ![PostgreSQL 17](https://img.shields.io/badge/PostgreSQL-17%20%2B%20pgvector-4169E1)
![Python](https://img.shields.io/badge/Python-scikit--learn-F7931E) ![Local AI](https://img.shields.io/badge/AI-Ollama%20(local)-000000)
![Tests](https://img.shields.io/badge/tests-190%2B%20automated-2E7D32)

> **Status:** feature-complete across all 9 planned milestones and runs locally with one command. Not yet deployed to a
> public server.

---

# Part 1 — For everyone

## The problem

A company's work is spread across many tools. Tasks live in **Jira**, code in **GitHub**, conversations in **Slack**,
documents in **Notion** and **Google Drive**, meetings in **Google Calendar**. Each tool shows its own small piece. Nobody
sees the whole picture, so problems are found late:

- a task is stuck because it is waiting on another task that is also late,
- an important item has nobody responsible for it,
- code has been waiting weeks for someone to review it,
- a deadline is going to be missed, and nobody knows until it is.

## What PRUDENCE does

PRUDENCE connects to those tools and acts like an experienced project lead who reads everything, all the time:

| | What it does | In everyday terms |
|---|---|---|
| 🔌 | **Connects** | Links to Jira, GitHub, Slack, Notion and Google with a token or a sign-in |
| 🗂️ | **Remembers** | Keeps an exact copy of what it reads, and lets you search all of it in one place |
| 🕸️ | **Understands** | Draws a map of who works on what, what depends on what, and what was said about it |
| 🚨 | **Notices** | Flags problems such as blocked work, missed deadlines, items with no owner, or slow reviews |
| 🔍 | **Explains** | Investigates *why* a problem is happening and shows the evidence behind every statement |
| 📈 | **Predicts** | Estimates when work will finish and how likely it is to be late, learned from your own history |
| 🧪 | **Tests ideas** | "What if we add a person?" "What if we cut this feature?" Compares options before you choose |
| ✅ | **Recommends and acts** | Suggests what to do. **Only after a manager approves**, it creates the tasks and books the meetings |
| 📊 | **Measures** | Checks whether the fix worked and tracks team-level results over time |

### Three promises

1. **It never changes anything without a person's approval.** Reading is automatic; creating tasks or booking meetings
   needs a manager to approve a specific plan.
2. **It never makes numbers up.** If there is not enough data, it says so. Every number shows where it came from.
3. **It never rates or watches individual employees.** It looks at the work, not the people.

## A short story

> *A shopping app team is preparing a big release.*
>
> PRUDENCE notices that the **payment feature is stuck**, because it is waiting for test credentials from a payment
> partner that are already overdue. It also sees that a **saved-cards feature depends on the payment feature**, and is
> due before the release review.
>
> It investigates and shows the evidence: the overdue task in Jira, a Slack conversation about the missing
> credentials, and a requirements document describing the dependency. Its models estimate the risk to the deadline. It
> recommends a plan to unblock the work.
>
> A manager reviews the plan, adjusts an owner, and approves it. PRUDENCE creates the tasks in Jira and books a working
> session in the calendar. It then keeps checking. When the tasks are done, it confirms the problem is solved.

You can watch this exact story happen in the app's built-in **demo** (see below).

---

## How to use the app

### Step 1: Start it

You need **Docker Desktop** installed and running. Then, in the project folder:

```bash
cp .env.example .env        # then fill in the three secret keys (see docs/SETUP.md)
docker compose --profile app up -d --build
```

The first start takes about 5–10 minutes. Then open **http://localhost:8080** in your browser.

### Step 2: Create your organization

Click **Create organization** and enter your name, email and a password. You become the **Owner**. A short four-step
setup follows: your organization's details, what you care about, colleagues to invite, and which tools you use.

### Step 3: Try the demo first (recommended)

Go to **Overview → Explore the demo**. PRUDENCE creates a separate, clearly labelled practice organization called
*Brightcart* with made-up data, and runs everything on it. In about 3–4 minutes every page is filled in. Nothing in the
demo can reach a real tool. Full walkthrough: [docs/DEMO.md](docs/DEMO.md).

### Step 4: Connect your own tools

Go to **Marketplace**, pick a tool, and follow the steps on its page. Most tools only need a token that you create in
that tool's settings; the page tells you exactly where and which permissions to give. Then on the integration page:

**Test connection** → **Discover resources** → tick the projects or channels to read → **Sync now**.

> **Tip:** Jira matters most. Connect a project with a few months of real history. Predictions start once about 30
> tasks have been finished.

### Step 5: Find your way around

| Menu | What you'll find |
|---|---|
| **Overview** | The headline numbers, a setup checklist and recent activity |
| **Intelligence** | Problems PRUDENCE has spotted, how serious each is, and why |
| **Investigations** | Ask a question ("Why is the payment feature late?") and get an answer with evidence |
| **Agents** | The AI helpers and a record of everything they did |
| **Organization Map** | An interactive map of people, projects, tasks and how they connect |
| **Memory** | Search everything ever written in your tools, with links back to the source |
| **Predictions** | When work will likely finish, and which items are at risk of being late |
| **Simulations** | Compare "what if" options side by side |
| **Decisions** | Recommendations to accept, change, reject or postpone |
| **Action Center** | Plans: approve them, run them, and follow their progress |
| **Calendar** | Meetings and focus time booked by approved plans |
| **Analytics** | Team-level trends; click any week to see the items behind the number |
| **Data Explorer** | Exactly what was read from each tool |
| **Integrations / Marketplace** | Connected tools and tools you can connect |
| **Administration** | Members, roles, teams, invitations, the full activity log, system health |

### Who can do what

| Role | Can |
|---|---|
| **Viewer** | See everything |
| **Analyst** | Also run investigations and simulations |
| **Manager** | Also invite people, **approve and run plans**, correct the map |
| **Admin / Owner** | Also manage the organization, members, connected tools and AI settings |

More detail: [User guide](docs/USER_GUIDE.md).

---

# Part 2 — Technical overview

PRUDENCE is a full-stack, multi-tenant SaaS-style platform built end to end. It covers data
integration, a temporal knowledge graph, retrieval-augmented AI agents, validated machine learning, Monte Carlo
simulation, an approval workflow with idempotent writes to external systems, observability and security hardening.

### At a glance

| | |
|---|---|
| **Scale** | ~40,000 lines of code: ~23k C#, ~13k TypeScript, Python ML service, 49 database tables, 177 API operations |
| **Backend** | .NET 10 / ASP.NET Core minimal APIs, EF Core, SignalR, OpenTelemetry |
| **Frontend** | React 19, TypeScript (strict), Vite, TanStack Query, Zustand, React Hook Form + Zod, Radix UI, React Flow, Three.js |
| **Data** | PostgreSQL 17 with pgvector (HNSW semantic search) and pg_trgm, JSONB, generated tsvector columns |
| **AI / ML** | Ollama (local LLM + embeddings), Python FastAPI + scikit-learn service, MCP (client and server) |
| **Integrations** | GitHub, Jira Cloud, Slack, Notion, Google Drive and Calendar (OAuth + PKCE), MCP servers, declarative REST/GraphQL connectors, Airbyte containers |
| **Testing** | 134 backend tests (xUnit + Testcontainers on real PostgreSQL), 13 ML, 19 frontend unit, 24 Playwright E2E journeys with axe accessibility checks |
| **Ops** | Single Docker image, Docker Compose, Prometheus + Grafana, structured JSON logs, health checks |

### Architecture

A **modular monolith**: one ASP.NET Core process serves the API, the React app, a real-time hub, an MCP server and
eight background workers, over one PostgreSQL database. A small Python service trains models; Ollama runs the language
model locally. This keeps the full stack runnable on a 16 GB laptop, with clean seams to split services out later.

```mermaid
flowchart LR
  SPA["React SPA"] -- "HTTPS /api · WebSocket" --> API
  subgraph API["ASP.NET Core 10 (one process)"]
    E["REST API · SignalR · MCP server"]
    W["Workers: sync → knowledge → events/agents →<br/>predictions → decisions → operations"]
    C["Connector SDK · SSRF guard"]
  end
  API --> PG[("PostgreSQL 17<br/>pgvector · pg_trgm")]
  W --> ML["ML service<br/>FastAPI · scikit-learn"]
  W --> OL["Ollama<br/>local LLM + embeddings"]
  C --> EXT["Jira · GitHub · Slack ·<br/>Notion · Google · MCP"]
```

**Data pipeline:** sync → preserve raw records (versioned) → normalize into a temporal knowledge graph and vector memory
→ deterministic event rules → evidence-citing agent investigations → ML predictions and simulations → deduplicated
recommendations → versioned, approved action plans → idempotent execution in Jira/GitHub/Calendar → monitoring and
outcome evaluation that feeds back into recommendations.

### Engineering highlights

**Multi-tenancy and security**
- Tenant isolation in depth: EF Core global query filters on every tenant entity, a `SaveChanges` guard that refuses
  cross-tenant writes, and membership re-validated against the database on every request.
- JWT access tokens held in memory only; rotating HttpOnly refresh cookies with **family-wide reuse (theft) detection**.
- Role-based access control with 18 permissions, enforced server-side, with privilege-escalation guards.
- Connector credentials encrypted with **AES-256-GCM**, bound to organization and installation via associated data,
  with key rotation.
- **SSRF protection** at socket-connect time (after DNS resolution, defeating DNS rebinding) for user-supplied URLs.
- CSP, HSTS, COOP/CORP, rate limiting, request limits, CSV formula-injection protection, append-only audit log.

**Data engineering**
- Airbyte-style streaming protocol with **checkpoints committed in the same transaction as their records** (crash-safe
  resume, no gaps).
- Raw provider data preserved verbatim with SHA-256 content hashing, full version history and soft deletion.
- Distributed-safe job claiming with `FOR UPDATE SKIP LOCKED`, per-organization advisory locks, and database-enforced
  invariants via partial unique indexes.

**Knowledge graph and retrieval**
- **Temporal knowledge graph**: every relationship has a validity period and is owned by the record that asserted it,
  so the graph can be fully re-derived from preserved data.
- Conservative identity resolution (exact ids and emails only; fuzzy matches become human-reviewed suggestions).
- **Hybrid search**: PostgreSQL full-text plus pgvector cosine similarity, fused with reciprocal rank fusion and recency
  weighting, with citations down to the exact record version.

**AI agents with guardrails**
- Twelve specialized agents with fixed, read-only tool sets, budgets and timeouts; complete run traces stored.
- Retrieved content passed as quoted data (prompt-injection resistant); LLM output constrained by JSON schema.
- **Citation validation**: invented evidence ids are removed, uncited claims capped at 30% confidence, all AI confidence
  capped at 85%. Graceful fallback to measured findings when no model is available.
- Exposes its tools to external AI assistants as an **MCP server**, with per-user auth and auditing.

**Machine learning done honestly**
- Feature engineering **without look-ahead** (features computed as of each item's creation date).
- Time-ordered cross-validation; a model is used only if it beats a naive baseline by a set margin.
- Split-conformal prediction intervals with measured coverage; Brier score and calibration for risk.
- Every prediction is stored and later scored against the real outcome.
- Models are **HMAC-signed**; unsigned or tampered models are never deserialized.
- **Monte Carlo simulation** (2,000 replays, common random numbers) of delivery under alternative plans.

**Safe automation**
- Plans are versioned; any edit withdraws approval; execution requires the approved version and a separate permission.
- **Idempotent external writes**: every created task carries a unique marker that is looked up before any retry, so a
  lost response never creates a duplicate.
- Closed-loop monitoring reads task status back from the source and raises recovery recommendations when plans drift.

**Product quality**
- WCAG 2 AA accessibility verified by automated axe checks; responsive down to phone width.
- A fully working **demo mode** that runs the real pipeline and real connector code against an in-process sandbox.
- Generated OpenAPI description; structured logs, OpenTelemetry traces and metrics, Prometheus alerts, Grafana dashboard.

### Project structure

```
backend/
  src/Prudence.Domain          Entities, roles and permissions (no framework dependencies)
  src/Prudence.Infrastructure  EF Core + PostgreSQL, tenant filters and write guard, encryption, audit, migrations
  src/Prudence.Connectors      Connector SDK, built-in connectors, normalizers, writers, SSRF guard
  src/Prudence.Api             Endpoints, background workers, agents, predictions, decisions, SignalR, MCP
  tests/Prudence.Tests         xUnit unit and Testcontainers integration tests
web/                           React app (landing, auth, app pages, components, design tokens) and Playwright E2E
ml/                            Python FastAPI + scikit-learn prediction service
ops/                           Prometheus and Grafana configuration
docs/                          Handbook and guides
```

### Run it as a developer

```bash
docker compose up -d                                    # PostgreSQL :5433 and ML service :8001
cd backend && dotnet run --project src/Prudence.Api     # API on :5080
cd web && npm install && npm run dev                    # Web on :5173 (hot reload)
```

Optional local AI: `ollama pull nomic-embed-text` and `ollama pull llama3.2`. Without them the app still works and says
which features are reduced.

### Tests

```bash
cd backend && dotnet test                     # 134 tests, real PostgreSQL via Testcontainers (needs Docker)
cd web && npm test && npm run typecheck       # 19 unit tests + strict type-check
cd web && E2E_BASE_URL=http://localhost:8080 npm run test:e2e    # Playwright journeys (desktop + mobile)
docker build --target test -t prudence-ml-test ml && docker run --rm prudence-ml-test   # 13 ML tests
```

---

## Documentation

| Document | For |
|---|---|
| [**Handbook**](docs/HANDBOOK.md) | **Start here:** the complete explanation of the architecture and every module |
| [Setup](docs/SETUP.md) | Installing and running locally, troubleshooting |
| [User guide](docs/USER_GUIDE.md) | Using the app |
| [Demo walkthrough](docs/DEMO.md) | The Shopping App story, step by step |
| [Architecture](docs/ARCHITECTURE.md) | Internal design in depth, with diagrams |
| [API](docs/API.md) | HTTP API, authentication, real-time and MCP |
| [Connector guide](docs/CONNECTOR_GUIDE.md) | Building new integrations |
| [Configuration](docs/CONFIGURATION.md) | Every setting |
| [Deployment](docs/DEPLOYMENT.md) | Production setup and go-live checklist |
| [Milestones](docs/MILESTONES.md) | What each milestone delivered, detailed test coverage, known limitations |

## Current limitations

Email is not sent yet (invitation links are copied by hand), organizations cannot be deleted yet, and the connectors
have been tested against simulated versions of each service and a real local MCP server, but not yet against live
company accounts. The full, honest list is in [docs/MILESTONES.md](docs/MILESTONES.md#known-limitations-honest-list).
