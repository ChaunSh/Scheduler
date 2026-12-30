using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

/// <summary>Projects the loaded agenda only. Cards keep the original IDs and action targets.</summary>
public sealed record AgendaFilter(
    string Query = "", bool Courses = true, bool Exams = true, bool Activities = true,
    bool Personal = true, bool Deadlines = true, bool Banners = true)
{
    public bool IsSearching => !string.IsNullOrWhiteSpace(Query);
    public bool IsFiltered => IsSearching || !Courses || !Exams || !Activities || !Personal || !Deadlines || !Banners;

    private bool Includes(TimelineItemKind kind) => kind switch
    {
        TimelineItemKind.Course => Courses,
        TimelineItemKind.Exam => Exams,
        TimelineItemKind.Activity => Activities,
        TimelineItemKind.PersonalEvent => Personal,
        _ => true
    };

    public List<EvaluatedDayDto> Apply(IEnumerable<EvaluatedDayDto> days)
    {
        var terms = new LocalSearchQuery(Query);
        var result = new List<EvaluatedDayDto>();
        foreach (var day in days)
        {
            var date = terms.DateToken(day.Date);
            var filtered = new EvaluatedDayDto
            {
                Date = day.Date,
                Banners = Banners ? day.Banners.Where(b => terms.Matches(date, b.Label)).ToList() : [],
                AllDayItems = day.AllDayItems.Where(i => Includes(i.Kind) && terms.Matches(date, i.Title, i.Location)).ToList(),
                TimelineItems = day.TimelineItems.Where(i => Includes(i.Kind) &&
                    terms.Matches(date, i.Title, i.Location, i.CourseCode, i.Subtitle)).ToList(),
                Deadlines = Deadlines ? day.Deadlines.Where(d => terms.Matches(date, d.Title, d.CourseTag)).ToList() : []
            };
            if (Count(filtered) > 0) result.Add(filtered);
        }
        return result;
    }

    public static int Count(EvaluatedDayDto day)
        => day.Banners.Count + day.AllDayItems.Count + day.TimelineItems.Count + day.Deadlines.Count;

    // Keep the day chosen by the calendar. Within that group, a task displayed early still shows
    // its true due time and follows the events that happen before it.
    public static IEnumerable<(EvaluatedTimelineItemDto? Item, CanvasDeadlineDto? Deadline)> InTimeOrder(
        EvaluatedDayDto day, TimeZoneInfo zone)
    {
        var rows = new List<(DateTime When, EvaluatedTimelineItemDto? Item, CanvasDeadlineDto? Deadline)>();
        foreach (var item in day.TimelineItems)
            rows.Add((day.Date.ToDateTime(item.StartTime), item, null));
        foreach (var task in day.Deadlines)
            rows.Add((task.IsAllDay ? DateTime.MinValue : TimeZoneInfo.ConvertTime(task.DueAtUtc, zone).DateTime, null, task));
        return rows.OrderBy(row => row.When).Select(row => (row.Item, row.Deadline));
    }
}
