using Scheduler.Client.Localization;
using Scheduler.Client.Models;

namespace Scheduler.Client.Layout;

/// <summary>Formats a course's instructor header and merged session lines for list display.</summary>
public static class CourseDisplayFormatter
{
    public static (string SharedInstructor, string SlotsSummary) FormatCourseSummary(
        CourseDto course,
        LocalizationService lang)
    {
        var slots = course.Slots;
        var distinctInstructors = slots
            .Select(s => string.IsNullOrWhiteSpace(s.Instructor) ? course.Instructor : s.Instructor)
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Select(i => i!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sharedInstructor = distinctInstructors.Count == 1
            && slots.Count > 0
            && slots.All(s => !string.IsNullOrWhiteSpace(string.IsNullOrWhiteSpace(s.Instructor) ? course.Instructor : s.Instructor))
            ? distinctInstructors[0]
            : course.Instructor?.Trim() ?? string.Empty;

        var daySep = lang.IsChinese ? "、" : ", ";
        var patternSep = lang.IsChinese ? "；" : "; ";

        var sessionGroups = slots
            .GroupBy(s => (
                SectionKey: (s.Section ?? string.Empty).Trim().ToUpperInvariant(),
                ComponentLabel: s.Component.DisplayLabel))
            .OrderBy(g => string.IsNullOrEmpty(g.Key.SectionKey) ? 1 : 0)
            .ThenBy(g => g.Key.SectionKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.SelectMany(s => s.Weekdays).DefaultIfEmpty((RustWeekday)7).Min(w => (int)w))
            .ThenBy(g => g.Min(s => s.StartTime));

        var lines = new List<string>();
        foreach (var group in sessionGroups)
        {
            var displaySection = group
                .Select(s => s.Section?.Trim())
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var prefix = string.IsNullOrWhiteSpace(displaySection)
                ? group.Key.ComponentLabel
                : $"{displaySection} ({group.Key.ComponentLabel})";

            var patterns = group
                .GroupBy(s =>
                {
                    var loc = string.IsNullOrWhiteSpace(s.Location) ? string.Empty : s.Location.Trim();
                    var effInst = string.IsNullOrWhiteSpace(s.Instructor) ? course.Instructor : s.Instructor;
                    var inst = string.IsNullOrEmpty(sharedInstructor) && !string.IsNullOrWhiteSpace(effInst)
                        ? effInst.Trim()
                        : string.Empty;
                    return (s.StartTime, s.EndTime, Location: loc, Instructor: inst);
                })
                .Select(pg => (
                    Key: pg.Key,
                    Weekdays: pg.SelectMany(s => s.Weekdays)
                        .Distinct()
                        .OrderBy(w => (int)w)
                        .ToList()))
                .OrderBy(p => p.Weekdays.Count > 0 ? (int)p.Weekdays[0] : 7)
                .ThenBy(p => p.Key.StartTime)
                .ToList();

            if (patterns.Count == 1)
            {
                var p = patterns[0];
                var days = string.Join(daySep, p.Weekdays.Select(lang.WeekdayShort));
                var time = $"{lang.FormatTime(p.Key.StartTime)}–{lang.FormatTime(p.Key.EndTime)}";
                var parts = new List<string> { prefix, $"{days} {time}".Trim() };
                if (!string.IsNullOrEmpty(p.Key.Location)) parts.Add(p.Key.Location);
                if (!string.IsNullOrEmpty(p.Key.Instructor)) parts.Add(p.Key.Instructor);
                lines.Add(string.Join("  ·  ", parts));
            }
            else
            {
                var patternTexts = patterns.Select(p =>
                {
                    var days = string.Join(daySep, p.Weekdays.Select(lang.WeekdayShort));
                    var time = $"{lang.FormatTime(p.Key.StartTime)}–{lang.FormatTime(p.Key.EndTime)}";
                    var text = $"{days} {time}".Trim();
                    if (!string.IsNullOrEmpty(p.Key.Location)) text += $" {p.Key.Location}";
                    if (!string.IsNullOrEmpty(p.Key.Instructor)) text += $" ({p.Key.Instructor})";
                    return text;
                });
                lines.Add($"{prefix}  ·  {string.Join(patternSep, patternTexts)}");
            }
        }

        return (sharedInstructor, string.Join(Environment.NewLine, lines));
    }
}
