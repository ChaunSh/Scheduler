using Scheduler.Client.Models;

namespace Scheduler.Client.Localization;

public static class MonthlyWeekdayOptions
{
    private static readonly (int Ordinal, string Key)[] Options =
    [
        (1, "First"), (2, "Second"), (3, "Third"), (4, "Fourth"), (5, "Fifth"),
        (-1, "Last"), (-2, "SecondLast"), (-3, "ThirdLast"), (-4, "FourthLast"), (-5, "FifthLast")
    ];

    public static int FromDate(DateOnly date) => (date.Day - 1) / 7 + 1;

    public static int IndexOf(int ordinal) => Array.FindIndex(Options, option => option.Ordinal == ordinal);

    public static int? ValueAt(int index) => index >= 0 && index < Options.Length ? Options[index].Ordinal : null;

    public static IEnumerable<string> Labels(LocalizationService lang, RustWeekday weekday)
    {
        var day = lang.CurrentCultureInfo.DateTimeFormat.GetDayName(weekday.ToDayOfWeek());
        return Options.Select(option => lang.Format($"Recurrence.Ordinal.{option.Key}", day));
    }
}
