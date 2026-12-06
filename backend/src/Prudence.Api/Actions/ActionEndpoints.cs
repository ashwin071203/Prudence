using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Common;
using Prudence.Api.Decisions;
using Prudence.Api.Notifications;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Decisions;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

namespace Prudence.Api.Actions;

public sealed record PlanBody(string? Title, string? Goal, DateOnly? StartDate, DateOnly? Deadline, bool? ClearDeadline, string? TimeZone, double? HoursPerDay,
    int[]? WorkingDays, int? WorkdayStartHour, int? WorkdayEndHour);
public sealed record TaskBody(string? Title, string? Description, string? CompletionCriteria, string? Priority, double? EffortHours, Guid[]? DependsOn,
    Guid? OwnerPersonId, bool? ClearOwner, DateOnly? Due, bool? ClearDue, Guid? TargetInstallationId, Guid? TargetContainerId, bool? ClearTarget);
public sealed record BookingBody(Guid? TaskId, string? Kind, string? Title, string? Description, int? DurationMinutes, DateTimeOffset? Start,
    Guid? InstallationId, string? CalendarId, string[]? Attendees, int? ReminderMinutes, int? Occurrences, bool? NotifyAttendees, bool? PickFirstFree);
public sealed record NoteBody(string? Note);
public sealed record SuggestBody(bool? OverwriteManual);

public static class ActionEndpoints
{
    private static readonly string[] Editable = [PlanStatuses.Draft, PlanStatuses.PendingApproval, PlanStatuses.Approved];
    private static readonly string[] Running = [PlanStatuses.Active, PlanStatuses.Attention];

    public static void MapActions(WebApplication app)
    {
        var g = app.MapGroup("/api/actions").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Actions");

        g.MapGet("/targets", async (ActionTargets targets, CancellationToken ct) =>
            Results.Ok(new { tasks = await targets.TaskTargetsAsync(ct), calendars = await targets.CalendarTargetsAsync(ct) }));

        g.MapGet("/plans", async (string? status, PrudenceDbContext db, CancellationToken ct) =>
        {
            var q = db.ActionPlans.AsNoTracking();
            if (!string.IsNullOrEmpty(status) && status != "all") q = status == "open"
                ? q.Where(p => p.Status != PlanStatuses.Completed && p.Status != PlanStatuses.Cancelled)
                : q.Where(p => p.Status == status);
            var plans = await q.OrderByDescending(p => p.UpdatedAt).Take(200).ToListAsync(ct);
            var ids = plans.Select(p => p.Id).ToList();
            var tasks = await db.ActionTasks.AsNoTracking().Where(t => ids.Contains(t.PlanId)).Select(t => new { t.PlanId, t.State, t.Due }).ToListAsync(ct);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var counts = await db.ActionPlans.AsNoTracking().GroupBy(p => p.Status).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok(new
            {
                items = plans.Select(p =>
                {
                    var mine = tasks.Where(t => t.PlanId == p.Id).ToList();
                    return new
                    {
                        p.Id, p.Title, p.Status, p.Deadline, p.CreatedAt, p.UpdatedAt, p.ApprovedAt, p.ExecutedAt, p.CompletedAt, p.RecommendationId,
                        tasks = mine.Count, done = mine.Count(t => t.State == TaskStates.Done), failed = mine.Count(t => t.State == TaskStates.Failed),
                        overdue = mine.Count(t => t.State is TaskStates.Created && t.Due < today),
                    };
                }),
                counts,
            });
        });

        g.MapGet("/plans/{id:guid}", async (Guid id, PrudenceDbContext db, ICurrentActor actor, CancellationToken ct) =>
            await Load(db, id, ct) is { } plan ? Results.Ok(await DetailAsync(db, plan, actor, ct)) : Problems.NotFound("Action plan"));

        g.MapPut("/plans/{id:guid}", async (Guid id, PlanBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Editable.Contains(plan.Status)) return Problems.Conflict($"A plan that is {plan.Status.Replace('_', ' ')} can no longer be edited.");
            var v = new Validator().Optional("goal", body.Goal, 2000)
                .Must(body.Title is null || body.Title.Trim().Length is >= 3 and <= 300, "title", "Use 3–300 characters.")
                .Must(body.TimeZone is null || DeadlinePlanner.ValidZone(body.TimeZone), "timeZone", "Unknown time zone.")
                .Must(body.HoursPerDay is null or (>= 0.5 and <= 12), "hoursPerDay", "Use 0.5–12 hours.")
                .Must(body.WorkingDays is null || (body.WorkingDays.Length > 0 && body.WorkingDays.All(d => d is >= 1 and <= 7)), "workingDays", "Choose at least one day (1 = Monday … 7 = Sunday).")
                .Must(body.WorkdayStartHour is null or (>= 0 and <= 22), "workdayStartHour", "Use 0–22.")
                .Must(body.WorkdayEndHour is null or (>= 1 and <= 24), "workdayEndHour", "Use 1–24.");
            var start = body.StartDate ?? plan.StartDate;
            var deadline = body.ClearDeadline == true ? null : body.Deadline ?? plan.Deadline;
            v.Must(deadline is null || deadline >= start, "deadline", "The deadline cannot be before the start.")
             .Must((body.WorkdayEndHour ?? plan.WorkdayEndHour) > (body.WorkdayStartHour ?? plan.WorkdayStartHour), "workdayEndHour", "The working day must end after it starts.");
            if (!v.IsValid) return v.Problem();
            if (body.Title is { } t) plan.Title = t.Trim();
            if (body.Goal is not null) plan.Goal = body.Goal.Trim();
            plan.StartDate = start; plan.Deadline = deadline;
            if (body.TimeZone is { } tz) plan.TimeZone = tz;
            if (body.HoursPerDay is { } h) plan.HoursPerDay = h;
            if (body.WorkingDays is { } wd) plan.WorkingDays = [.. wd.Distinct().Order()];
            if (body.WorkdayStartHour is { } ws) plan.WorkdayStartHour = ws;
            if (body.WorkdayEndHour is { } we) plan.WorkdayEndHour = we;
            Edited(plan, db, audit, actor, "Changed plan settings");
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/plans/{id:guid}/tasks", async (Guid id, TaskBody body, PrudenceDbContext db, ActionTargets targets, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Editable.Contains(plan.Status)) return Problems.Conflict("Tasks can only be added before the plan is executed.");
            var count = await db.ActionTasks.CountAsync(t => t.PlanId == id, ct);
            if (count >= 30) return Problems.Conflict("A plan can hold at most 30 tasks.");
            var task = new ActionTask(plan.OrganizationId, plan.Id, (body.Title ?? "").Trim(), count);
            var error = await ApplyTaskAsync(db, targets, plan, task, body, true, ct);
            if (error is not null) return error;
            db.ActionTasks.Add(task);
            Edited(plan, db, audit, actor, $"Added task \"{task.Title}\"");
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPut("/plans/{id:guid}/tasks/{tid:guid}", async (Guid id, Guid tid, TaskBody body, PrudenceDbContext db, ActionTargets targets, ActionExecutor executor,
            Integrations.IntegrationService integrations, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            var task = await db.ActionTasks.SingleOrDefaultAsync(t => t.Id == tid && t.PlanId == id, ct);
            if (task is null) return Problems.NotFound("Task");
            if (Editable.Contains(plan.Status))
            {
                var error = await ApplyTaskAsync(db, targets, plan, task, body, false, ct);
                if (error is not null) return error;
                Edited(plan, db, audit, actor, $"Changed task \"{task.Title}\"");
                await db.SaveChangesAsync(ct);
                return Results.Ok(await DetailAsync(db, plan, actor, ct));
            }
            // After execution: owner, title and due date changes go to the external system right away. The person making
            // them holds both the approval and the execution permission, so the change is approved and audited as one step.
            if (!Running.Contains(plan.Status) || task.State is TaskStates.Done or TaskStates.Cancelled) return Problems.Conflict("This task can no longer be changed.");
            if (!actor.Has(Permissions.ActionsExecute)) return Problems.Forbidden("Changing a task in another system requires the execute-actions permission.");
            var v = new Validator().Must(body.Title is null || body.Title.Trim().Length is >= 3 and <= 250, "title", "Use 3–250 characters.")
                .Must(body.Description is null && body.CompletionCriteria is null && body.DependsOn is null && body.TargetInstallationId is null && body.ClearTarget is null && body.EffortHours is null,
                    "body", "After execution only the title, owner and due date can change.");
            if (!v.IsValid) return v.Problem();
            string? assignee = null;
            if (body.OwnerPersonId is { } op)
            {
                var person = await db.Entities.AsNoTracking().SingleOrDefaultAsync(e => e.Id == op && e.Kind == "person", ct);
                if (person is null) { v.Add("ownerPersonId", "Choose a known person."); return v.Problem(); }
                task.OwnerPersonId = person.Id; task.OwnerName = person.Title; task.OwnerBasis = "Chosen by a manager";
            }
            if (body.Title is { } title) task.Title = title.Trim();
            if (body.Due is { } due) { task.Due = due; task.DueBasis = "manual"; task.DueExplanation = "Set by a manager after execution."; }
            if (body.ClearDue == true) { task.Due = null; task.DueBasis = "manual"; }
            if (task.ExternalId is not null && task.TargetInstallationId is { } inst)
            {
                if (body.OwnerPersonId is not null && await db.IntegrationInstallations.AsNoTracking().SingleOrDefaultAsync(i => i.Id == inst, ct) is { } installation
                    && await integrations.ResolveAsync(installation, ct) is ITaskWriter writer)
                    assignee = await executor.AssigneeAsync(writer, task.OwnerPersonId, ct);
                var update = new TaskUpdate(body.Title?.Trim(), body.Due, body.ClearDue == true, assignee);
                var error = await executor.UpdateExternalAsync(plan, task, update, actor.UserId!.Value, ct);
                if (error is not null) task.LastError = error;
                if (body.OwnerPersonId is not null && assignee is null) task.LastError = $"{task.OwnerName} has no linked account in {task.TargetConnector}; the owner was changed in PRUDENCE only.";
            }
            audit.Record("plan.task_updated", "action_plan", plan.Id.ToString(), $"Changed executed task \"{task.Title}\"");
            plan.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapDelete("/plans/{id:guid}/tasks/{tid:guid}", async (Guid id, Guid tid, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Editable.Contains(plan.Status)) return Problems.Conflict("Tasks can only be removed before the plan is executed.");
            var task = await db.ActionTasks.SingleOrDefaultAsync(t => t.Id == tid && t.PlanId == id, ct);
            if (task is null) return Problems.NotFound("Task");
            db.ActionTasks.Remove(task);
            foreach (var other in await db.ActionTasks.Where(t => t.PlanId == id && t.Id != tid).ToListAsync(ct))
                if (other.DependsOn.Contains(tid)) other.DependsOn = [.. other.DependsOn.Where(d => d != tid)];
            Edited(plan, db, audit, actor, $"Removed task \"{task.Title}\"");
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/plans/{id:guid}/suggest-deadlines", async (Guid id, SuggestBody? body, PrudenceDbContext db, DeadlinePlanner planner, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Editable.Contains(plan.Status)) return Problems.Conflict("Deadlines can only be suggested before the plan is executed.");
            var tasks = await db.ActionTasks.Where(t => t.PlanId == id).OrderBy(t => t.Order).ToListAsync(ct);
            var notes = await planner.SuggestAsync(plan, tasks, body?.OverwriteManual == true, ct);
            Edited(plan, db, audit, actor, "Recalculated suggested deadlines");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { notes, plan = await DetailAsync(db, plan, actor, ct) });
        }).RequirePermission(Permissions.DecisionsApprove);

        // ---------- Calendar bookings ----------

        g.MapPost("/plans/{id:guid}/bookings", async (Guid id, BookingBody body, PrudenceDbContext db, SchedulingService scheduling, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Editable.Contains(plan.Status) && !Running.Contains(plan.Status)) return Problems.Conflict("This plan is closed.");
            if (await db.CalendarBookings.CountAsync(b => b.PlanId == id && b.State != BookingStates.Cancelled, ct) >= 20) return Problems.Conflict("A plan can hold at most 20 calendar events.");
            var kind = body.Kind ?? "focus";
            var v = ValidateBooking(body, true).Must(kind is "focus" or "checkpoint", "kind", "Choose focus or checkpoint.");
            ActionTask? task = null;
            if (body.TaskId is { } tid && (task = await db.ActionTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tid && t.PlanId == id, ct)) is null) v.Add("taskId", "Choose a task of this plan.");
            if (!v.IsValid) return v.Problem();
            var b = new CalendarBooking(plan.OrganizationId, plan.Id, kind, (body.Title ?? (task is null ? $"Follow-up: {plan.Title}" : $"Focus: {task.Title}")).Trim())
            {
                TaskId = task?.Id, Description = body.Description?.Trim(), InstallationId = body.InstallationId, CalendarId = body.CalendarId ?? "primary",
                Attendees = [.. (body.Attendees ?? []).Select(a => a.Trim().ToLowerInvariant()).Distinct()], ReminderMinutes = body.ReminderMinutes ?? 10,
                Occurrences = body.Occurrences ?? 1, NotifyAttendees = body.NotifyAttendees ?? false,
            };
            var duration = TimeSpan.FromMinutes(body.DurationMinutes ?? (kind == "focus" ? Math.Clamp((int)((task?.EffortHours ?? 1) * 60), 30, 240) : 30));
            b.Start = body.Start ?? default; b.End = b.Start + duration;
            await scheduling.CheckAsync(plan, b, task?.Due ?? plan.Deadline, body.Start is null, ct);
            db.CalendarBookings.Add(b);
            if (Editable.Contains(plan.Status)) Edited(plan, db, audit, actor, $"Proposed calendar event \"{b.Title}\"");
            else { audit.Record("plan.booking_proposed", "action_plan", plan.Id.ToString(), $"Proposed calendar event \"{b.Title}\" (needs approval of the plan's next execution)"); plan.UpdatedAt = DateTimeOffset.UtcNow; }
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPut("/plans/{id:guid}/bookings/{bid:guid}", async (Guid id, Guid bid, BookingBody body, PrudenceDbContext db, SchedulingService scheduling, ActionExecutor executor,
            ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            var b = await db.CalendarBookings.SingleOrDefaultAsync(x => x.Id == bid && x.PlanId == id, ct);
            if (b is null) return Problems.NotFound("Calendar event");
            if (b.State == BookingStates.Cancelled) return Problems.Conflict("This event was cancelled.");
            var v = ValidateBooking(body, false);
            if (!v.IsValid) return v.Problem();
            var scheduled = b.State == BookingStates.Scheduled;
            if (scheduled && !actor.Has(Permissions.ActionsExecute)) return Problems.Forbidden("Moving an event in Google Calendar requires the execute-actions permission.");
            if (body.Title is { } t) b.Title = t.Trim();
            if (body.Description is { } d) b.Description = d.Trim();
            if (body.Attendees is { } at) b.Attendees = [.. at.Select(a => a.Trim().ToLowerInvariant()).Distinct()];
            if (body.ReminderMinutes is { } rm) b.ReminderMinutes = rm;
            if (body.Occurrences is { } oc) b.Occurrences = oc;
            if (body.NotifyAttendees is { } na) b.NotifyAttendees = na;
            if (!scheduled && body.InstallationId is { } inst) b.InstallationId = inst;
            if (!scheduled && body.CalendarId is { } cal) b.CalendarId = cal;
            var duration = body.DurationMinutes is { } dm ? TimeSpan.FromMinutes(dm) : b.End - b.Start;
            if (body.Start is { } s) b.Start = s;
            b.End = b.Start + duration;
            var task = b.TaskId is { } tid ? await db.ActionTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == tid, ct) : null;
            await scheduling.CheckAsync(plan, b, task?.Due ?? plan.Deadline, body.PickFirstFree == true, ct);
            if (scheduled)
            {
                var (error, ok) = await executor.RescheduleAsync(plan, b, ct);
                db.ActionExecutions.Add(new ActionExecution(plan.OrganizationId, plan.Id, "event.upsert", $"{b.ExternalId}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}", DateTimeOffset.UtcNow)
                {
                    BookingId = b.Id, Connector = "google-calendar", Target = b.CalendarId, ApprovedByUserId = actor.UserId, ExecutedByUserId = actor.UserId,
                    Status = ok ? ExecutionStatuses.Succeeded : ExecutionStatuses.Failed, Error = error, FinishedAt = DateTimeOffset.UtcNow,
                    Request = new JsonObject { ["start"] = b.Start.ToString("O"), ["end"] = b.End.ToString("O"), ["reason"] = "rescheduled" }.ToJsonString(),
                });
                audit.Record("plan.event_rescheduled", "action_plan", plan.Id.ToString(), $"Moved calendar event \"{b.Title}\" to {b.Start:yyyy-MM-dd HH:mm}" + (ok ? "" : $" — failed: {error}"));
                plan.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else if (Editable.Contains(plan.Status)) Edited(plan, db, audit, actor, $"Changed calendar event \"{b.Title}\"");
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapDelete("/plans/{id:guid}/bookings/{bid:guid}", async (Guid id, Guid bid, PrudenceDbContext db, ActionExecutor executor, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            var b = await db.CalendarBookings.SingleOrDefaultAsync(x => x.Id == bid && x.PlanId == id, ct);
            if (b is null) return Problems.NotFound("Calendar event");
            if (b.State == BookingStates.Scheduled)
            {
                if (!actor.Has(Permissions.ActionsExecute)) return Problems.Forbidden("Cancelling an event in Google Calendar requires the execute-actions permission.");
                var (error, ok) = await executor.CancelEventAsync(b, ct);
                db.ActionExecutions.Add(new ActionExecution(plan.OrganizationId, plan.Id, "event.cancel", $"{b.ExternalId}:cancel", DateTimeOffset.UtcNow)
                {
                    BookingId = b.Id, Connector = "google-calendar", Target = b.CalendarId, ApprovedByUserId = actor.UserId, ExecutedByUserId = actor.UserId,
                    Status = ok ? ExecutionStatuses.Succeeded : ExecutionStatuses.Failed, Error = error, FinishedAt = DateTimeOffset.UtcNow,
                });
                if (!ok) { await db.SaveChangesAsync(ct); return Problems.Conflict($"Google Calendar did not cancel the event: {error}"); }
                audit.Record("plan.event_cancelled", "action_plan", plan.Id.ToString(), $"Cancelled calendar event \"{b.Title}\"");
            }
            else
            {
                db.CalendarBookings.Remove(b);
                if (Editable.Contains(plan.Status)) Edited(plan, db, audit, actor, $"Removed calendar event \"{b.Title}\"");
            }
            plan.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        // ---------- Approval and execution ----------

        g.MapPost("/plans/{id:guid}/submit", async (Guid id, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, NotificationPublisher notify, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (plan.Status != PlanStatuses.Draft) return Problems.Conflict("Only draft plans can be submitted for approval.");
            var tasks = await db.ActionTasks.AsNoTracking().Where(t => t.PlanId == id).ToListAsync(ct);
            if (tasks.Count == 0) return Problems.Conflict("Add at least one task before submitting.");
            if (tasks.Any(t => t.TargetInstallationId is not null && t.TargetContainer is null)) return Problems.Conflict("Every task with a target needs a project or repository.");
            plan.Status = PlanStatuses.PendingApproval; plan.SubmittedAt = DateTimeOffset.UtcNow; plan.SubmittedByUserId = actor.UserId; plan.UpdatedAt = DateTimeOffset.UtcNow;
            audit.Record("plan.submitted", "action_plan", plan.Id.ToString(), $"Submitted \"{plan.Title}\" (version {plan.Version}) for approval");
            var approvers = await db.Memberships.AsNoTracking().Where(m => m.UserId != actor.UserId).Select(m => new { m.UserId, m.Role }).ToListAsync(ct);
            foreach (var m in approvers.Where(m => Permissions.Has(m.Role, Permissions.DecisionsApprove)))
                notify.Stage(m.UserId, Severity.Notice, "approvals", "Action plan awaiting approval", plan.Title, $"/app/action-center/{plan.Id}");
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/plans/{id:guid}/approve", async (Guid id, NoteBody? body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, NotificationPublisher notify, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (plan.Status != PlanStatuses.PendingApproval) return Problems.Conflict("Only plans awaiting approval can be approved.");
            var v = new Validator().Optional("note", body?.Note, 2000);
            if (!v.IsValid) return v.Problem();
            plan.Status = PlanStatuses.Approved; plan.ApprovedAt = DateTimeOffset.UtcNow; plan.ApprovedByUserId = actor.UserId; plan.ApprovedVersion = plan.Version;
            plan.ApprovalNote = body?.Note?.Trim(); plan.UpdatedAt = DateTimeOffset.UtcNow;
            var self = plan.SubmittedByUserId == actor.UserId;
            audit.Record("plan.approved", "action_plan", plan.Id.ToString(), $"Approved \"{plan.Title}\" (version {plan.Version})" + (self ? " — approved by the person who submitted it" : ""),
                new() { ["version"] = plan.Version.ToString(), ["note"] = plan.ApprovalNote });
            if (plan.SubmittedByUserId is { } sub && sub != actor.UserId)
                notify.Stage(sub, Severity.Info, "approvals", "Action plan approved", plan.Title, $"/app/action-center/{plan.Id}");
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/plans/{id:guid}/return", async (Guid id, NoteBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, NotificationPublisher notify, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (plan.Status is not (PlanStatuses.PendingApproval or PlanStatuses.Approved)) return Problems.Conflict("Only plans awaiting approval or approved can be returned to draft.");
            var v = new Validator().Required("note", body.Note, 2000, 3);
            if (!v.IsValid) return v.Problem();
            Withdraw(plan);
            plan.ApprovalNote = body.Note!.Trim();
            audit.Record("plan.returned", "action_plan", plan.Id.ToString(), $"Returned \"{plan.Title}\" to draft", new() { ["note"] = plan.ApprovalNote });
            if (plan.SubmittedByUserId is { } sub && sub != actor.UserId)
                notify.Stage(sub, Severity.Notice, "approvals", "Action plan returned for changes", $"{plan.Title}: {plan.ApprovalNote}", $"/app/action-center/{plan.Id}");
            await db.SaveChangesAsync(ct);
            await notify.FlushAsync(ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.DecisionsApprove);

        g.MapPost("/plans/{id:guid}/execute", async (Guid id, PrudenceDbContext db, ActionExecutor executor, ICurrentActor actor, AuditWriter audit,
            NotificationPublisher notify, IHubContext<LiveHub> hub, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            var retry = plan.Status == PlanStatuses.Attention || (plan.Status == PlanStatuses.Active && await db.CalendarBookings.AnyAsync(b => b.PlanId == id && b.State == BookingStates.Proposed, ct));
            if (plan.Status != PlanStatuses.Approved && !retry) return Problems.Conflict("Only an approved plan can be executed.");
            if (!retry && plan.ApprovedVersion != plan.Version) return Problems.Conflict("The plan changed after it was approved. Submit it for approval again.");
            // Execution must finish even if the browser goes away; it is bounded by the plan size (≤ 30 tasks, ≤ 20 events).
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var summary = await executor.ExecuteAsync(plan, actor.UserId!.Value, cts.Token);
            audit.Record(retry ? "plan.retried" : "plan.executed", "action_plan", plan.Id.ToString(),
                $"Executed \"{plan.Title}\": {summary.Created} task(s) created, {summary.Reused} found from an earlier attempt, {summary.Failed} failed, {summary.Events} event(s) scheduled, {summary.EventsFailed} failed, {summary.Tracked} tracked in PRUDENCE only",
                new() { ["approvedBy"] = plan.ApprovedByUserId?.ToString(), ["version"] = plan.ApprovedVersion?.ToString() });
            foreach (var u in new[] { plan.ApprovedByUserId, plan.SubmittedByUserId, plan.CreatedByUserId }.OfType<Guid>().Distinct().Where(u => u != actor.UserId))
                notify.Stage(u, summary.Failed + summary.EventsFailed > 0 ? Severity.Warning : Severity.Info, "actions",
                    summary.Failed + summary.EventsFailed > 0 ? "Action plan executed with failures" : "Action plan executed", plan.Title, $"/app/action-center/{plan.Id}");
            await db.SaveChangesAsync(CancellationToken.None);
            await notify.FlushAsync(CancellationToken.None);
            await hub.Clients.Group(LiveHub.OrgGroup(plan.OrganizationId)).SendAsync("actions", new { planId = plan.Id }, CancellationToken.None);
            return Results.Ok(new { summary, plan = await DetailAsync(db, plan, actor, CancellationToken.None) });
        }).RequirePermission(Permissions.ActionsExecute).RequireRateLimiting("connector");

        g.MapPost("/plans/{id:guid}/refresh", async (Guid id, PrudenceDbContext db, ActionExecutor executor, ICurrentActor actor, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (!Running.Contains(plan.Status) && plan.Status != PlanStatuses.Completed) return Problems.Conflict("Only executed plans have external status to refresh.");
            var summary = await executor.RefreshAsync(plan, ct);
            return Results.Ok(new { summary, plan = await DetailAsync(db, plan, actor, ct) });
        }).RequireRateLimiting("connector");

        g.MapPost("/plans/{id:guid}/tasks/{tid:guid}/complete", async (Guid id, Guid tid, NoteBody? body, PrudenceDbContext db, ActionExecutor executor, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            var task = await db.ActionTasks.SingleOrDefaultAsync(t => t.Id == tid && t.PlanId == id, ct);
            if (task is null) return Problems.NotFound("Task");
            if (!Running.Contains(plan.Status) || task.State != TaskStates.Created) return Problems.Conflict("Only open tasks of an executed plan can be completed.");
            if (task.ExternalId is not null) return Problems.Conflict($"This task lives in {task.TargetConnector}; its status comes from there. Close it there and refresh.");
            task.State = TaskStates.Done; task.DoneAt = DateTimeOffset.UtcNow; task.VerifiedBy = "manual"; task.VerifiedByUserId = actor.UserId;
            db.ActionExecutions.Add(new ActionExecution(plan.OrganizationId, plan.Id, "task.complete", $"{task.Marker}:complete", DateTimeOffset.UtcNow)
            { TaskId = task.Id, ExecutedByUserId = actor.UserId, Status = ExecutionStatuses.Succeeded, FinishedAt = DateTimeOffset.UtcNow, Request = new JsonObject { ["note"] = body?.Note }.ToJsonString() });
            audit.Record("plan.task_completed", "action_plan", plan.Id.ToString(), $"Marked \"{task.Title}\" done (tracked in PRUDENCE only; verified by a person)");
            await db.SaveChangesAsync(ct);
            await executor.RefreshAsync(plan, ct);
            return Results.Ok(await DetailAsync(db, plan, actor, ct));
        }).RequirePermission(Permissions.ActionsExecute);

        g.MapPost("/plans/{id:guid}/cancel", async (Guid id, NoteBody body, PrudenceDbContext db, ICurrentActor actor, AuditWriter audit, CancellationToken ct) =>
        {
            var plan = await Load(db, id, ct);
            if (plan is null) return Problems.NotFound("Action plan");
            if (plan.Status is PlanStatuses.Completed or PlanStatuses.Cancelled or PlanStatuses.Executing) return Problems.Conflict($"A {plan.Status} plan cannot be cancelled.");
            var v = new Validator().Required("note", body.Note, 2000, 3);
            if (!v.IsValid) return v.Problem();
            var external = await db.ActionTasks.CountAsync(t => t.PlanId == id && t.ExternalId != null && t.State == TaskStates.Created, ct);
            plan.Status = PlanStatuses.Cancelled; plan.ApprovalNote = body.Note!.Trim(); plan.UpdatedAt = DateTimeOffset.UtcNow;
            foreach (var b in await db.CalendarBookings.Where(b => b.PlanId == id && b.State == BookingStates.Proposed).ToListAsync(ct)) b.State = BookingStates.Cancelled;
            if (plan.RecommendationId is { } rid && await db.Recommendations.SingleOrDefaultAsync(r => r.Id == rid, ct) is { } rec)
            {
                rec.PlanId = null;
                db.RecommendationActivities.Add(new RecommendationActivity(rec.OrganizationId, rec.Id, "plan_cancelled", body.Note.Trim(), actor.UserId, DateTimeOffset.UtcNow));
            }
            audit.Record("plan.cancelled", "action_plan", plan.Id.ToString(), $"Cancelled \"{plan.Title}\"" + (external > 0 ? $"; {external} task(s) already created stay in their systems" : ""), new() { ["note"] = body.Note.Trim() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { plan.Id, plan.Status, externalTasksLeft = external });
        }).RequirePermission(Permissions.DecisionsApprove);

        // ---------- Calendar overview ----------

        var cal = app.MapGroup("/api/calendar").RequireAuthorization().RequirePermission(Permissions.DataRead).WithTags("Calendar");
        cal.MapGet("", async (DateOnly? from, DateOnly? to, PrudenceDbContext db, ActionTargets targets, CancellationToken ct) =>
        {
            var start = (from ?? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7)).ToDateTime(TimeOnly.MinValue);
            var end = (to ?? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(60)).ToDateTime(TimeOnly.MaxValue);
            var s = new DateTimeOffset(start, TimeSpan.Zero); var e = new DateTimeOffset(end, TimeSpan.Zero);
            var bookings = await db.CalendarBookings.AsNoTracking().Where(b => b.State != BookingStates.Cancelled && b.Start <= e && b.End >= s).OrderBy(b => b.Start).Take(500).ToListAsync(ct);
            var planIds = bookings.Select(b => b.PlanId).Distinct().ToList();
            var plans = await db.ActionPlans.AsNoTracking().Where(p => planIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => new { p.Title, p.Status }, ct);
            var taskIds = bookings.Select(b => b.TaskId).OfType<Guid>().ToList();
            var tasks = await db.ActionTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => new { t.Title, t.State, t.ExternalUrl, t.ExternalKey }, ct);
            return Results.Ok(new
            {
                bookings = bookings.Select(b => new
                {
                    booking = BookingDto(b), plan = plans.GetValueOrDefault(b.PlanId), planId = b.PlanId,
                    task = b.TaskId is { } t ? tasks.GetValueOrDefault(t) : null,
                }),
                calendars = await targets.CalendarTargetsAsync(ct),
            });
        });
    }

    // ---------- Helpers ----------

    private static Task<ActionPlan?> Load(PrudenceDbContext db, Guid id, CancellationToken ct) => db.ActionPlans.SingleOrDefaultAsync(p => p.Id == id, ct);

    /// <summary>Any edit makes a new version; an approval or pending request for the old version no longer applies.</summary>
    private static void Edited(ActionPlan plan, PrudenceDbContext db, AuditWriter audit, ICurrentActor actor, string what)
    {
        var withdrawn = plan.Status is PlanStatuses.PendingApproval or PlanStatuses.Approved;
        plan.Version++;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        if (withdrawn) { Withdraw(plan); plan.ApprovalNote = $"Returned to draft because it was changed: {what}."; }
        audit.Record("plan.edited", "action_plan", plan.Id.ToString(), $"{what} in \"{plan.Title}\" (version {plan.Version}){(withdrawn ? "; the approval no longer applies" : "")}");
    }

    private static void Withdraw(ActionPlan plan)
    {
        plan.Status = PlanStatuses.Draft; plan.ApprovedAt = null; plan.ApprovedByUserId = null; plan.ApprovedVersion = null; plan.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static Validator ValidateBooking(BookingBody body, bool create)
    {
        var v = new Validator().Optional("title", body.Title, 250).Optional("description", body.Description, 4000)
            .Must(body.DurationMinutes is null or (>= 15 and <= 480), "durationMinutes", "Use 15–480 minutes.")
            .Must(body.ReminderMinutes is null or (>= 0 and <= 10080), "reminderMinutes", "Use 0–10080 minutes.")
            .Must(body.Occurrences is null or (>= 1 and <= 12), "occurrences", "Use 1–12 weekly occurrences.")
            .Must(body.Attendees is null || body.Attendees.Length <= 20, "attendees", "At most 20 attendees.")
            .Must(body.CalendarId is null || body.CalendarId.Length <= 300, "calendarId", "Too long.");
        foreach (var a in body.Attendees ?? []) if (!System.Net.Mail.MailAddress.TryCreate(a.Trim(), out _)) { v.Add("attendees", $"\"{a}\" is not an e-mail address."); break; }
        if (create) v.Must(body.InstallationId is not null, "installationId", "Choose a connected Google Calendar.");
        return v;
    }

    private static async Task<IResult?> ApplyTaskAsync(PrudenceDbContext db, ActionTargets targets, ActionPlan plan, ActionTask task, TaskBody body, bool create, CancellationToken ct)
    {
        var v = new Validator();
        if (create || body.Title is not null) v.Required("title", body.Title, 250, 3);
        v.Optional("description", body.Description, 8000).Optional("completionCriteria", body.CompletionCriteria, 2000)
         .Must(body.Priority is null or "low" or "medium" or "high", "priority", "Choose low, medium or high.")
         .Must(body.EffortHours is null or (> 0 and <= 400), "effortHours", "Use 0–400 hours.")
         .Must(body.Due is null || body.Due >= plan.StartDate, "due", "The due date cannot be before the plan starts.");
        if (body.DependsOn is { } deps)
        {
            var ids = await db.ActionTasks.AsNoTracking().Where(t => t.PlanId == plan.Id).Select(t => t.Id).ToListAsync(ct);
            v.Must(deps.All(ids.Contains) && !deps.Contains(task.Id), "dependsOn", "Depend only on other tasks of this plan.");
        }
        if (body.OwnerPersonId is { } op && !await db.Entities.AsNoTracking().AnyAsync(e => e.Id == op && e.Kind == "person", ct)) v.Add("ownerPersonId", "Choose a known person.");
        TaskTarget? target = null; TaskContainer? container = null;
        if (body.TargetInstallationId is { } inst)
        {
            target = (await targets.TaskTargetsAsync(ct)).FirstOrDefault(t => t.InstallationId == inst);
            if (target is null) v.Add("targetInstallationId", "Choose a connected Jira or GitHub integration.");
            else if ((container = target.Containers.FirstOrDefault(c => c.Id == body.TargetContainerId)) is null) v.Add("targetContainerId", $"Choose a {target.ContainerKind} of {target.Name}.");
        }
        if (!v.IsValid) return v.Problem();
        if (body.Title is { } title) task.Title = title.Trim();
        if (body.Description is { } d) task.Description = d.Trim();
        if (body.CompletionCriteria is { } c) task.CompletionCriteria = c.Trim();
        if (body.Priority is { } p) task.Priority = p;
        if (body.EffortHours is { } h) task.EffortHours = h;
        if (body.DependsOn is { } dd) task.DependsOn = [.. dd.Distinct()];
        if (body.OwnerPersonId is { } owner)
        {
            var person = await db.Entities.AsNoTracking().SingleAsync(e => e.Id == owner, ct);
            task.OwnerPersonId = person.Id; task.OwnerName = person.Title; task.OwnerBasis = "Chosen by a manager";
        }
        if (body.ClearOwner == true) { task.OwnerPersonId = null; task.OwnerName = null; task.OwnerBasis = null; }
        if (body.Due is { } due) { task.Due = due; task.DueBasis = "manual"; task.DueExplanation = "Set by a manager."; }
        if (body.ClearDue == true) { task.Due = null; task.DueBasis = "manual"; task.DueExplanation = null; }
        if (target is not null && container is not null)
        { task.TargetInstallationId = target.InstallationId; task.TargetContainerId = container.Id; task.TargetContainer = container.Key; task.TargetConnector = target.Connector; }
        if (body.ClearTarget == true) { task.TargetInstallationId = null; task.TargetContainerId = null; task.TargetContainer = null; task.TargetConnector = null; }
        return null;
    }

    private static object BookingDto(CalendarBooking b) => new
    {
        b.Id, b.TaskId, b.Kind, b.Title, b.Description, b.Start, b.End, b.TimeZone, b.InstallationId, b.CalendarId, b.Attendees, b.ReminderMinutes,
        b.Occurrences, b.NotifyAttendees, b.Availability, conflicts = DecisionEndpoints.Parse(b.Conflicts), alternatives = DecisionEndpoints.Parse(b.Alternatives),
        b.CheckedAt, b.State, b.ExternalUrl, b.LastError, b.RescheduleReason,
    };

    internal static async Task<object> DetailAsync(PrudenceDbContext db, ActionPlan plan, ICurrentActor actor, CancellationToken ct)
    {
        var tasks = await db.ActionTasks.AsNoTracking().Where(t => t.PlanId == plan.Id).OrderBy(t => t.Order).ToListAsync(ct);
        var bookings = await db.CalendarBookings.AsNoTracking().Where(b => b.PlanId == plan.Id).OrderBy(b => b.Start).ToListAsync(ct);
        var executions = await db.ActionExecutions.AsNoTracking().Where(e => e.PlanId == plan.Id).OrderByDescending(e => e.StartedAt).Take(100).ToListAsync(ct);
        var rec = plan.RecommendationId is { } rid ? await db.Recommendations.AsNoTracking().Where(r => r.Id == rid)
            .Select(r => new { r.Id, r.Title, r.Status, r.Urgency, r.OutcomeStatus }).SingleOrDefaultAsync(ct) : null;
        var userIds = new[] { plan.CreatedByUserId, plan.SubmittedByUserId, plan.ApprovedByUserId, plan.ExecutedByUserId }
            .Concat(executions.Select(e => e.ExecutedByUserId)).Concat(tasks.Select(t => t.VerifiedByUserId)).OfType<Guid>().Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        string? Name(Guid? id) => id is { } x ? users.GetValueOrDefault(x) : null;
        var installIds = tasks.Select(t => t.TargetInstallationId).Concat(bookings.Select(b => b.InstallationId)).OfType<Guid>().Distinct().ToList();
        var installs = await db.IntegrationInstallations.AsNoTracking().Where(i => installIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.DisplayName, ct);
        var history = await db.AuditEvents.AsNoTracking().Where(a => a.TargetType == "action_plan" && a.TargetId == plan.Id.ToString())
            .OrderByDescending(a => a.OccurredAt).Take(100).Select(a => new { a.Action, a.Summary, a.OccurredAt, a.ActorUserId }).ToListAsync(ct);
        var historyUsers = history.Select(h => h.ActorUserId).OfType<Guid>().Except(users.Keys).ToList();
        foreach (var u in await db.Users.AsNoTracking().Where(u => historyUsers.Contains(u.Id)).ToListAsync(ct)) users[u.Id] = u.DisplayName;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, DeadlinePlanner.Zone(plan.TimeZone)).DateTime);

        var warnings = new List<string>();
        if (tasks.Any(t => t.TargetInstallationId is null)) warnings.Add($"{tasks.Count(t => t.TargetInstallationId is null)} task(s) have no Jira or GitHub target: they are tracked in PRUDENCE only and must be marked done by a person.");
        if (plan.Deadline is { } dl && tasks.Any(t => t.Due > dl)) warnings.Add($"{tasks.Count(t => t.Due > dl)} task(s) are due after the plan deadline {dl:yyyy-MM-dd}.");
        if (tasks.Any(t => t.OwnerPersonId is null)) warnings.Add($"{tasks.Count(t => t.OwnerPersonId is null)} task(s) have no owner.");
        if (bookings.Any(b => b.State == BookingStates.Proposed && (DecisionEndpoints.Parse(b.Conflicts) as JsonArray)?.Count > 0)) warnings.Add("Some proposed calendar events overlap busy time.");
        var editable = Editable.Contains(plan.Status);
        return new
        {
            plan = new
            {
                plan.Id, plan.Title, plan.Goal, plan.Status, plan.StartDate, plan.Deadline, plan.TimeZone, plan.HoursPerDay, plan.WorkingDays, plan.WorkdayStartHour, plan.WorkdayEndHour,
                plan.Version, plan.CreatedAt, plan.UpdatedAt, createdBy = Name(plan.CreatedByUserId), plan.SubmittedAt, submittedBy = Name(plan.SubmittedByUserId),
                plan.ApprovedAt, approvedBy = Name(plan.ApprovedByUserId), plan.ApprovedVersion, plan.ApprovalNote, plan.ExecutedAt, executedBy = Name(plan.ExecutedByUserId),
                plan.CompletedAt, plan.LastCheckedAt, selfApproved = plan.ApprovedByUserId is not null && plan.ApprovedByUserId == plan.SubmittedByUserId,
            },
            recommendation = rec,
            tasks = tasks.Select(t => new
            {
                t.Id, t.Order, t.Title, t.Description, t.CompletionCriteria, t.Priority, t.EffortHours, t.DependsOn, t.OwnerPersonId, t.OwnerName, t.OwnerBasis,
                t.Due, t.DueBasis, t.DueExplanation, t.TargetInstallationId, target = t.TargetInstallationId is { } ti ? installs.GetValueOrDefault(ti) : null,
                t.TargetContainerId, t.TargetContainer, t.TargetConnector, t.State, t.ExternalKey, t.ExternalUrl, t.ExternalStatus, t.ExternalAssignee, t.ExternalDue,
                t.DoneAt, t.VerifiedBy, verifiedByUser = Name(t.VerifiedByUserId), t.LastCheckedAt, t.LastError,
                overdue = t.State == TaskStates.Created && (t.ExternalDue ?? t.Due) < today,
            }),
            bookings = bookings.Select(BookingDto).Select((b, i) => new { booking = b, calendar = bookings[i].InstallationId is { } bi ? installs.GetValueOrDefault(bi) : null }),
            executions = executions.Select(e => new
            {
                e.Id, e.Operation, e.Connector, e.Target, e.Status, request = DecisionEndpoints.Parse(e.Request), result = DecisionEndpoints.Parse(e.Result), e.Error,
                e.StartedAt, e.FinishedAt, executedBy = Name(e.ExecutedByUserId), approvedBy = Name(e.ApprovedByUserId), e.TaskId, e.BookingId,
            }),
            history = history.Select(h => new { h.Action, h.Summary, h.OccurredAt, user = h.ActorUserId is { } u ? users.GetValueOrDefault(u) : null }),
            warnings,
            can = new
            {
                edit = editable && actor.Has(Permissions.DecisionsApprove),
                submit = plan.Status == PlanStatuses.Draft && actor.Has(Permissions.DecisionsApprove),
                approve = plan.Status == PlanStatuses.PendingApproval && actor.Has(Permissions.DecisionsApprove),
                execute = (plan.Status == PlanStatuses.Approved && plan.ApprovedVersion == plan.Version || plan.Status == PlanStatuses.Attention
                           || (plan.Status == PlanStatuses.Active && bookings.Any(b => b.State == BookingStates.Proposed))) && actor.Has(Permissions.ActionsExecute),
                refresh = (Running.Contains(plan.Status) || plan.Status == PlanStatuses.Completed),
                cancel = plan.Status is not (PlanStatuses.Completed or PlanStatuses.Cancelled or PlanStatuses.Executing) && actor.Has(Permissions.DecisionsApprove),
                changeExecuted = Running.Contains(plan.Status) && actor.Has(Permissions.DecisionsApprove) && actor.Has(Permissions.ActionsExecute),
            },
        };
    }
}
