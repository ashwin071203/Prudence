# Deploying PRUDENCE

PRUDENCE ships as **one container image** (API + built web app) plus **PostgreSQL with pgvector**.
Verify locally first, then promote the same image to a host.

## 1. Verify locally (production mode)

```bash
cp .env.example .env            # set AUTH_SIGNING_KEY (48 random bytes) and SECRETS_ENCRYPTION_KEY (32 random bytes), base64
docker compose --profile app up -d --build
open http://localhost:8080
```

Optional: run the browser suite against it — `cd web && E2E_BASE_URL=http://localhost:8080 npm run test:e2e`.

## 2. Production checklist

| Item | Why |
|---|---|
| HTTPS in front of the container (platform TLS or a reverse proxy) | Refresh cookies are `Secure`; set `Auth__CookieSecure=true` (the default). |
| `Auth__SigningKey` from the host's secret store, ≥32 chars | Signs access tokens. Rotating it signs everyone out of their current access token; refresh cookies re-issue transparently. |
| `Secrets__EncryptionKeys__k1` + `Secrets__ActiveKeyId` from the secret store | Encrypts connector credentials at rest. Required; see section 4. |
| `ConnectionStrings__Prudence` to a managed or self-hosted PostgreSQL **with the `vector` extension available** | The initial migration runs `CREATE EXTENSION vector` and `pg_trgm`. |
| `App__PublicUrl=https://your-domain` | Used in invitation links. |
| `Database__MigrateOnStartup=true` for single-instance deploys | For multiple instances, run migrations as a release step instead. |
| Backups for PostgreSQL | The only stateful component. |
| Health checks → `/health/ready`; liveness → `/health/live` | Readiness includes the database. |
| `Observability__MetricsPort` (e.g. 9464) on a port that is **not** published; scrape it from inside the network | Metrics are served only on that port (checked by the socket, not the Host header) and contain no tenant data. Optional: `OTEL_EXPORTER_OTLP_ENDPOINT` for an OpenTelemetry collector. |
| Serve over HTTPS | Responses then carry HSTS; CSP, COOP/CORP, nosniff and frame denial are always sent. |
| Watch Administration → Platform, or the Prometheus alert rules in `ops/prometheus/alerts.yml` | Operational alerts (failing syncs, stalled workers, failed writes) also notify administrators in-app. |
| Forwarded headers | The app trusts `X-Forwarded-For/Proto` from the proxy in front of it; do not expose the container directly. |

Environment variables use the `Section__Key` form, e.g. `Auth__SigningKey`.

## 3. Hosting options (all work with the same image)

- **A single VM** (e.g. any Linux host with Docker): copy `docker-compose.yml`, put Caddy or Nginx in front for TLS.
  Simplest and cheapest; PostgreSQL runs alongside with a mounted volume.
- **Container platforms** (Render, Railway, Fly.io, Azure Container Apps, Google Cloud Run, AWS App Runner):
  deploy the image, attach a PostgreSQL instance that supports pgvector, set the variables above.
  SignalR uses WebSockets — enable them where the platform requires it. With more than one instance,
  sticky sessions or a SignalR backplane are needed (not required for a single instance).

Note: the web app and API are served from the same origin, so no CORS configuration is needed. If you ever host
the web app separately, set `Cors__Origins__0=https://web-origin` and keep cookies on the API's domain.

## 4. Connector credentials and OAuth

- `SECRETS_ENCRYPTION_KEY` (compose) / `Secrets__EncryptionKeys__k1` + `Secrets__ActiveKeyId=k1`: 32 random bytes, base64
  (`openssl rand -base64 32`). The API refuses to start without it. Store it in the host's secret manager and back it up
  with the database — without it, stored connector credentials cannot be decrypted. To rotate, add `k2`, set
  `Secrets__ActiveKeyId=k2`, keep `k1` until every integration has been used once (re-encrypted), then remove it.
- Google Drive/Calendar: create an OAuth client (Web application) in Google Cloud Console, enable the Drive and
  Calendar APIs, add the redirect URI `https://your-domain/api/integrations/oauth/callback`, then set
  `Connectors__OAuth__google__ClientId` and `...__ClientSecret`. Until Google verifies the app, only listed test users can consent.
  Booking action-plan events needs the additional scope `https://www.googleapis.com/auth/calendar.events`; add it to the
  OAuth consent screen. PRUDENCE asks for it separately ("Grant scheduling access"), so a read-only connection keeps working without it.
- Write access for action plans (Milestone 7): the Jira account needs *Create issues* (and *Assign issues* to assign) in
  the target projects; GitHub tokens need *Issues: write* (fine-grained) or `repo` (classic). Without these, execution fails
  with the provider's message on each task and nothing else is affected. Only an approved plan is ever executed.
- Keep `Connectors__AllowPrivateNetworks` and `Connectors__AllowInsecureHttp` at their production default (`false`).
  Enable them only for a trusted self-hosted network where connectors must reach internal services.
- Outbound HTTPS from the container to provider APIs must be allowed (api.github.com, *.atlassian.net, slack.com,
  api.notion.com, *.googleapis.com, accounts.google.com, and any MCP/custom endpoints you configure).

## 5. Airbyte runner (optional)

PRUDENCE's built-in connectors and the sync worker need nothing extra. The **Airbyte source (Docker)** connector,
which runs `airbyte/source-*` images, is **off by default** and shows *Needs server setup* until you enable it.

**Security first.** To start containers, the API needs the Docker CLI and access to a Docker daemon. Access to the
Docker socket is equivalent to root on that host. Enable it only on a host you dedicate to PRUDENCE, or point the
API at a separate, isolated Docker host (for example `DOCKER_HOST=tcp://…` with TLS) used only for source containers.
Each source container runs with memory/CPU limits, `--cap-drop ALL` and `no-new-privileges`, and is removed after
every operation. Its configuration is copied in, never passed on the command line.

Settings:

| Variable | Recommended |
|---|---|
| `Airbyte__DockerEnabled=true` | Only after reading the note above |
| `Airbyte__AllowedImages__0=airbyte/source-postgres`, `__1=…` | Pin the sources your organization approved. Empty allows any `airbyte/source-*` image. |
| `Airbyte__Memory=1g`, `Airbyte__Cpus=1` | Raise for heavy sources. Each running sync uses one container. |
| `Airbyte__Network=<network>` | Optional. Use a network that reaches only the systems the sources must read. |
| `Airbyte__DockerPath=docker` | Path to the Docker CLI inside the API container |

The published image does **not** include the Docker CLI. To use the runner from the container, extend the image
(install `docker-ce-cli`) and mount the socket (`/var/run/docker.sock`) or set `DOCKER_HOST`. Users must pin an exact
tag (`latest` is refused). Airbyte connectors carry their own licences (MIT or Elastic License 2.0). Check the licence
of each image you allow.

Sync capacity: `Ingestion__WorkerConcurrency` (default 2) jobs run at once, at most one per integration.
`Ingestion__MaxRecordsPerJob` (default 50,000) ends a large run as *partial*; the next run continues from the checkpoint.
With several API instances, either keep the worker on all of them (claims are safe) or set
`Ingestion__WorkerEnabled=false` on the ones that should only serve requests. Raw records are stored in PostgreSQL:
size your disk and backups for the volume you sync.

## 6. Ollama, embeddings and future services

Memory search uses Ollama for embeddings when it is reachable. Pull the embedding model once (274 MB, CPU is fine):

```bash
ollama pull nomic-embed-text          # on the host, or: docker compose --profile ai exec ollama ollama pull nomic-embed-text
```

Set `Ollama__BaseUrl` (compose: `OLLAMA_BASE_URL`, default `http://host.docker.internal:11434`). Without Ollama, or
with `Memory__EmbeddingsEnabled=false`, search is keyword-only and the Memory page says so; passages embed automatically
once Ollama becomes available. The model must output 768 dimensions. Normalization runs in the API process
(`Knowledge__WorkerEnabled`); when you scale out, any number of instances may run it — an advisory lock per organization
prevents overlap.

Investigations use a chat model for interpretation (2 GB, CPU is fine; ~4 GB RAM while loaded):

```bash
ollama pull llama3.2                  # default (Agents__ChatModel); qwen2.5:3b works too
```

Only one model call runs at a time per instance, with `keep_alive` 5 minutes so the model unloads when idle — on a
16 GB machine this leaves room for PostgreSQL, the API and the embedding model. Expect one to several minutes per
interpretation on a CPU. Set `Agents__LlmEnabled=false` to run investigations without a model (measured findings
only). Event detection and investigations run in the API process (`Agents__WorkerEnabled`); with several instances,
event passes are serialized per organization by an advisory lock and investigations are claimed with
`SKIP LOCKED`, so any number may run it.

**MCP endpoint.** `POST /mcp` exposes the read-only agent tools to MCP clients (for example an IDE assistant). Clients
authenticate with a PRUDENCE access token (`Authorization: Bearer …`) and see only that user's organization; calls are
audited. Behind a reverse proxy, no extra configuration is needed (plain JSON responses, no SSE).

## 7. ML service (predictions)

Predictions are trained by a small Python service (`ml/`, ~300 MB image, 1 GB memory limit, CPU only). Compose
builds and starts it with the stack and binds it to `127.0.0.1:${ML_PORT:-8001}` for local development; in production
keep it on the internal network only.

| Variable | Where | Notes |
|---|---|---|
| `ML_SERVICE_KEY` | `.env` → both `ml` and `api` | Shared key (≥16 chars). Signs stored models; **set your own** — changing it invalidates existing models, which are retrained on the next run. |
| `Ml__BaseUrl` | API | `http://ml:8000` in compose. Empty disables training; estimates fall back to measured history. |
| `Predictions__WorkerEnabled` | API | With several instances, runs are serialized per organization by an advisory lock, so any number may run it. |

Run the service's own tests: `docker build --target test -t prudence-ml-test ml && docker run --rm prudence-ml-test`.
The API's contract test runs against a live service with
`PRUDENCE_ML_URL=http://localhost:8001 PRUDENCE_ML_KEY=<key> dotnet test --filter MlServiceContract`.

If the service is down, existing estimates stay visible, new ones use measured history, and the Predictions page shows
the outage.

## 8. Monitoring (optional)

The API serves Prometheus metrics on an internal port (`Observability__MetricsPort`, 9464 in compose) that is not
published. To run Prometheus and Grafana next to it on one machine:

```bash
# set GRAFANA_ADMIN_PASSWORD in .env first
docker compose --profile app --profile observability up -d
```

- Prometheus: http://127.0.0.1:9090 — scrapes `api:9464`, evaluates `ops/prometheus/alerts.yml` (API down, 5xx rate,
  worker errors, repeated sync failures, failed provider writes). Add Alertmanager to deliver them.
- Grafana: http://127.0.0.1:3000 — the *PRUDENCE — platform overview* dashboard is provisioned (requests, latency,
  workers, syncs, provider writes, alerts, memory).
- Both bind to localhost only and add about 1 GB of memory limits in total; skip the profile on a 16 GB machine
  that also runs Ollama if memory is tight. The in-app Operations view works without them.
- To send traces to a collector instead (Jaeger, Tempo, an APM vendor), set `OTEL_EXPORTER_OTLP_ENDPOINT`.

Licences: Prometheus is Apache-2.0; Grafana OSS is AGPL-3.0 and is used unmodified as a separate service.

## 9. Integrations: what each needs before it works live

Nothing below was exercised against live accounts while PRUDENCE was being built. Each connector was tested against scripted provider APIs, and the MCP connector was also tested against a real local MCP server. Connect your own accounts to verify.

| Integration | Server setup | Per organization | Writes (approved plans only) |
|---|---|---|---|
| GitHub | none | Token: fine-grained (Metadata, Issues, Pull requests: read) or classic `repo` | Issues: write |
| Jira Cloud | none | Site URL, email and API token | *Create issues*, and *Assign issues* to assign |
| Slack | none | Bot token (`channels:read`, `channels:history`, `groups:read`, `groups:history`, `users:read`; optional `users:read.email`); invite the bot to each channel | none |
| Notion | none | Internal integration secret; share each page or database with it | none |
| **Google Drive** | **OAuth client required**: `Connectors__OAuth__google__ClientId/ClientSecret`, Drive API enabled, redirect URI `https://your-domain/api/integrations/oauth/callback` | Sign in with Google | none |
| **Google Calendar** | **Same OAuth client**, with the Calendar API enabled and the `calendar.events` scope added to the consent screen for booking | Sign in with Google, then *Grant scheduling access* to book | Events |
| MCP server | `Connectors__AllowPrivateNetworks=true` only if the server is on your private network | URL and optional token | none |
| Custom (declarative) | none | As declared by the spec | none |
| Airbyte sources | `Airbyte__DockerEnabled=true` and Docker access (see §5) | The source's JSON config | none |

Until the Google OAuth client is configured, Google Drive and Calendar show **Needs server setup** and cannot be installed. Unverified Google apps accept only the test users you list in Google Cloud Console. Publishing the app for everyone requires Google's verification, and restricted scopes may require a security assessment.

Not provided: email delivery (invitations are copy-a-link), Jira Data Center/Server, GitHub Enterprise Server, stdio MCP servers, webhooks.

## 10. Go-live readiness checklist

Work through this list on the target host before announcing the URL.

- [ ] `docker compose --profile app up -d --build` passes locally, and the full test suites pass (backend, web unit, E2E against the container, ML).
- [ ] Secrets come from the host's secret store and are **not** the `.env.example` placeholders: `Auth__SigningKey`, `Secrets__EncryptionKeys__k1`, `Ml__ServiceKey`/`ML_SERVICE_KEY`, the PostgreSQL password and the Grafana password if used.
- [ ] `SECRETS_ENCRYPTION_KEY` is backed up separately from the database.
- [ ] HTTPS is terminated in front of the container, and `Auth__CookieSecure=true`. `App__PublicUrl` is the public `https://` URL.
- [ ] PostgreSQL has the `vector` and `pg_trgm` extensions available, automated backups, and a tested restore.
- [ ] Only the web port is published. PostgreSQL, the ML service (8000) and metrics (9464) stay on the internal network.
- [ ] `Connectors__AllowPrivateNetworks=false` and `Connectors__AllowInsecureHttp=false` (the production defaults).
- [ ] The Google OAuth client is created with the production redirect URI, if Google is needed (see §9).
- [ ] Ollama is reachable if AI interpretation is wanted. Otherwise set `Agents__LlmEnabled=false`, and investigations will report measured findings only.
- [ ] Health checks point at `/health/ready` and `/health/live`.
- [ ] Someone watches **Administration → Platform**, or Prometheus alerts are delivered (§8).
- [ ] The demo stays enabled (it is isolated and labelled). Tell users that each account can create one demo organization and that demo organizations cannot be deleted yet.
- [ ] The first Owner account is created, and a second Owner or Admin exists so the organization is not locked to one person.
- [ ] Licences reviewed: all bundled code is under permissive licences (MIT, Apache-2.0, BSD, OFL fonts). Grafana OSS (AGPL-3.0) is optional and runs unmodified as a separate service. Airbyte images carry their own licences.
