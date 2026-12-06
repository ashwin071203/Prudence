using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Audit;
using Prudence.Api.Common;
using Prudence.Api.Notifications;
using Prudence.Connectors;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Integrations;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Integrations;

public static class IntegrationEndpoints
{
    // ---------- DTOs ----------
    public sealed record ConnectorCard(string Key, string Name, string Version, string Category, string Publisher, string Summary,
        string AuthKind, string Availability, string? AvailabilityNote, int? PlannedMilestone, ConnectorCapabilities Capabilities,
        bool Custom, int Installed);

    public sealed record ConnectorDetail(ConnectorCard Card, ConnectorManifest Manifest, string? OAuthRedirectUri, IReadOnlyList<InstallationSummary> Installations);

    public sealed record InstallationSummary(Guid Id, string DisplayName, string Status, string? Identity, DateTimeOffset? LastCheckedAt);

    public sealed record HealthDto(string? Status, string? Message, DateTimeOffset? CheckedAt, DateTimeOffset? LastSuccessAt, int ConsecutiveFailures);

    public sealed record ResourceCounts(int Total, int Available, int Limited, int Unavailable, int Selected, int Missing);

    public sealed record InstallationDto(Guid Id, string ConnectorKey, string ConnectorName, string ConnectorVersion, string? LatestVersion,
        string Category, string AuthKind, bool Custom, string DisplayName, string Status, HealthDto Health, string? Identity,
        IReadOnlyList<string> GrantedScopes, IReadOnlyList<string> Warnings, JsonObject Config, IReadOnlyDictionary<string, string> CredentialHints,
        DateTimeOffset? CredentialsUpdatedAt, DateTimeOffset? CredentialsExpireAt, DateTimeOffset? LastDiscoveredAt,
        IReadOnlyList<string> DiscoveryLimitations, ResourceCounts Resources, DateTimeOffset CreatedAt, string? CreatedBy,
        DateTimeOffset? DisabledAt, SyncSummary Sync, bool IsDemo);

    /// <param name="LastSuccessAt">Finish time of the last run that stored data — the freshness of this integration's records.</param>
    public sealed record SyncSummary(bool Syncable, int? IntervalMinutes, DateTimeOffset? LastSyncAt, string? LastStatus, DateTimeOffset? LastSuccessAt);

    public sealed record InstallationDetail(InstallationDto Installation, ConnectorManifest Manifest, JsonNode? Schemas, IReadOnlyList<ActivityDto> Activity);

    public sealed record ActivityDto(DateTimeOffset At, string Action, string? Actor, string? Summary);

    public sealed record ResourceDto(Guid Id, string Key, string Name, string Type, string Access, string? ParentKey, string? Url,
        long? EstimatedCount, string? LimitationReason, JsonNode? Fields, bool Selected, bool Present, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt);

    public sealed record ResourcePage(IReadOnlyList<ResourceDto> Items, int Total, int Page, int PageSize, IReadOnlyList<string> Types);

    public sealed record InstallRequest(string? ConnectorKey, string? DisplayName, Dictionary<string, string?>? Config, Dictionary<string, string?>? Credentials);
    public sealed record UpdateRequest(string? DisplayName, Dictionary<string, string?>? Config);
    public sealed record CredentialsRequest(Dictionary<string, string?>? Credentials);
    public sealed record SelectionRequest(List<string>? Keys, bool Selected);


    public static void MapIntegrations(this IEndpointRouteBuilder app)
    {
        var market = app.MapGroup("/api/marketplace").WithTags("Marketplace");
        var g = app.MapGroup("/api/integrations").WithTags("Integrations");

        // ---------- Marketplace ----------
        market.MapGet("/connectors", async (string? q, string? category, PrudenceDbContext db, ConnectorCatalog catalog, IntegrationService svc, CancellationToken ct) =>
        {
            var counts = await db.IntegrationInstallations.GroupBy(i => i.ConnectorKey).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var cards = await AllCardsAsync(db, catalog, svc, counts, ct);
            if (!string.IsNullOrWhiteSpace(category)) cards = cards.Where(c => c.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                cards = cards.Where(c => c.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || c.Summary.Contains(term, StringComparison.OrdinalIgnoreCase)
                                         || c.Category.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            var categories = (await AllCardsAsync(db, catalog, svc, counts, ct)).Select(c => c.Category).Distinct().Order().ToList();
            return Results.Ok(new { items = cards, categories });
        }).RequirePermission(Permissions.IntegrationsRead);

        market.MapGet("/connectors/{key}", async (string key, PrudenceDbContext db, ConnectorCatalog catalog, IntegrationService svc, OAuthClients oauth, CancellationToken ct) =>
        {
            var (connector, custom) = await svc.FindInstallableAsync(key, ct);
            var manifest = connector?.Manifest ?? catalog.Planned.FirstOrDefault(p => p.Key == key);
            if (manifest is null) return Problems.NotFound("Connector");
            var installs = await db.IntegrationInstallations.Where(i => i.ConnectorKey == key).OrderBy(i => i.CreatedAt)
                .Select(i => new { i.Id, i.DisplayName, i.Status, i.Identity, i.LastCheckedAt }).ToListAsync(ct);
            var card = Card(manifest, svc, custom is not null, installs.Count);
            return Results.Ok(new ConnectorDetail(card, manifest,
                IntegrationService.IsOAuth(manifest) ? oauth.RedirectUri : null,
                installs.Select(i => new InstallationSummary(i.Id, i.DisplayName, IntegrationService.StatusName(i.Status), i.Identity, i.LastCheckedAt)).ToList()));
        }).RequirePermission(Permissions.IntegrationsRead);

        // ---------- Installations ----------
        g.MapGet("", async (PrudenceDbContext db, IntegrationService svc, CancellationToken ct) =>
        {
            var installs = await db.IntegrationInstallations.OrderBy(i => i.CreatedAt).ToListAsync(ct);
            var dtos = new List<InstallationDto>();
            var counts = await CountsAsync(db, null, ct);
            var names = await AuditEndpoints.ActorNames(db, installs.Select(i => (Guid?)i.CreatedByUserId), ct);
            var latest = await LatestCustomVersionsAsync(db, ct);
            foreach (var i in installs)
            {
                var connector = await svc.ResolveAsync(i, ct);
                dtos.Add(ToDto(i, connector, counts.GetValueOrDefault(i.Id) ?? new ResourceCounts(0, 0, 0, 0, 0, 0), names, latest));
            }
            return Results.Ok(dtos);
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapGet("/{id:guid}", async (Guid id, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            return Results.Ok(await DetailAsync(db, svc, actor, i, ct));
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapPost("", async (InstallRequest req, PrudenceDbContext db, IntegrationService svc, SecretProtector secrets, OAuthClients oauth,
            ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var v = new Validator().Required("connectorKey", req.ConnectorKey, 80).Optional("displayName", req.DisplayName, 120);
            if (!v.IsValid) return v.Problem();
            var (connector, custom) = await svc.FindInstallableAsync(req.ConnectorKey!, ct);
            if (connector is null) return Problems.NotFound("Connector");
            var manifest = connector.Manifest;
            var (availability, note) = svc.AvailabilityOf(manifest);
            if (availability != ConnectorAvailability.Available)
                return Results.Problem(statusCode: 409, title: "Connector not available", detail: note ?? "This connector cannot be installed yet.");

            var (configErrors, config) = svc.ValidateConfig(manifest, req.Config);
            var isOAuth = IntegrationService.IsOAuth(manifest);
            var (credErrors, credentials) = isOAuth ? (new Dictionary<string, string>(), new Dictionary<string, string>())
                : IntegrationService.ValidateCredentials(manifest, req.Credentials);
            foreach (var (k, m) in configErrors.Concat(credErrors)) v.Add(k, m);
            if (!v.IsValid) return v.Problem();

            var name = string.IsNullOrWhiteSpace(req.DisplayName) ? manifest.Name : req.DisplayName.Trim();
            var installation = new IntegrationInstallation(actor.OrganizationId!.Value, manifest.Key, manifest.Version, name,
                config.ToJsonString(), actor.UserId!.Value, custom?.Id);

            if (isOAuth)
            {
                db.IntegrationInstallations.Add(installation);
                var url = StartOAuth(db, oauth, secrets, actor, installation, manifest);
                audit.Record("integration.installed", "integration", installation.Id.ToString(), $"Started installing {manifest.Name} (awaiting authorization)",
                    new() { ["connector"] = manifest.Key, ["version"] = manifest.Version });
                await db.SaveChangesAsync(ct);
                return Results.Created($"/api/integrations/{installation.Id}", new { installationId = installation.Id, check = (ConnectionCheck?)null, authorizationUrl = url });
            }

            // Test before saving: a failed check returns the reason and stores nothing.
            var check = await svc.GuardedCheckAsync(connector, svc.CreateContext(credentials, config), ct);
            if (!check.Ok)
                return Results.Problem(statusCode: 422, title: "Connection check failed", detail: check.Message,
                    extensions: new Dictionary<string, object?> { ["check"] = check });

            db.IntegrationInstallations.Add(installation);
            installation.SetCredentials(secrets.ProtectDictionary(credentials, IntegrationService.SecretContext(installation.OrganizationId, installation.Id)),
                IntegrationService.Hints(manifest, credentials));
            installation.RecordCheck(true, "ok", check.Message, check.Identity, check.GrantedScopes, check.Warnings);
            audit.Record("integration.installed", "integration", installation.Id.ToString(), $"Installed {manifest.Name} as {check.Identity}",
                new() { ["connector"] = manifest.Key, ["version"] = manifest.Version, ["identity"] = check.Identity });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/integrations/{installation.Id}", new { installationId = installation.Id, check, authorizationUrl = (string?)null });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPut("/{id:guid}", async (Guid id, UpdateRequest req, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.IsDemo) return Problems.Conflict(IntegrationService.DemoNotAvailable);
            var connector = await svc.ResolveAsync(i, ct);
            if (connector is null) return Problems.Conflict("The connector version this integration uses is no longer available.");
            var v = new Validator().Required("displayName", req.DisplayName, 120);
            var (configErrors, config) = svc.ValidateConfig(connector.Manifest, req.Config);
            foreach (var (k, m) in configErrors) v.Add(k, m);
            if (!v.IsValid) return v.Problem();

            var configChanged = !JsonNode.DeepEquals(config, IntegrationService.ParseConfig(i.ConfigJson));
            i.Rename(req.DisplayName!);
            ConnectionCheck? check = null;
            if (configChanged)
            {
                i.UpdateConfig(config.ToJsonString());
                if (i.Status != InstallationStatus.Disabled) (check, _) = await svc.CheckAsync(i, ct);
            }
            audit.Record("integration.updated", "integration", i.Id.ToString(), configChanged ? $"Changed settings of {i.DisplayName}" : $"Renamed integration to {i.DisplayName}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { installation = await DetailAsync(db, svc, actor, i, ct), check });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPost("/{id:guid}/check", async (Guid id, PrudenceDbContext db, IntegrationService svc, NotificationPublisher notify, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.Status == InstallationStatus.Disabled) return Problems.Conflict("Enable the integration before testing it.");
            var before = i.Status;
            var (check, changed) = await svc.CheckAsync(i, ct);
            audit.Record("integration.checked", "integration", i.Id.ToString(), $"Tested {i.DisplayName}: {check.Message}",
                new() { ["status"] = IntegrationService.StatusName(check.Status) });
            if (changed) await StageHealthChangeAsync(db, notify, i, before, check, ct);
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            return Results.Ok(new { check, installation = await DetailAsync(db, svc, actor, i, ct) });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPost("/{id:guid}/discover", async (Guid id, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.Status != InstallationStatus.Connected) return Problems.Conflict("Discovery needs a connected integration. Test the connection first.");
            var outcome = await svc.DiscoverAsync(i, ct);
            if (!outcome.Ok)
            {
                await db.SaveChangesAsync(ct);
                return Results.Problem(statusCode: 422, title: "Discovery failed", detail: outcome.Failure!.Message,
                    extensions: new Dictionary<string, object?> { ["check"] = outcome.Failure });
            }
            audit.Record("integration.discovered", "integration", i.Id.ToString(),
                $"Discovered {outcome.Found} resources in {i.DisplayName} ({outcome.Added} new, {outcome.Missing} no longer visible)",
                new() { ["found"] = outcome.Found.ToString(), ["added"] = outcome.Added.ToString(), ["missing"] = outcome.Missing.ToString() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { outcome.Found, outcome.Added, outcome.Missing, outcome.Truncated, outcome.Limitations, installation = await DetailAsync(db, svc, actor, i, ct) });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapGet("/{id:guid}/resources", async (Guid id, string? q, string? type, string? access, bool? selected, int? page, int? pageSize, PrudenceDbContext db, CancellationToken ct) =>
        {
            if (!await db.IntegrationInstallations.AnyAsync(x => x.Id == id, ct)) return Problems.NotFound("Integration");
            var p = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? 50, 1, 200);
            var query = db.DiscoveredResources.Where(r => r.InstallationId == id);
            var types = await query.Select(r => r.Type).Distinct().OrderBy(t => t).ToListAsync(ct);
            if (!string.IsNullOrWhiteSpace(type)) query = query.Where(r => r.Type == type);
            if (!string.IsNullOrWhiteSpace(access)) query = query.Where(r => r.Access == access);
            if (selected is { } s) query = query.Where(r => r.Selected == s);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(r => EF.Functions.ILike(r.Name, $"%{EscapeLike(q.Trim())}%"));
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(r => r.Present).ThenBy(r => r.Type).ThenBy(r => r.Name).ThenBy(r => r.Id)
                .Skip((p - 1) * size).Take(size).ToListAsync(ct);
            return Results.Ok(new ResourcePage(rows.Select(r => new ResourceDto(r.Id, r.Key, r.Name, r.Type, r.Access, r.ParentKey, r.Url, r.EstimatedCount,
                r.LimitationReason, r.FieldsJson is null ? null : JsonNode.Parse(r.FieldsJson), r.Selected, r.Present, r.FirstSeenAt, r.LastSeenAt)).ToList(),
                total, p, size, types));
        }).RequirePermission(Permissions.IntegrationsRead);

        g.MapPut("/{id:guid}/resources/selection", async (Guid id, SelectionRequest req, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            var keys = req.Keys?.Distinct().Take(1000).ToList() ?? [];
            if (keys.Count == 0) return new Validator().Must(false, "keys", "Choose at least one resource.").Problem();
            var rows = await db.DiscoveredResources.Where(r => r.InstallationId == id && keys.Contains(r.Key)).ToListAsync(ct);
            var changed = 0;
            var refused = 0;
            foreach (var r in rows)
            {
                var before = r.Selected;
                r.Select(req.Selected);
                if (req.Selected && !r.Selected) refused++;
                if (before != r.Selected) changed++;
            }
            if (changed > 0)
                audit.Record(req.Selected ? "integration.resources_selected" : "integration.resources_deselected", "integration", i.Id.ToString(),
                    $"{(req.Selected ? "Selected" : "Deselected")} {changed} resource(s) in {i.DisplayName} for synchronization");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { changed, refused, notFound = keys.Count - rows.Count });
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapPut("/{id:guid}/credentials", async (Guid id, CredentialsRequest req, PrudenceDbContext db, IntegrationService svc, SecretProtector secrets,
            ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.IsDemo) return Problems.Conflict(IntegrationService.DemoNotAvailable);
            var connector = await svc.ResolveAsync(i, ct);
            if (connector is null) return Problems.Conflict("The connector version this integration uses is no longer available.");
            if (IntegrationService.IsOAuth(connector.Manifest)) return Problems.Conflict("This integration uses OAuth. Use Reconnect to authorize again.");
            var (errors, credentials) = IntegrationService.ValidateCredentials(connector.Manifest, req.Credentials);
            if (errors.Count > 0)
            {
                var v = new Validator();
                foreach (var (k, m) in errors) v.Add(k, m);
                return v.Problem();
            }
            // Never replace working credentials with broken ones.
            var check = await svc.GuardedCheckAsync(connector, svc.CreateContext(credentials, IntegrationService.ParseConfig(i.ConfigJson)), ct);
            if (!check.Ok)
                return Results.Problem(statusCode: 422, title: "The new credentials did not work", detail: check.Message + " The existing credentials were kept.",
                    extensions: new Dictionary<string, object?> { ["check"] = check });

            i.SetCredentials(secrets.ProtectDictionary(credentials, IntegrationService.SecretContext(i.OrganizationId, i.Id)), IntegrationService.Hints(connector.Manifest, credentials));
            if (i.Status != InstallationStatus.Disabled) i.RecordCheck(true, "ok", check.Message, check.Identity, check.GrantedScopes, check.Warnings);
            audit.Record("integration.credentials_rotated", "integration", i.Id.ToString(), $"Replaced the credentials of {i.DisplayName}",
                new() { ["identity"] = check.Identity });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { check, installation = await DetailAsync(db, svc, actor, i, ct) });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPost("/{id:guid}/disable", async (Guid id, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.Status != InstallationStatus.Disabled)
            {
                i.Disable();
                audit.Record("integration.disabled", "integration", i.Id.ToString(), $"Disabled {i.DisplayName}");
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(await DetailAsync(db, svc, actor, i, ct));
        }).RequirePermission(Permissions.IntegrationsManage);

        g.MapPost("/{id:guid}/enable", async (Guid id, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.Status != InstallationStatus.Disabled) return Results.Ok(await DetailAsync(db, svc, actor, i, ct));
            i.Enable();
            ConnectionCheck? check = null;
            if (i.EncryptedCredentials is not null) (check, _) = await svc.CheckAsync(i, ct);
            audit.Record("integration.enabled", "integration", i.Id.ToString(), $"Enabled {i.DisplayName}" + (check is null ? "" : $": {check.Message}"));
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, svc, actor, i, ct));
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapPost("/{id:guid}/upgrade", async (Guid id, PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.IsDemo) return Problems.Conflict(IntegrationService.DemoNotAvailable);
            if (i.CustomConnectorId is not { } customId) return Problems.Conflict("Built-in connectors are upgraded with PRUDENCE itself.");
            var custom = await db.CustomConnectors.SingleAsync(c => c.Id == customId, ct);
            if (custom.PublishedVersion is null || custom.PublishedVersion == i.ConnectorVersion) return Problems.Conflict("Already on the latest published version.");
            var from = i.ConnectorVersion;
            i.PinVersion(custom.PublishedVersion);
            var connector = await svc.ResolveAsync(i, ct);
            if (connector is null) return Problems.Conflict("The published version could not be loaded.");
            var (errors, config) = svc.ValidateConfig(connector.Manifest, IntegrationService.ParseConfig(i.ConfigJson).ToDictionary(kv => kv.Key, kv => (string?)kv.Value?.ToString()));
            if (errors.Count == 0) i.UpdateConfig(config.ToJsonString());
            ConnectionCheck? check = null;
            if (i.Status != InstallationStatus.Disabled) (check, _) = await svc.CheckAsync(i, ct);
            audit.Record("integration.upgraded", "integration", i.Id.ToString(), $"Upgraded {i.DisplayName} from {from} to {i.ConnectorVersion}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { check, installation = await DetailAsync(db, svc, actor, i, ct) });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        g.MapDelete("/{id:guid}", async (Guid id, PrudenceDbContext db, IntegrationService svc, SecretProtector secrets, OAuthClients oauth, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            var connector = await svc.ResolveAsync(i, ct);
            bool? revoked = null;
            if (connector is not null && IntegrationService.IsOAuth(connector.Manifest) && i.EncryptedCredentials is not null)
            {
                try
                {
                    var creds = secrets.UnprotectDictionary(i.EncryptedCredentials, IntegrationService.SecretContext(i.OrganizationId, i.Id));
                    var token = creds.GetValueOrDefault("refresh_token") ?? creds.GetValueOrDefault("access_token");
                    revoked = token is not null && await oauth.RevokeAsync(connector.Manifest.Auth.OAuth!, token, ct);
                }
                catch (SecretDecryptionException) { revoked = false; }
            }
            var resourceCount = await db.DiscoveredResources.CountAsync(r => r.InstallationId == id, ct);
            var recordCount = await db.RawRecords.LongCountAsync(r => r.InstallationId == id, ct);
            db.IntegrationInstallations.Remove(i);
            audit.Record("integration.removed", "integration", i.Id.ToString(), $"Removed {i.DisplayName}",
                new() { ["connector"] = i.ConnectorKey, ["resources_deleted"] = resourceCount.ToString(), ["records_deleted"] = recordCount.ToString(), ["provider_token_revoked"] = revoked?.ToString().ToLowerInvariant() ?? "not_applicable" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { removed = true, resourcesDeleted = resourceCount, recordsDeleted = recordCount, providerTokenRevoked = revoked });
        }).RequirePermission(Permissions.IntegrationsManage);

        // ---------- OAuth ----------
        g.MapPost("/{id:guid}/oauth/start", async (Guid id, OAuthStartBody? body, PrudenceDbContext db, IntegrationService svc, SecretProtector secrets, OAuthClients oauth,
            ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Integration");
            if (i.IsDemo) return Problems.Conflict(IntegrationService.DemoNotAvailable);
            var connector = await svc.ResolveAsync(i, ct);
            if (connector is null || !IntegrationService.IsOAuth(connector.Manifest)) return Problems.Conflict("This integration does not use OAuth.");
            var (availability, note) = svc.AvailabilityOf(connector.Manifest);
            if (availability != ConnectorAvailability.Available) return Results.Problem(statusCode: 409, title: "OAuth not configured", detail: note);
            if (i.Status == InstallationStatus.Disabled) return Problems.Conflict("Enable the integration before reconnecting it.");
            var scopes = connector.Manifest.Auth.Scopes.ToList();
            if (body?.Access == "scheduling")
            {
                // Write access is requested separately, only when someone asks for it, on top of the read scopes already granted.
                if (connector is not Prudence.Connectors.Sdk.ICalendarWriter writer) return Problems.Conflict("This integration has no scheduling access to grant.");
                scopes.Add(writer.WriteScope);
                audit.Record("integration.scheduling_requested", "integration", i.Id.ToString(), $"Requested scheduling access for {i.DisplayName}");
            }
            else if (body?.Access is { Length: > 0 }) return Problems.Conflict("Unknown access level.");
            var url = StartOAuth(db, oauth, secrets, actor, i, connector.Manifest, scopes);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { authorizationUrl = url });
        }).RequirePermission(Permissions.IntegrationsManage).RequireRateLimiting("connector");

        // The provider redirects the browser here without our access token, so this endpoint is anonymous and is authenticated
        // by the single-use, hashed, 10-minute state value that is bound to the organization, user and installation.
        app.MapGet(OAuthClients.CallbackPath, async (string? state, string? code, string? error, PrudenceDbContext db, HttpCurrentActor actor,
            IntegrationService svc, SecretProtector secrets, OAuthClients oauth, AuditWriter audit, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(state) || state.Length > 200) return Results.Redirect("/app/integrations?oauth=error&reason=invalid_state");
            var pending = await db.OAuthAuthorizations.SingleOrDefaultAsync(a => a.StateHash == TokenHashing.Hash(state), ct);
            if (pending is null || !pending.IsUsable(DateTimeOffset.UtcNow)) return Results.Redirect("/app/integrations?oauth=error&reason=expired_state");
            pending.Consume();
            await db.SaveChangesAsync(ct);

            // Act as the person who started the flow, in their organization — but only if they still hold the permission.
            var membership = await db.Memberships.IgnoreQueryFilters()
                .SingleOrDefaultAsync(m => m.OrganizationId == pending.OrganizationId && m.UserId == pending.UserId, ct);
            if (membership is null || !Permissions.Has(membership.Role, Permissions.IntegrationsManage))
                return Results.Redirect("/app/integrations?oauth=error&reason=permission");
            actor.OverrideOrganizationId = pending.OrganizationId;
            actor.OverrideUserId = pending.UserId;

            var target = $"/app/integrations/{pending.InstallationId}";
            var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == pending.InstallationId, ct);
            if (i is null) return Results.Redirect("/app/integrations?oauth=error&reason=removed");
            if (!string.IsNullOrEmpty(error))
            {
                audit.Record("integration.authorization_denied", "integration", i.Id.ToString(), $"Authorization for {i.DisplayName} was not granted ({Short(error)})");
                await db.SaveChangesAsync(ct);
                return Results.Redirect($"{target}?oauth=error&reason={Uri.EscapeDataString(Short(error))}");
            }
            var connector = await svc.ResolveAsync(i, ct);
            if (connector is null || string.IsNullOrEmpty(code)) return Results.Redirect($"{target}?oauth=error&reason=invalid_response");

            OAuthTokens tokens;
            try
            {
                var verifier = secrets.Unprotect(pending.ProtectedVerifier, $"oauth:{pending.StateHash}");
                tokens = await oauth.ExchangeCodeAsync(connector.Manifest.Auth.OAuth!, code, verifier, ct);
            }
            catch (Exception ex) when (ex is ProviderException or SecretDecryptionException)
            {
                loggers.CreateLogger("Prudence.OAuth").LogWarning("OAuth code exchange failed for installation {Installation}: {Error}", i.Id, ex.Message);
                return Results.Redirect($"{target}?oauth=error&reason=exchange_failed");
            }

            var credentials = IntegrationService.OAuthCredentials(tokens, null);
            i.SetCredentials(secrets.ProtectDictionary(credentials, IntegrationService.SecretContext(i.OrganizationId, i.Id)),
                new Dictionary<string, string> { ["authorization"] = "OAuth consent" }, tokens.ExpiresAt);
            var (check, _) = await svc.CheckAsync(i, ct);
            audit.Record("integration.authorized", "integration", i.Id.ToString(),
                $"Authorized {i.DisplayName}" + (check.Ok ? $" as {check.Identity}" : $", but the check failed: {check.Message}"),
                new() { ["scopes"] = tokens.Scope });
            await db.SaveChangesAsync(ct);
            return Results.Redirect($"{target}?oauth={(check.Ok ? "connected" : "error&reason=check_failed")}");
        }).AllowAnonymous().WithTags("Integrations");
    }

    private static string Short(string s) => new(s.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').Take(60).ToArray());

    private static string StartOAuth(PrudenceDbContext db, OAuthClients oauth, SecretProtector secrets, ICurrentActor actor, IntegrationInstallation i, ConnectorManifest manifest, IReadOnlyList<string>? scopes = null)
    {
        var state = TokenHashing.NewToken();
        var (verifier, challenge) = OAuthClients.CreatePkce();
        var stateHash = TokenHashing.Hash(state);
        // The encrypted verifier is bound to the state hash, so it cannot be replayed against another authorization.
        db.OAuthAuthorizations.Add(new OAuthAuthorization(i.OrganizationId, actor.UserId!.Value, i.Id, stateHash,
            secrets.Protect(verifier, $"oauth:{stateHash}"), TimeSpan.FromMinutes(10)));
        return oauth.AuthorizationUrl(manifest.Auth.OAuth!, scopes ?? manifest.Auth.Scopes, state, challenge);
    }

    // ---------- Helpers ----------

    private static async Task<List<ConnectorCard>> AllCardsAsync(PrudenceDbContext db, ConnectorCatalog catalog, IntegrationService svc, Dictionary<string, int> counts, CancellationToken ct)
    {
        var cards = catalog.BuiltIn.Select(c => Card(c.Manifest, svc, false, counts.GetValueOrDefault(c.Manifest.Key))).ToList();
        var customs = await db.CustomConnectors.Include(c => c.Versions).Where(c => c.PublishedVersion != null).ToListAsync(ct);
        foreach (var custom in customs)
        {
            var (connector, _) = await svc.FindInstallableAsync(Prudence.Connectors.BuiltIn.DeclarativeConnector.KeyPrefix + custom.Key, ct);
            if (connector is not null) cards.Add(Card(connector.Manifest, svc, true, counts.GetValueOrDefault(connector.Manifest.Key)));
        }
        cards.AddRange(catalog.Planned.Select(p => Card(p, svc, false, 0)));
        return cards
            .OrderBy(c => c.Availability switch { "available" => 0, "requires_configuration" => 1, _ => 2 })
            .ThenBy(c => c.Custom ? 1 : 0)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ConnectorCard Card(ConnectorManifest m, IntegrationService svc, bool custom, int installed)
    {
        var (availability, note) = svc.AvailabilityOf(m);
        return new ConnectorCard(m.Key, m.Name, m.Version, m.Category, m.Publisher, m.Summary, m.Auth.Kind,
            IntegrationService.StatusName(availability), note, m.PlannedMilestone, m.Capabilities, custom, installed);
    }

    private static async Task<Dictionary<Guid, ResourceCounts?>> CountsAsync(PrudenceDbContext db, Guid? installationId, CancellationToken ct)
    {
        var query = db.DiscoveredResources.AsQueryable();
        if (installationId is { } id) query = query.Where(r => r.InstallationId == id);
        var rows = await query.GroupBy(r => r.InstallationId).Select(x => new
        {
            x.Key,
            Total = x.Count(r => r.Present),
            Available = x.Count(r => r.Present && r.Access == "available"),
            Limited = x.Count(r => r.Present && r.Access == "limited"),
            Unavailable = x.Count(r => r.Present && r.Access == "unavailable"),
            Selected = x.Count(r => r.Present && r.Selected),
            Missing = x.Count(r => !r.Present),
        }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Key, r => (ResourceCounts?)new ResourceCounts(r.Total, r.Available, r.Limited, r.Unavailable, r.Selected, r.Missing));
    }

    private static async Task<Dictionary<Guid, string?>> LatestCustomVersionsAsync(PrudenceDbContext db, CancellationToken ct) =>
        await db.CustomConnectors.ToDictionaryAsync(c => c.Id, c => c.PublishedVersion, ct);

    private static InstallationDto ToDto(IntegrationInstallation i, IConnector? connector, ResourceCounts counts, Dictionary<Guid, string> names, Dictionary<Guid, string?> latest)
    {
        var m = connector?.Manifest;
        return new(
        i.Id, i.ConnectorKey, m?.Name ?? i.ConnectorKey, i.ConnectorVersion,
        i.CustomConnectorId is { } cid ? latest.GetValueOrDefault(cid) : i.ConnectorVersion,
        m?.Category ?? "Unknown", m?.Auth.Kind ?? "unknown", i.CustomConnectorId is not null, i.DisplayName,
        IntegrationService.StatusName(i.Status),
        new HealthDto(i.LastCheckStatus, i.LastCheckMessage, i.LastCheckedAt, i.LastSuccessAt, i.ConsecutiveFailures),
        i.Identity, i.GrantedScopes, i.Warnings, IntegrationService.ParseConfig(i.ConfigJson), i.CredentialHints,
        i.CredentialsUpdatedAt, i.CredentialsExpireAt, i.LastDiscoveredAt, i.DiscoveryLimitations, counts, i.CreatedAt,
        names.GetValueOrDefault(i.CreatedByUserId), i.DisabledAt,
        new SyncSummary(connector is ISyncSource && !i.IsDemo, i.SyncIntervalMinutes, i.LastSyncAt, i.LastSyncStatus, i.LastSyncSucceededAt), i.IsDemo);
    }

    private static async Task<InstallationDetail> DetailAsync(PrudenceDbContext db, IntegrationService svc, ICurrentActor actor, IntegrationInstallation i, CancellationToken ct)
    {
        var connector = await svc.ResolveAsync(i, ct);
        var counts = (await CountsAsync(db, i.Id, ct)).GetValueOrDefault(i.Id) ?? new ResourceCounts(0, 0, 0, 0, 0, 0);
        var names = await AuditEndpoints.ActorNames(db, [i.CreatedByUserId], ct);
        var latest = await LatestCustomVersionsAsync(db, ct);
        var activity = new List<ActivityDto>();
        if (actor.Has(Permissions.AuditRead))
        {
            var target = i.Id.ToString();
            var events = await db.AuditEvents.Where(a => a.TargetType == "integration" && a.TargetId == target)
                .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(20).ToListAsync(ct);
            var actorNames = await AuditEndpoints.ActorNames(db, events.Select(e => e.ActorUserId), ct);
            activity = events.Select(e => new ActivityDto(e.OccurredAt, e.Action,
                e.ActorUserId is { } uid ? actorNames.GetValueOrDefault(uid) : e.ActorKind == "system" ? "PRUDENCE (automatic)" : null, e.Summary)).ToList();
        }
        var manifest = connector?.Manifest;
        return new InstallationDetail(ToDto(i, connector, counts, names, latest), manifest!,
            i.SchemasJson is null ? null : JsonNode.Parse(i.SchemasJson), activity);
    }

    /// <summary>Notifies everyone who can manage integrations when an integration changes health.</summary>
    public static async Task StageHealthChangeAsync(PrudenceDbContext db, NotificationPublisher notify, IntegrationInstallation i, InstallationStatus before, ConnectionCheck check, CancellationToken ct)
    {
        if (i.Status == before) return;
        var managers = await db.Memberships.Select(m => new { m.UserId, m.Role }).ToListAsync(ct);
        var recovered = i.Status == InstallationStatus.Connected;
        foreach (var m in managers.Where(m => Permissions.Has(m.Role, Permissions.IntegrationsManage)))
            notify.Stage(m.UserId, recovered ? Severity.Notice : Severity.Warning, "integrations",
                recovered ? $"{i.DisplayName} is connected again" : $"{i.DisplayName} needs attention",
                check.Message, $"/app/integrations/{i.Id}");
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

public sealed record OAuthStartBody(string? Access);
