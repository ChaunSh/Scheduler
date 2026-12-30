using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

public static class AgendaSummary
{
    public static IEnumerable<ExamDto> UpcomingExams(IEnumerable<ExamDto> exams,
        IReadOnlyList<EvaluatedDayDto> days, DateTime now)
    {
        if (days.Count == 0) return [];
        var today = DateOnly.FromDateTime(now);
        var currentTime = TimeOnly.FromDateTime(now);
        return exams.Where(e => e.ExamDate >= days[0].Date && e.ExamDate <= days[^1].Date &&
                (e.ExamDate > today || e.ExamDate == today && (e.EndTime < e.StartTime || e.EndTime > currentTime)))
            .OrderBy(e => e.ExamDate).ThenBy(e => e.StartTime)
            .Take(4);
    }
}
