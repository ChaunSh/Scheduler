using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

public sealed record TimelineWindow(
    int VisibleStartHour,
    int VisibleEndHour,
    int ActiveStartHour,
    int ActiveEndHour,
    bool HasEarlyOverflow,
    bool HasLateOverflow,
    double PixelsPerHour)
{
    public int TotalHours => Math.Max(1, VisibleEndHour - VisibleStartHour);
    public double TotalHeight => TotalHours * PixelsPerHour;
}

public readonly record struct TimelineCardRect(double X, double Y, double Width, double Height);

public readonly record struct HorizontalScrollLayout(bool EnableHorizontalScroll, double HostWidth);

public sealed record TimedDeadlineGroup(
    TimeOnly DueTime,
    TimeOnly SlotStartTime,
    TimeOnly SlotEndTime,
    bool EndsAtMidnight,
    IReadOnlyList<CanvasDeadlineDto> Deadlines);

public static class TimelineLayoutCalculator
{
    public const double MinPixelsPerHour = 36.0;
    public const double MaxPixelsPerHour = 180.0;
    public const double DefaultPixelsPerHour = 64.0;
    public const double MinimumEventHeight = 24;
    public const double MinimumDeadlineHeight = 26;

    public static HorizontalScrollLayout ComputeHorizontalScrollLayout(double viewportWidth, double minWidth)
    {
        var min = double.IsFinite(minWidth) && minWidth > 0 ? minWidth : 0.0;
        if (min > 0 && double.IsFinite(viewportWidth) && viewportWidth > 0 && viewportWidth < min)
            return new HorizontalScrollLayout(true, min);
        return new HorizontalScrollLayout(false, double.NaN);
    }

    // Keep the gutter visible and open on whole columns around the chosen date.
    public static (double HostWidth, double Offset) FitSevenDays(
        double viewportWidth, double minimumWidth, double gutterWidth, int selectedDay)
    {
        var layout = ComputeHorizontalScrollLayout(viewportWidth, minimumWidth);
        if (!layout.EnableHorizontalScroll) return (double.NaN, 0);
        var minColumn = (minimumWidth - gutterWidth) / 7;
        var space = viewportWidth - gutterWidth;
        var visible = Math.Clamp((int)Math.Floor(space / minColumn), 1, 7);
        var column = Math.Max(minColumn, space / visible);
        var first = Math.Clamp(selectedDay - (visible - 1) / 2, 0, 7 - visible);
        return (gutterWidth + 7 * column, first * column);
    }

    public static double ComputeDayColumnWidth(double totalWidth, int dayCount, double timeGutterWidth = 58.0)
    {
        var width = double.IsFinite(totalWidth) ? Math.Max(320.0, totalWidth) : 900.0;
        var cols = Math.Max(1, dayCount);
        return Math.Max(40.0, (width - timeGutterWidth) / cols);
    }

    public static double ClampZoom(double pixelsPerHour)
        => double.IsFinite(pixelsPerHour) ? Math.Clamp(pixelsPerHour, MinPixelsPerHour, MaxPixelsPerHour) : DefaultPixelsPerHour;

    public static double ZoomOffset(double scrollOffset, double anchorY, double oldScale, double newScale)
        => Math.Max(0, (scrollOffset + anchorY) * ClampZoom(newScale) / ClampZoom(oldScale) - anchorY);

    public static (bool Compact, int TitleLines, int DetailLines) CardLayout(double height, bool hasBadge)
    {
        var compact = height < 44;
        var remaining = height - (hasBadge ? 44 : 24);
        return (compact, height >= 90 ? 2 : 1, remaining >= 34 ? 2 : remaining >= 16 ? 1 : 0);
    }

    public static TimeOnly ResolveDeadlineLocalTime(CanvasDeadlineDto deadline, TimeZoneInfo? timeZone = null)
    {
        var local = TimeZoneInfo.ConvertTime(deadline.DueAtUtc, timeZone ?? TimeZoneInfo.Local);
        return TimeOnly.FromDateTime(local.DateTime);
    }

    public static (TimeOnly Start, TimeOnly End, bool EndsAtMidnight) ComputeDeadlineSlot(TimeOnly dueTime)
    {
        var dueMinuteKey = new TimeOnly(dueTime.Hour, dueTime.Minute);
        var dueMinutes = dueTime.Hour * 60 + dueTime.Minute;
        if (dueMinutes + 30 < 24 * 60)
        {
            var endMinutes = dueMinutes + 30;
            return (dueMinuteKey, new TimeOnly(endMinutes / 60, endMinutes % 60), false);
        }
        if (dueMinutes + 30 == 24 * 60)
            return (dueMinuteKey, new TimeOnly(23, 59, 59), true);
        return (new TimeOnly(23, 30), new TimeOnly(23, 59, 59), true);
    }

    public static IReadOnlyList<TimedDeadlineGroup> GroupTimedDeadlines(
        IEnumerable<CanvasDeadlineDto> deadlines,
        TimeZoneInfo? timeZone = null)
    {
        return deadlines
            .Where(d => !d.IsAllDay)
            .Select(d =>
            {
                var local = ResolveDeadlineLocalTime(d, timeZone);
                var minuteKey = new TimeOnly(local.Hour, local.Minute);
                return (Deadline: d, MinuteKey: minuteKey);
            })
            .GroupBy(x => x.MinuteKey)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var (start, end, endsAtMidnight) = ComputeDeadlineSlot(g.Key);
                var ordered = g
                    .Select(x => x.Deadline)
                    .OrderBy(d => d.IsCompleted)
                    .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(d => d.Id)
                    .ToList();
                return new TimedDeadlineGroup(g.Key, start, end, endsAtMidnight, ordered);
            })
            .ToList();
    }

    public static (IReadOnlyList<(int LaneIndex, int TotalLanes)> ItemLanes, IReadOnlyList<(int LaneIndex, int TotalLanes)> DeadlineLanes)
        AssignDayLanes(
            IReadOnlyList<EvaluatedTimelineItemDto> items,
            IReadOnlyList<TimedDeadlineGroup> deadlineGroups,
            TimelineWindow window)
    {
        // Reserve the full clickable height, including cards pushed up against the bottom edge.
        // A cancelled instance may have been excluded from the engine's overlap calculation.
        var eventSeconds = (int)Math.Ceiling(MinimumEventHeight * 3600 / window.PixelsPerHour);
        var deadlineSeconds = (int)Math.Ceiling(MinimumDeadlineHeight * 3600 / window.PixelsPerHour);
        if (deadlineGroups.Count == 0 && items.All(item => !item.IsGhost &&
                ToEndSeconds(item.StartTime, item.EndTime, item.EndsAtMidnight)
                    - item.StartTime.ToTimeSpan().TotalSeconds >= eventSeconds))
        {
            return (items.Select(i => (i.LaneIndex, i.TotalLanes)).ToList(), []);
        }

        var itemLanes = new (int LaneIndex, int TotalLanes)[items.Count];
        var deadlineLanes = new (int LaneIndex, int TotalLanes)[deadlineGroups.Count];

        static int KindRank(TimelineItemKind kind) => kind switch
        {
            TimelineItemKind.Exam => 0,
            TimelineItemKind.Course => 1,
            TimelineItemKind.Activity => 2,
            TimelineItemKind.PersonalEvent => 3,
            _ => 4
        };

        static int ToEndSeconds(TimeOnly start, TimeOnly end, bool endsAtMidnight)
        {
            if (endsAtMidnight || end < start) return 24 * 3600;
            var startSec = (int)start.ToTimeSpan().TotalSeconds;
            var endSec = (int)end.ToTimeSpan().TotalSeconds;
            return endSec > startSec ? endSec : Math.Min(24 * 3600, startSec + 60);
        }

        var candidates = new List<(bool IsDeadline, int Index, int StartSec, int EndSec, int KindRank, Guid TieBreaker)>(
            items.Count + deadlineGroups.Count);

        void Add(bool isDeadline, int index, int start, int end, int rank, Guid tie)
        {
            var minSpan = isDeadline ? deadlineSeconds : eventSeconds;
            start = Math.Min(start, window.VisibleEndHour * 3600 - minSpan);
            candidates.Add((isDeadline, index, start, Math.Max(end, start + minSpan), rank, tie));
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var startSec = (int)item.StartTime.ToTimeSpan().TotalSeconds;
            var endSec = ToEndSeconds(item.StartTime, item.EndTime, item.EndsAtMidnight);
            Add(false, i, startSec, endSec, KindRank(item.Kind), item.SlotId ?? item.EntityId);
        }

        for (var g = 0; g < deadlineGroups.Count; g++)
        {
            var group = deadlineGroups[g];
            var startSec = (int)group.SlotStartTime.ToTimeSpan().TotalSeconds;
            var endSec = ToEndSeconds(group.SlotStartTime, group.SlotEndTime, group.EndsAtMidnight);
            var tie = group.Deadlines.Count > 0 ? group.Deadlines[0].Id : Guid.Empty;
            Add(true, g, startSec, endSec, 4, tie);
        }

        if (candidates.Count == 0)
            return (itemLanes, deadlineLanes);

        candidates.Sort((a, b) =>
        {
            var cmp = a.StartSec.CompareTo(b.StartSec);
            if (cmp != 0) return cmp;
            cmp = b.EndSec.CompareTo(a.EndSec);
            if (cmp != 0) return cmp;
            cmp = a.KindRank.CompareTo(b.KindRank);
            if (cmp != 0) return cmp;
            cmp = a.TieBreaker.CompareTo(b.TieBreaker);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var compStart = 0;
        var compMaxEnd = candidates[0].EndSec;
        for (var i = 1; i <= candidates.Count; i++)
        {
            var flush = i == candidates.Count || candidates[i].StartSec >= compMaxEnd;
            if (flush)
            {
                var laneEnds = new List<int>();
                var assigned = new (bool IsDeadline, int Index, int LaneIndex)[i - compStart];
                for (var k = compStart; k < i; k++)
                {
                    var cand = candidates[k];
                    var laneIdx = -1;
                    for (var l = 0; l < laneEnds.Count; l++)
                    {
                        if (laneEnds[l] <= cand.StartSec)
                        {
                            laneIdx = l;
                            laneEnds[l] = cand.EndSec;
                            break;
                        }
                    }
                    if (laneIdx < 0)
                    {
                        laneIdx = laneEnds.Count;
                        laneEnds.Add(cand.EndSec);
                    }
                    assigned[k - compStart] = (cand.IsDeadline, cand.Index, laneIdx);
                }

                var totalLanes = Math.Max(1, laneEnds.Count);
                foreach (var a in assigned)
                {
                    if (a.IsDeadline)
                        deadlineLanes[a.Index] = (a.LaneIndex, totalLanes);
                    else
                        itemLanes[a.Index] = (a.LaneIndex, totalLanes);
                }

                if (i < candidates.Count)
                {
                    compStart = i;
                    compMaxEnd = candidates[i].EndSec;
                }
            }
            else if (candidates[i].EndSec > compMaxEnd)
            {
                compMaxEnd = candidates[i].EndSec;
            }
        }

        return (itemLanes, deadlineLanes);
    }

    /// <summary>
    /// Computes the visible hour window from configurable active hours, auto-expanding
    /// earlier (down to 0) or later (up to 24) if any item falls outside active hours.
    /// </summary>
    public static TimelineWindow ComputeVisibleWindow(
        IEnumerable<EvaluatedDayDto> days,
        int activeStartHour = 8,
        int activeEndHour = 22,
        double pixelsPerHour = DefaultPixelsPerHour,
        TimeZoneInfo? deadlineTimeZone = null)
    {
        activeStartHour = Math.Clamp(activeStartHour, 0, 22);
        activeEndHour = Math.Clamp(activeEndHour, activeStartHour + 2, 24);

        var visibleStart = activeStartHour;
        var visibleEnd = activeEndHour;
        var earlyOverflow = false;
        var lateOverflow = false;

        foreach (var day in days)
        {
            foreach (var item in day.TimelineItems)
            {
                var startH = item.StartTime.Hour;
                var endH = item.EndTime.Hour + (item.EndTime.Minute > 0 || item.EndTime.Second > 0 ? 1 : 0);
                if (item.EndsAtMidnight || item.EndTime < item.StartTime) endH = 24;
                else if (endH <= startH) endH = Math.Min(24, startH + 1);

                if (startH < activeStartHour)
                {
                    earlyOverflow = true;
                    visibleStart = Math.Min(visibleStart, startH);
                }
                if (endH > activeEndHour)
                {
                    lateOverflow = true;
                    visibleEnd = Math.Max(visibleEnd, Math.Min(24, endH));
                }
            }

            foreach (var ddl in day.Deadlines)
            {
                if (ddl.IsAllDay) continue;
                var dueTime = ResolveDeadlineLocalTime(ddl, deadlineTimeZone);
                var (slotStart, slotEnd, endsAtMidnight) = ComputeDeadlineSlot(dueTime);
                var startH = slotStart.Hour;
                var endH = endsAtMidnight ? 24 : slotEnd.Hour + (slotEnd.Minute > 0 || slotEnd.Second > 0 ? 1 : 0);
                if (startH < activeStartHour)
                {
                    earlyOverflow = true;
                    visibleStart = Math.Min(visibleStart, startH);
                }
                if (endH > activeEndHour)
                {
                    lateOverflow = true;
                    visibleEnd = Math.Max(visibleEnd, Math.Min(24, endH));
                }
            }
        }

        return new TimelineWindow(
            Math.Clamp(visibleStart, 0, 23),
            Math.Clamp(visibleEnd, Math.Clamp(visibleStart, 0, 23) + 1, 24),
            activeStartHour,
            activeEndHour,
            earlyOverflow,
            lateOverflow,
            ClampZoom(pixelsPerHour));
    }

    public static TimelineCardRect ComputeCardRect(
        TimeOnly startTime,
        TimeOnly endTime,
        int laneIndex,
        int totalLanes,
        double columnX,
        double columnWidth,
        TimelineWindow window,
        double gutterPadding = 2.0,
        double minimumHeight = 0)
    {
        var lanes = Math.Max(1, totalLanes);
        var lane = Math.Clamp(laneIndex, 0, lanes - 1);

        var startMinutes = startTime.Hour * 60.0 + startTime.Minute + startTime.Second / 60.0;
        var endMinutes = endTime.Hour * 60.0 + endTime.Minute + endTime.Second / 60.0;
        if (endMinutes < startMinutes) endMinutes = 24 * 60;
        else if (endMinutes == startMinutes) endMinutes += 15;

        var originMinutes = window.VisibleStartHour * 60.0;
        var y = (startMinutes - originMinutes) * (window.PixelsPerHour / 60.0);
        var rawHeight = (endMinutes - startMinutes) * (window.PixelsPerHour / 60.0);
        // A visual minimum can only be applied together with AssignDayLanes for this zoom.
        var h = Math.Max(minimumHeight, rawHeight - Math.Min(2, rawHeight * 0.1));
        y = Math.Min(y, window.TotalHeight - h);

        var usableWidth = Math.Max(12.0, columnWidth - gutterPadding * 2);
        var laneWidth = usableWidth / lanes;
        var x = columnX + gutterPadding + lane * laneWidth;
        var w = laneWidth - (lanes > 1 ? Math.Min(2, laneWidth * 0.1) : 0);

        return new TimelineCardRect(x, Math.Max(0, y), w, h);
    }

    public static double? ComputeCurrentTimeY(TimeOnly nowTime, TimelineWindow window)
    {
        var nowMinutes = nowTime.Hour * 60.0 + nowTime.Minute;
        var startMinutes = window.VisibleStartHour * 60.0;
        var endMinutes = window.VisibleEndHour * 60.0;
        if (nowMinutes < startMinutes || nowMinutes > endMinutes) return null;
        return (nowMinutes - startMinutes) * (window.PixelsPerHour / 60.0);
    }

    public static (TimeOnly Start, TimeOnly End) SnapDragRangeTo15Minutes(
        double startY,
        double endY,
        TimelineWindow window)
    {
        var y0 = Math.Max(0, Math.Min(startY, endY));
        var y1 = Math.Max(0, Math.Max(startY, endY));
        var minPerPx = 60.0 / window.PixelsPerHour;
        var origin = window.VisibleStartHour * 60.0;

        var rawStart = origin + y0 * minPerPx;
        var rawEnd = origin + y1 * minPerPx;

        var snappedStart = (int)(Math.Floor(rawStart / 15.0) * 15);
        var snappedEnd = (int)(Math.Ceiling(rawEnd / 15.0) * 15);
        if (Math.Abs(endY - startY) < 3 || snappedEnd <= snappedStart)
            snappedEnd = snappedStart + 60;

        // TimeOnly cannot represent 24:00. Keep the final selection valid at 23:45.
        var last = Math.Min(23 * 60 + 59, window.VisibleEndHour * 60);
        snappedStart = Math.Clamp(snappedStart, (int)origin, window.VisibleEndHour * 60 - 15);
        snappedEnd = Math.Clamp(snappedEnd, Math.Min(last, snappedStart + 15), last);

        return (
            new TimeOnly(snappedStart / 60, snappedStart % 60),
            new TimeOnly(snappedEnd / 60, snappedEnd % 60)
        );
    }
}
