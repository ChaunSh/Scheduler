using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

/// <summary>Layout for a Monday-first calendar, independent of the range kept in the client cache.</summary>
public static class MonthLayout
{
    public static int WeekCount(DateOnly date)
    {
        var first = new DateOnly(date.Year, date.Month, 1);
        var leading = RustWeekdayExtensions.FromDateOnly(first).DaysSinceMonday();
        return (leading + DateTime.DaysInMonth(first.Year, first.Month) + 6) / 7;
    }

    // Choose what fits by importance, then let the day view order the chosen entries chronologically.
    public static EvaluatedDayDto VisibleItems(EvaluatedDayDto day, int capacity)
    {
        var result = new EvaluatedDayDto { Date = day.Date };
        int Remaining() => Math.Max(0, capacity - AgendaFilter.Count(result));
        var events = day.TimelineItems.OrderBy(item => item.StartTime).ToList();
        var deadlines = day.Deadlines.OrderBy(d => d.DueAtUtc).ToList();
        result.TimelineItems.AddRange(events.Where(i => !i.IsGhost && i.Kind == TimelineItemKind.Exam).Take(Remaining()));
        result.Deadlines.AddRange(deadlines.Where(d => !d.IsCompleted).Take(Remaining()));
        result.AllDayItems.AddRange(day.AllDayItems.Take(Remaining()));
        result.TimelineItems.AddRange(events.Where(i => !i.IsGhost && i.Kind != TimelineItemKind.Exam).Take(Remaining()));
        result.TimelineItems.AddRange(events.Where(i => i.IsGhost).Take(Remaining()));
        result.Deadlines.AddRange(deadlines.Where(d => d.IsCompleted).Take(Remaining()));
        return result;
    }

    public static int ChipCount(double height, int weeks)
    {
        // Leave space for the weekday heading and the date button, including cell padding.
        var available = (height - 36) / weeks - 38;
        return Math.Clamp((int)(available / 24), 1, 4);
    }
}
