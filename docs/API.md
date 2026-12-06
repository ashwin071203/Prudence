# API reference

The web app uses the same HTTP API that is documented here. The machine-readable description is generated from the endpoints themselves and served by every instance:

```
GET /openapi/v1.json
```

Load that file into any OpenAPI tool (Swagger UI, Postman, Insomnia) or a client generator. It lists routes and shapes only and contains no data.

## Conventions

- **JSON** request and response bodies, in camelCase. Times are ISO 8601 in UTC.
- **Tenant scope:** every route under `/api` (except `/api/auth`) works in the organization named in the access token. No URL parameter can reach another organization. Ids from another organization return `404`.
- **Permissions** are checked on the server for every request (see the roles table in the [user guide](USER_GUIDE.md#roles)). Missing permission returns `403`.
- **Errors** are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`), and every response carries an `X-Correlation-Id` header (send your own to correlate logs):

  ```json
  { "type": "...", "title": "Validation failed", "status": 400,
    "errors": { "name": ["Enter a name."] }, "traceId": "..." }
  ```

  Status codes: `400` validation, `401` no or expired token, `403` permission or missing anti-forgery header, `404` not found in your organization, `409` state conflict (for example, approving a plan that changed, or changing a demo integration), `423` account locked, `429` rate limited (with `Retry-After`).
- **Lists** are bounded. Long lists accept paging or filter parameters, as shown for each route in the OpenAPI document.

## Authentication

| Step | Request | Result |
|---|---|---|
| Sign up | `POST /api/auth/register` `{ organizationName, displayName, email, password, timeZone }` | Session JSON with `accessToken`, plus an HttpOnly refresh cookie |
| Sign in | `POST /api/auth/login` `{ email, password }` | Same as sign up |
| Call the API | `Authorization: Bearer <accessToken>` | Access tokens last 15 minutes |
| Refresh | `POST /api/auth/refresh` with header `X-Requested-With: prudence` and the cookie | New access token. The refresh token rotates, and reusing an old refresh token signs out the whole session family |
| Switch organization | `POST /api/auth/refresh` `{ organizationId }` | Session in that organization (you must be a member) |
| Sign out | `POST /api/auth/logout` | Clears the cookie |

The refresh cookie is `SameSite=Strict` and `Secure`. The custom header forces a CORS preflight, so other sites cannot trigger a refresh.

### Rate limits

| Policy | Limit | Applies to |
|---|---|---|
| `auth` | 20 per minute per IP (`RateLimits__AuthPerMinute`) | register, login, invitation lookup and acceptance |
| `session` | 240 per minute per IP (`RateLimits__SessionPerMinute`) | refresh, logout, opening the demo |
| `connector` | 30 per minute per user (`RateLimits__ConnectorPerMinute`) | operations that call a provider: test, discover, install, sync now, execute a plan |

## Other interfaces

- **Real-time:** a SignalR hub at `/hubs/live`, which takes the access token as the `access_token` query parameter (WebSockets cannot send headers). It pushes notifications and live updates for your user in your organization.
- **MCP:** `POST /mcp` exposes the read-only agent tools (search memory, read entities, events, predictions, simulations) to MCP clients. It takes a bearer access token, and every call is audited.
- **Health:** `GET /health/live` and `GET /health/ready`, which are unauthenticated.
- **Metrics:** Prometheus format, on the internal metrics port only ([DEPLOYMENT.md §8](DEPLOYMENT.md#8-monitoring-optional)).

## Endpoints

Grouped by module. Generated from `/openapi/v1.json`, which is the authoritative source.

149 paths and 177 operations at the time of writing.

### Actions

- `GET` `/api/actions/targets`
- `GET` `/api/actions/plans`
- `GET` `/api/actions/plans/{id}`
- `PUT` `/api/actions/plans/{id}`
- `POST` `/api/actions/plans/{id}/tasks`
- `PUT` `/api/actions/plans/{id}/tasks/{tid}`
- `DELETE` `/api/actions/plans/{id}/tasks/{tid}`
- `POST` `/api/actions/plans/{id}/suggest-deadlines`
- `POST` `/api/actions/plans/{id}/bookings`
- `PUT` `/api/actions/plans/{id}/bookings/{bid}`
- `DELETE` `/api/actions/plans/{id}/bookings/{bid}`
- `POST` `/api/actions/plans/{id}/submit`
- `POST` `/api/actions/plans/{id}/approve`
- `POST` `/api/actions/plans/{id}/return`
- `POST` `/api/actions/plans/{id}/execute`
- `POST` `/api/actions/plans/{id}/refresh`
- `POST` `/api/actions/plans/{id}/tasks/{tid}/complete`
- `POST` `/api/actions/plans/{id}/cancel`

### Agents

- `GET` `/api/agents`
- `PUT` `/api/agents/{key}`
- `GET` `/api/agents/{key}/runs`
- `GET` `/api/agents/runs/{id}`

### Analytics

- `GET` `/api/analytics/kpis`
- `GET` `/api/analytics/containers`
- `GET` `/api/analytics/series`
- `GET` `/api/analytics/kpis/{key}/drill`
- `GET` `/api/analytics/export.csv`
- `GET` `/api/analytics/report`
- `GET` `/api/analytics/dashboards`
- `POST` `/api/analytics/dashboards`
- `PUT` `/api/analytics/dashboards/{id}`
- `DELETE` `/api/analytics/dashboards/{id}`

### Audit

- `GET` `/api/audit`

### Auth

- `POST` `/api/auth/register`
- `POST` `/api/auth/login`
- `POST` `/api/auth/refresh`
- `POST` `/api/auth/logout`
- `GET` `/api/auth/invitations/{token}`
- `POST` `/api/auth/invitations/accept`

### Calendar

- `GET` `/api/calendar`

### Decisions

- `GET` `/api/recommendations`
- `POST` `/api/recommendations`
- `GET` `/api/recommendations/effectiveness`
- `GET` `/api/recommendations/{id}`
- `POST` `/api/recommendations/refresh`
- `POST` `/api/recommendations/{id}/decision`
- `POST` `/api/recommendations/{id}/comments`
- `POST` `/api/recommendations/{id}/plan`

### Demo

- `POST` `/api/demo`
- `GET` `/api/demo/status`
- `POST` `/api/demo/jira/{key}/status`

### Developer

- `GET` `/api/developer/sdk`
- `POST` `/api/developer/validate`
- `POST` `/api/developer/test`
- `GET` `/api/developer/connectors`
- `POST` `/api/developer/connectors`
- `GET` `/api/developer/connectors/{id}`
- `DELETE` `/api/developer/connectors/{id}`
- `PUT` `/api/developer/connectors/{id}/draft`
- `DELETE` `/api/developer/connectors/{id}/draft`
- `POST` `/api/developer/connectors/{id}/publish`

### Events

- `GET` `/api/events`
- `GET` `/api/events/{id}`
- `POST` `/api/events/{id}/acknowledge`
- `POST` `/api/events/{id}/resolve`
- `POST` `/api/events/{id}/dismiss`
- `POST` `/api/events/{id}/reopen`
- `POST` `/api/events/{id}/investigate`
- `POST` `/api/events/scan`
- `GET` `/api/events/rules`
- `PUT` `/api/events/rules/{key}`
- `PUT` `/api/events/rules/{key}/subscription`

### Integrations

- `GET` `/api/integrations/oauth/callback`
- `GET` `/api/integrations`
- `POST` `/api/integrations`
- `GET` `/api/integrations/{id}`
- `PUT` `/api/integrations/{id}`
- `DELETE` `/api/integrations/{id}`
- `POST` `/api/integrations/{id}/check`
- `POST` `/api/integrations/{id}/discover`
- `GET` `/api/integrations/{id}/resources`
- `PUT` `/api/integrations/{id}/resources/selection`
- `PUT` `/api/integrations/{id}/credentials`
- `POST` `/api/integrations/{id}/disable`
- `POST` `/api/integrations/{id}/enable`
- `POST` `/api/integrations/{id}/upgrade`
- `POST` `/api/integrations/{id}/oauth/start`

### Investigations

- `GET` `/api/investigations`
- `POST` `/api/investigations`
- `GET` `/api/investigations/{id}`
- `POST` `/api/investigations/{id}/cancel`
- `POST` `/api/investigations/{id}/rerun`
- `POST` `/api/investigations/findings/{id}/feedback`
- `GET` `/api/investigations/schedules`
- `POST` `/api/investigations/schedules`
- `PUT` `/api/investigations/schedules/{id}`
- `DELETE` `/api/investigations/schedules/{id}`

### Knowledge

- `GET` `/api/knowledge/overview`
- `GET` `/api/knowledge/entities`
- `GET` `/api/knowledge/entities/{id}`
- `GET` `/api/knowledge/graph`
- `GET` `/api/knowledge/edges`
- `POST` `/api/knowledge/relationships/{id}/reject`
- `POST` `/api/knowledge/relationships/{id}/restore`
- `POST` `/api/knowledge/entities/{id}/outdated`
- `DELETE` `/api/knowledge/entities/{id}/outdated`
- `POST` `/api/knowledge/reprocess`
- `GET` `/api/knowledge/people`
- `GET` `/api/knowledge/suggestions`
- `POST` `/api/knowledge/suggestions/{id}/accept`
- `POST` `/api/knowledge/suggestions/{id}/reject`
- `POST` `/api/knowledge/people/{id}/merge`
- `POST` `/api/knowledge/identities/{id}/split`
- `GET` `/api/knowledge/timeline`
- `GET` `/api/knowledge/lineage/{recordId}`

### MCP

- `GET` `/mcp`
- `DELETE` `/mcp`
- `POST` `/mcp`

### Marketplace

- `GET` `/api/marketplace/connectors`
- `GET` `/api/marketplace/connectors/{key}`

### Me

- `PUT` `/api/me/profile`
- `POST` `/api/me/password`

### Memory

- `GET` `/api/memory/search`
- `GET` `/api/memory/status`
- `GET` `/api/memory/items`
- `GET` `/api/memory/items/{id}`
- `POST` `/api/memory/items/{id}/outdated`
- `DELETE` `/api/memory/items/{id}/outdated`

### Notifications

- `GET` `/api/notifications`
- `POST` `/api/notifications/{id}/read`
- `POST` `/api/notifications/read-all`

### Organization

- `GET` `/api/organization`
- `PUT` `/api/organization`
- `POST` `/api/organization/onboarding`
- `GET` `/api/members`
- `PUT` `/api/members/{id}`
- `DELETE` `/api/members/{id}`
- `GET` `/api/invitations`
- `POST` `/api/invitations`
- `DELETE` `/api/invitations/{id}`
- `GET` `/api/teams`
- `POST` `/api/teams`
- `PUT` `/api/teams/{id}`
- `DELETE` `/api/teams/{id}`

### Overview

- `GET` `/api/overview`

### Platform

- `GET` `/api/platform/modules`
- `GET` `/api/platform/status`
- `GET` `/api/platform/operations`
- `POST` `/api/platform/operations/check`

### Predictions

- `GET` `/api/predictions/overview`
- `GET` `/api/predictions`
- `GET` `/api/predictions/entity/{id}`
- `GET` `/api/predictions/accuracy`
- `GET` `/api/predictions/forecasts`
- `GET` `/api/predictions/models`
- `POST` `/api/predictions/run`

### Sync

- `GET` `/api/integrations/{id}/sync`
- `POST` `/api/integrations/{id}/sync`
- `PUT` `/api/integrations/{id}/schedule`
- `GET` `/api/sync/jobs`
- `GET` `/api/sync/jobs/{id}`
- `POST` `/api/sync/jobs/{id}/cancel`

### Data

- `GET` `/api/data/overview`
- `GET` `/api/data/records`
- `GET` `/api/data/records/{id}`

### Search

- `GET` `/api/search`

### Simulations

- `GET` `/api/simulations`
- `POST` `/api/simulations`
- `GET` `/api/simulations/containers`
- `GET` `/api/simulations/{id}`
- `DELETE` `/api/simulations/{id}`
- `POST` `/api/simulations/{id}/scenarios`
- `PUT` `/api/simulations/{id}/scenarios/{sid}`
- `DELETE` `/api/simulations/{id}/scenarios/{sid}`
- `POST` `/api/simulations/{id}/recompute`
- `POST` `/api/simulations/{id}/clone`
- `GET` `/api/simulations/{id}/report`

