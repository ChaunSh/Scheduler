using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

public static class CanvasDeadlineTime
{
    public static DateOnly DueDate(CanvasDeadlineDto item, TimeZoneInfo zone) =>
        item.IsAllDay ? item.DueLocalDate : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(item.DueAtUtc, zone).DateTime);

    public static bool TryBuildUpdate(CanvasDeadlineDto item, TimeZoneInfo zone, DateOnly date,
        TimeOnly time, bool allDay, DateOnly? displayDate, out UpdateCanvasDeadlineRequestDto request)
    {
        // The editor has minute precision. Leave the instant (including seconds and
        // the offset of a repeated DST hour) alone when only the placement changed.
        var original = TimeZoneInfo.ConvertTime(item.DueAtUtc, zone);
        var changed = allDay != item.IsAllDay || date != DueDate(item, zone)
            || (!allDay && (time.Hour != original.Hour || time.Minute != original.Minute));
        CanvasDueChangeDto? due = null;
        if (changed)
        {
            var local = date.ToDateTime(allDay ? new TimeOnly(23, 59) : time);
            if (zone.IsInvalidTime(local))
            {
                request = null!;
                return false;
            }
            var offset = zone.IsAmbiguousTime(local)
                ? zone.GetAmbiguousTimeOffsets(local).Max()
                : zone.GetUtcOffset(local);
            due = new(new DateTimeOffset(local, offset).ToUniversalTime(), date, allDay);
        }
        request = new() { ExpectedRev = item.Rev, DisplayDate = displayDate, Due = due };
        return true;
    }
}
