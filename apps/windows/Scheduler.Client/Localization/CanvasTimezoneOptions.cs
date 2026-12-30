namespace Scheduler.Client.Localization;

public sealed record CanvasTimezoneChoice(string Id, string Label);

public static class CanvasTimezoneOptions
{
    private static readonly string[] CuratedIanaIds =
    [
        "Asia/Hong_Kong",
        "Asia/Shanghai",
        "Asia/Taipei",
        "Asia/Singapore",
        "Asia/Tokyo",
        "Asia/Seoul",
        "Australia/Sydney",
        "Europe/London",
        "Europe/Berlin",
        "America/New_York",
        "America/Chicago",
        "America/Los_Angeles",
        "UTC"
    ];

    public static string ResolveIanaId(string? configuredZone)
    {
        var zone = ResolveTimeZoneInfo(configuredZone);
        if (zone.HasIanaId) return zone.Id;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana))
            return iana;
        return "UTC";
    }

    public static TimeZoneInfo ResolveTimeZoneInfo(string? configuredZone)
    {
        var trimmed = configuredZone?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return TimeZoneInfo.Local;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(trimmed);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return TimeZoneInfo.Local;
        }
    }

    public static List<CanvasTimezoneChoice> BuildChoices(LocalizationService lang, string? currentConfigured = null)
    {
        var localIana = ResolveIanaId(null);
        var localOffset = FormatUtcOffset(TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow));
        var list = new List<CanvasTimezoneChoice>
        {
            new(string.Empty, lang.Format("Canvas.TimezoneSystem", localOffset, localIana))
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in CuratedIanaIds)
        {
            if (seen.Add(id))
                list.Add(new CanvasTimezoneChoice(id, FormatChoiceLabel(id)));
        }

        var trimmed = currentConfigured?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            list.Add(new CanvasTimezoneChoice(trimmed, FormatChoiceLabel(trimmed)));

        return list;
    }

    private static string FormatChoiceLabel(string ianaId)
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(ianaId);
            var offset = FormatUtcOffset(tz.GetUtcOffset(DateTimeOffset.UtcNow));
            return $"{offset}  {ianaId}";
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return ianaId;
        }
    }

    private static string FormatUtcOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return $"UTC{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }
}
