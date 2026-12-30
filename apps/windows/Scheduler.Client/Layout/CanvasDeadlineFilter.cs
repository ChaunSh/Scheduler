using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

public enum CanvasDeadlineBucket { Due, Missed, Done }

public static class CanvasDeadlineFilter
{
    public static bool HasStatusChange(IEnumerable<CanvasDeadlineDto> items, DateTimeOffset before, DateTimeOffset now)
        => items.Any(d => Classify(d, before) != Classify(d, now));

    public static CanvasDeadlineBucket Classify(CanvasDeadlineDto item, DateTimeOffset nowUtc)
    {
        if (item.IsCompleted) return CanvasDeadlineBucket.Done;
        return item.DueAtUtc < nowUtc ? CanvasDeadlineBucket.Missed : CanvasDeadlineBucket.Due;
    }

    public static (int DueCount, int MissedCount, int DoneCount, List<CanvasDeadlineDto> Filtered) FilterAndSort(
        IEnumerable<CanvasDeadlineDto> items,
        CanvasDeadlineBucket bucket,
        DateTimeOffset nowUtc,
        string? search = null,
        TimeZoneInfo? zone = null)
    {
        var query = new LocalSearchQuery(search);
        int due = 0, missed = 0, done = 0;
        var filtered = new List<CanvasDeadlineDto>();

        foreach (var item in items)
        {
            if (!query.IsEmpty && !query.Matches(item.Title, item.CourseTag, item.Description,
                query.DateToken(CanvasDeadlineTime.DueDate(item, zone ?? TimeZoneInfo.Local)), query.DateToken(item.DisplayDate)))
                continue;
            var b = Classify(item, nowUtc);
            switch (b)
            {
                case CanvasDeadlineBucket.Due: due++; break;
                case CanvasDeadlineBucket.Missed: missed++; break;
                case CanvasDeadlineBucket.Done: done++; break;
            }
            if (b == bucket) filtered.Add(item);
        }

        filtered.Sort((a, b) =>
        {
            var byTime = bucket switch
            {
                CanvasDeadlineBucket.Due => a.DueAtUtc.CompareTo(b.DueAtUtc),
                CanvasDeadlineBucket.Missed => b.DueAtUtc.CompareTo(a.DueAtUtc),
                _ => (b.CompletedAt ?? b.DueAtUtc).CompareTo(a.CompletedAt ?? a.DueAtUtc)
            };
            if (byTime != 0) return byTime;
            var byTitle = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
            return byTitle != 0 ? byTitle : a.Id.CompareTo(b.Id);
        });

        return (due, missed, done, filtered);
    }
}
