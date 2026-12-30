using System.Globalization;
using Scheduler.Client.Models;
using Scheduler.Client.Validation;

namespace Scheduler.Client.Modules;

/// <summary>All adapters produce drafts. Only the normal SIS wizard may commit a reviewed draft.</summary>
public sealed class CourseImport(ModuleCatalog catalog)
{
    private static readonly string[] Chinese =
        ["课程代码", "课程名称", "星期", "开始时间", "结束时间", "地点", "教师", "班别", "类型", "班号", "周次", "单双周", "起始日期", "结束日期"];
    private const int MaxSlots = 120;

    public async Task<SisParsePreviewDto> PreviewAsync(PluginPackage package, SemesterDto semester,
        CourseDocument document, Func<Guid, string, CancellationToken, Task<SisParsePreviewDto>> hkust,
        CancellationToken ct = default)
    {
        var importer = package.Manifest.Importer;
        if (importer is null) throw new PluginException("Missing");
        catalog.RequireCurrent(package);
        ct.ThrowIfCancellationRequested();
        SisParsePreviewDto preview;
        if (package.Id == ModuleIds.Hkust)
        {
            if (!document.Text.Contains("trCLASS_MTG_VW$", StringComparison.Ordinal) ||
                !document.Text.Contains("PAGROUPDIVIDER", StringComparison.Ordinal)) throw new PluginException("Sis");
            preview = await hkust(semester.Id, document.Text, ct);
        }
        else
        {
            var rows = importer.UseScript
                ? await new PluginRuntime(catalog).InvokeAsync<Dictionary<string, string>[]>(package, new
                {
                    kind = "import", format = importer.Format, text = document.Text, rows = document.Rows,
                    workbook = document.IsWorkbook, date1904 = document.Uses1904Dates,
                    settings = catalog.GetSettings(package),
                    semester = new { start = semester.StartDate, end = semester.EndDate,
                        weeks = semester.TotalTeachingWeeks, weekStart = semester.WeekStartDay.ToString() },
                }, ct)
                : Project(document, importer);
            preview = Draft(package.Id, semester, rows, document);
        }
        ct.ThrowIfCancellationRequested();
        catalog.RequireCurrent(package);
        return preview;
    }

    private static Dictionary<string, string>[] Project(CourseDocument doc, CourseImporter importer)
    {
        if (doc.Rows.Count < 2) throw new PluginException("Columns");
        var headers = doc.Rows[0];
        var mapping = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < headers.Length; i++)
        {
            var label = headers[i].Trim();
            if (label.Length == 0) continue;
            string? column;
            if (importer.Columns is { } columns)
            {
                column = columns.FirstOrDefault(pair => pair.Value.Equals(label, StringComparison.OrdinalIgnoreCase)).Key;
            }
            else
            {
                int n = Array.IndexOf(Chinese, label);
                column = n >= 0 ? CourseColumns.All[n] : CourseColumns.All.FirstOrDefault(
                    k => k.Equals(label, StringComparison.OrdinalIgnoreCase));
            }
            if (column is not null && !mapping.TryAdd(column, i)) throw new PluginException("Columns");
        }
        if (!CourseColumns.Required.All(mapping.ContainsKey)) throw new PluginException("Columns");
        return doc.Rows.Skip(1).Select(row => mapping.ToDictionary(pair => pair.Key,
            pair => pair.Value < row.Length ? row[pair.Value].Trim() : "")).ToArray();
    }

    private static SisParsePreviewDto Draft(string id, SemesterDto term, Dictionary<string, string>[] rows, CourseDocument document)
    {
        if (rows.Length < 1) throw new PluginException("Empty");
        if (rows.Length > MaxSlots) throw new PluginException("LimitRows");
        var preview = new SisParsePreviewDto
        {
            ParserId = id, SemesterId = term.Id.ToString(),
            SemesterBounds = new(term.StartDate, term.EndDate),
        };
        var groups = new Dictionary<string, ParsedCourseDraftDto>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Length; i++)
        {
            try
            {
                var row = rows[i];
                if (row == null || !CourseColumns.Required.All(row.ContainsKey)
                    || row.Any(p => !CourseColumns.All.Contains(p.Key) || p.Value is null ||
                        (p.Value.Length != 0 && !PluginSchema.Text(p.Value.Trim(), 256))))
                    throw new PluginException("Output");
                string Field(string key) => row.GetValueOrDefault(key)?.Trim() ?? "";
                string? Optional(string key) => Field(key) is { Length: > 0 } value ? value : null;
                string code = Field("code"), title = Field("title");
                if (!PluginSchema.Text(code, 60) || !PluginSchema.Text(title, 160)) throw new PluginException("Fields");
                if (!groups.TryGetValue(code, out var course))
                {
                    course = new ParsedCourseDraftDto { Code = code, Title = title };
                    groups.Add(code, course);
                    preview.Courses.Add(course);
                }
                else if (course.Title != title) throw new PluginException("Duplicate");

                var start = ReadTime(Field("start"), document.IsWorkbook);
                var end = ReadTime(Field("end"), document.IsWorkbook);
                if (start == end) throw new PluginException("Time");
                var from = ReadDate(Field("from"), document);
                var to = ReadDate(Field("to"), document);
                var effectiveStart = from ?? term.StartDate;
                var effectiveEnd = to ?? term.EndDate;
                if (effectiveStart < term.StartDate || effectiveEnd > term.EndDate || effectiveStart > effectiveEnd)
                    throw new PluginException("Date");
                var section = Optional("section");
                var slot = new ParsedSlotDraftDto
                {
                    ClassNbr = Optional("classNo"), Section = section, Weekdays = Days(Field("days")),
                    Component = Optional("type") is { } type ? CourseComponentValue.FromDisplay(type)
                        : CourseComponentValue.InferFromSection(section),
                    StartTime = start, EndTime = end, Location = Optional("room"),
                    Instructor = Optional("teacher"), IsLocationTbd = Optional("room") == null,
                    StartDate = from, EndDate = to, EffectiveStartDate = effectiveStart, EffectiveEndDate = effectiveEnd,
                    WeekParity = Field("parity").ToLowerInvariant() switch
                    {
                        "" or "all" or "全部" or "每周" => null,
                        "even" or "双" or "双周" => WeekParity.Even,
                        "odd" or "单" or "单周" => WeekParity.Odd,
                        _ => throw new PluginException("Week"),
                    },
                };
                SetWeeks(slot, Field("weeks"), term.TotalTeachingWeeks);
                course.Slots.Add(slot);
                course.MeetingCount++;
            }
            catch (PluginException ex) { throw new PluginException(ex.Code, ex) { Row = i + 1 }; }
        }
        return preview;
    }

    private static TimeOnly ReadTime(string input, bool excel)
    {
        if (excel && double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double days)
            && days is >= 0 and < 1)
        {
            var seconds = (int)Math.Round(days * 86400);
            if (seconds is >= 0 and < 86400) return TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds));
        }
        if (ScheduleFormValidator.TryParseFlexibleTime(input, out var parsed)) return parsed;
        throw new PluginException("Time");
    }

    private static DateOnly? ReadDate(string value, CourseDocument document)
    {
        if (value.Length == 0) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date)) return date;
        if (document.IsWorkbook &&
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int serial))
        {
            // The same date in the 1900 and 1904 workbook systems differs by 1462 days.
            if (document.Uses1904Dates && serial is >= 0 and < 2957004) serial += 1462;
            else if (document.Uses1904Dates || serial is <= 60 or >= 2958466) throw new PluginException("Date");
            return DateOnly.FromDateTime(DateTime.FromOADate(serial));
        }
        throw new PluginException("Date");
    }

    private static List<RustWeekday> Days(string text)
    {
        var tokens = text.Replace("星期", "").Replace("周", "").ToLowerInvariant()
            .Split([',', '，', '、', '/', ' ', ';', '|', '+'], StringSplitOptions.RemoveEmptyEntries);
        var days = new SortedSet<RustWeekday>();
        foreach (string token in tokens)
        {
            var day = token switch
            {
                "1" or "mon" or "monday" or "mo" or "一" => RustWeekday.Mon,
                "2" or "tue" or "tuesday" or "tu" or "二" => RustWeekday.Tue,
                "3" or "wed" or "wednesday" or "we" or "三" => RustWeekday.Wed,
                "4" or "thu" or "thursday" or "th" or "四" => RustWeekday.Thu,
                "5" or "fri" or "friday" or "fr" or "五" => RustWeekday.Fri,
                "6" or "sat" or "saturday" or "sa" or "六" => RustWeekday.Sat,
                "7" or "sun" or "sunday" or "su" or "日" or "天" => RustWeekday.Sun,
                _ => throw new PluginException("Day"),
            };
            days.Add(day);
        }
        return days.Count != 0 ? [.. days] : throw new PluginException("Day");
    }

    private static void SetWeeks(ParsedSlotDraftDto slot, string text, int total)
    {
        if (text == "") return;
        var weeks = new SortedSet<int>();
        foreach (var part in text.Split([',', '，', '、', ';'], StringSplitOptions.TrimEntries))
        {
            var range = part.Split(['-', '–', '~'], StringSplitOptions.TrimEntries);
            if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out int first)
                || !int.TryParse(range[^1], out int last) || first < 1 || first > last || last > Math.Min(total, 255))
                throw new PluginException("Week");
            for (int i = first; i <= last; i++) weeks.Add(i);
        }
        if (weeks.Count > 1 && weeks.Max - weeks.Min + 1 == weeks.Count)
            slot.WeekRange = new(weeks.Min, weeks.Max);
        else slot.ExplicitWeeks = [.. weeks];
    }
}
