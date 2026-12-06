using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Agents;
using Prudence.Api.Common;
using Prudence.Api.Knowledge;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Intelligence;

public static class IntelligenceEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapIntelligence(this WebApplication app)
    {
        MapEvents(app);
        MapInvestigations(app);
        MapAgents(app);
        McpServer.Map(app);
    }

    // ------------------------------------------------------------------ events

    private static object EventDto(BusinessEvent e, IReadOnlyDictionary<Guid, Domain.Knowledge.KnowledgeEntity> subjects) => new
    {
        e.Id, rule = e.RuleKey, ruleName = EventRules.Find(e.RuleKey)?.Name ?? e.RuleKey, e.Category, e.Kind, e.Certainty, e.Severity, e.Score,
        e.Title, e.Summary, e.Status, active = e.ClearedAt is null, e.OccurredAt, e.FirstDetectedAt, e.LastDetectedAt, e.Detections, e.ClearedAt,
        e.AcknowledgedAt, e.ResolvedAt, e.ResolutionNote, e.EscalatedAt, e.InvestigationId,
        subject = e.SubjectId is { } s && subjects.TryGetValue(s, out var en) ? KnowledgeDtos.Summary(en) : null,
    };

    private static void MapEvents(WebApplication app)
    {
        var g = app.MapGroup("/api/events").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Events");

        g.MapGet("", async (string? status, string? severity, string? category, string? rule, string? certainty, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            const int size = 50;
            var q = db.BusinessEvents.AsNoTracking();
            q = (status ?? "active") switch
            {
                "active" => q.Where(e => e.ClearedAt == null && (e.Status == EventStatuses.Open || e.Status == EventStatuses.Acknowledged)),
                "all" => q,
                var s => q.Where(e => e.Status == s),
            };
            if (!string.IsNullOrWhiteSpace(severity)) q = q.Where(e => e.Severity == severity);
            if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.Category == category);
            if (!string.IsNullOrWhiteSpace(rule)) q = q.Where(e => e.RuleKey == rule);
            if (!string.IsNullOrWhiteSpace(certainty)) q = q.Where(e => e.Certainty == certainty);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(e => e.ClearedAt == null).ThenByDescending(e => e.Score).ThenByDescending(e => e.LastDetectedAt)
                .Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var subjectIds = rows.Where(r => r.SubjectId != null).Select(r => r.SubjectId!.Value).Distinct().ToList();
            var subjects = await db.Entities.AsNoTracking().Where(e => subjectIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
            var activeCounts = await db.BusinessEvents.Where(e => e.ClearedAt == null && (e.Status == EventStatuses.Open || e.Status == EventStatuses.Acknowledged))
                .GroupBy(e => e.Severity).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var lastScan = await db.BusinessEvents.MaxAsync(e => (DateTimeOffset?)e.LastDetectedAt, ct);
            return Results.Ok(new { items = rows.Select(r => EventDto(r, subjects)), total, page = p, pageSize = size, activeBySeverity = activeCounts, lastDetectedAt = lastScan });
        });

        g.MapGet("/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var e = await db.BusinessEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return Problems.NotFound("Event");
            var evidence = JsonSerializer.Deserialize<List<EvidenceRef>>(e.Evidence, Json) ?? [];
            // Related: other active events whose subject is this subject or directly linked to it (correlation).
            var related = new List<BusinessEvent>();
            var history = new List<BusinessEvent>();
            var linkIds = new List<Guid>();
            if (e.SubjectId is { } sid)
            {
                linkIds = await db.Relationships.AsNoTracking().Where(r => (r.FromId == sid || r.ToId == sid) && r.ValidTo == null && r.RejectedAt == null)
                    .Select(r => r.FromId == sid ? r.ToId : r.FromId).Distinct().Take(300).ToListAsync(ct);
                related = await db.BusinessEvents.AsNoTracking().Where(x => x.Id != id && x.ClearedAt == null && x.SubjectId != null
                    && (linkIds.Contains(x.SubjectId.Value) || x.SubjectId == sid)).OrderByDescending(x => x.Score).Take(20).ToListAsync(ct);
                history = await db.BusinessEvents.AsNoTracking().Where(x => x.Id != id && x.SubjectId == sid && x.ClearedAt != null)
                    .OrderByDescending(x => x.FirstDetectedAt).Take(20).ToListAsync(ct);
            }
            else
            {
                history = await db.BusinessEvents.AsNoTracking().Where(x => x.Id != id && x.CorrelationKey == e.CorrelationKey).OrderByDescending(x => x.FirstDetectedAt).Take(20).ToListAsync(ct);
            }
            var ids = related.Concat(history).Append(e).Where(x => x.SubjectId != null).Select(x => x.SubjectId!.Value)
                .Concat(evidence.Where(v => v.Kind == "entity").Select(v => v.Id)).Distinct().ToList();
            var subjects = await db.Entities.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
            var memoryIds = evidence.Where(v => v.Kind == "memory").Select(v => v.Id).ToList();
            var memory = await db.MemoryItems.AsNoTracking().Where(m => memoryIds.Contains(m.Id)).Select(m => new { m.Id, m.RawRecordId, m.Text, m.OccurredAt, m.SourceUrl }).ToDictionaryAsync(m => m.Id, ct);
            var relIds = evidence.Where(v => v.Kind == "relationship").Select(v => v.Id).ToList();
            var rels = await db.Relationships.AsNoTracking().Where(r => relIds.Contains(r.Id)).Select(r => new { r.Id, r.SourceRecordId, r.FromId, r.ToId, r.Type }).ToDictionaryAsync(r => r.Id, ct);
            var rule = EventRules.Find(e.RuleKey);
            return Results.Ok(new
            {
                @event = EventDto(e, subjects),
                factors = JsonNode.Parse(e.ScoreFactors),
                data = JsonNode.Parse(e.Data),
                rule = rule is null ? null : new { rule.Key, rule.Name, rule.Description, rule.Basis },
                evidence = evidence.Select(v => new
                {
                    v.Kind, v.Id, v.Label,
                    entity = v.Kind == "entity" && subjects.TryGetValue(v.Id, out var en) ? KnowledgeDtos.Summary(en) : null,
                    recordId = v.Kind == "memory" && memory.TryGetValue(v.Id, out var m) ? m.RawRecordId : v.Kind == "relationship" && rels.TryGetValue(v.Id, out var r) ? r.SourceRecordId : null,
                    excerpt = v.Kind == "memory" && memory.TryGetValue(v.Id, out var mm) ? (mm.Text.Length > 400 ? mm.Text[..400] + "…" : mm.Text) : null,
                    relationship = v.Kind == "relationship" && rels.TryGetValue(v.Id, out var rr) ? new { from = rr.FromId, to = rr.ToId, type = rr.Type } : null,
                }),
                related = related.Select(x => EventDto(x, subjects)),
                history = history.Select(x => EventDto(x, subjects)),
                explanation = new
                {
                    kind = e.Kind == "raw" ? "Reported by a connected application." : "Derived by a PRUDENCE rule from synchronized data.",
                    certainty = e.Certainty == "confirmed" ? "Confirmed by structured data." : "A potential risk: based on a signal (for example a keyword match) that needs a person to confirm.",
                    severity = "Severity follows the score: 80+ critical, 60+ high, 40+ medium, 20+ low. The factors below add up to the score.",
                },
            });
        });

        IResult? Missing(BusinessEvent? e) => e is null ? Problems.NotFound("Event") : null;

        g.MapPost("/{id:guid}/acknowledge", async (Guid id, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var e = await db.BusinessEvents.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (Missing(e) is { } nf) return nf;
            e!.Acknowledge(actor.UserId!.Value, DateTimeOffset.UtcNow);
            audit.Record("event.acknowledged", "business_event", id.ToString(), $"Acknowledged: {e.Title}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);

        foreach (var (path, dismiss) in new[] { ("resolve", false), ("dismiss", true) })
            g.MapPost($"/{{id:guid}}/{path}", async (Guid id, NoteBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
            {
                var e = await db.BusinessEvents.SingleOrDefaultAsync(x => x.Id == id, ct);
                if (Missing(e) is { } nf) return nf;
                var note = body.Note?.Trim();
                var v = new Validator().Optional("note", note, 1000).Must(!dismiss || !string.IsNullOrEmpty(note), "note", "Say why this is not a real issue.");
                if (!v.IsValid) return v.Problem();
                e!.Resolve(actor.UserId!.Value, string.IsNullOrEmpty(note) ? null : note, DateTimeOffset.UtcNow, dismiss);
                audit.Record(dismiss ? "event.dismissed" : "event.resolved", "business_event", id.ToString(), $"{(dismiss ? "Dismissed" : "Resolved")}: {e.Title}", new() { ["note"] = note });
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            }).RequirePermission(Permissions.EventsManage);

        g.MapPost("/{id:guid}/reopen", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var e = await db.BusinessEvents.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (Missing(e) is { } nf) return nf;
            if (e!.ClearedAt is not null) return Problems.Conflict("The condition no longer holds, so this event cannot be reopened. It will be detected again if it recurs.");
            e.Reopen();
            audit.Record("event.reopened", "business_event", id.ToString(), $"Reopened: {e.Title}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);

        g.MapPost("/{id:guid}/investigate", async (Guid id, PrudenceDbContext db, InvestigationService service, ICurrentActor actor, CancellationToken ct) =>
        {
            if (!await db.BusinessEvents.AnyAsync(x => x.Id == id, ct)) return Problems.NotFound("Event");
            try
            {
                var r = await service.CreateAsync(actor.OrganizationId!.Value, "event", null, null, id, null, actor.UserId, ct);
                return Results.Accepted($"/api/investigations/{r.Investigation.Id}", new { id = r.Investigation.Id, duplicate = r.Duplicate });
            }
            catch (InvestigationRequestException ex) { return new Validator().Must(false, "event", ex.Message).Problem(); }
        }).RequirePermission(Permissions.InvestigationsRun);

        // Run every enabled rule now for this organization (the worker also does this after each sync and every few minutes).
        g.MapPost("/scan", async (IntelligenceWorker worker, ICurrentActor actor, CancellationToken ct) =>
        {
            await worker.ProcessEventsAsync(actor.OrganizationId!.Value, ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);

        g.MapGet("/rules", async (EventEngine engine, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            var rules = await engine.RulesAsync(ct);
            var mine = await db.EventSubscriptions.AsNoTracking().Where(s => s.UserId == actor.UserId).ToDictionaryAsync(s => s.RuleKey, s => s.Mode, ct);
            var counts = await db.BusinessEvents.Where(e => e.ClearedAt == null).GroupBy(e => e.RuleKey).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            return Results.Ok(rules.Select(r => new
            {
                r.Definition.Key, r.Definition.Name, r.Definition.Category, r.Definition.Description, r.Definition.Basis,
                parameters = r.Definition.Parameters.Select(p => new { p.Key, p.Label, p.Default, p.Min, p.Max, p.Unit, value = r[p.Key] }),
                r.Enabled, notifySeverity = r.NotifySeverity, notifyRole = r.NotifyRole.ToString(), r.AutoInvestigate, r.AutoInvestigateSeverity, r.EscalateAfterHours,
                r.Customized, activeEvents = counts.GetValueOrDefault(r.Definition.Key), subscription = mine.GetValueOrDefault(r.Definition.Key, "default"),
            }));
        });

        g.MapPut("/rules/{key}", async (string key, RuleBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, IntelligenceSignal signal, CancellationToken ct) =>
        {
            var def = EventRules.Find(key);
            if (def is null) return Problems.NotFound("Rule");
            var v = new Validator()
                .Must(EventSeverities.All.Contains(body.NotifySeverity), "notifySeverity", "Choose a severity.")
                .Must(EventSeverities.All.Contains(body.AutoInvestigateSeverity), "autoInvestigateSeverity", "Choose a severity.")
                .Must(Enum.TryParse<Role>(body.NotifyRole, out _), "notifyRole", "Choose a role.")
                .Must(body.EscalateAfterHours is null or (>= 1 and <= 720), "escalateAfterHours", "Use 1 to 720 hours, or leave empty for never.");
            var thresholds = new JsonObject();
            foreach (var p in def.Parameters)
            {
                if (body.Thresholds?.TryGetValue(p.Key, out var value) != true) continue;
                if (value < p.Min || value > p.Max) v.Add($"thresholds.{p.Key}", $"Use a value from {p.Min} to {p.Max}.");
                else thresholds[p.Key] = value;
            }
            if (!v.IsValid) return v.Problem();
            var s = await db.EventRuleSettings.SingleOrDefaultAsync(x => x.RuleKey == key, ct);
            if (s is null) { s = new EventRuleSetting(actor.OrganizationId!.Value, key); db.EventRuleSettings.Add(s); }
            s.Enabled = body.Enabled;
            s.Thresholds = thresholds.ToJsonString();
            s.NotifySeverity = body.NotifySeverity;
            s.NotifyRole = body.NotifyRole;
            s.AutoInvestigate = body.AutoInvestigate;
            s.AutoInvestigateSeverity = body.AutoInvestigateSeverity;
            s.EscalateAfterHours = body.EscalateAfterHours;
            s.UpdatedAt = DateTimeOffset.UtcNow;
            s.UpdatedByUserId = actor.UserId;
            audit.Record("event_rule.updated", "event_rule", key, $"Updated rule \"{def.Name}\"{(body.Enabled ? "" : " (disabled)")}",
                new() { ["thresholds"] = thresholds.ToJsonString(), ["notify"] = $"{body.NotifySeverity}+ to {body.NotifyRole}+", ["autoInvestigate"] = body.AutoInvestigate.ToString() });
            await db.SaveChangesAsync(ct);
            signal.GraphChanged();
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);

        g.MapPut("/rules/{key}/subscription", async (string key, SubscriptionBody body, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
        {
            if (EventRules.Find(key) is null) return Problems.NotFound("Rule");
            if (body.Mode is not ("default" or "all" or "muted")) return new Validator().Must(false, "mode", "Use default, all or muted.").Problem();
            var s = await db.EventSubscriptions.SingleOrDefaultAsync(x => x.UserId == actor.UserId && x.RuleKey == key, ct);
            if (body.Mode == "default") { if (s is not null) db.EventSubscriptions.Remove(s); }
            else if (s is null) db.EventSubscriptions.Add(new EventSubscription(actor.OrganizationId!.Value, actor.UserId!.Value, key, body.Mode));
            else s.Mode = body.Mode;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    // ------------------------------------------------------------------ investigations

    private static void MapInvestigations(WebApplication app)
    {
        var g = app.MapGroup("/api/investigations").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Investigations");

        g.MapGet("", async (string? status, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            const int size = 30;
            var q = db.Investigations.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where(i => i.Status == status);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(i => i.CreatedAt).Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var counts = await db.Findings.Where(f => ids.Contains(f.InvestigationId)).GroupBy(f => f.InvestigationId).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var userIds = rows.Where(r => r.RequestedByUserId != null).Select(r => r.RequestedByUserId!.Value).Distinct().ToList();
            var users = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            return Results.Ok(new
            {
                items = rows.Select(i => new
                {
                    i.Id, i.Title, i.Trigger, i.Status, i.Phase, i.Confidence, i.AiUsed, i.CreatedAt, i.CompletedAt, i.EventId, i.SubjectId,
                    findings = counts.GetValueOrDefault(i.Id), requestedBy = i.RequestedByUserId is { } u ? users.GetValueOrDefault(u) : null,
                }),
                total, page = p, pageSize = size,
            });
        });

        g.MapPost("", async (CreateInvestigationBody body, InvestigationService service, ICurrentActor actor, CancellationToken ct) =>
        {
            var v = new Validator().Optional("question", body.Question?.Trim(), 1000);
            if (!v.IsValid) return v.Problem();
            try
            {
                var r = await service.CreateAsync(actor.OrganizationId!.Value, "manual", string.IsNullOrWhiteSpace(body.Question) ? null : body.Question, body.SubjectId, body.EventId, null, actor.UserId, ct);
                return Results.Accepted($"/api/investigations/{r.Investigation.Id}", new { id = r.Investigation.Id, duplicate = r.Duplicate });
            }
            catch (InvestigationRequestException ex) { return new Validator().Must(false, body.SubjectId is null ? "question" : "subjectId", ex.Message).Problem(); }
        }).RequirePermission(Permissions.InvestigationsRun);

        g.MapGet("/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var i = await db.Investigations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Investigation");
            var evidence = await db.EvidenceItems.AsNoTracking().Where(e => e.InvestigationId == id).ToListAsync(ct);
            var findings = await db.Findings.AsNoTracking().Where(f => f.InvestigationId == id).OrderBy(f => f.Order).ToListAsync(ct);
            var runs = await db.AgentRuns.AsNoTracking().Where(r => r.InvestigationId == id).OrderBy(r => r.CreatedAt).ToListAsync(ct);
            var agentIds = runs.Select(r => r.AgentId).Distinct().ToList();
            var agents = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
            var subject = i.SubjectId is { } sid ? await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == sid, ct) : null;
            var ev = i.EventId is { } eid ? await db.BusinessEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eid, ct) : null;
            var requester = i.RequestedByUserId is { } u ? await db.Users.Where(x => x.Id == u).Select(x => x.DisplayName).SingleOrDefaultAsync(ct) : null;
            return Results.Ok(new
            {
                i.Id, i.Title, i.Question, i.Trigger, i.Status, i.Phase, plan = JsonNode.Parse(i.Plan), i.Conclusion, i.Confidence, i.AiUsed, i.AiNote,
                impact = JsonNode.Parse(i.Impact), i.CreatedAt, i.StartedAt, i.CompletedAt, i.Error, i.CancelRequested, requestedBy = requester,
                subject = subject is null ? null : KnowledgeDtos.Summary(subject),
                @event = ev is null ? null : new { ev.Id, ev.Title, ev.Severity, ev.Status },
                findings = findings.Select(f => new
                {
                    f.Id, f.Kind, f.Statement, f.Confidence, f.Basis, evidence = f.EvidenceRefs, f.Assumptions, missingEvidence = f.MissingEvidence,
                    agent = f.RunId is { } r && runs.FirstOrDefault(x => x.Id == r) is { } run && agents.TryGetValue(run.AgentId, out var a) ? a.Name : null,
                    f.Feedback, f.FeedbackNote,
                }),
                evidence = evidence.OrderBy(e => int.Parse(e.Ref[1..])).Select(e => new
                {
                    e.Id, e.Ref, e.Kind, e.TargetId, e.RecordId, e.Title, e.Excerpt, e.System, e.SourceUrl, e.SourceTimestamp, e.Note,
                    collectedBy = e.CollectedByRunId is { } r && runs.FirstOrDefault(x => x.Id == r) is { } run && agents.TryGetValue(run.AgentId, out var a) ? a.Name : null,
                }),
                // Timeline: every dated piece of evidence, oldest first.
                timeline = evidence.Where(e => e.SourceTimestamp != null).OrderBy(e => e.SourceTimestamp)
                    .Select(e => new { at = e.SourceTimestamp, e.Ref, e.Kind, e.Title }),
                runs = runs.Select(r => new
                {
                    r.Id, agent = agents.TryGetValue(r.AgentId, out var a) ? new { a.Key, a.Name } : null, r.ParentRunId, r.Task, r.Status, r.Attempts, r.Model,
                    r.StartedAt, r.FinishedAt, r.DurationMs, r.ToolCalls, r.LlmCalls, r.LlmMs, r.PromptTokens, r.CompletionTokens, r.Confidence, r.Error,
                }),
                notice = MemoryEndpoints.Notice,
            });
        });

        g.MapPost("/{id:guid}/cancel", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var i = await db.Investigations.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Investigation");
            if (i.Status == InvestigationStatuses.Queued) { i.Status = InvestigationStatuses.Cancelled; i.Phase = "Cancelled before it started"; i.CompletedAt = DateTimeOffset.UtcNow; }
            else if (i.Status == InvestigationStatuses.Running) i.CancelRequested = true;
            else return Problems.Conflict("This investigation has already finished.");
            audit.Record("investigation.cancelled", "investigation", id.ToString(), $"Cancelled: {i.Title}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.InvestigationsRun);

        g.MapPost("/{id:guid}/rerun", async (Guid id, PrudenceDbContext db, InvestigationService service, ICurrentActor actor, CancellationToken ct) =>
        {
            var i = await db.Investigations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Problems.NotFound("Investigation");
            try
            {
                var r = await service.CreateAsync(actor.OrganizationId!.Value, i.Trigger == "recurring" ? "recurring" : "manual", i.Question, i.SubjectId, i.EventId, i.ScheduleId, actor.UserId, ct);
                return Results.Accepted($"/api/investigations/{r.Investigation.Id}", new { id = r.Investigation.Id, duplicate = r.Duplicate });
            }
            catch (InvestigationRequestException ex) { return Problems.Conflict(ex.Message); }
        }).RequirePermission(Permissions.InvestigationsRun);

        g.MapPost("/findings/{id:guid}/feedback", async (Guid id, FeedbackBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var f = await db.Findings.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (f is null) return Problems.NotFound("Finding");
            var v = new Validator().Must(body.Verdict is null or "helpful" or "wrong", "verdict", "Use helpful or wrong.").Optional("note", body.Note?.Trim(), 1000);
            if (!v.IsValid) return v.Problem();
            f.Feedback = body.Verdict;
            f.FeedbackNote = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
            f.FeedbackByUserId = actor.UserId;
            f.FeedbackAt = DateTimeOffset.UtcNow;
            audit.Record("finding.feedback", "finding", id.ToString(), $"Marked a finding as {body.Verdict ?? "unrated"}", new() { ["note"] = f.FeedbackNote });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.InvestigationsRun);

        g.MapGet("/schedules", async (PrudenceDbContext db, CancellationToken ct) =>
            Results.Ok(await db.InvestigationSchedules.AsNoTracking().OrderBy(s => s.Name)
                .Select(s => new { s.Id, s.Name, s.Interval, s.Enabled, s.NextRunAt, s.LastRunAt, s.LastInvestigationId }).ToListAsync(ct)));

        g.MapPost("/schedules", async (ScheduleBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, IntelligenceSignal signal, CancellationToken ct) =>
        {
            var v = new Validator().Required("name", body.Name?.Trim(), 120).Must(body.Interval is "daily" or "weekly", "interval", "Choose daily or weekly.");
            if (!v.IsValid) return v.Problem();
            if (await db.InvestigationSchedules.AnyAsync(s => s.Name == body.Name!.Trim(), ct)) return new Validator().Must(false, "name", "A schedule with this name exists.").Problem();
            var s = new InvestigationSchedule(actor.OrganizationId!.Value, body.Name!.Trim(), body.Interval, body.StartNow ? DateTimeOffset.UtcNow : IntelligenceWorker.Next(body.Interval, DateTimeOffset.UtcNow), actor.UserId);
            db.InvestigationSchedules.Add(s);
            audit.Record("investigation_schedule.created", "investigation_schedule", s.Id.ToString(), $"Scheduled a {body.Interval} organizational review \"{s.Name}\"");
            await db.SaveChangesAsync(ct);
            // Wake the scheduler so "run the first review now" does not wait for the next interval.
            if (body.StartNow) signal.GraphChanged();
            return Results.Created($"/api/investigations/schedules/{s.Id}", new { s.Id });
        }).RequirePermission(Permissions.EventsManage);

        g.MapPut("/schedules/{id:guid}", async (Guid id, ScheduleBody body, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var s = await db.InvestigationSchedules.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Problems.NotFound("Schedule");
            var v = new Validator().Required("name", body.Name?.Trim(), 120).Must(body.Interval is "daily" or "weekly", "interval", "Choose daily or weekly.");
            if (!v.IsValid) return v.Problem();
            if (s.Interval != body.Interval) s.NextRunAt = IntelligenceWorker.Next(body.Interval, s.LastRunAt ?? DateTimeOffset.UtcNow);
            s.Name = body.Name!.Trim();
            s.Interval = body.Interval;
            s.Enabled = body.Enabled;
            audit.Record("investigation_schedule.updated", "investigation_schedule", id.ToString(), $"Updated schedule \"{s.Name}\"{(s.Enabled ? "" : " (paused)")}");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);

        g.MapDelete("/schedules/{id:guid}", async (Guid id, PrudenceDbContext db, AuditWriter audit, CancellationToken ct) =>
        {
            var s = await db.InvestigationSchedules.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Problems.NotFound("Schedule");
            db.InvestigationSchedules.Remove(s);
            audit.Record("investigation_schedule.deleted", "investigation_schedule", id.ToString(), $"Deleted schedule \"{s.Name}\"");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.EventsManage);
    }

    // ------------------------------------------------------------------ agents

    private static void MapAgents(WebApplication app)
    {
        var g = app.MapGroup("/api/agents").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Agents");

        g.MapGet("", async (PrudenceDbContext db, ICurrentActor actor, IChatModel chat, AgentOptions options, CancellationToken ct) =>
        {
            var agents = await AgentCatalog.EnsureAsync(db, actor.OrganizationId!.Value, ct);
            var stats = await db.AgentRuns.AsNoTracking().GroupBy(r => r.AgentId).Select(x => new
            {
                x.Key, Runs = x.Count(), Succeeded = x.Count(r => r.Status == RunStatuses.Succeeded), Failed = x.Count(r => r.Status == RunStatuses.Failed || r.Status == RunStatuses.TimedOut),
                AvgMs = x.Average(r => (double?)r.DurationMs), AvgConfidence = x.Average(r => r.Confidence), Tools = x.Sum(r => r.ToolCalls), Llm = x.Sum(r => r.LlmCalls),
                LlmMs = x.Sum(r => r.LlmMs), Tokens = x.Sum(r => r.PromptTokens + r.CompletionTokens), Last = x.Max(r => (DateTimeOffset?)r.CreatedAt),
            }).ToDictionaryAsync(x => x.Key, ct);
            var feedback = await db.Findings.AsNoTracking().Where(f => f.Feedback != null && f.RunId != null)
                .Join(db.AgentRuns, f => f.RunId, r => r.Id, (f, r) => new { r.AgentId, f.Feedback }).GroupBy(x => x.AgentId)
                .Select(x => new { x.Key, Helpful = x.Count(y => y.Feedback == "helpful"), Wrong = x.Count(y => y.Feedback == "wrong") }).ToDictionaryAsync(x => x.Key, ct);
            var kinds = await db.Entities.Where(e => !e.IsStub && e.MergedIntoId == null).GroupBy(e => e.Kind).Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var model = options.LlmEnabled ? await chat.StatusAsync(options.ChatModel, ct) : new ModelStatus(false, false, options.ChatModel, "The language model is turned off on this instance (Agents__LlmEnabled=false).", []);
            return Results.Ok(new
            {
                model = new { model.Model, model.Reachable, model.Installed, model.Message, enabled = options.LlmEnabled },
                agents = agents.Select(a =>
                {
                    var d = AgentCatalog.Find(a.Key);
                    var s = stats.GetValueOrDefault(a.Id);
                    var fb = feedback.GetValueOrDefault(a.Id);
                    return new
                    {
                        a.Id, a.Key, a.Name, a.Responsibility, a.Objectives, a.Instructions, a.Tools, model = a.Model ?? (a.MaxLlmCalls > 0 ? options.ChatModel : null),
                        a.Enabled, a.TimeoutSeconds, a.MaxToolCalls, a.MaxLlmCalls, availableFromMilestone = d?.AvailableFromMilestone,
                        scope = d?.Scope ?? [], coverage = d is null || d.Scope.Length == 0 ? (int?)null : d.Scope.Sum(k => kinds.GetValueOrDefault(k)),
                        evaluation = new
                        {
                            runs = s?.Runs ?? 0, succeeded = s?.Succeeded ?? 0, failed = s?.Failed ?? 0, averageMs = s?.AvgMs, averageConfidence = s?.AvgConfidence,
                            toolCalls = s?.Tools ?? 0, llmCalls = s?.Llm ?? 0, llmSeconds = (s?.LlmMs ?? 0) / 1000.0, tokens = s?.Tokens ?? 0, lastRunAt = s?.Last,
                            helpful = fb?.Helpful ?? 0, wrong = fb?.Wrong ?? 0,
                        },
                    };
                }),
                tools = AgentTools.Specs.Select(t => new { t.Name, t.Description }),
                policy = "Agents only read. Their tools are fixed in code, run under the organization's permissions and cannot change anything. A language model, when used, interprets evidence; it never decides access or takes actions.",
            });
        });

        g.MapPut("/{key}", async (string key, AgentBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var d = AgentCatalog.Find(key);
            if (d is null) return Problems.NotFound("Agent");
            var agents = await AgentCatalog.EnsureAsync(db, actor.OrganizationId!.Value, ct);
            var a = agents.Single(x => x.Key == key);
            var v = new Validator().Optional("instructions", body.Instructions?.Trim(), 4000).Optional("model", body.Model?.Trim(), 120)
                .Must(body.TimeoutSeconds is >= 10 and <= 1800, "timeoutSeconds", "Use 10 to 1800 seconds.")
                .Must(body.MaxToolCalls is >= 1 and <= 50, "maxToolCalls", "Use 1 to 50.")
                .Must(!body.Enabled || d.AvailableFromMilestone is null, "enabled", $"This agent arrives in Milestone {d.AvailableFromMilestone} and cannot be enabled yet.")
                .Must(body.Model is null || System.Text.RegularExpressions.Regex.IsMatch(body.Model.Trim(), "^[a-zA-Z0-9._:/-]*$"), "model", "Use an Ollama model name such as qwen2.5:3b.");
            if (!v.IsValid) return v.Problem();
            a.Enabled = body.Enabled;
            a.Instructions = body.Instructions?.Trim() ?? "";
            a.Model = string.IsNullOrWhiteSpace(body.Model) ? null : body.Model.Trim();
            a.TimeoutSeconds = body.TimeoutSeconds;
            a.MaxToolCalls = body.MaxToolCalls;
            a.UpdatedAt = DateTimeOffset.UtcNow;
            audit.Record("agent.configured", "agent", a.Id.ToString(), $"Configured {a.Name}{(a.Enabled ? "" : " (disabled)")}",
                new() { ["model"] = a.Model, ["timeoutSeconds"] = a.TimeoutSeconds.ToString(), ["maxToolCalls"] = a.MaxToolCalls.ToString() });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(Permissions.AgentsConfigure);

        g.MapGet("/{key}/runs", async (string key, int? page, PrudenceDbContext db, CancellationToken ct) =>
        {
            var a = await db.Agents.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
            if (a is null) return Problems.NotFound("Agent");
            var p = Math.Max(1, page ?? 1);
            var q = db.AgentRuns.AsNoTracking().Where(r => r.AgentId == a.Id);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(r => r.CreatedAt).Skip((p - 1) * 25).Take(25)
                .Select(r => new { r.Id, r.InvestigationId, r.Task, r.Status, r.CreatedAt, r.DurationMs, r.ToolCalls, r.LlmCalls, r.Confidence, r.Error, r.Model }).ToListAsync(ct);
            return Results.Ok(new { items = rows, total, page = p, pageSize = 25 });
        });

        g.MapGet("/runs/{id:guid}", async (Guid id, PrudenceDbContext db, CancellationToken ct) =>
        {
            var r = await db.AgentRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Problems.NotFound("Run");
            var steps = await db.AgentSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Index).ToListAsync(ct);
            var agent = await db.Agents.AsNoTracking().Where(a => a.Id == r.AgentId).Select(a => new { a.Key, a.Name }).SingleAsync(ct);
            return Results.Ok(new
            {
                r.Id, agent, r.InvestigationId, r.ParentRunId, r.Task, r.Status, r.Attempts, r.Model, r.CreatedAt, r.StartedAt, r.FinishedAt, r.DurationMs,
                r.ToolCalls, r.LlmCalls, r.LlmMs, r.PromptTokens, r.CompletionTokens, r.Confidence, r.Error,
                steps = steps.Select(s => new { s.Index, s.Kind, s.Title, detail = JsonNode.Parse(s.Detail), s.At, s.DurationMs }),
            });
        });
    }

    public sealed record NoteBody(string? Note);
    public sealed record RuleBody(bool Enabled, Dictionary<string, double>? Thresholds, string NotifySeverity, string NotifyRole, bool AutoInvestigate, string AutoInvestigateSeverity, int? EscalateAfterHours);
    public sealed record SubscriptionBody(string Mode);
    public sealed record CreateInvestigationBody(string? Question, Guid? SubjectId, Guid? EventId);
    public sealed record FeedbackBody(string? Verdict, string? Note);
    public sealed record ScheduleBody(string? Name, string Interval, bool Enabled = true, bool StartNow = false);
    public sealed record AgentBody(bool Enabled, string? Instructions, string? Model, int TimeoutSeconds, int MaxToolCalls);
}
