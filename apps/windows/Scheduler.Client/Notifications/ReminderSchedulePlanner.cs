using Scheduler.Client.Localization;
using Scheduler.Client.Models;

namespace Scheduler.Client.Notifications;

public sealed record DueReminder(
    string Key,
    string Title,
    string Body,
    DateTimeOffset TriggerAtLocal,
    TimelineItemKind? Kind,
    Guid EntityId);

public static class ReminderSchedulePlanner
{
    // Query only the dates that can fire during this tick, including the previous
    // minute across midnight. A long lead time must not force a year-long expansion.
    public static List<(DateOnly Start, DateOnly End)> QueryRanges(
        DateTimeOffset now, IEnumerable<int> offsets, TimeZoneInfo? timeZone = null)
    {
        timeZone ??= TimeZoneInfo.Local;
        var dates = new SortedSet<DateOnly>();
        foreach (var minutes in offsets.Distinct())
        {
            if (minutes < 0 || minutes > (DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks) / TimeSpan.TicksPerMinute)
                continue;
            var instant = now.ToUniversalTime().AddMinutes(minutes);
            // Convert both instants separately across daylight-saving transitions.
            dates.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, timeZone).DateTime));
            if (instant.UtcTicks >= 2 * TimeSpan.TicksPerMinute)
                dates.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant.AddMinutes(-2), timeZone).DateTime));
        }
        if (dates.Count > 0) dates.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime));
        var ranges = new List<(DateOnly Start, DateOnly End)>();
        foreach (var day in dates)
        {
            if (ranges.Count > 0 && ranges[^1].End.DayNumber + 1 == day.DayNumber)
                ranges[^1] = (ranges[^1].Start, day);
            else ranges.Add((day, day));
        }
        return ranges;
    }

    public static List<DueReminder> ComputeDueReminders(
        DateTimeOffset nowLocal,
        TimeSpan lookbackWindow,
        IEnumerable<EvaluatedDayDto> days,
        IReadOnlyDictionary<Guid, List<int>> courseReminders,
        IReadOnlyDictionary<Guid, List<int>> examReminders,
        IReadOnlyDictionary<Guid, List<int>> activityReminders,
        IReadOnlyDictionary<Guid, List<int>> personalReminders,
        ISet<string> alreadyFiredKeys,
        IReadOnlyDictionary<Guid, List<int>>? deadlineOverrides = null,
        TimeZoneInfo? timeZone = null,
        LocalizationService? localization = null,
        IEnumerable<CanvasDeadlineDto>? canvasDeadlines = null)
    {
        var lang = localization ?? new LocalizationService();
        var windowStart = nowLocal - lookbackWindow;
        var due = new List<DueReminder>();

        DateTimeOffset Local(DateOnly day, TimeOnly time)
        {
            var local = day.ToDateTime(time);
            return new DateTimeOffset(local, timeZone?.GetUtcOffset(local) ?? nowLocal.Offset);
        }

        bool IsDue(DateTimeOffset start, int minutes, out DateTimeOffset trigger)
        {
            trigger = default;
            if (minutes < 0 || minutes > start.UtcTicks / TimeSpan.TicksPerMinute) return false;
            trigger = start.ToUniversalTime().AddMinutes(-minutes);
            if (trigger <= windowStart || trigger > nowLocal) return false;
            trigger = timeZone is null ? trigger.ToOffset(nowLocal.Offset) : TimeZoneInfo.ConvertTime(trigger, timeZone);
            return true;
        }

        var deadlines = canvasDeadlines is null ? new List<CanvasDeadlineDto>() : null;
        foreach (var day in days)
        {
            foreach (var item in day.TimelineItems)
            {
                if (item.IsGhost || item.IsContinuation) continue;
                var offsets = item.Kind switch
                {
                    TimelineItemKind.Course => courseReminders.TryGetValue(item.EntityId, out var cr) ? cr : [15],
                    TimelineItemKind.Exam => examReminders.TryGetValue(item.EntityId, out var er) ? er : [10080, 1440, 120],
                    TimelineItemKind.Activity => activityReminders.TryGetValue(item.EntityId, out var ar) ? ar : [30],
                    TimelineItemKind.PersonalEvent => personalReminders.TryGetValue(item.EntityId, out var pr) ? pr : [15],
                    _ => []
                };

                var startLocal = Local(day.Date, item.StartTime);
                foreach (var min in offsets.Distinct())
                {
                    if (!IsDue(startLocal, min, out var trig)) continue;
                    var key = $"{item.EntityId}:{item.SlotId}:{day.Date:yyyy-MM-dd}:{item.StartTime:HH:mm}:{min}";
                    if (alreadyFiredKeys.Contains(key)) continue;

                    var loc = string.IsNullOrWhiteSpace(item.Location) ? string.Empty : $" · {item.Location}";
                    due.Add(new DueReminder(
                        key,
                        item.Title,
                        $"{lang.FormatMonthDay(day.Date)} {lang.FormatTime(item.StartTime)}{loc} · {FormatOffset(min, lang)}",
                        trig,
                        item.Kind,
                        item.EntityId));
                }
            }

            foreach (var item in day.AllDayItems)
            {
                var map = item.Kind == TimelineItemKind.Activity ? activityReminders : personalReminders;
                if (!map.TryGetValue(item.EntityId, out var offsets)) continue;
                // All-day entries are anchored to 09:00 in the local time zone.
                var anchor = Local(day.Date, new TimeOnly(9, 0));
                foreach (var min in offsets.Distinct())
                {
                    if (!IsDue(anchor, min, out var trig)) continue;
                    var key = $"all:{item.EntityId}:{day.Date:yyyy-MM-dd}:{min}";
                    if (alreadyFiredKeys.Contains(key)) continue;
                    due.Add(new DueReminder(key, item.Title, $"{lang.FormatMonthDay(day.Date)}  ·  {item.Location}".TrimEnd(' ', '·'),
                        trig, item.Kind, item.EntityId));
                }
            }

            deadlines?.AddRange(day.Deadlines);
        }

        foreach (var ddl in canvasDeadlines ?? deadlines!)
        {
            if (ddl.IsCompleted) continue;
            var offsets = deadlineOverrides != null && deadlineOverrides.TryGetValue(ddl.Id, out var custom)
                ? custom : ddl.RemindersMinutes.Count > 0 ? ddl.RemindersMinutes : [1440, 120];
            var dueLocal = timeZone is null ? ddl.DueAtUtc.ToOffset(nowLocal.Offset) : TimeZoneInfo.ConvertTime(ddl.DueAtUtc, timeZone);
            foreach (var min in offsets.Distinct())
            {
                if (!IsDue(dueLocal, min, out var trig)) continue;
                var key = $"ddl:{ddl.Id}:{ddl.DueAtUtc.UtcTicks}:{min}";
                if (alreadyFiredKeys.Contains(key)) continue;

                due.Add(new DueReminder(
                    key,
                    lang.Format("Reminder.CanvasTitle", ddl.Title),
                    $"{lang.FormatMonthDay(DateOnly.FromDateTime(dueLocal.DateTime))} {lang.FormatTime(TimeOnly.FromDateTime(dueLocal.DateTime))} · {FormatOffset(min, lang)}",
                    trig,
                    null,
                    ddl.Id));
            }
        }

        return due.DistinctBy(d => d.Key).OrderBy(d => d.TriggerAtLocal).ToList();
    }

    private static string FormatOffset(int minutes, LocalizationService lang) => minutes switch
    {
        0 => lang.Get("Reminder.Now"),
        >= 1440 when minutes % 1440 == 0 => lang.Format("Reminder.Days", minutes / 1440),
        >= 60 when minutes % 60 == 0 => lang.Format("Reminder.Hours", minutes / 60),
        _ => lang.Format("Reminder.Minutes", minutes)
    };
}
