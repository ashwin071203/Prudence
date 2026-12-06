using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Audit;
using Prudence.Api.Common;
using Prudence.Connectors.BuiltIn;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Integrations;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Integrations;

/// <summary>Developer area: author, validate, test and publish organization-private declarative connectors.</summary>
public static class DeveloperEndpoints
{
    public sealed record SpecRequest(string? Spec);
    public sealed record TestRequest(string? Spec, Dictionary<string, string?>? Credentials, bool Discover = true);

    public sealed record VersionDto(Guid Id, string Version, string Name, string Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
        DateTimeOffset? PublishedAt, string? Author);
    public sealed record CustomConnectorDto(Guid Id, string Key, string MarketplaceKey, string Name, string? PublishedVersion,
        VersionDto? Draft, IReadOnlyList<VersionDto> Versions, int Installations, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    public static void MapDeveloper(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/developer").WithTags("Developer");

        g.MapGet("/sdk", () => Results.Ok(new
        {
            template = DeclarativeSpecs.Template,
            authKinds = new[] { "none", "bearer", "api_key", "basic" },
            protocols = new[] { "rest", "graphql" },
            paginationTypes = new[] { "none", "link", "cursor", "page" },
            rules = new[]
            {
                "Definitions are private to your organization and run with the same retry, rate-limit and network rules as built-in connectors.",
                "Resources are read-only: GraphQL mutations and non-GET REST calls are not allowed.",
                "Paths are relative to the base URL; a definition cannot reach another host.",
                "Published versions are immutable. Publish a higher version to change behaviour; installations upgrade explicitly.",
                "Credentials are never part of a definition. They are entered at installation and encrypted at rest.",
            },
        })).RequirePermission(Permissions.IntegrationsRead);

        g.MapPost("/validate", (SpecRequest req, OutboundPolicy policy) =>
        {
            var (spec, issues) = DeclarativeSpecs.Parse(req.Spec ?? "", policy);
            return Results.Ok(new { valid = spec is not null, issues, manifest = spec is null ? null : new DeclarativeConnector(spec).Manifest });
        }).RequirePermission(Permissions.IntegrationsManage);

        // Dry run: executes the definition with the supplied credentials. Nothing is stored.
        g.MapPost("/test", async (TestRequest req, OutboundPolicy policy, IntegrationService svc, CancellationToken ct) =>
        {
            var (spec, issues) = DeclarativeSpecs.Parse(req.Spec ?? "", policy);
            if (spec is null) return Results.Ok(new { valid = false, issues, check = (ConnectionCheck?)null, discovery = (DiscoveryResult?)null });
            var connector = new DeclarativeConnector(spec);
            var (errors, credentials) = IntegrationService.ValidateCredentials(connector.Manifest, req.Credentials);
            if (errors.Count > 0)
            {
                var v = new Validator();
                foreach (var (k, m) in errors) v.Add(k, m);
                return v.Problem();
            }
            var context = svc.CreateContext(credentials, new());
            var check = await svc.GuardedCheckAsync(connector, context, ct);
            DiscoveryResult? discovery = null;
            ConnectionCheck? discoveryFailure = null;
            if (check.Ok && req.Discover) (discovery, discoveryFailure) = await svc.GuardedDiscoverAsync(connector, context, ct);
            return Results.Ok(new { valid = true, issues, check, discovery, discoveryFailure });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapGet("/connectors", async (PrudenceDbContext db, CancellationToken ct) =>
            Results.Ok(await ListAsync(db, null, ct))).RequirePermission(Permissions.IntegrationsRead);

        g.MapGet("/connectors/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var c = (await ListAsync(db, id, ct)).SingleOrDefault();
            if (c is null) return Problems.NotFound("Custom connector");
            var specs = await db.CustomConnectorVersions.Where(v => v.CustomConnectorId == id).ToDictionaryAsync(v => v.Id, v => v.SpecJson, ct);
            return Results.Ok(new { connector = c, specs = specs.ToDictionary(kv => kv.Key.ToString(), kv => Pretty(kv.Value)) });
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapPost("/connectors", async (SpecRequest req, PrudenceDbContext db, OutboundPolicy policy, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var (spec, issues) = DeclarativeSpecs.Parse(req.Spec ?? "", policy);
            if (spec is null) return IssuesProblem(issues);
            if (await db.CustomConnectors.AnyAsync(c => c.Key == spec.Key, ct))
                return Problems.Conflict($"A custom connector with key \"{spec.Key}\" already exists. Open it to add a new version.");
            var connector = new CustomConnector(actor.OrganizationId!.Value, spec.Key, spec.Name, actor.UserId!.Value);
            db.CustomConnectors.Add(connector);
            db.CustomConnectorVersions.Add(new CustomConnectorVersion(connector.OrganizationId, connector.Id, spec.Version, spec.Name, Canonical(spec), actor.UserId!.Value));
            audit.Record("developer.connector_created", "custom_connector", connector.Id.ToString(), $"Created custom connector {spec.Name} ({spec.Key}) draft {spec.Version}");
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/developer/connectors/{connector.Id}", (await ListAsync(db, connector.Id, ct)).Single());
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapPut("/connectors/{id:guid}/draft", async (Guid id, SpecRequest req, PrudenceDbContext db, OutboundPolicy policy, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var connector = await db.CustomConnectors.Include(c => c.Versions).SingleOrDefaultAsync(c => c.Id == id, ct);
            if (connector is null) return Problems.NotFound("Custom connector");
            var (spec, issues) = DeclarativeSpecs.Parse(req.Spec ?? "", policy);
            if (spec is null) return IssuesProblem(issues);
            if (spec.Key != connector.Key) return IssuesProblem([new SpecIssue("$.key", $"The key cannot change; it must stay \"{connector.Key}\".")]);
            if (connector.PublishedVersion is { } published && CompareSemVer(spec.Version, published) <= 0)
                return IssuesProblem([new SpecIssue("$.version", $"Use a version higher than the published {published}.")]);
            var draft = connector.Draft;
            if (connector.Versions.Any(v => v.Version == spec.Version && v.Id != draft?.Id))
                return IssuesProblem([new SpecIssue("$.version", $"Version {spec.Version} already exists.")]);

            if (draft is null)
            {
                draft = new CustomConnectorVersion(connector.OrganizationId, connector.Id, spec.Version, spec.Name, Canonical(spec), actor.UserId!.Value);
                db.CustomConnectorVersions.Add(draft);
            }
            else draft.UpdateDraft(spec.Version, spec.Name, Canonical(spec));
            audit.Record("developer.draft_saved", "custom_connector", connector.Id.ToString(), $"Saved draft {spec.Version} of {spec.Name}");
            await db.SaveChangesAsync(ct);
            return Results.Ok((await ListAsync(db, id, ct)).Single());
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapPost("/connectors/{id:guid}/publish", async (Guid id, PrudenceDbContext db, OutboundPolicy policy, AuditWriter audit, CancellationToken ct) =>
        {
            var connector = await db.CustomConnectors.Include(c => c.Versions).SingleOrDefaultAsync(c => c.Id == id, ct);
            if (connector is null) return Problems.NotFound("Custom connector");
            if (connector.Draft is not { } draft) return Problems.Conflict("There is no draft to publish.");
            // Re-validate at publish time: the deployment's network policy may have changed since the draft was saved.
            var (spec, issues) = DeclarativeSpecs.Parse(draft.SpecJson, policy);
            if (spec is null) return IssuesProblem(issues);
            connector.MarkPublished(draft);
            audit.Record("developer.connector_published", "custom_connector", connector.Id.ToString(), $"Published {connector.Name} {draft.Version} to the organization marketplace");
            await db.SaveChangesAsync(ct);
            return Results.Ok((await ListAsync(db, id, ct)).Single());
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapDelete("/connectors/{id:guid}/draft", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var connector = await db.CustomConnectors.Include(c => c.Versions).SingleOrDefaultAsync(c => c.Id == id, ct);
            if (connector is null) return Problems.NotFound("Custom connector");
            if (connector.Draft is not { } draft) return Problems.NotFound("Draft");
            if (connector.PublishedVersion is null) return Problems.Conflict("This is the only version. Delete the connector instead.");
            db.CustomConnectorVersions.Remove(draft);
            audit.Record("developer.draft_discarded", "custom_connector", connector.Id.ToString(), $"Discarded draft {draft.Version} of {connector.Name}");
            await db.SaveChangesAsync(ct);
            return Results.Ok((await ListAsync(db, id, ct)).Single());
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapDelete("/connectors/{id:guid}", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var connector = await db.CustomConnectors.SingleOrDefaultAsync(c => c.Id == id, ct);
            if (connector is null) return Problems.NotFound("Custom connector");
            var installs = await db.IntegrationInstallations.CountAsync(i => i.CustomConnectorId == id, ct);
            if (installs > 0) return Problems.Conflict($"{installs} integration(s) use this connector. Remove them first.");
            db.CustomConnectors.Remove(connector);
            audit.Record("developer.connector_deleted", "custom_connector", connector.Id.ToString(), $"Deleted custom connector {connector.Name}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.IntegrationsManage);
    }

    private static IResult IssuesProblem(IReadOnlyList<SpecIssue> issues) =>
        Results.Problem(statusCode: 400, title: "The definition is not valid.", detail: issues.Count == 1 ? issues[0].Message : $"{issues.Count} problems found.",
            extensions: new Dictionary<string, object?> { ["issues"] = issues });

    private static string Canonical(DeclarativeSpec spec) => JsonSerializer.Serialize(spec, DeclarativeSpecs.JsonOptions);

    private static string Pretty(string json)
    {
        try { return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, DeclarativeSpecs.JsonOptions); }
        catch (JsonException) { return json; }
    }

    public static int CompareSemVer(string a, string b)
    {
        var pa = a.Split('.').Select(int.Parse).ToArray();
        var pb = b.Split('.').Select(int.Parse).ToArray();
        for (var i = 0; i < 3; i++)
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        return 0;
    }

    private static async Task<List<CustomConnectorDto>> ListAsync(PrudenceDbContext db, Guid? id, CancellationToken ct)
    {
        var query = db.CustomConnectors.Include(c => c.Versions).AsQueryable();
        if (id is { } only) query = query.Where(c => c.Id == only);
        var list = await query.OrderBy(c => c.Name).ToListAsync(ct);
        var ids = list.Select(c => (Guid?)c.Id).ToList();
        var installs = await db.IntegrationInstallations.Where(i => ids.Contains(i.CustomConnectorId))
            .GroupBy(i => i.CustomConnectorId).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key!.Value, x => x.Count, ct);
        var names = await AuditEndpoints.ActorNames(db, list.SelectMany(c => c.Versions).Select(v => (Guid?)v.AuthorUserId), ct);

        VersionDto V(CustomConnector c, CustomConnectorVersion v) => new(v.Id, v.Version, v.Name,
            v.PublishedAt is null ? "draft" : v.Version == c.PublishedVersion ? "published" : "superseded",
            v.CreatedAt, v.UpdatedAt, v.PublishedAt, names.GetValueOrDefault(v.AuthorUserId));

        return list.Select(c => new CustomConnectorDto(c.Id, c.Key, DeclarativeConnector.KeyPrefix + c.Key, c.Name, c.PublishedVersion,
            c.Draft is { } d ? V(c, d) : null,
            c.Versions.OrderByDescending(v => v.CreatedAt).Select(v => V(c, v)).ToList(),
            installs.GetValueOrDefault(c.Id), c.CreatedAt, c.UpdatedAt)).ToList();
    }
}
