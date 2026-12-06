using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Connectors.Normalization;
using Prudence.Domain.Analytics;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Analytics;

public sealed record DashboardBody(string? Name, bool? Shared, List<string>? Kpis, int? Weeks, Guid? ContainerId);

public static class AnalyticsEndpoints
{
    public static void MapAnalytics(WebApplication app)
    {
        var g = app.MapGroup("/api/analytics").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Analytics");

        g.MapGet("/kpis", (AnalyticsService svc) => Results.Ok(svc.Visible()));

        g.MapGet("/containers", async (PrudenceDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Entities.AsNoTracking()
                .Where(e => (e.Kind == EntityKinds.Project || e.Kind == EntityKinds.Repository) && e.MergedIntoId == null && e.DeletedAtSource == null)
                .OrderBy(e => e.Title).Take(500).Select(e => new { id = e.Id, title = e.Title, kind = e.Kind, connector = e.ConnectorKey }).ToListAsync(ct)));

        g.MapGet("/series", async (string? kpis, int? weeks, Guid? containerId, AnalyticsService svc, CancellationToken ct) =>
        {
            var (defs, error) = Resolve(svc, kpis);
            if (error is not null) return error;
            var w = AnalyticsService.ClampWeeks(weeks);
            return Results.Ok(new { weeks = w, containerId, generatedAt = DateTimeOffset.UtcNow, series = await svc.SeriesAsync(defs, w, containerId, ct) });
        });

        g.MapGet("/kpis/{key}/drill", async (string key, DateOnly? week, Guid? containerId, AnalyticsService svc, ICurrentActor actor, CancellationToken ct) =>
        {
            var k = AnalyticsService.Find(key);
            if (k is null) return Problems.NotFound("KPI");
            if (!actor.Has(k.Permission)) return Problems.Forbidden($"This KPI requires the {k.Permission} permission.");
            if (week is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["week"] = ["Choose a week (the Monday it starts)."] });
            var r = await svc.DrillAsync(k, week.Value, containerId, ct);
            if (r is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["week"] = ["The week must be a Monday within the last two years."] });
            return Results.Ok(new { kpi = k, week, value = r.Value.Value, total = r.Value.Total, truncated = r.Value.Total > r.Value.Rows.Count, rows = r.Value.Rows });
        });

        g.MapGet("/export.csv", async (string? kpis, int? weeks, Guid? containerId, AnalyticsService svc, AuditWriter audit, PrudenceDbContext db, CancellationToken ct) =>
        {
            var (defs, error) = Resolve(svc, kpis);
            if (error is not null) return error;
            var w = AnalyticsService.ClampWeeks(weeks);
            var series = await svc.SeriesAsync(defs, w, containerId, ct);
            var sb = new StringBuilder("week_start,kpi,name,value,unit,contributors,partial_week,basis\n");
            foreach (var s in series)
                foreach (var p in s.Points)
                    sb.Append(CultureInfo.InvariantCulture, $"{p.Week:yyyy-MM-dd},{AnalyticsService.Csv(s.Kpi.Key)},{AnalyticsService.Csv(s.Kpi.Name)},{(p.Value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "")},{AnalyticsService.Csv(s.Kpi.Unit)},{p.N},{(p.Partial ? "yes" : "no")},{s.Kpi.Basis}\n");
            audit.Record("analytics.exported", "analytics", "csv", $"Exported {series.Count} KPI(s) over {w} weeks as CSV");
            await db.SaveChangesAsync(ct);
            return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv; charset=utf-8", $"prudence-kpis-{DateTimeOffset.UtcNow:yyyyMMdd}.csv");
        });

        g.MapGet("/report", async (string? kpis, int? weeks, Guid? containerId, string? format, AnalyticsService svc, AuditWriter audit,
            PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var (defs, error) = Resolve(svc, kpis);
            if (error is not null) return error;
            var w = AnalyticsService.ClampWeeks(weeks);
            var series = await svc.SeriesAsync(defs, w, containerId, ct);
            var org = await db.Organizations.AsNoTracking().Where(o => o.Id == actor.OrganizationId).Select(o => o.Name).SingleOrDefaultAsync(ct) ?? "Organization";
            var container = containerId is { } cid ? await db.Entities.AsNoTracking().Where(e => e.Id == cid).Select(e => e.Title).SingleOrDefaultAsync(ct) : null;
            var now = DateTimeOffset.UtcNow;
            if (format == "md")
            {
                audit.Record("analytics.exported", "analytics", "report", $"Downloaded the executive summary ({series.Count} KPI(s), {w} weeks)");
                await db.SaveChangesAsync(ct);
                return Results.File(Encoding.UTF8.GetBytes(AnalyticsService.Markdown(org, container, w, series, now)), "text/markdown; charset=utf-8", $"prudence-summary-{now:yyyyMMdd}.md");
            }
            return Results.Ok(new
            {
                generatedAt = now, weeks = w, container,
                improved = series.Where(s => s.Summary.Direction == "improved").Select(s => s.Kpi.Key),
                worsened = series.Where(s => s.Summary.Direction == "worsened").Select(s => s.Kpi.Key),
                sentences = series.Select(s => new { key = s.Kpi.Key, group = s.Kpi.Group, direction = s.Summary.Direction, text = AnalyticsService.Sentence(s, w) }),
            });
        });

        // Saved dashboards: private to their owner unless shared with the organization; only the owner changes them.
        var d = g.MapGroup("/dashboards");
        d.MapGet("", async (PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var me = actor.UserId;
            var list = await db.AnalyticsDashboards.AsNoTracking().Where(x => x.OwnerUserId == me || x.Shared).OrderBy(x => x.Name).ToListAsync(ct);
            var owners = list.Select(x => x.OwnerUserId).Distinct().ToList();
            var names = await db.Users.AsNoTracking().Where(u => owners.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            return Results.Ok(list.Select(x => Dto(x, names.GetValueOrDefault(x.OwnerUserId), me)));
        });

        d.MapPost("", async (DashboardBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            if (Validate(body, out var problem) is not { } config) return problem!;
            var x = new AnalyticsDashboard(actor.OrganizationId!.Value, actor.UserId!.Value, body.Name!.Trim(), DateTimeOffset.UtcNow) { Shared = body.Shared ?? false, Config = config };
            db.AnalyticsDashboards.Add(x);
            audit.Record("analytics.dashboard_created", "analytics_dashboard", x.Id.ToString(), $"Saved dashboard \"{x.Name}\"{(x.Shared ? " (shared)" : "")}");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/analytics/dashboards/{x.Id}", Dto(x, null, actor.UserId));
        });

        d.MapPut("/{id:guid}", async (Guid id, DashboardBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var x = await db.AnalyticsDashboards.SingleOrDefaultAsync(y => y.Id == id && (y.OwnerUserId == actor.UserId || y.Shared), ct);
            if (x is null) return Problems.NotFound("Dashboard");
            if (x.OwnerUserId != actor.UserId) return Problems.Forbidden("Only the person who saved this dashboard can change it. Save a copy instead.");
            if (Validate(body, out var problem) is not { } config) return problem!;
            x.Name = body.Name!.Trim(); x.Shared = body.Shared ?? x.Shared; x.Config = config; x.UpdatedAt = DateTimeOffset.UtcNow;
            audit.Record("analytics.dashboard_updated", "analytics_dashboard", x.Id.ToString(), $"Updated dashboard \"{x.Name}\"{(x.Shared ? " (shared)" : "")}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(x, null, actor.UserId));
        });

        d.MapDelete("/{id:guid}", async (Guid id, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var x = await db.AnalyticsDashboards.SingleOrDefaultAsync(y => y.Id == id && (y.OwnerUserId == actor.UserId || y.Shared), ct);
            if (x is null) return Problems.NotFound("Dashboard");
            if (x.OwnerUserId != actor.UserId && !actor.Has(Permissions.OrganizationManage))
                return Problems.Forbidden("Only the person who saved this dashboard, or an organization admin, can delete it.");
            db.AnalyticsDashboards.Remove(x);
            audit.Record("analytics.dashboard_deleted", "analytics_dashboard", x.Id.ToString(), $"Deleted dashboard \"{x.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static (List<KpiDefinition> Defs, IResult? Error) Resolve(AnalyticsService svc, string? kpis)
    {
        var visible = svc.Visible().ToList();
        if (string.IsNullOrWhiteSpace(kpis)) return (visible, null);
        var keys = kpis.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(30).ToList();
        var unknown = keys.Where(k => AnalyticsService.Find(k) is null).ToList();
        if (unknown.Count > 0) return ([], Results.ValidationProblem(new Dictionary<string, string[]> { ["kpis"] = [$"Unknown KPI: {string.Join(", ", unknown)}."] }));
        var hidden = keys.Where(k => visible.All(v => v.Key != k)).ToList();
        if (hidden.Count > 0) return ([], Problems.Forbidden($"You do not have permission to view: {string.Join(", ", hidden)}."));
        return (keys.Select(k => visible.First(v => v.Key == k)).ToList(), null);
    }

    private static string? Validate(DashboardBody body, out IResult? problem)
    {
        var v = new Validator();
        v.Must(!string.IsNullOrWhiteSpace(body.Name) && body.Name.Trim().Length <= 80, "name", "Give the dashboard a name of at most 80 characters.");
        var kpis = (body.Kpis ?? []).Distinct().ToList();
        v.Must(kpis.Count is > 0 and <= 20, "kpis", "Choose between 1 and 20 KPIs.");
        var unknown = kpis.Where(k => AnalyticsService.Find(k) is null).ToList();
        v.Must(unknown.Count == 0, "kpis", $"Unknown KPI: {string.Join(", ", unknown)}.");
        v.Must(body.Weeks is null or 4 or 12 or 26 or 52, "weeks", "The range must be 4, 12, 26 or 52 weeks.");
        if (!v.IsValid) { problem = v.Problem(); return null; }
        problem = null;
        return new JsonObject
        {
            ["kpis"] = new JsonArray(kpis.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
            ["weeks"] = body.Weeks ?? 12,
            ["containerId"] = body.ContainerId?.ToString(),
        }.ToJsonString();
    }

    private static object Dto(AnalyticsDashboard x, string? ownerName, Guid? me)
    {
        var c = JsonNode.Parse(x.Config) as JsonObject ?? [];
        return new
        {
            id = x.Id, name = x.Name, shared = x.Shared, mine = x.OwnerUserId == me, owner = ownerName,
            kpis = (c["kpis"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>().ToList(),
            weeks = c["weeks"]?.GetValue<int>() ?? 12,
            containerId = Guid.TryParse(c["containerId"]?.GetValue<string>(), out var g) ? g : (Guid?)null,
            createdAt = x.CreatedAt, updatedAt = x.UpdatedAt,
        };
    }
}
