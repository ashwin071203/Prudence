# Setup guide (local machine)

This guide sets up PRUDENCE on one computer. It was written and tested on **Windows 11 with 16 GB RAM and no GPU**. The same steps work on macOS and Linux; use `cp` instead of `Copy-Item`.

## 1. Install the prerequisites

| Tool | Version | Needed for |
|---|---|---|
| Docker Desktop | current | PostgreSQL, the ML service and the production-mode container (always needed) |
| .NET SDK | 10 | Backend development and tests only |
| Node.js | 22+ (24 recommended) | Frontend development and the browser tests only |
| Ollama | current | Optional. Meaning-based memory search and AI interpretation in investigations |

In Docker Desktop → *Settings → Resources*, give the Docker VM **at least 6 GB** of memory. The stack's limits are PostgreSQL 1 GB, the API 1 GB and the ML service 1 GB. Ollama runs best on the host, outside Docker.

## 2. Configure secrets

```powershell
Copy-Item .env.example .env
# Generate the two keys and paste them into .env:
[Convert]::ToBase64String((1..48 | % { Get-Random -Max 256 }))   # AUTH_SIGNING_KEY
[Convert]::ToBase64String((1..32 | % { Get-Random -Max 256 }))   # SECRETS_ENCRYPTION_KEY (exactly 32 bytes)
```

Also set `ML_SERVICE_KEY` to a long random value. `.env` is git-ignored, so never commit it. Keep a copy of `SECRETS_ENCRYPTION_KEY`: without it, the stored connector credentials cannot be read.

## 3. Run in production mode (to verify)

```powershell
docker compose --profile app up -d --build
```

The first build takes about 5–10 minutes. Then open **http://localhost:8080**. Migrations apply automatically. Check **http://localhost:8080/health/ready**.

## 4. Optional: the local AI models

```powershell
ollama pull nomic-embed-text     # 274 MB, embeddings for memory search
ollama pull llama3.2             # 2 GB, interpretation in investigations (about 4 GB RAM while loaded)
```

The container reaches the host's Ollama at `http://host.docker.internal:11434`. Without Ollama, PRUDENCE still works: memory search is keyword-only and investigations report measured findings only, and both say so.

**Memory budget on 16 GB:** Windows plus a browser (about 5 GB), Docker (about 3 GB in use) and Ollama with `llama3.2` loaded (about 4 GB) fit. Skip the `observability` profile and close other heavy applications while investigations run. Ollama unloads the model after 5 idle minutes.

## 5. Development mode (hot reload)

```powershell
docker compose up -d                                        # PostgreSQL on localhost:5433 and the ML service on localhost:8001
cd backend; dotnet run --project src/Prudence.Api          # API on http://localhost:5080
cd web; npm install; npm run dev                            # web on http://localhost:5173
```

## 6. Run the tests

```powershell
cd backend; dotnet test                                     # needs Docker (Testcontainers). Stop a running dev API first: it locks the build output.
cd web; npm test; npm run typecheck
cd web; npx playwright install chromium; $env:E2E_BASE_URL="http://localhost:8080"; npm run test:e2e
docker build --target test -t prudence-ml-test ml; docker run --rm prudence-ml-test
```

The sign-in rate limit is 20 per minute per IP address. Against the production container, run the browser suite a few spec files at a time, with a minute between runs, for example `npx playwright test e2e/demo.spec.ts`.

## 7. First steps

1. **Create organization**. You become its Owner.
2. Try the **Shopping App demo** first ([DEMO.md](DEMO.md)). It runs in a separate, clearly labelled organization.
3. Back in your organization, connect a real application from the **Marketplace** ([USER_GUIDE.md](USER_GUIDE.md#connecting-applications)).

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The API container exits at start with `Secrets:EncryptionKeys…` in its log | `SECRETS_ENCRYPTION_KEY` is missing, not base64, or not exactly 32 bytes. |
| You are signed out on every reload when using plain http (not localhost) | Set `AUTH_COOKIE_SECURE=false` for plain-http testing only. Use `true` behind HTTPS. |
| *Predictions* says "ML service unavailable" | `docker compose ps ml`. Also check that `ML_SERVICE_KEY` is the same for both services. |
| Investigations take minutes | Normal for a 3B model on a CPU. Set `AGENTS_LLM_ENABLED=false` for measured findings only. |
| `dotnet test` fails with "file is locked" | A dev API is running. Stop it first. |
| Port 5433 already in use | Set `POSTGRES_PORT` in `.env`. |
| Google Drive/Calendar show "Needs server setup" | Configure a Google OAuth client ([DEPLOYMENT.md §4](DEPLOYMENT.md#4-connector-credentials-and-oauth)). |
