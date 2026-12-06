using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Prudence.Api.Decisions;
using Prudence.Api.Integrations;
using Prudence.Connectors.Normalization;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Decisions;
using Prudence.Domain.Integrations;
using Prudence.Domain.Knowledge;
using Prudence.Infrastructure.Persistence;

namespace Prudence.Api.Actions;

public sealed record TaskContainer(Guid Id, string Title, string Key);
public sealed record TaskTarget(Guid InstallationId, string Name, string Connector, string ContainerKind, IReadOnlyList<string> Limitations, bool Healthy, IReadOnlyList<TaskContainer> Containers);
public sealed record CalendarChoice(string Id, string Name, bool Primary);
public sealed record CalendarTarget(Guid InstallationId, string Name, bool Healthy, bool CanWrite, string WriteScope, IReadOnlyList<CalendarChoice> Calendars);

/// <summary>Where tasks and events can be written: installations whose connector supports it, with their containers.</summary>
public sealed class ActionTargets(PrudenceDbContext db, IntegrationService integrations)
{
    public async Task<List<TaskTarget>> TaskTargetsAsync(CancellationToken ct)
    {
        var installs = await db.IntegrationInstallations.AsNoTracking().Where(i => i.Status != InstallationStatus.Disabled).ToListAsync(ct);
        var result = new List<TaskTarget>();
        foreach (var i in installs)
        {
            if (await integrations.ResolveAsync(i, ct) is not ITaskWriter w) continue;
            var containers = await db.Entities.AsNoTracking()
                .Where(e => e.Kind == w.ContainerKind && e.DeletedAtSource == null && (e.InstallationId == i.Id || (e.InstallationId == null && e.ConnectorKey == i.ConnectorKey)))
                .OrderBy(e => e.Title).Take(500).ToListAsync(ct);
            result.Add(new TaskTarget(i.Id, i.DisplayName, i.ConnectorKey, w.ContainerKind, w.WriteLimitations, i.Status == InstallationStatus.Connected,
                containers.Select(c => ContainerKey(c) is { } k ? new TaskContainer(c.Id, c.Title, k) : null).OfType<TaskContainer>().ToList()));
        }
        return result;
    }

    public async Task<List<CalendarTarget>> CalendarTargetsAsync(CancellationToken ct)
    {
        var installs = await db.IntegrationInstallations.AsNoTracking().Where(i => i.Status != InstallationStatus.Disabled).ToListAsync(ct);
        var result = new List<CalendarTarget>();
        foreach (var i in installs)
        {
            if (await integrations.ResolveAsync(i, ct) is not ICalendarWriter w) continue;
            var cals = await db.DiscoveredResources.AsNoTracking().Where(r => r.InstallationId == i.Id && (r.Type == "calendar" || r.Type == "primary_calendar") && r.ProviderId != null)
                .OrderByDescending(r => r.Type == "primary_calendar").ThenBy(r => r.Name).ToListAsync(ct);
            var choices = cals.Select(c => new CalendarChoice(c.ProviderId!, c.Name, c.Type == "primary_calendar")).ToList();
            if (!choices.Any(c => c.Primary)) choices.Insert(0, new CalendarChoice("primary", "Primary calendar", true));
            result.Add(new CalendarTarget(i.Id, i.DisplayName, i.Status == InstallationStatus.Connected, i.GrantedScopes.Any(s => s == w.WriteScope || s == "https://www.googleapis.com/auth/calendar"), w.WriteScope, choices));
        }
        return result;
    }

    /// <summary>Provider key of a container entity: the Jira project key, or the GitHub owner/repo.</summary>
    public static string? ContainerKey(KnowledgeEntity e)
    {
        if (e.Kind == EntityKinds.Repository) return e.Title.Contains('/') ? e.Title : null;
        if (e.Kind == EntityKinds.Project)
            return JsonNode.Parse(e.Attributes) is JsonObject a && a["key"] is JsonValue v && v.TryGetValue<string>(out var k) && !string.IsNullOrEmpty(k) ? k
                // Projects known only from their issues carry the key in their reference key.
                : e.RefKey is { } rk && rk.StartsWith("jira-project:", StringComparison.Ordinal) ? rk["jira-project:".Length..] : null;
        return null;
    }
}

/// <summary>
/// Suggests deadlines from effort, dependencies, working days and — where a connected calendar shows it — the owner's
/// measured busy time. Without calendar data it says the availability is assumed.
/// </summary>
public sealed class DeadlinePlanner(PrudenceDbContext db, IntegrationService integrations, ILogger<DeadlinePlanner> log)
{
    public async Task<List<string>> SuggestAsync(ActionPlan plan, List<ActionTask> tasks, bool overwriteManual, CancellationToken ct)
    {
        var notes = new List<string>();
        var tz = Zone(plan.TimeZone);
        var start = plan.StartDate;
        var horizon = start.AddDays(120);
        var workday = Math.Max(1, plan.WorkdayEndHour - plan.WorkdayStartHour);

        // Measured busy hours per owner per day, when an owner's calendar is visible to a connected calendar.
        var busy = await BusyHoursAsync(plan, tasks, start, horizon, tz, notes, ct);

        var used = new Dictionary<(Guid?, DateOnly), double>();
        var finish = new Dictionary<Guid, DateOnly>();
        foreach (var t in Order(tasks, notes))
        {
            var earliest = start;
            var after = t.DependsOn.Select(d => finish.TryGetValue(d, out var f) ? f : (DateOnly?)null).OfType<DateOnly>().ToList();
            if (after.Count > 0) earliest = Next(after.Max(), plan.WorkingDays);
            var day = earliest;
            while (!plan.WorkingDays.Contains(Iso(day))) day = day.AddDays(1);
            var remaining = Math.Max(0.25, t.EffortHours);
            var owner = t.OwnerPersonId;
            double busyTotal = 0;
            var measured = owner is { } o && busy.ContainsKey(o);
            var guard = 0;
            while (remaining > 1e-6 && guard++ < 400)
            {
                if (plan.WorkingDays.Contains(Iso(day)))
                {
                    var b = owner is { } ow && busy.TryGetValue(ow, out var perDay) ? perDay.GetValueOrDefault(day) : 0;
                    busyTotal += b;
                    var capacity = Math.Max(0, Math.Min(plan.HoursPerDay, workday - b));
                    // Unowned tasks do not share a person's capacity.
                    var key = (owner ?? t.Id, day);
                    var free = capacity - used.GetValueOrDefault(key);
                    if (free > 0)
                    {
                        var take = Math.Min(free, remaining);
                        used[key] = used.GetValueOrDefault(key) + take;
                        remaining -= take;
                        if (remaining <= 1e-6) break;
                    }
                }
                day = day.AddDays(1);
            }
            finish[t.Id] = day;
            if (t.DueBasis == "manual" && !overwriteManual && t.Due is not null) continue;
            t.Due = day;
            t.DueBasis = "suggested";
            t.DueExplanation = $"{t.EffortHours:0.#} h of work at up to {plan.HoursPerDay:0.#} focus h per working day from {earliest:yyyy-MM-dd}"
                + (after.Count > 0 ? ", after the tasks it depends on" : "")
                + (owner is null ? "; no owner, so no shared workload" : "; the owner's other plan tasks are scheduled first")
                + (measured ? $"; calendar shows {busyTotal:0.#} busy h in that period (measured)" : "; working hours assumed (no calendar data)")
                + (plan.Deadline is { } dl && day > dl ? $". Ends after the plan deadline {dl:yyyy-MM-dd}." : ".");
        }
        if (plan.Deadline is { } deadline && finish.Values.Any(f => f > deadline))
            notes.Add($"{finish.Values.Count(f => f > deadline)} task(s) end after the plan deadline {deadline:yyyy-MM-dd}; reduce effort, add owners or move the deadline.");
        return notes;
    }

    private static IEnumerable<ActionTask> Order(List<ActionTask> tasks, List<string> notes)
    {
        var ids = tasks.Select(t => t.Id).ToHashSet();
        var done = new HashSet<Guid>();
        var result = new List<ActionTask>();
        var pending = tasks.OrderBy(t => t.Priority switch { "high" => 0, "medium" => 1, _ => 2 }).ThenBy(t => t.Order).ToList();
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(t => t.DependsOn.Where(ids.Contains).All(done.Contains));
            if (next is null)
            {
                notes.Add("Some task dependencies form a cycle; those tasks are scheduled in list order.");
                next = pending[0];
            }
            pending.Remove(next); done.Add(next.Id); result.Add(next);
        }
        return result;
    }

    private async Task<Dictionary<Guid, Dictionary<DateOnly, double>>> BusyHoursAsync(ActionPlan plan, List<ActionTask> tasks, DateOnly from, DateOnly to,
        TimeZoneInfo tz, List<string> notes, CancellationToken ct)
    {
        var result = new Dictionary<Guid, Dictionary<DateOnly, double>>();
        var owners = tasks.Where(t => t.OwnerPersonId is not null).Select(t => t.OwnerPersonId!.Value).Distinct().ToList();
        if (owners.Count == 0) return result;
        var emails = await db.PersonIdentities.AsNoTracking().Where(p => owners.Contains(p.PersonId) && p.Email != null)
            .Select(p => new { p.PersonId, p.Email }).ToListAsync(ct);
        if (emails.Count == 0) { notes.Add("Owners have no known e-mail address, so their calendars cannot be checked; working hours are assumed."); return result; }
        var calendar = await FirstCalendarAsync(ct);
        if (calendar is null) { notes.Add("No Google Calendar is connected, so availability is assumed from working hours."); return result; }
        var (writer, context) = calendar.Value;
        var startAt = Local(from, plan.WorkdayStartHour, tz);
        var endAt = Local(to, plan.WorkdayEndHour, tz);
        try
        {
            var ids = emails.Select(e => e.Email!).Distinct().ToList();
            var busy = await writer.FreeBusyAsync(context, ids, startAt, endAt, ct);
            foreach (var e in emails)
            {
                if (!busy.Busy.TryGetValue(e.Email!, out var intervals)) continue;
                var perDay = result.TryGetValue(e.PersonId, out var d) ? d : result[e.PersonId] = [];
                foreach (var iv in intervals)
                    for (var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(iv.Start, tz).DateTime); day <= DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(iv.End, tz).DateTime); day = day.AddDays(1))
                    {
                        var ws = Local(day, plan.WorkdayStartHour, tz); var we = Local(day, plan.WorkdayEndHour, tz);
                        var overlap = (Min(iv.End, we) - Max(iv.Start, ws)).TotalHours;
                        if (overlap > 0) perDay[day] = perDay.GetValueOrDefault(day) + overlap;
                    }
            }
            if (busy.Errors.Count > 0) notes.Add($"{busy.Errors.Count} owner calendar(s) are not visible to the connected account; their availability is assumed.");
        }
        catch (ProviderException ex)
        {
            log.LogInformation("Free/busy lookup failed: {Error}", ex.Message);
            notes.Add($"Calendar availability could not be read ({ex.Message}); working hours are assumed.");
        }
        return result;
    }

    internal async Task<(ICalendarWriter Writer, ConnectorContext Context)?> FirstCalendarAsync(CancellationToken ct, Guid? installationId = null)
    {
        var installs = await db.IntegrationInstallations.Where(i => i.Status == InstallationStatus.Connected && (installationId == null || i.Id == installationId)).ToListAsync(ct);
        foreach (var i in installs)
        {
            if (await integrations.ResolveAsync(i, ct) is not ICalendarWriter w) continue;
            var (context, _) = await integrations.ContextForAsync(i, (IConnector)w, ct);
            if (context is not null) return (w, context);
        }
        return null;
    }

    internal static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    internal static bool ValidZone(string id)
    {
        try { TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    internal static DateTimeOffset Local(DateOnly day, int hour, TimeZoneInfo tz)
    {
        var local = day.ToDateTime(new TimeOnly(Math.Clamp(hour, 0, 23), 0));
        if (hour >= 24) local = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, tz.GetUtcOffset(local));
    }

    private static int Iso(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;
    private static DateOnly Next(DateOnly d, int[] days) { var n = d.AddDays(1); while (!days.Contains(Iso(n))) n = n.AddDays(1); return n; }
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}

/// <summary>Finds free slots for calendar bookings using measured free/busy where available.</summary>
public sealed class SchedulingService(DeadlinePlanner planner, ILogger<SchedulingService> log)
{
    public async Task CheckAsync(ActionPlan plan, CalendarBooking b, DateOnly? latest, bool pickFirstFree, CancellationToken ct)
    {
        var tz = DeadlinePlanner.Zone(plan.TimeZone);
        b.TimeZone = plan.TimeZone;
        var duration = b.End > b.Start ? b.End - b.Start : TimeSpan.FromMinutes(30);
        var now = DateTimeOffset.UtcNow;
        var fromDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);
        if (fromDay < plan.StartDate) fromDay = plan.StartDate;
        // Search at least two weeks so a busy week still yields options; slots after `latest` are a fallback.
        var toDay = latest is { } l && l > fromDay.AddDays(14) ? l : fromDay.AddDays(14);
        var windowStart = DeadlinePlanner.Local(fromDay, plan.WorkdayStartHour, tz);
        var windowEnd = DeadlinePlanner.Local(toDay, plan.WorkdayEndHour, tz);

        var busy = new List<(string Calendar, BusyInterval Interval)>();
        var calendar = b.InstallationId is { } inst ? await planner.FirstCalendarAsync(ct, inst) : null;
        b.Availability = "unknown";
        if (calendar is { } c)
        {
            try
            {
                var ids = new[] { b.CalendarId ?? "primary" }.Concat(b.Attendees).Distinct().ToList();
                var r = await c.Writer.FreeBusyAsync(c.Context, ids, windowStart, windowEnd.AddDays(1), ct);
                foreach (var (cal, list) in r.Busy) busy.AddRange(list.Select(i => (cal, i)));
                b.Availability = r.Busy.Count > 0 ? "measured" : "unknown";
                b.LastError = r.Errors.Count > 0 ? $"Not visible: {string.Join(", ", r.Errors.Keys)}" : null;
            }
            catch (ProviderException ex)
            {
                log.LogInformation("Free/busy failed: {Error}", ex.Message);
                b.LastError = $"Availability could not be read: {ex.Message}";
            }
        }
        else b.LastError = b.InstallationId is null ? "Choose a connected calendar." : "The calendar integration is not connected.";

        bool Free(DateTimeOffset s, DateTimeOffset e) => !busy.Any(x => x.Interval.Start < e && x.Interval.End > s);
        var slots = new List<(DateTimeOffset S, DateTimeOffset E)>();
        for (var day = fromDay; day <= toDay && slots.Count < 8; day = day.AddDays(1))
        {
            var iso = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;
            if (!plan.WorkingDays.Contains(iso)) continue;
            var s = DeadlinePlanner.Local(day, plan.WorkdayStartHour, tz);
            var end = DeadlinePlanner.Local(day, plan.WorkdayEndHour, tz);
            if (s < now) s = RoundUp(now, TimeSpan.FromMinutes(30));
            for (; s + duration <= end && slots.Count < 8; s = s.AddMinutes(30))
                if (Free(s, s + duration) && !slots.Any(x => x.S.Date == s.Date && x.S < s + duration && x.E > s)) slots.Add((s, s + duration));
        }

        if (pickFirstFree || b.Start == default)
        {
            if (slots.Count > 0)
            {
                b.Start = slots[0].S; b.End = slots[0].E;
                if (latest is { } due && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(b.Start, tz).DateTime) > due)
                    b.LastError = (b.LastError is null ? "" : b.LastError + " ") + $"No free slot before {due:yyyy-MM-dd}; the first free slot after it was chosen.";
            }
            else if (b.Start == default) { b.Start = windowStart; b.End = windowStart + duration; }
        }
        var conflicts = busy.Where(x => x.Interval.Start < b.End && x.Interval.End > b.Start).ToList();
        b.Conflicts = new JsonArray([.. conflicts.Select(x => (JsonNode)new JsonObject { ["calendar"] = x.Calendar, ["start"] = x.Interval.Start.ToString("O"), ["end"] = x.Interval.End.ToString("O") })]).ToJsonString();
        b.Alternatives = new JsonArray([.. slots.Where(x => x.S != b.Start).Take(3).Select(x => (JsonNode)new JsonObject { ["start"] = x.S.ToString("O"), ["end"] = x.E.ToString("O") })]).ToJsonString();
        b.CheckedAt = now;
    }

    private static DateTimeOffset RoundUp(DateTimeOffset t, TimeSpan step) => new(t.Ticks + (step.Ticks - t.Ticks % step.Ticks) % step.Ticks, t.Offset);
}
