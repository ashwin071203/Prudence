using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Domain.Decisions;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Observability;

/// <summary>Operations view for administrators: worker health, queues, failures with retry paths, alerts and API usage.</summary>
public static class OperationsEndpoints
{
    public static void MapOperations(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/platform/operations").RequireAuthorization().RequirePermission(Permissions.AuditRead).WithTags("Platform");

        g.MapGet("", async (PrudenceDbContext db, ApiUsage usage, ICurrentActor actor, IConfiguration config, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var week = now.AddDays(-7);
            var queues = new
            {
                syncQueued = await db.SyncJobs.CountAsync(j => j.Status == SyncJobStatus.Queued, ct),
                syncRunning = await db.SyncJobs.CountAsync(j => j.Status == SyncJobStatus.Running, ct),
                investigationsQueued = await db.Investigations.CountAsync(i => i.Status == InvestigationStatuses.Queued, ct),
                investigationsRunning = await db.Investigations.CountAsync(i => i.Status == InvestigationStatuses.Running, ct),
                recordsAwaitingNormalization = await db.RawRecords.CountAsync(r => r.NormalizedVersion != r.Version, ct),
                normalizationErrors = await db.RawRecords.CountAsync(r => r.NormalizationError != null, ct),
                passagesAwaitingEmbedding = await db.MemoryItems.CountAsync(m => m.EmbeddedAt == null && m.SupersededAt == null, ct),
                plansExecuting = await db.ActionPlans.CountAsync(p => p.Status == PlanStatuses.Executing, ct),
            };
            var installs = await db.IntegrationInstallations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.DisplayName, ct);
            var failedSyncs = await db.SyncJobs.AsNoTracking().Where(j => (j.Status == SyncJobStatus.Failed || j.Status == SyncJobStatus.Partial) && j.FinishedAt > week)
                .OrderByDescending(j => j.FinishedAt).Take(20).Select(j => new { j.Id, j.InstallationId, j.Status, j.Message, j.FinishedAt, j.Trigger }).ToListAsync(ct);
            var failedInvestigations = await db.Investigations.AsNoTracking().Where(i => i.Status == InvestigationStatuses.Failed && i.CompletedAt > week)
                .OrderByDescending(i => i.CompletedAt).Take(20).Select(i => new { i.Id, i.Title, i.Error, i.CompletedAt }).ToListAsync(ct);
            var failedExecutions = await db.ActionExecutions.AsNoTracking().Where(e => e.Status == ExecutionStatuses.Failed && e.StartedAt > week)
                .OrderByDescending(e => e.StartedAt).Take(20).Select(e => new { e.Id, e.PlanId, e.Operation, e.Connector, e.Error, e.StartedAt }).ToListAsync(ct);
            var normalizationErrors = await db.RawRecords.AsNoTracking().Where(r => r.NormalizationError != null)
                .OrderByDescending(r => r.ChangedAt).Take(10).Select(r => new { r.Id, r.Title, r.ConnectorKey, r.NormalizationError, r.ChangedAt }).ToListAsync(ct);
            var alerts = await db.OperationalAlerts.AsNoTracking().Where(a => a.ResolvedAt == null || a.ResolvedAt > week)
                .OrderBy(a => a.ResolvedAt != null).ThenByDescending(a => a.LastSeenAt).Take(50).ToListAsync(ct);
            var (routes, hours, since) = usage.For(actor.OrganizationId!.Value);
            return Results.Ok(new
            {
                checkedAt = now,
                workers = Telemetry.Workers.All.Select(w => new
                {
                    w.Key, w.Label, status = w.Status(now), w.BusySince, w.LastSuccessAt, w.LastFailureAt, w.LastError, w.ConsecutiveFailures, w.Runs, w.Failures,
                    w.LastDurationSeconds, expectedEverySeconds = w.MaxQuiet.TotalSeconds,
                }),
                queues,
                failures = new
                {
                    syncs = failedSyncs.Select(j => new { j.Id, j.InstallationId, integration = installs.GetValueOrDefault(j.InstallationId), j.Status, j.Message, j.FinishedAt, j.Trigger,
                        retry = $"/app/integrations/{j.InstallationId}?tab=sync" }),
                    investigations = failedInvestigations.Select(i => new { i.Id, i.Title, i.Error, i.CompletedAt, retry = $"/app/investigations/{i.Id}" }),
                    executions = failedExecutions.Select(e => new { e.Id, e.PlanId, e.Operation, e.Connector, e.Error, e.StartedAt, retry = $"/app/action-center/{e.PlanId}" }),
                    normalization = normalizationErrors,
                },
                alerts = alerts.Select(a => new { a.Id, a.Key, a.Severity, a.Title, a.Detail, a.Link, a.FirstSeenAt, a.LastSeenAt, a.ResolvedAt, a.Occurrences }),
                apiUsage = new { since = since > now.AddHours(-24) ? since : now.AddHours(-24), routes, hours },
                telemetry = new
                {
                    metrics = config.GetValue("Observability:MetricsPort", 0) is > 0 and var port ? $"Prometheus format on internal port {port} (/metrics)" : null,
                    otlp = !string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]) || !string.IsNullOrWhiteSpace(config["Observability:OtlpEndpoint"]),
                    logs = "Structured JSON on standard output with correlation ids",
                },
            });
        });

        // Re-evaluates the alert conditions now (the monitor also does this every few minutes).
        g.MapPost("/check", async (HttpContext http, OperationsOptions options, ICurrentActor actor, CancellationToken ct) =>
            Results.Ok(await OperationsMonitor.EvaluateAsync(http.RequestServices, actor.OrganizationId!.Value, options, ct)));
    }

    /// <summary>Counts API requests per organization and route template (no paths with ids, no query strings).</summary>
    public static IApplicationBuilder UseApiUsage(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        await next(ctx);
        if (!ctx.Request.Path.StartsWithSegments("/api")) return;
        if (ctx.GetEndpoint() is not RouteEndpoint e) return;
        if (!Guid.TryParse(ctx.User.FindFirst(PrudenceClaims.OrganizationId)?.Value, out var org)) return;
        ctx.RequestServices.GetRequiredService<ApiUsage>().Record(org, $"{ctx.Request.Method} {e.RoutePattern.RawText}", ctx.Response.StatusCode);
    });
}
