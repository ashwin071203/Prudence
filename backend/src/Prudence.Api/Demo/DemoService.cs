using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Ingestion;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Integrations;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Demo;

public sealed class DemoOptions
{
    /// <summary>Process a new demo organization in the background right after it is created (off in tests, which drive it directly).</summary>
    public bool PrepareInBackground { get; set; } = true;
}

/// <summary>
/// Creates the fictional Shopping App demo organization: the scenario's provider-shaped records are stored under
/// demo integrations exactly as a sync would store them, then processed by the ordinary pipeline. Nothing is sent to
/// or read from a real provider.
/// </summary>
public sealed class DemoService(PrudenceDbContext db, HttpCurrentActor actor, AuditWriter audit)
{
    public const string Trigger = "demo";

    public async Task<Organization> CreateAsync(Guid userId, string timeZone, CancellationToken ct)
    {
        var name = $"{DemoScenario.Company} — Shopping App (demo)";
        var baseSlug = "brightcart-demo";
        var slug = baseSlug;
        for (var i = 2; await db.Organizations.AnyAsync(o => o.Slug == slug, ct); i++) slug = $"{baseSlug}-{i}";
        var org = new Organization(name, slug, timeZone, Prudence.Domain.Common.DataOrigin.Demo);
        db.AddRange(org, new Membership(org.Id, userId, Role.Owner));
        actor.OverrideOrganizationId = org.Id;
        actor.OverrideUserId = userId;
        foreach (var (team, description) in DemoScenario.Teams) db.Teams.Add(new Team(org.Id, team, description));
        audit.Record("organization.created", "organization", org.Id.ToString(), $"Created the demo organization {org.Name} (fictional data)");

        var scenario = new DemoScenario(DateTimeOffset.UtcNow);
        foreach (var spec in scenario.Build()) Load(org.Id, userId, spec);
        audit.Record("demo.loaded", "organization", org.Id.ToString(),
            "Loaded the fictional Shopping App scenario into demo integrations. No provider was contacted.");
        await db.SaveChangesAsync(ct);
        return org;
    }

    private void Load(Guid orgId, Guid userId, DemoIntegration spec)
    {
        var now = DateTimeOffset.UtcNow;
        var installation = new IntegrationInstallation(orgId, spec.ConnectorKey, "1.0.0", spec.DisplayName, spec.Config.ToJsonString(), userId);
        installation.MarkDemo();
        installation.RecordCheck(true, "ok", Integrations.IntegrationService.DemoCheckMessage, DemoSandboxHandler.SandboxIdentity, spec.Scopes,
            ["Demo integration: its data is fictional and approved writes go to the PRUDENCE demo sandbox."]);
        installation.RecordDiscovery(["Demo integration: resources are fixed by the scenario."], "{}");
        db.IntegrationInstallations.Add(installation);
        foreach (var r in spec.Resources)
        {
            var row = new Prudence.Domain.Integrations.DiscoveredResource(orgId, installation.Id, r.Key);
            row.Update(r.Name, r.Type, "available", null, r.ProviderId, r.Url, spec.Records.Count(x => x.ResourceKey == r.Key), null, null);
            row.Select(true);
            db.DiscoveredResources.Add(row);
        }

        var job = new SyncJob(orgId, installation.Id, SyncModesKnown.FullRefresh, Trigger, userId, []);
        job.Begin(spec.Resources.Count);
        foreach (var r in spec.Resources)
        {
            var records = spec.Records.Where(x => x.ResourceKey == r.Key).ToList();
            foreach (var rec in records) Store(installation, job.Id, rec, now);
            job.Count(records.Count, records.Count, 0, 0, 0);
            job.CompleteResource(new SyncResourceResult(r.Key, r.Name, "succeeded", records.Count, records.Count, 0, 0, null));
        }
        job.Finish(SyncJobStatus.Succeeded, "Loaded the fictional demo scenario. No provider was contacted.");
        installation.RecordSync(SyncJobStatus.Succeeded, job.FinishedAt!.Value, true);
        db.SyncJobs.Add(job);
    }

    private RawRecord Store(IntegrationInstallation installation, Guid jobId, DemoRecord rec, DateTimeOffset now, RawRecord? existing = null)
    {
        var record = existing ?? new RawRecord(installation.OrganizationId, installation.Id, rec.ResourceKey, rec.Stream, rec.ExternalId);
        if (existing is null) db.RawRecords.Add(record);
        var json = rec.Data.ToJsonString();
        var previous = record.Apply(json, SyncEngine.Hash(json), rec.Title, rec.Url, rec.UpdatedAt, false,
            installation.ConnectorKey, installation.ConnectorVersion, jobId, SyncEngine.SearchText(rec.Title, rec.Data), now);
        if (previous is not null) db.RawRecordVersions.Add(previous);
        return record;
    }

    // ---------- Simulated changes in the demo Jira ----------

    public static readonly string[] JiraStatuses = ["To Do", "In Progress", "Blocked", "Done"];

    public sealed record ChangeResult(string Key, string From, string To, string Where);

    /// <summary>
    /// Plays the part of a person working in the demo Jira: changes an issue's status. Issues created by an approved
    /// plan live in the sandbox; the scenario's own issues live in the demo Jira's records. Either way the change is
    /// then stored as the next demo sync would store it, so PRUDENCE sees it through its normal pipeline.
    /// </summary>
    public async Task<ChangeResult?> ChangeJiraStatusAsync(Guid orgId, Guid userId, string key, string status, CancellationToken ct)
    {
        var jira = await db.IntegrationInstallations.SingleOrDefaultAsync(i => i.IsDemo && i.ConnectorKey == "jira", ct);
        if (jira is null) return null;
        var now = DateTimeOffset.UtcNow;
        var by = new JsonObject { ["accountId"] = "demo-presenter", ["displayName"] = "Demo presenter" };

        JsonObject issue;
        string where;
        var item = await db.DemoSandboxItems.SingleOrDefaultAsync(i => i.InstallationId == jira.Id && i.Kind == DemoSandboxKinds.JiraIssue && i.Key == key, ct);
        RawRecord? record;
        if (item is not null)
        {
            issue = (JsonObject)JsonNode.Parse(item.Json)!;
            record = await db.RawRecords.SingleOrDefaultAsync(r => r.InstallationId == jira.Id && r.Stream == "issues" && r.ExternalId == item.ExternalId, ct);
            where = "sandbox";
        }
        else
        {
            record = await db.RawRecords.SingleOrDefaultAsync(r => r.InstallationId == jira.Id && r.Stream == "issues" && r.Title != null && r.Title.StartsWith(key + " "), ct);
            if (record is null) return null;
            issue = (JsonObject)JsonNode.Parse(record.Data)!;
            where = "scenario";
        }

        var fields = (JsonObject)issue["fields"]!;
        var from = (fields["status"] as JsonObject).Str("name") ?? "To Do";
        if (from == status) return new ChangeResult(key, from, status, where);
        fields["status"] = DemoSandboxHandler.JiraStatus(status);
        fields["updated"] = JiraTime(now);
        fields["resolution"] = status == "Done" ? new JsonObject { ["name"] = "Done" } : null;
        fields["resolutiondate"] = status == "Done" ? JiraTime(now) : null;
        var changelog = issue["changelog"] as JsonObject ?? (JsonObject)(issue["changelog"] = new JsonObject { ["histories"] = new JsonArray() });
        var histories = changelog["histories"] as JsonArray ?? (JsonArray)(changelog["histories"] = new JsonArray());
        histories.Add(new JsonObject
        {
            ["id"] = $"demo{now.ToUnixTimeMilliseconds()}", ["created"] = JiraTime(now), ["author"] = by,
            ["items"] = new JsonArray(new JsonObject { ["field"] = "status", ["fieldtype"] = "jira", ["fromString"] = from, ["toString"] = status }),
        });
        item?.Replace(issue.ToJsonString());

        // The next demo sync: the changed issue is stored as a sync would store it (sandbox-created issues appear for the first time).
        var job = new SyncJob(orgId, jira.Id, SyncModesKnown.Incremental, Trigger, userId, [$"project:{DemoScenario.ProjectKey}"]);
        job.Begin(1);
        var keyText = issue.Str("key") ?? key;
        var title = $"{keyText} {fields.Str("summary")}";
        var isNew = record is null;
        Store(jira, job.Id, new DemoRecord($"project:{DemoScenario.ProjectKey}", "issues", issue.Str("id")!, issue, title,
            $"{DemoScenario.JiraSite}/browse/{keyText}", fields.Str("updated")), now, record);
        job.Count(1, isNew ? 1 : 0, isNew ? 0 : 1, 0, 0);
        job.CompleteResource(new SyncResourceResult($"project:{DemoScenario.ProjectKey}", $"Shopping App ({DemoScenario.ProjectKey})", "succeeded", 1, isNew ? 1 : 0, isNew ? 0 : 1, 0, null));
        job.Finish(SyncJobStatus.Succeeded, $"Demo change: {keyText} moved from {from} to {status}. No provider was contacted.");
        jira.RecordSync(SyncJobStatus.Succeeded, job.FinishedAt!.Value, true);
        db.SyncJobs.Add(job);
        audit.Record("demo.simulated_change", "integration", jira.Id.ToString(), $"Simulated in the demo Jira: {keyText} {from} → {status}",
            new() { ["key"] = keyText, ["from"] = from, ["to"] = status });
        await db.SaveChangesAsync(ct);
        return new ChangeResult(keyText, from, status, where);
    }

    private static string JiraTime(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture);
}

/// <summary>
/// Runs the ordinary pipeline for a demo organization right after it is created, so the walkthrough does not wait for
/// the periodic workers: normalization, event detection (which queues automatic investigations), predictions and
/// recommendations. Each step uses the same runners as the workers.
/// </summary>
public sealed class DemoPreparer(IServiceScopeFactory scopes, ILogger<DemoPreparer> log) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly ConcurrentDictionary<Guid, string> _phase = new();

    public void Enqueue(Guid orgId)
    {
        _phase[orgId] = "Waiting to start";
        _queue.Writer.TryWrite(orgId);
    }

    /// <summary>What preparation is doing for the organization now, or null when it is not running.</summary>
    public string? Phase(Guid orgId) => _phase.TryGetValue(orgId, out var p) ? p : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var org in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await PrepareAsync(org, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Demo preparation failed for {Organization}", org); }
            finally { _phase.TryRemove(org, out _); }
        }
    }

    public async Task PrepareAsync(Guid orgId, CancellationToken ct)
    {
        _phase[orgId] = "Processing records into the knowledge graph";
        var knowledge = scopes.CreateScope().ServiceProvider.GetRequiredService<Knowledge.KnowledgeWorker>();
        for (var i = 0; i < 200; i++)
        {
            var worked = await knowledge.ProcessOrganizationAsync(orgId, ct);
            if (!worked && await PendingAsync(orgId, ct) == 0) break;
            if (!worked) await Task.Delay(TimeSpan.FromSeconds(1), ct); // another instance holds the organization's lock
        }

        _phase[orgId] = "Detecting business events";
        await scopes.CreateScope().ServiceProvider.GetRequiredService<Agents.IntelligenceWorker>().ProcessEventsAsync(orgId, ct);

        _phase[orgId] = "Training prediction models";
        using (var scope = Tenant(orgId))
            await scope.ServiceProvider.GetRequiredService<Predictions.PredictionRunner>().RunAsync(orgId, true, null, ct);

        _phase[orgId] = "Preparing recommendations";
        using (var scope = Tenant(orgId))
            await scope.ServiceProvider.GetRequiredService<Decisions.DecisionRunner>().RunAsync(orgId, ct);
        _phase.TryRemove(orgId, out _);
    }

    /// <summary>Re-runs normalization, events and recommendations after a simulated change.</summary>
    public async Task RefreshAsync(Guid orgId, CancellationToken ct)
    {
        var knowledge = scopes.CreateScope().ServiceProvider.GetRequiredService<Knowledge.KnowledgeWorker>();
        for (var i = 0; i < 20 && await knowledge.ProcessOrganizationAsync(orgId, ct); i++) { }
        await scopes.CreateScope().ServiceProvider.GetRequiredService<Agents.IntelligenceWorker>().ProcessEventsAsync(orgId, ct);
        using var scope = Tenant(orgId);
        await scope.ServiceProvider.GetRequiredService<Decisions.DecisionRunner>().RunAsync(orgId, ct);
    }

    private async Task<int> PendingAsync(Guid orgId, CancellationToken ct)
    {
        using var scope = Tenant(orgId);
        return await scope.ServiceProvider.GetRequiredService<PrudenceDbContext>().RawRecords.CountAsync(r => r.NormalizedVersion < r.Version, ct);
    }

    private IServiceScope Tenant(Guid orgId)
    {
        var scope = scopes.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<HttpCurrentActor>();
        actor.OverrideOrganizationId = orgId;
        actor.OverrideKind = "system";
        return scope;
    }
}
