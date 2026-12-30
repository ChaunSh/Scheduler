using Scheduler.Client.Localization;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

// Use the underlying records, since a cancelled occurrence may have no calendar item.
public sealed record ScheduleAdjustment(EntityKind Kind, Guid Id, DateOnly Date, string Title,
    string Subtitle, DateOnly? Until = null, DateOnly? MovedTo = null)
{
    public bool AppliesTo(DateOnly day) => (Date <= day && day <= (Until ?? Date)) || day == MovedTo;

    public static IEnumerable<CalendarDayOverrideDto> RulesForClass(EvaluatedTimelineItemDto item,
        IEnumerable<CalendarDayOverrideDto> days)
    {
        if (item.Kind != TimelineItemKind.Course) yield break;
        var weekday = item.SubstitutedFromWeekday ?? (item.GhostReason as SubstitutedOutGhost)?.TargetWeekday;
        foreach (var day in days)
        {
            if (day.TargetDate != item.OriginalDate) continue;
            if (day.Kind is DaySubstitutionDayOverride sub && sub.TargetWeekday == weekday ||
                day.Kind is HolidayCancelDayOverride && item.GhostReason is HolidayCancelledGhost)
                yield return day;
        }
    }

    public static IEnumerable<ScheduleAdjustment> Build(LocalizationService lang,
        IEnumerable<HolidayDto> holidays, IEnumerable<CalendarDayOverrideDto> days,
        IEnumerable<CourseInstanceOverrideDto> instances, IEnumerable<RecurrenceExceptionDto> exceptions,
        IEnumerable<CourseDto> courses, IEnumerable<ActivityDto> activities, IEnumerable<PersonalEventDto> personal)
    {
        static string Join(params string?[] parts) =>
            string.Join("  ·  ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        string Dates(DateOnly date, DateOnly? target) => target is { } other && other != date
            ? $"{lang.FormatDate(date)} → {lang.FormatDate(other)}" : lang.FormatDate(date);

        foreach (var h in holidays)
        {
            var range = h.StartDate == h.EndDate ? lang.FormatDate(h.StartDate)
                : $"{lang.FormatDate(h.StartDate)} – {lang.FormatDate(h.EndDate)}";
            yield return new(EntityKind.Holiday, h.Id, h.StartDate, h.Name,
                Join(lang.Get("Holiday.ModeMarker"), range), Until: h.EndDate);
        }
        foreach (var d in days)
        {
            var type = d.Kind is DaySubstitutionDayOverride makeup
                ? lang.Format("Adjustment.Makeup", lang.WeekdayShort(makeup.TargetWeekday))
                : lang.Get("Adjustment.CancelDay");
            yield return new(EntityKind.CalendarDayOverride, d.Id, d.TargetDate,
                string.IsNullOrWhiteSpace(d.Label) ? type : d.Label, Join(type, lang.FormatDate(d.TargetDate)));
        }

        var slots = courses.SelectMany(c => c.Slots.Select(s => (Course: c, Slot: s))).ToDictionary(x => x.Slot.Id);
        foreach (var entry in instances)
        {
            if (!slots.TryGetValue(entry.SlotId, out var parent)) continue;
            var moved = entry.Kind as RescheduleInstanceOverride;
            var label = entry.Kind switch
            {
                RescheduleInstanceOverride r => Join(lang.Get("Adjustment.Move"),
                    $"{lang.FormatTime(r.NewStartTime)}–{lang.FormatTime(r.NewEndTime)}", r.NewLocation),
                ModifyLocationInstanceOverride m => Join(lang.Get("Form.ChangeRoomThisClass"), m.NewLocation),
                _ => lang.Get("Form.CancelThisClass")
            };
            yield return new(EntityKind.CourseInstanceOverride, entry.Id, entry.OriginalDate,
                Join(parent.Course.ToString(), parent.Slot.Section),
                Join(label, Dates(entry.OriginalDate, moved?.NewDate), lang.FormatTime(parent.Slot.StartTime)),
                MovedTo: moved?.NewDate);
        }

        var owners = activities.Where(a => a.Recurrence != null)
            .ToDictionary(a => (RecurrenceOwnerKind.Activity, a.Id), a => a.Title);
        foreach (var p in personal.Where(p => p.Recurrence != null))
            owners[(RecurrenceOwnerKind.PersonalEvent, p.Id)] = p.Title;
        foreach (var entry in exceptions)
        {
            if (!owners.TryGetValue((entry.OwnerKind, entry.OwnerId), out var title)) continue;
            var edit = entry.Action as ModifyExceptionAction;
            var type = lang.Get(edit is null ? "Adjustment.Skipped" : "Adjustment.Changed");
            yield return new(EntityKind.RecurrenceException, entry.Id, entry.OccurrenceDate,
                Join(title, edit?.OverrideTitle), Join(type, Dates(entry.OccurrenceDate, edit?.OverrideDate),
                    edit?.OverrideLocation), MovedTo: edit?.OverrideDate);
        }
    }
}
