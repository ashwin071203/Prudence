# Configuration reference

Every setting is an environment variable in `Section__Key` form (in `docker-compose.yml`, many are mapped from shorter names in `.env`). For an overview of the important ones, see the [Handbook](HANDBOOK.md#16-configuration).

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
| `Airbyte__DockerEnabled` | Let the API start Airbyte source containers. Needs the Docker CLI and access to a Docker daemon — read the [security note](DEPLOYMENT.md#5-airbyte-runner-optional) first. | Development: `true`; otherwise `false` |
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
