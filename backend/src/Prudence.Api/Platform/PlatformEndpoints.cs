using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Platform;

public static class PlatformEndpoints
{
    public sealed record DependencyStatus(string Key, string Name, string Status, string Detail, long? LatencyMs, string Role);

    /// <summary>
    /// A KPI value with its provenance. kind: "measured" (counted from records), "estimated" (model output) or
    /// "interpreted" (AI-generated). Only measured values exist in this milestone.
    /// </summary>
    public sealed record Metric(string Key, string Label, double? Value, string Kind, string Source, string Definition, DateTimeOffset AsOf, string? Link);

    public sealed record ChecklistItem(string Key, string Label, bool Done, bool Available, string? Link, string? Note);

    public static void MapPlatform(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/platform/modules", () => Results.Ok(new { currentMilestone = ModuleCatalog.CurrentMilestone, modules = ModuleCatalog.All }))
            .WithTags("Platform");

        app.MapGet("/api/platform/status", async (PrudenceDbContext db, IConfiguration config, IHttpClientFactory http, CancellationToken ct) =>
        {
            var checks = await Task.WhenAll(
                CheckDatabase(db, ct),
                CheckHttp(http, "ollama", "Ollama (local LLM)", config["Ollama:BaseUrl"], "/api/tags", "Language model inference for agents (Milestone 5).", ct, ParseOllama),
                CheckTcp("redis", "Redis", config.GetConnectionString("Redis"), "Caching and coordination (introduced when needed).", ct),
                CheckHttp(http, "airbyte", "Airbyte", config["Airbyte:BaseUrl"], "/api/v1/health", "Data synchronization (Milestone 3).", ct),
                CheckHttp(http, "ml", "PRUDENCE ML service", config["Ml:BaseUrl"], "/health", "Statistical models and forecasting (Milestone 6).", ct));
            return Results.Ok(new { checkedAt = DateTimeOffset.UtcNow, dependencies = checks });
        }).RequirePermission(Permissions.OrganizationRead).WithTags("Platform");

        app.MapGet("/api/overview", async (PrudenceDbContext db, ICurrentActor actor, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var org = await db.Organizations.SingleAsync(o => o.Id == actor.OrganizationId, ct);
            var members = await db.Memberships.CountAsync(ct);
            var teams = await db.Teams.CountAsync(ct);
            var pending = await db.Invitations.CountAsync(i => i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now, ct);
            var signedIn7d = await db.Memberships.CountAsync(m => m.User!.LastLoginAt != null && m.User.LastLoginAt > now.AddDays(-7), ct);
            var connected = await db.IntegrationInstallations.CountAsync(i => i.Status == Prudence.Domain.Integrations.InstallationStatus.Connected, ct);
            var installed = await db.IntegrationInstallations.CountAsync(ct);
            var discovered = await db.DiscoveredResources.CountAsync(r => r.Present, ct);
            var records = await db.RawRecords.LongCountAsync(r => !r.Deleted, ct);
            var lastRetrieved = records > 0 ? await db.RawRecords.MaxAsync(r => (DateTimeOffset?)r.RetrievedAt, ct) : null;
            var graphEntities = await db.Entities.CountAsync(e => !e.IsStub && e.MergedIntoId == null && e.Kind != "person", ct);
            var people = await db.Entities.CountAsync(e => e.Kind == "person" && e.MergedIntoId == null, ct);
            var lastNormalized = graphEntities > 0 ? await db.RawRecords.MaxAsync(r => r.NormalizedAt, ct) : null;
            var failedSyncs = await db.SyncJobs.CountAsync(j => j.Status == Prudence.Domain.Ingestion.SyncJobStatus.Failed && j.FinishedAt > now.AddDays(-1), ct);
            var activeEvents = await db.BusinessEvents.CountAsync(e => e.ClearedAt == null && (e.Status == "open" || e.Status == "acknowledged"), ct);
            var urgentEvents = await db.BusinessEvents.CountAsync(e => e.ClearedAt == null && e.Status == "open" && (e.Severity == "high" || e.Severity == "critical"), ct);
            var lastDetected = await db.BusinessEvents.MaxAsync(e => (DateTimeOffset?)e.LastDetectedAt, ct);
            var investigations = await db.Investigations.CountAsync(ct);
            var deadlinePredictions = await db.Predictions.Where(p => p.Kind == "deadline_risk" && p.Status == "open")
                .Select(p => new { p.SubjectId, p.MadeAt, p.Probability }).ToListAsync(ct);
            var atRisk = deadlinePredictions.GroupBy(p => p.SubjectId).Count(g => g.MaxBy(p => p.MadeAt)!.Probability >= 0.5);
            var lastPrediction = deadlinePredictions.Count == 0 ? (DateTimeOffset?)null : deadlinePredictions.Max(p => p.MadeAt);
            var simulations = await db.Simulations.CountAsync(ct);
            var openRecommendations = await db.Recommendations.CountAsync(r => r.Status == "proposed", ct);
            var decidedRecommendations = await db.Recommendations.CountAsync(r => r.DecidedAt != null, ct);
            var anyRecommendation = await db.Recommendations.AnyAsync(ct);
            var lastRecommendation = await db.Recommendations.MaxAsync(r => (DateTimeOffset?)r.LastDetectedAt, ct);
            var awaitingApproval = await db.ActionPlans.CountAsync(p => p.Status == "pending_approval", ct);
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var overdueTasks = await db.ActionTasks.CountAsync(t => t.State == "created" && (t.ExternalDue ?? t.Due) < today, ct);
            var lastPlanCheck = await db.ActionPlans.MaxAsync(p => (DateTimeOffset?)(p.LastCheckedAt ?? p.UpdatedAt), ct);

            var metrics = new[]
            {
                new Metric("members", "Members", members, "measured", "PRUDENCE directory · memberships", "Count of people with a membership in this organization.", now, "/app/administration/members"),
                new Metric("teams", "Teams", teams, "measured", "PRUDENCE directory · teams", "Count of teams defined in this organization.", now, "/app/administration/teams"),
                new Metric("pending_invitations", "Pending invitations", pending, "measured", "PRUDENCE directory · invitations", "Invitations not yet accepted, revoked or expired.", now, "/app/administration/invitations"),
                new Metric("active_members_7d", "Signed in · 7 days", signedIn7d, "measured", "PRUDENCE identity · sign-in records", "Members whose most recent sign-in is within the last 7 days.", now, "/app/administration/members"),
                new Metric("connected_applications", "Connected applications", connected, "measured", "PRUDENCE integrations · installations", "Integrations whose most recent connection check succeeded and that are not disabled.", now, "/app/integrations"),
                new Metric("records_preserved", "Records preserved", records, "measured", "PRUDENCE ingestion · raw records",
                    "Provider records stored exactly as received, excluding those deleted at the source. As of the most recent retrieval.", lastRetrieved ?? now, "/app/data-explorer"),
                new Metric("sync_failures_24h", "Failed syncs · 24 hours", failedSyncs, "measured", "PRUDENCE ingestion · sync jobs",
                    "Sync runs that finished as failed in the last 24 hours. Partially completed runs are not counted.", now, "/app/data-explorer?tab=activity"),
                new Metric("graph_entities", "In the organization map", graphEntities, "measured", "PRUDENCE knowledge graph · entities",
                    "Projects, repositories, work items, documents, channels, meetings and records normalized from synchronized data. People are counted separately; mentioned-but-unread items are excluded.", lastNormalized ?? now, "/app/organization-map"),
                new Metric("people_resolved", "People across applications", people, "measured", "PRUDENCE knowledge graph · identity resolution",
                    "Distinct people after matching accounts by id and e-mail address (members included). Name-only matches are not merged until a person confirms them.", lastNormalized ?? now, "/app/organization-map?tab=people"),
                new Metric("active_events", "Active events", activeEvents, "measured", "PRUDENCE event intelligence · rules",
                    "Open or acknowledged events whose condition still holds, detected by deterministic rules over synchronized data (blocked work, stale reviews, deadline risk, failing syncs…).", lastDetected ?? now, "/app/intelligence"),
                new Metric("urgent_events", "Unacknowledged high-severity events", urgentEvents, "measured", "PRUDENCE event intelligence · severity scoring",
                    "Open events scored high or critical that nobody has acknowledged yet. Each event lists the factors behind its score.", lastDetected ?? now, "/app/intelligence?severity=high"),
                new Metric("deadline_risk_items", "Items likely to miss their due date", deadlinePredictions.Count == 0 ? null : atRisk, "estimated", "PRUDENCE predictions · deadline risk",
                    "Open work items whose latest deadline-risk estimate is 50% or more. A statistical estimate from a validated model, or from measured history when no model is reliable yet. Empty until predictions exist.", lastPrediction ?? now, "/app/predictions"),
                new Metric("pending_decisions", "Recommendations awaiting a decision", openRecommendations, "measured", "PRUDENCE decisions · recommendations",
                    "Recommendations generated from events, investigations, predictions and simulations (or entered by people) that nobody has accepted, rejected or deferred yet.", lastRecommendation ?? now, "/app/decisions"),
                new Metric("plans_awaiting_approval", "Action plans awaiting approval", awaitingApproval, "measured", "PRUDENCE actions · approvals",
                    "Action plans submitted for approval. Nothing is created in Jira, GitHub or Google Calendar until a plan is approved and executed.", now, "/app/action-center?status=pending_approval"),
                new Metric("overdue_actions", "Overdue action tasks", overdueTasks, "measured", "PRUDENCE actions · task status from Jira and GitHub",
                    "Tasks of executed plans that are still open after their due date, using the due date in the source system when it has one. Status is read from the source system, never inferred from calendar events.", lastPlanCheck ?? now, "/app/action-center"),
            };

            var checklist = new[]
            {
                new ChecklistItem("profile", "Complete the organization profile", org.Industry is not null, true, "/app/settings/organization", null),
                new ChecklistItem("invite", "Invite a colleague", members > 1 || pending > 0, true, "/app/administration/invitations", null),
                new ChecklistItem("team", "Define your first team", teams > 0, true, "/app/administration/teams", null),
                new ChecklistItem("connect", "Connect GitHub, Jira, Slack, Notion, Google Drive or Calendar", installed > 0, true, "/app/marketplace", null),
                new ChecklistItem("discover", "Discover what a connected application exposes", discovered > 0, installed > 0, "/app/integrations", installed > 0 ? null : "Connect an application first."),
                new ChecklistItem("sync", "Synchronize the resources you selected", records > 0, discovered > 0, "/app/integrations", discovered > 0 ? null : "Discover resources first."),
                new ChecklistItem("understand", "Explore the organization map built from your data", graphEntities > 0, records > 0, "/app/organization-map", records > 0 ? null : "Synchronize data first."),
                new ChecklistItem("simulate", "Simulate a delivery decision for a project", simulations > 0, graphEntities > 0, "/app/simulations", graphEntities > 0 ? null : "PRUDENCE needs synchronized work items to simulate."),
                new ChecklistItem("decide", "Review a recommendation and decide on it", decidedRecommendations > 0, anyRecommendation, "/app/decisions", anyRecommendation ? null : "Recommendations appear once events, investigations, predictions or simulations exist."),
                new ChecklistItem("investigate", "Ask PRUDENCE to investigate a question or an event", investigations > 0, graphEntities > 0, "/app/investigations", graphEntities > 0 ? null : "PRUDENCE needs synchronized data to investigate."),
            };

            object? activity = null;
            if (actor.Has(Permissions.AuditRead))
            {
                var recent = await db.AuditEvents.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(8).ToListAsync(ct);
                var names = await Audit.AuditEndpoints.ActorNames(db, recent.Select(a => a.ActorUserId), ct);
                activity = recent.Select(a => new { a.Id, a.Action, a.Summary, a.OccurredAt, ActorName = a.ActorUserId is { } id ? names.GetValueOrDefault(id) : null }).ToList();
            }

            return Results.Ok(new
            {
                organization = Organizations.OrganizationEndpoints.ToDto(org),
                generatedAt = now,
                metrics,
                checklist,
                recentActivity = activity,
                recentActivityAvailable = activity is not null,
            });
        }).RequirePermission(Permissions.OrganizationRead).WithTags("Overview");

        app.MapGet("/api/search", async (string? q, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var term = (q ?? "").Trim();
            if (term.Length < 2) return Results.Ok(Array.Empty<object>());
            var like = $"%{term.Replace("%", "").Replace("_", "")}%";
            var people = await db.Memberships.Where(m => EF.Functions.ILike(m.User!.DisplayName, like) || EF.Functions.ILike(m.User!.Email, like))
                .OrderBy(m => m.User!.DisplayName)
                .Select(m => new { type = "person", id = m.Id, title = m.User!.DisplayName, subtitle = m.Role.ToString() + " · " + m.User.Email, link = "/app/administration/members" })
                .Take(8).ToListAsync(ct);
            var teams = await db.Teams.Where(t => EF.Functions.ILike(t.Name, like)).OrderBy(t => t.Name)
                .Select(t => new { type = "team", id = t.Id, title = t.Name, subtitle = t.Description ?? "Team", link = "/app/administration/teams" })
                .Take(8).ToListAsync(ct);
            var lowered = $"%{term.ToLowerInvariant().Replace("%", "").Replace("_", "")}%";
            var entities = await db.Entities.Where(e => e.MergedIntoId == null && !e.IsStub && e.Kind != "team" && EF.Functions.Like(e.SearchText, lowered))
                .OrderByDescending(e => e.SourceUpdatedAt ?? e.LastSeenAt)
                .Select(e => new { type = e.Kind, id = e.Id, title = e.Title, subtitle = e.Status ?? e.Kind, link = "/app/organization-map/entities/" + e.Id })
                .Take(10).ToListAsync(ct);
            return Results.Ok(people.Concat(teams).Concat(entities));
        }).RequirePermission(Permissions.DataRead).WithTags("Search");
    }

    private static async Task<DependencyStatus> CheckDatabase(PrudenceDbContext db, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(ct)).Count();
            var version = (await db.Database.SqlQueryRaw<string>("select extversion as \"Value\" from pg_extension where extname = 'vector'").ToListAsync(ct)).FirstOrDefault();
            return new("postgres", "PostgreSQL + pgvector", pending == 0 ? "healthy" : "degraded",
                pending == 0 ? $"Connected. pgvector {version ?? "not installed"}." : $"{pending} pending migration(s).", sw.ElapsedMilliseconds, "System of record.");
        }
        catch (Exception ex)
        {
            return new("postgres", "PostgreSQL + pgvector", "unavailable", ex.GetType().Name, sw.ElapsedMilliseconds, "System of record.");
        }
    }

    private static string ParseOllama(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var names = doc.RootElement.TryGetProperty("models", out var m) ? m.EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToList() : [];
        return names.Count == 0 ? "Reachable. No models pulled yet." : $"Reachable. Models: {string.Join(", ", names)}.";
    }

    private static async Task<DependencyStatus> CheckHttp(IHttpClientFactory factory, string key, string name, string? baseUrl, string path, string role,
        CancellationToken ct, Func<string, string>? describe = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return new(key, name, "not_configured", "No endpoint configured.", null, role);
        var sw = Stopwatch.StartNew();
        try
        {
            var client = factory.CreateClient("probe");
            using var res = await client.GetAsync(baseUrl.TrimEnd('/') + path, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return new(key, name, "degraded", $"HTTP {(int)res.StatusCode}.", sw.ElapsedMilliseconds, role);
            string detail;
            try { detail = describe?.Invoke(body) ?? "Reachable."; } catch { detail = "Reachable."; }
            return new(key, name, "healthy", detail, sw.ElapsedMilliseconds, role);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(key, name, "unavailable", $"Configured at {baseUrl} but not reachable.", sw.ElapsedMilliseconds, role);
        }
    }

    private static async Task<DependencyStatus> CheckTcp(string key, string name, string? connection, string role, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(connection)) return new(key, name, "not_configured", "Not required in this milestone.", null, role);
        var hostPort = connection.Split(',')[0].Split(':');
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(1500);
            await tcp.ConnectAsync(hostPort[0], hostPort.Length > 1 ? int.Parse(hostPort[1]) : 6379, cts.Token);
            return new(key, name, "healthy", "Reachable.", sw.ElapsedMilliseconds, role);
        }
        catch
        {
            return new(key, name, "unavailable", "Configured but not reachable.", sw.ElapsedMilliseconds, role);
        }
    }
}
