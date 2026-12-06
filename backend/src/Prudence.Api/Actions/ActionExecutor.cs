using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Decisions;
using Prudence.Api.Integrations;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Decisions;
using Prudence.Domain.Integrations;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Actions;

/// <summary>Creates an action plan from an accepted recommendation, with suggested targets, owners and deadlines.</summary>
public sealed class PlanFactory(PrudenceDbContext db, ActionTargets targets, DeadlinePlanner planner, SchedulingService scheduling)
{
    public async Task<(ActionPlan Plan, List<string> Notes)> CreateAsync(Recommendation r, Guid userId, string timeZone, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var tz = DeadlinePlanner.Zone(timeZone);
        var plan = new ActionPlan(r.OrganizationId, RecommendationEngine.Clip($"Plan: {r.Title}", 300), r.Id, userId, now)
        {
            TimeZone = timeZone,
            StartDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime),
            Deadline = r.ProposedDeadline,
            Goal = (JsonNode.Parse(r.ExpectedOutcome) as JsonObject)?["statement"]?.GetValue<string>(),
        };
        if (plan.Deadline < plan.StartDate) plan.Deadline = plan.StartDate;
        var owner = r.SuggestedOwner is null ? null : JsonNode.Parse(r.SuggestedOwner) as JsonObject;
        var taskTargets = await targets.TaskTargetsAsync(ct);
        var tasks = new List<ActionTask>();
        var order = 0;
        foreach (var t in (JsonNode.Parse(r.ProposedTasks) as JsonArray ?? []).OfType<JsonObject>())
        {
            var task = new ActionTask(plan.OrganizationId, plan.Id, RecommendationEngine.Clip(t.Str("title") ?? "Task", 250), order++)
            {
                Description = t.Str("description") ?? "",
                CompletionCriteria = t.Str("criteria") ?? "",
                EffortHours = t["effortHours"]?.GetValue<double>() ?? 2,
                Priority = r.Urgency is "critical" or "high" ? "high" : "medium",
                OwnerPersonId = Guid.TryParse(owner.Str("personId"), out var pid) ? pid : null,
                OwnerName = owner.Str("name"),
                OwnerBasis = owner.Str("basis") is { } basis ? $"Suggested: {basis}" : null,
            };
            if (Guid.TryParse(t.Str("containerId"), out var cid))
                foreach (var target in taskTargets.Where(x => x.Healthy))
                    if (target.Containers.FirstOrDefault(c => c.Id == cid) is { } container)
                    {
                        task.TargetInstallationId = target.InstallationId; task.TargetContainerId = container.Id;
                        task.TargetContainer = container.Key; task.TargetConnector = target.Connector;
                        break;
                    }
            tasks.Add(task);
        }
        var notes = await planner.SuggestAsync(plan, tasks, true, ct);
        db.ActionPlans.Add(plan);
        db.ActionTasks.AddRange(tasks);

        // A follow-up checkpoint on the plan deadline, when a calendar is connected.
        var calendars = await targets.CalendarTargetsAsync(ct);
        if (calendars.FirstOrDefault(c => c.Healthy) is { } cal)
        {
            var b = new CalendarBooking(plan.OrganizationId, plan.Id, "checkpoint", RecommendationEngine.Clip($"Follow-up: {r.Title}", 250))
            {
                InstallationId = cal.InstallationId, CalendarId = cal.Calendars.FirstOrDefault(c => c.Primary)?.Id ?? "primary",
                Description = $"Check progress of the action plan for \"{r.Title}\".",
            };
            var latest = tasks.Select(t => t.Due).Max() ?? plan.Deadline;
            b.Start = default; b.End = default(DateTimeOffset) + TimeSpan.FromMinutes(30);
            await scheduling.CheckAsync(plan, b, latest, true, ct);
            db.CalendarBookings.Add(b);
        }
        else notes.Add("No Google Calendar is connected, so no calendar events are proposed.");
        if (tasks.Any(t => t.TargetInstallationId is null)) notes.Add($"{tasks.Count(t => t.TargetInstallationId is null)} task(s) have no Jira or GitHub target and will be tracked in PRUDENCE only unless you choose one.");
        return (plan, notes);
    }
}

/// <summary>
/// Carries out approved plans and keeps their status in step with the external systems. Every external call is recorded
/// with who approved and who ran it. Creations are idempotent: Jira and GitHub tasks carry a marker that is looked up
/// before any retry, and calendar events use a client-chosen id.
/// </summary>
public sealed class ActionExecutor(PrudenceDbContext db, IntegrationService integrations, IConfiguration config, ILogger<ActionExecutor> log)
{
    public sealed record ExecutionSummary(int Created, int Reused, int Failed, int Events, int EventsFailed, int Tracked);

    public async Task<ExecutionSummary> ExecuteAsync(ActionPlan plan, Guid userId, CancellationToken ct)
    {
        var tasks = await db.ActionTasks.Where(t => t.PlanId == plan.Id).OrderBy(t => t.Order).ToListAsync(ct);
        var bookings = await db.CalendarBookings.Where(b => b.PlanId == plan.Id).ToListAsync(ct);
        plan.Status = PlanStatuses.Executing;
        plan.ExecutedAt = DateTimeOffset.UtcNow; plan.ExecutedByUserId = userId;
        await db.SaveChangesAsync(ct);

        int created = 0, reused = 0, failed = 0, events = 0, eventsFailed = 0, tracked = 0;
        var approver = plan.ApprovedByUserId is { } a ? await db.Users.AsNoTracking().Where(u => u.Id == a).Select(u => u.DisplayName).FirstOrDefaultAsync(ct) : null;
        var baseUrl = (config["App:PublicUrl"] ?? "http://localhost:5173").TrimEnd('/');
        var contexts = new Dictionary<Guid, (IConnector? Connector, ConnectorContext? Context, string? Error)>();

        foreach (var t in tasks.Where(t => t.State is TaskStates.Planned or TaskStates.Failed or TaskStates.Creating))
        {
            if (t.TargetInstallationId is null || t.TargetContainer is null)
            {
                t.State = TaskStates.Created; t.LastError = null; tracked++;
                continue;
            }
            var (connector, context, error) = await ContextAsync(contexts, t.TargetInstallationId.Value, ct);
            var exec = new ActionExecution(plan.OrganizationId, plan.Id, "task.create", t.Marker, DateTimeOffset.UtcNow)
            {
                TaskId = t.Id, Connector = t.TargetConnector, Target = t.TargetContainer, ApprovedByUserId = plan.ApprovedByUserId, ExecutedByUserId = userId,
            };
            db.ActionExecutions.Add(exec);
            if (connector is not ITaskWriter writer || context is null)
            {
                Fail(t, exec, error ?? "The target integration cannot create tasks."); failed++;
                await db.SaveChangesAsync(ct);
                continue;
            }
            try
            {
                // A previous attempt may have reached the provider; look for its marker before creating again.
                if (t.State is TaskStates.Creating or TaskStates.Failed && await writer.FindByMarkerAsync(context, t.TargetContainer, t.Marker, ct) is { } existing)
                {
                    Record(t, existing); exec.Status = ExecutionStatuses.Reused; exec.Result = Result(existing); exec.FinishedAt = DateTimeOffset.UtcNow; reused++;
                    await db.SaveChangesAsync(ct);
                    continue;
                }
                var assignee = await AssigneeAsync(writer, t.OwnerPersonId, ct);
                var description = $"{t.Description}\n\nDone when: {t.CompletionCriteria}\n\n" +
                                  $"Created by PRUDENCE from the approved action plan \"{plan.Title}\"" +
                                  (approver is null ? "" : $" (approved by {approver} on {plan.ApprovedAt:yyyy-MM-dd})") +
                                  $": {baseUrl}/app/action-center/{plan.Id}" +
                                  (t.OwnerName is not null && assignee is null ? $"\nIntended owner: {t.OwnerName} (no linked account in this system)." : "");
                var draft = new TaskDraft(t.TargetContainer, t.Title, description, t.Marker, t.Due, assignee, t.Priority);
                exec.Request = new JsonObject { ["container"] = t.TargetContainer, ["title"] = t.Title, ["due"] = t.Due?.ToString("yyyy-MM-dd"), ["assignee"] = assignee }.ToJsonString();
                t.State = TaskStates.Creating;
                await db.SaveChangesAsync(ct);
                var result = await writer.CreateTaskAsync(context, draft, ct);
                Record(t, result);
                exec.Status = ExecutionStatuses.Succeeded; exec.Result = Result(result); exec.FinishedAt = DateTimeOffset.UtcNow; created++;
            }
            catch (ProviderException ex) when (ex.Status is CheckStatus.Unreachable)
            {
                // The provider may or may not have created it: leave the task in "creating" so the next attempt checks the marker.
                exec.Status = ExecutionStatuses.Failed; exec.Error = $"Outcome unknown: {ex.Message} The next attempt checks whether it was created before retrying."; exec.FinishedAt = DateTimeOffset.UtcNow;
                t.LastError = exec.Error; failed++;
            }
            catch (Exception ex) when (ex is ProviderException or ConnectorConfigurationException)
            {
                Fail(t, exec, ex.Message); failed++;
            }
            await db.SaveChangesAsync(ct);
        }

        foreach (var b in bookings.Where(b => b.State is BookingStates.Proposed or BookingStates.Failed))
        {
            var exec = new ActionExecution(plan.OrganizationId, plan.Id, "event.upsert", b.ExternalId, DateTimeOffset.UtcNow)
            {
                BookingId = b.Id, TaskId = b.TaskId, Connector = "google-calendar", Target = b.CalendarId, ApprovedByUserId = plan.ApprovedByUserId, ExecutedByUserId = userId,
                Request = new JsonObject { ["calendar"] = b.CalendarId, ["title"] = b.Title, ["start"] = b.Start.ToString("O"), ["end"] = b.End.ToString("O"), ["attendees"] = new JsonArray([.. b.Attendees.Select(x => (JsonNode)x)]) }.ToJsonString(),
            };
            db.ActionExecutions.Add(exec);
            var outcome = await UpsertEventAsync(contexts, plan, b, tasks, ct);
            if (outcome.Error is null) { exec.Status = ExecutionStatuses.Succeeded; exec.Result = new JsonObject { ["id"] = b.ExternalId, ["url"] = b.ExternalUrl }.ToJsonString(); events++; }
            else { exec.Status = ExecutionStatuses.Failed; exec.Error = outcome.Error; eventsFailed++; }
            exec.FinishedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        plan.Status = failed + eventsFailed > 0 ? PlanStatuses.Attention : PlanStatuses.Active;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        if (created + reused + tracked + events > 0)
            await ActionTimeline.AddAsync(db, plan, await ActionTimeline.SubjectAsync(db, plan, ct), $"plan:{plan.Id}:executed:{plan.ExecutedAt?.ToUnixTimeSeconds()}", "prudence_plan_executed",
                $"Approved action plan executed: {plan.Title} ({created + reused} task(s) in other systems, {tracked} tracked in PRUDENCE, {events} calendar event(s))", null, ct);
        await db.SaveChangesAsync(ct);
        static KeyValuePair<string, object?> Op(string v) => new("operation", v);
        static KeyValuePair<string, object?> Outcome(string v) => new("outcome", v);
        if (created > 0) Observability.Telemetry.ProviderCalls.Add(created, Op("task.create"), Outcome("succeeded"));
        if (reused > 0) Observability.Telemetry.ProviderCalls.Add(reused, Op("task.create"), Outcome("found_existing"));
        if (failed > 0) Observability.Telemetry.ProviderCalls.Add(failed, Op("task.create"), Outcome("failed"));
        if (events > 0) Observability.Telemetry.ProviderCalls.Add(events, Op("event.upsert"), Outcome("succeeded"));
        if (eventsFailed > 0) Observability.Telemetry.ProviderCalls.Add(eventsFailed, Op("event.upsert"), Outcome("failed"));
        return new ExecutionSummary(created, reused, failed, events, eventsFailed, tracked);
    }

    internal async Task<(string? Error, bool Done)> UpsertEventAsync(Dictionary<Guid, (IConnector?, ConnectorContext?, string?)> contexts, ActionPlan plan, CalendarBooking b, List<ActionTask> tasks, CancellationToken ct)
    {
        if (b.InstallationId is null) return Fail(b, "No calendar was chosen.");
        var (connector, context, error) = await ContextAsync(contexts, b.InstallationId.Value, ct);
        if (connector is not ICalendarWriter cw || context is null) return Fail(b, error ?? "The calendar integration cannot create events.");
        if (!cw.CanWrite(context)) return Fail(b, "Scheduling access was not granted. In Integrations, open Google Calendar and grant scheduling access, then retry.");
        var task = tasks.FirstOrDefault(t => t.Id == b.TaskId);
        var description = (b.Description ?? "") +
                          (task is null ? "" : $"\n\nTask: {task.Title}{(task.ExternalUrl is null ? "" : $" — {task.ExternalUrl}")}\nThis event does not complete the task; its status comes from {(task.TargetConnector ?? "PRUDENCE")}.") +
                          $"\n\nFrom PRUDENCE action plan \"{plan.Title}\".";
        try
        {
            var r = await cw.UpsertEventAsync(context, b.CalendarId ?? "primary", new CalendarEventDraft(b.ExternalId, b.Title, description.Trim(), b.Start, b.End, b.TimeZone,
                b.Attendees, b.ReminderMinutes, b.Occurrences > 1 ? $"FREQ=WEEKLY;COUNT={b.Occurrences}" : null, b.NotifyAttendees,
                new Dictionary<string, string> { ["prudencePlan"] = plan.Id.ToString(), ["prudenceBooking"] = b.Id.ToString() }), ct);
            b.State = BookingStates.Scheduled; b.ExternalUrl = r.Url; b.LastError = null; b.RescheduleReason = null;
            return (null, true);
        }
        catch (Exception ex) when (ex is ProviderException or ArgumentException or ConnectorConfigurationException)
        {
            return Fail(b, ex.Message);
        }
    }

    private static (string?, bool) Fail(CalendarBooking b, string error) { b.State = BookingStates.Failed; b.LastError = error; return (error, false); }

    public async Task<(string? Error, bool Ok)> CancelEventAsync(CalendarBooking b, CancellationToken ct)
    {
        if (b.State != BookingStates.Scheduled || b.InstallationId is null) { b.State = BookingStates.Cancelled; return (null, true); }
        var (connector, context, error) = await ContextAsync([], b.InstallationId.Value, ct);
        if (connector is not ICalendarWriter cw || context is null) return (error ?? "The calendar integration is unavailable.", false);
        try { await cw.CancelEventAsync(context, b.CalendarId ?? "primary", b.ExternalId, b.NotifyAttendees, ct); }
        catch (ProviderException ex) { return (ex.Message, false); }
        b.State = BookingStates.Cancelled;
        return (null, true);
    }

    public async Task<(string? Error, bool Ok)> RescheduleAsync(ActionPlan plan, CalendarBooking b, CancellationToken ct)
    {
        var tasks = await db.ActionTasks.AsNoTracking().Where(t => t.PlanId == plan.Id).ToListAsync(ct);
        var r = await UpsertEventAsync([], plan, b, tasks, ct);
        return (r.Error, r.Error is null);
    }

    /// <summary>Pushes an owner, title or due-date change of an already created task to its system.</summary>
    public async Task<string?> UpdateExternalAsync(ActionPlan plan, ActionTask t, TaskUpdate update, Guid userId, CancellationToken ct)
    {
        if (t.TargetInstallationId is null || t.ExternalId is null || t.TargetContainer is null) return null;
        var (connector, context, error) = await ContextAsync([], t.TargetInstallationId.Value, ct);
        var exec = new ActionExecution(plan.OrganizationId, plan.Id, "task.update", $"{t.Marker}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}", DateTimeOffset.UtcNow)
        {
            TaskId = t.Id, Connector = t.TargetConnector, Target = $"{t.TargetContainer} {t.ExternalKey}", ApprovedByUserId = userId, ExecutedByUserId = userId,
            Request = System.Text.Json.JsonSerializer.Serialize(update),
        };
        db.ActionExecutions.Add(exec);
        if (connector is not ITaskWriter w || context is null) { exec.Status = ExecutionStatuses.Failed; exec.Error = error ?? "Unavailable."; exec.FinishedAt = DateTimeOffset.UtcNow; return exec.Error; }
        try
        {
            var r = await w.UpdateTaskAsync(context, t.TargetContainer, t.ExternalId, update, ct);
            Record(t, r);
            exec.Status = ExecutionStatuses.Succeeded; exec.Result = Result(r);
        }
        catch (Exception ex) when (ex is ProviderException or ConnectorConfigurationException) { exec.Status = ExecutionStatuses.Failed; exec.Error = ex.Message; }
        exec.FinishedAt = DateTimeOffset.UtcNow;
        return exec.Error;
    }

    public async Task<string?> AssigneeAsync(ITaskWriter writer, Guid? personId, CancellationToken ct)
    {
        if (personId is not { } p) return null;
        var ids = await db.PersonIdentities.AsNoTracking().Where(i => i.PersonId == p).ToListAsync(ct);
        return ids.Select(i => writer.AssigneeFor(i.Namespace, i.ExternalId, i.Handle)).FirstOrDefault(x => x is not null);
    }

    public sealed record RefreshSummary(int Checked, int Done, int Reopened, int Cancelled, int Errors, bool PlanCompleted);

    /// <summary>Reads each created task's status from its system. Calendar events never mark a task done.</summary>
    public async Task<RefreshSummary> RefreshAsync(ActionPlan plan, CancellationToken ct)
    {
        var tasks = await db.ActionTasks.Where(t => t.PlanId == plan.Id).ToListAsync(ct);
        var bookings = await db.CalendarBookings.Where(b => b.PlanId == plan.Id).ToListAsync(ct);
        var contexts = new Dictionary<Guid, (IConnector?, ConnectorContext?, string?)>();
        int check = 0, done = 0, reopened = 0, cancelled = 0, errors = 0;
        var now = DateTimeOffset.UtcNow;
        var subject = await ActionTimeline.SubjectAsync(db, plan, ct);
        foreach (var t in tasks.Where(t => t.ExternalId is not null && t.TargetInstallationId is not null && t.State is TaskStates.Created or TaskStates.Done or TaskStates.Cancelled))
        {
            var (connector, context, error) = await ContextAsync(contexts, t.TargetInstallationId!.Value, ct);
            if (connector is not ITaskWriter w || context is null) { t.LastError = error; errors++; continue; }
            try
            {
                var r = await w.GetTaskAsync(context, t.TargetContainer!, t.ExternalId!, ct);
                var wasDone = t.State == TaskStates.Done;
                Record(t, r);
                t.LastCheckedAt = now; t.LastError = null; check++;
                if (r.Done && !wasDone)
                {
                    done++;
                    await ActionTimeline.AddAsync(db, plan, subject, $"task:{t.Id}:done:{t.ReopenCount}", "prudence_task_done", $"Action task done in {t.TargetConnector}: {t.Title}", new JsonObject { ["url"] = t.ExternalUrl }, ct);
                }
                if (!r.Done && !r.Cancelled && wasDone)
                {
                    reopened++;
                    await ActionTimeline.AddAsync(db, plan, subject, $"task:{t.Id}:reopened:{t.ReopenCount}", "prudence_task_reopened", $"Action task reopened in {t.TargetConnector}: {t.Title}", new JsonObject { ["url"] = t.ExternalUrl }, ct);
                }
                if (r.Cancelled) cancelled++;
            }
            catch (ProviderException ex) when (ex.HttpStatus is 404 or 410)
            {
                t.State = TaskStates.Cancelled; t.ExternalStatus = "Deleted in the source system"; t.LastError = ex.Message; cancelled++;
            }
            catch (Exception ex) when (ex is ProviderException or ConnectorConfigurationException) { t.LastError = ex.Message; errors++; }
        }
        // A booked focus block after its task's (new) due date should be moved.
        foreach (var b in bookings.Where(b => b.State is BookingStates.Scheduled or BookingStates.Proposed && b.TaskId is not null))
        {
            var t = tasks.FirstOrDefault(x => x.Id == b.TaskId);
            var due = t?.ExternalDue ?? t?.Due;
            b.RescheduleReason = t is not null && t.State is not (TaskStates.Done or TaskStates.Cancelled) && due is { } d && DateOnly.FromDateTime(b.Start.UtcDateTime) > d
                ? $"The task is now due {d:yyyy-MM-dd}, before this event." : null;
        }
        plan.LastCheckedAt = now;
        var finished = tasks.Count > 0 && tasks.All(t => t.State is TaskStates.Done or TaskStates.Cancelled) && tasks.Any(t => t.State == TaskStates.Done);
        var completedNow = false;
        if (finished && plan.Status is PlanStatuses.Active or PlanStatuses.Attention)
        {
            plan.Status = PlanStatuses.Completed; plan.CompletedAt = now; completedNow = true;
            await ActionTimeline.AddAsync(db, plan, subject, $"plan:{plan.Id}:completed:{now.ToUnixTimeSeconds()}", "prudence_plan_completed", $"Action plan completed: {plan.Title}", null, ct);
            if (plan.RecommendationId is { } rid && await db.Recommendations.SingleOrDefaultAsync(r => r.Id == rid, ct) is { } rec && rec.Status == RecommendationStatuses.Accepted)
            {
                rec.Status = RecommendationStatuses.Completed; rec.UpdatedAt = now;
                db.RecommendationActivities.Add(new RecommendationActivity(rec.OrganizationId, rec.Id, "completed", "Every task of its action plan is verified done in the source systems.", null, now));
            }
        }
        else if (!finished && plan.Status == PlanStatuses.Completed)
        {
            plan.Status = PlanStatuses.Active; plan.CompletedAt = null;
        }
        await db.SaveChangesAsync(ct);
        return new RefreshSummary(check, done, reopened, cancelled, errors, completedNow);
    }

    private static void Record(ActionTask t, ExternalTask r)
    {
        t.ExternalId = r.Id; t.ExternalKey = r.Key; t.ExternalUrl = r.Url; t.ExternalStatus = r.Status; t.ExternalAssignee = r.AssigneeId; t.ExternalDue = r.Due;
        t.LastError = null;
        if (r.UpdatedAt is { } u) t.ExternalUpdatedAt = u;
        if (!r.Done && !r.Cancelled && t.State == TaskStates.Done) { t.ReopenedAt = DateTimeOffset.UtcNow; t.ReopenCount++; }
        if (r.Done) { if (t.State != TaskStates.Done) t.DoneAt = r.UpdatedAt ?? DateTimeOffset.UtcNow; t.State = TaskStates.Done; t.VerifiedBy = "provider"; }
        else if (r.Cancelled) t.State = TaskStates.Cancelled;
        else { t.State = TaskStates.Created; t.DoneAt = null; t.VerifiedBy = null; }
    }

    private static string Result(ExternalTask r) => new JsonObject { ["id"] = r.Id, ["key"] = r.Key, ["url"] = r.Url, ["status"] = r.Status }.ToJsonString();

    private static void Fail(ActionTask t, ActionExecution exec, string error)
    {
        t.State = TaskStates.Failed; t.LastError = RecommendationEngine.Clip(error, 1000);
        exec.Status = ExecutionStatuses.Failed; exec.Error = t.LastError; exec.FinishedAt = DateTimeOffset.UtcNow;
    }

    private async Task<(IConnector? Connector, ConnectorContext? Context, string? Error)> ContextAsync(
        Dictionary<Guid, (IConnector?, ConnectorContext?, string?)> cache, Guid installationId, CancellationToken ct)
    {
        if (cache.TryGetValue(installationId, out var hit)) return hit;
        var i = await db.IntegrationInstallations.SingleOrDefaultAsync(x => x.Id == installationId, ct);
        (IConnector?, ConnectorContext?, string?) result;
        if (i is null) result = (null, null, "The integration was removed.");
        else if (i.Status == InstallationStatus.Disabled) result = (null, null, $"{i.DisplayName} is disabled.");
        else
        {
            var connector = await integrations.ResolveAsync(i, ct);
            if (connector is null) result = (null, null, $"The connector for {i.DisplayName} is not available.");
            else
            {
                var (context, failure) = await integrations.ContextForAsync(i, connector, ct);
                result = (connector, context, failure?.Message);
                if (context is null) log.LogInformation("No context for installation {Installation}: {Error}", i.Id, failure?.Message);
            }
        }
        cache[installationId] = result;
        return result;
    }
}
