using System.Globalization;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;

namespace Scheduler.Client.Validation;

public sealed record FormValidationResult(
    bool CanSave,
    bool ParityRequiresSemesterError,
    List<string> Errors,
    List<string> Warnings);

public enum PreviewDayStatus
{
    None,
    ExistingHoliday,
    ExistingSubstitution,
    ProposedHolidayGreen,
    ProposedSubstitutionAmber
}

public sealed record PreviewCalendarDayInfo(
    DateOnly Date,
    PreviewDayStatus Status,
    string BadgeText);

public static class ScheduleFormValidator
{
    public static string FormatTimeInput(TimeOnly? value)
        => value is { } time
            ? time.ToString(time.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture)
            : string.Empty;

    public static bool TryParseFlexibleTime(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        // Normalize only the full-width keys commonly entered with a Chinese IME.
        var trimmed = text.Trim();
        var s = string.Create(trimmed.Length, trimmed, static (buffer, input) =>
        {
            for (var i = 0; i < input.Length; i++)
            {
                buffer[i] = input[i] switch
                {
                    >= '０' and <= '９' => (char)(input[i] - '０' + '0'),
                    '：' or '．' or '.' => ':',
                    var c => c
                };
            }
        });
        if (!s.Contains(':', StringComparison.Ordinal))
        {
            if (s.Length is < 1 or > 4 || !s.All(char.IsAsciiDigit)) return false;
            s = s.Length <= 2 ? s + ":00" : s.Insert(s.Length - 2, ":");
        }

        var parts = s.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length is < 1 or > 2 || !p.All(char.IsAsciiDigit))) return false;
        var sec = 0;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) || h > 23 ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m > 59 ||
            parts.Length == 3 && (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out sec) || sec > 59))
            return false;
        time = new TimeOnly(h, m, sec);
        return true;
    }

    public static bool TryParseReminders(string? text, out List<int> minutes)
    {
        minutes = [];
        if (string.IsNullOrWhiteSpace(text)) return true;
        var parts = text.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        var seen = new HashSet<int>();
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var value) || value < 0)
            {
                minutes.Clear();
                return false;
            }
            if (seen.Add(value)) minutes.Add(value);
        }
        return true;
    }

    public static bool TryParseTeachingWeeks(string rangeText, string weeksText, out WeekRangeTuple? range, out List<int>? weeks)
    {
        range = null;
        weeks = null;
        if (!string.IsNullOrWhiteSpace(rangeText))
        {
            var parts = rangeText.Split(['-', '–'], StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var start) ||
                !int.TryParse(parts[1], out var end) || start < 1 || end < start) return false;
            range = new(start, end);
        }
        if (!string.IsNullOrWhiteSpace(weeksText))
        {
            var values = new SortedSet<int>();
            foreach (var word in weeksText.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(word, out var value) || value <= 0) return false;
                values.Add(value);
            }
            if (values.Count == 0) return false;
            weeks = [.. values];
        }
        return true;
    }

    public static string FormatCourseDateFallbackPlaceholder(SemesterDto? semester, LocalizationService i18n)
    {
        if (semester is null) return i18n.Get("Form.CourseDateFallbackNoTerm");
        return i18n.Format(
            "Form.CourseDateFallbackHint",
            semester.StartDate.ToString("yyyy-MM-dd"),
            semester.EndDate.ToString("yyyy-MM-dd"));
    }

    public static FormValidationResult ValidateCourseSlot(
        SemesterDto? semester,
        string courseCode,
        string courseTitle,
        TimeOnly startTime,
        TimeOnly endTime,
        DateOnly? customStartDate,
        DateOnly? customEndDate,
        LocalizationService i18n)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (semester is null)
            errors.Add(i18n.Get("Form.SemesterRequired"));
        if (string.IsNullOrWhiteSpace(courseCode))
            errors.Add(i18n.Get("Form.CourseCodeRequired"));
        if (string.IsNullOrWhiteSpace(courseTitle))
            errors.Add(i18n.Get("Form.TitleRequired"));
        if (endTime == startTime)
            errors.Add(i18n.Get("Form.InvalidTime"));
        if ((customEndDate ?? semester?.EndDate) < (customStartDate ?? semester?.StartDate))
            errors.Add(i18n.Get("Form.InvalidRange"));

        if (semester is not null)
        {
            var effStart = customStartDate ?? semester.StartDate;
            var effEnd = customEndDate ?? semester.EndDate;
            if (effStart < semester.StartDate || effEnd > semester.EndDate)
                warnings.Add(i18n.Get("Form.OutOfSemesterWarning"));
        }

        return new FormValidationResult(errors.Count == 0, false, errors, warnings);
    }

    /// <summary>
    /// Enforces hard constraints for Activity & PersonalEvent forms:
    /// - Selecting ODD or EVEN teaching week recurrence (`SEMESTER_WEEK_PARITY`) strictly requires `semesterId != null`.
    /// - Non-all-day items require `distinct endpoints, with an earlier end on the next day`.
    /// - Unbound items (no semester) require an explicit `startDate`.
    /// </summary>
    public static FormValidationResult ValidateL2Item(
        string title,
        Guid? semesterId,
        DateOnly? startDate,
        bool isAllDay,
        TimeOnly? startTime,
        TimeOnly? endTime,
        RecurrenceRuleDto? recurrence,
        LocalizationService i18n,
        DateOnly? semesterStart = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var parityMissingSem = false;

        if (string.IsNullOrWhiteSpace(title))
            errors.Add(i18n.Get("Form.TitleRequired"));

        if (!isAllDay)
        {
            if (startTime is null || endTime is null)
                errors.Add(i18n.Get("Form.TimesRequired"));
            else if (endTime.Value == startTime.Value)
                errors.Add(i18n.Get("Form.InvalidTime"));
        }

        if (recurrence is not null)
        {
            if (recurrence.Frequency is SemesterWeekParityFrequency parity)
            {
                if (semesterId is null)
                {
                    parityMissingSem = true;
                    errors.Add(i18n.Get("Form.ParityRequiresSemester"));
                }
                if (parity.Parity == WeekParity.All)
                    errors.Add(i18n.Get("Form.InvalidRepeat"));
                if (parity.Weekdays.Count == 0)
                    errors.Add(i18n.Get("Form.WeekdayRequired"));
            }
            else if (recurrence.Frequency is WeeklyFrequency weekly && weekly.Weekdays.Count == 0)
            {
                errors.Add(i18n.Get("Form.WeekdayRequired"));
            }
            else if (recurrence.Frequency is MonthlyByWeekdayFrequency mw && (mw.Ordinal == 0 || mw.Ordinal < -5 || mw.Ordinal > 5))
            {
                errors.Add(i18n.Get("Form.InvalidRepeat"));
            }

            if (recurrence.End is UntilEnd until && until.Date < (startDate ?? semesterStart))
                errors.Add(i18n.Get("Form.InvalidRange"));
            if (recurrence.End is CountEnd { Count: <= 0 } ||
                recurrence.Frequency is DailyFrequency { Interval: <= 0 } or WeeklyFrequency { Interval: <= 0 }
                    or MonthlyByMonthdayFrequency { Interval: <= 0 } or MonthlyByMonthdayFrequency { DayOfMonth: < 1 or > 31 }
                    or MonthlyByWeekdayFrequency { Interval: <= 0 })
                errors.Add(i18n.Get("Form.InvalidRepeat"));
            if (startDate is null && semesterId is null)
                errors.Add(i18n.Get("Form.UnboundStartRequired"));
        }
        else if (startDate is null)
        {
            errors.Add(i18n.Get("Form.DateRequired"));
        }

        return new FormValidationResult(errors.Count == 0, parityMissingSem, errors, warnings);
    }

    public static Dictionary<DateOnly, PreviewCalendarDayInfo> BuildCalendarPdfPreview(
        int year,
        int month,
        IEnumerable<EvaluatedDayDto> existingDays,
        IEnumerable<AiProposalDto> pendingCalendarProposals,
        LocalizationService i18n)
    {
        var result = new Dictionary<DateOnly, PreviewCalendarDayInfo>();
        var daysInMonth = DateTime.DaysInMonth(year, month);
        for (int d = 1; d <= daysInMonth; d++)
        {
            var date = new DateOnly(year, month, d);
            result[date] = new PreviewCalendarDayInfo(date, PreviewDayStatus.None, string.Empty);
        }

        foreach (var day in existingDays)
        {
            if (day.Date.Year != year || day.Date.Month != month) continue;
            var sub = day.Banners.FirstOrDefault(b => b.Kind == BannerKind.DaySubstitution);
            if (sub is not null)
            {
                var wd = sub.TargetWeekday.HasValue ? i18n.WeekdayShort(sub.TargetWeekday.Value) : sub.Label;
                result[day.Date] = new PreviewCalendarDayInfo(day.Date, PreviewDayStatus.ExistingSubstitution, i18n.Format("Badge.SubShort", wd));
                continue;
            }
            var hol = day.Banners.FirstOrDefault(b => b.Kind is BannerKind.Holiday or BannerKind.HolidayCancel);
            if (hol is not null)
            {
                result[day.Date] = new PreviewCalendarDayInfo(day.Date, PreviewDayStatus.ExistingHoliday, i18n.Get("Badge.HolidayShort"));
            }
        }

        foreach (var p in pendingCalendarProposals.Where(x => x.Status == ProposalStatus.Pending))
        {
            if (p.Action is not AcademicCalendarRuleProposalAction rule) continue;
            if (rule.Holiday is { } h)
            {
                for (var cur = h.StartDate; cur <= h.EndDate; cur = cur.AddDays(1))
                {
                    if (cur.Year == year && cur.Month == month)
                        result[cur] = new PreviewCalendarDayInfo(cur, PreviewDayStatus.ProposedHolidayGreen, $"{i18n.Get("Badge.HolidayShort")} · {h.Name}");
                }
            }
            if (rule.DayOverride is { } ov && ov.TargetDate.Year == year && ov.TargetDate.Month == month)
            {
                if (ov.Kind is HolidayCancelDayOverride)
                {
                    result[ov.TargetDate] = new PreviewCalendarDayInfo(ov.TargetDate, PreviewDayStatus.ProposedHolidayGreen, $"{i18n.Get("Badge.HolidayShort")} · {ov.Label}");
                }
                else if (ov.Kind is DaySubstitutionDayOverride sub)
                {
                    var wd = i18n.WeekdayShort(sub.TargetWeekday);
                    result[ov.TargetDate] = new PreviewCalendarDayInfo(ov.TargetDate, PreviewDayStatus.ProposedSubstitutionAmber, i18n.Format("Badge.SubShort", wd));
                }
            }
        }

        return result;
    }
}
