using Scheduler.Client.Models;

namespace Scheduler.Client.Widget;

public sealed record WidgetClassItem(
    Guid EntityId,
    Guid? SlotId,
    string Title,
    string? Location,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? ColorHex,
    bool IsMovedIn,
    bool IsOngoing,
    int MinutesRemainingOrUntilStart,
    bool EndsAtMidnight = false);

public sealed record WidgetUrgentItem(
    bool IsExam,
    Guid EntityId,
    string Title,
    string? SubtitleOrTag,
    DateOnly Date,
    TimeOnly? Time,
    int DaysUntil,
    bool IsCompleted);

public sealed record WidgetSnapshot(
    DateOnly Today,
    List<DayBannerDto> TodayBanners,
    List<WidgetClassItem> RemainingClasses,
    List<WidgetUrgentItem> UpcomingExamsAndDdls,
    WidgetClassItem? PrimaryCompactClass,
    WidgetUrgentItem? PrimaryCompactUrgent)
{
    public bool HasSameContent(WidgetSnapshot? other) =>
        other is not null && Today == other.Today &&
        RemainingClasses.Select(c => c.IsOngoing ? c with { MinutesRemainingOrUntilStart = 0 } : c)
            .SequenceEqual(other.RemainingClasses.Select(c => c.IsOngoing ? c with { MinutesRemainingOrUntilStart = 0 } : c)) &&
        UpcomingExamsAndDdls.SequenceEqual(other.UpcomingExamsAndDdls) &&
        TodayBanners.Select(b => (b.Kind, b.Label, b.TargetWeekday))
            .SequenceEqual(other.TodayBanners.Select(b => (b.Kind, b.Label, b.TargetWeekday)));
}

public static class WidgetSnapshotBuilder
{
    public const int MaxUrgentItems = 8;

    public static WidgetSnapshot Build(
        DateTimeOffset nowLocal,
        IReadOnlyList<EvaluatedDayDto> evaluatedHorizonDays, TimeZoneInfo? timeZone = null)
    {
        var today = DateOnly.FromDateTime(nowLocal.DateTime);
        var nowTime = TimeOnly.FromDateTime(nowLocal.DateTime);
        var nowMinutes = nowTime.Hour * 60 + nowTime.Minute;

        var todayDto = evaluatedHorizonDays.FirstOrDefault(d => d.Date == today);
        var banners = todayDto?.Banners.ToList() ?? [];

        var remainingClasses = new List<WidgetClassItem>();
        if (todayDto is not null)
        {
            foreach (var item in todayDto.TimelineItems
                         .Where(it => !it.IsGhost && it.Kind == TimelineItemKind.Course && (it.EndsAtMidnight || it.EndTime > nowTime))
                         .OrderBy(it => it.StartTime)
                         .ThenBy(it => it.Title, StringComparer.Ordinal))
            {
                var startMin = item.StartTime.Hour * 60 + item.StartTime.Minute;
                var endMin = item.EndsAtMidnight ? 1440 : item.EndTime.Hour * 60 + item.EndTime.Minute;
                var isOngoing = item.StartTime <= nowTime;
                var mins = isOngoing ? Math.Max(1, endMin - nowMinutes) : Math.Max(0, startMin - nowMinutes);
                remainingClasses.Add(new WidgetClassItem(
                    item.EntityId,
                    item.SlotId,
                    item.Title,
                    item.Location,
                    item.StartTime,
                    item.EndTime,
                    item.ColorHex,
                    item.IsMovedIn,
                    isOngoing,
                    mins, item.EndsAtMidnight));
            }
        }

        var urgents = new List<WidgetUrgentItem>();
        foreach (var day in evaluatedHorizonDays.Where(d => d.Date >= today))
        {
            var daysUntil = day.Date.DayNumber - today.DayNumber;

            foreach (var exam in day.TimelineItems.Where(it => !it.IsGhost && (!it.IsContinuation || day.Date == today) && it.Kind == TimelineItemKind.Exam))
            {
                if (day.Date == today && !exam.EndsAtMidnight && exam.EndTime <= nowTime)
                    continue;
                urgents.Add(new WidgetUrgentItem(
                    IsExam: true,
                    EntityId: exam.EntityId,
                    Title: exam.Title,
                    SubtitleOrTag: string.IsNullOrWhiteSpace(exam.Location) ? exam.CourseCode : $"{exam.CourseCode} {exam.Location}".Trim(),
                    Date: day.Date,
                    Time: exam.StartTime,
                    DaysUntil: daysUntil,
                    IsCompleted: false));
            }

            foreach (var ddl in day.Deadlines)
            {
                if (ddl.IsCompleted && day.Date > today)
                    continue;
                var dueLocal = timeZone is null ? ddl.DueAtUtc.ToOffset(nowLocal.Offset) : TimeZoneInfo.ConvertTime(ddl.DueAtUtc, timeZone);
                TimeOnly? dueTime = ddl.IsAllDay ? null : TimeOnly.FromDateTime(dueLocal.DateTime);
                urgents.Add(new WidgetUrgentItem(
                    IsExam: false,
                    EntityId: ddl.Id,
                    Title: ddl.Title,
                    SubtitleOrTag: ddl.CourseTag,
                    Date: day.Date,
                    Time: dueTime,
                    DaysUntil: daysUntil,
                    IsCompleted: ddl.IsCompleted));
            }
        }

        var orderedUrgents = urgents
            .OrderBy(u => u.IsCompleted)
            .ThenBy(u => u.Date)
            .ThenBy(u => u.Time ?? new TimeOnly(23, 59))
            .ThenBy(u => u.IsExam ? 0 : 1)
            .ThenBy(u => u.Title, StringComparer.Ordinal)
            .Take(MaxUrgentItems)
            .ToList();

        var primaryClass = remainingClasses.FirstOrDefault();
        var primaryUrgent = orderedUrgents.FirstOrDefault(u => !u.IsCompleted) ?? orderedUrgents.FirstOrDefault();

        return new WidgetSnapshot(
            today,
            banners,
            remainingClasses,
            orderedUrgents,
            primaryClass,
            primaryUrgent);
    }
}

/// <summary>
/// Pure Win32 window style and layered alpha calculations for the borderless floating companion widget.
/// </summary>
public static class Win32WidgetStyleHelper
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    public const long WS_CAPTION = 0x00C00000L;
    public const long WS_THICKFRAME = 0x00040000L;
    public const long WS_MINIMIZEBOX = 0x00020000L;
    public const long WS_MAXIMIZEBOX = 0x00010000L;
    public const long WS_SYSMENU = 0x00080000L;

    public const long WS_EX_TRANSPARENT = 0x00000020L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    public const long WS_EX_LAYERED = 0x00080000L;

    public const uint LWA_ALPHA = 0x00000002;
    public const double MinOpacity = 0.20;
    public const double MaxOpacity = 1.00;

    public static (int X, int Y) FitToWorkArea(int x, int y, int width, int height,
        int left, int top, int workWidth, int workHeight)
        => (Math.Clamp(x, left, left + Math.Max(0, workWidth - width)),
            Math.Clamp(y, top, top + Math.Max(0, workHeight - height)));

    public static nint ComputeBorderlessWindowStyle(nint currentStyle)
    {
        const long chromeMask = WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
        return unchecked((nint)(((long)currentStyle) & ~chromeMask));
    }

    public static nint ComputeExtendedWindowStyle(nint currentExStyle, bool isLockedClickThrough)
    {
        long ex = (long)currentExStyle;
        ex |= WS_EX_LAYERED | WS_EX_TOOLWINDOW;
        ex &= ~WS_EX_APPWINDOW;
        if (isLockedClickThrough)
            ex |= WS_EX_TRANSPARENT;
        else
            ex &= ~WS_EX_TRANSPARENT;
        return unchecked((nint)ex);
    }

    public static double ClampOpacity(double opacity)
        => Math.Clamp(double.IsNaN(opacity) ? 0.88 : opacity, MinOpacity, MaxOpacity);

    public static byte ComputeLayeredAlphaByte(double opacity)
    {
        var clamped = ClampOpacity(opacity);
        return (byte)Math.Clamp((int)Math.Round(clamped * 255.0), 51, 255);
    }
}
