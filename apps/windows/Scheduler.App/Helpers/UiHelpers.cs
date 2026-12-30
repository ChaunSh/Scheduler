using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Scheduler.App.Helpers;

public static class UiHelpers
{
    public static void AddSearchShortcut(UserControl page, Func<AutoSuggestBox> currentSearch)
        => AddFindShortcut(page, () =>
        {
            var box = currentSearch();
            return box.IsLoaded && box.IsEnabled && box.Focus(FocusState.Keyboard);
        });

    public static void AddFindShortcut(UserControl page, Func<bool> focus)
    {
        var shortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.F,
            Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        shortcut.Invoked += (_, args) => args.Handled = focus();
        page.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        page.KeyboardAccelerators.Add(shortcut);
    }

    private static readonly AccessibilitySettings? Accessibility = CreateAccessibilitySettings();

    private static AccessibilitySettings? CreateAccessibilitySettings()
    {
        try { return new AccessibilitySettings(); }
        catch { return null; }
    }

    public static bool IsHighContrast
    {
        get
        {
            try { return Accessibility?.HighContrast ?? false; }
            catch { return false; }
        }
    }

    public static Color ContrastInk(Color fill)
    {
        static double Linear(double v) => v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
        var luminance = .2126 * Linear(fill.R / 255d) + .7152 * Linear(fill.G / 255d) + .0722 * Linear(fill.B / 255d);
        return luminance > .179 ? Colors.Black : Colors.White;
    }

    public static string GetThemeDictionaryKey(ElementTheme theme = ElementTheme.Default)
    {
        if (IsHighContrast) return "HighContrast";
        return theme switch
        {
            ElementTheme.Dark => "Dark",
            ElementTheme.Light => "Light",
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light"
        };
    }

    public static Brush Theme(string key, FrameworkElement? scope = null)
    {
        var actualTheme = scope?.ActualTheme ?? ElementTheme.Default;
        var dictKey = GetThemeDictionaryKey(actualTheme);
        if (TryLookupThemeBrush(Application.Current.Resources, dictKey, key, out var brush))
            return brush;
        if (Application.Current.Resources.TryGetValue(key, out var res) && res is Brush direct)
            return direct;
        return new SolidColorBrush(Colors.Transparent);
    }

    private static bool TryLookupThemeBrush(ResourceDictionary dict, string dictKey, string key, out Brush brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(dictKey, out var tdObj)
            && tdObj is ResourceDictionary td
            && td.TryGetValue(key, out var themedVal)
            && themedVal is Brush themedBrush)
        {
            brush = themedBrush;
            return true;
        }
        if (dictKey == "Dark"
            && dict.ThemeDictionaries.TryGetValue("Default", out var defObj)
            && defObj is ResourceDictionary defDict
            && defDict.TryGetValue(key, out var defVal)
            && defVal is Brush defBrush)
        {
            brush = defBrush;
            return true;
        }
        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryLookupThemeBrush(merged, dictKey, key, out brush))
                return true;
        }
        brush = null!;
        return false;
    }

    public static CornerRadius ControlRadius => Radius("ControlCornerRadius");
    public static CornerRadius OverlayRadius => Radius("OverlayCornerRadius");

    private static CornerRadius Radius(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is CornerRadius radius ? radius : default;

    public static Style? AppStyle(string key)
        => Application.Current.Resources.TryGetValue(key, out var s) ? s as Style : null;

    public static void Label(FrameworkElement element, string label)
    {
        ToolTipService.SetToolTip(element, label);
        AutomationProperties.SetName(element, label);
    }

    public static void SetAutomation(FrameworkElement element, string? id = null, string? name = null, bool alsoToolTip = false)
    {
        if (!string.IsNullOrEmpty(id))
            AutomationProperties.SetAutomationId(element, id);
        if (!string.IsNullOrEmpty(name))
        {
            AutomationProperties.SetName(element, name);
            if (alsoToolTip) ToolTipService.SetToolTip(element, name);
        }
    }

    public static TextBlock CreateSecondaryText(string text = "", bool caption = false, FrameworkElement? scope = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = Theme("TextFillColorSecondaryBrush", scope),
            TextWrapping = TextWrapping.Wrap
        };
        var style = AppStyle(caption ? "CaptionTextBlockStyle" : "BodyTextBlockStyle");
        if (style is not null) tb.Style = style;
        return tb;
    }

    public static Button IconButton(string glyph, double size = 14) => new()
    {
        Style = AppStyle("SubtleButtonStyle"),
        Content = new FontIcon { Glyph = glyph, FontSize = size },
        Padding = new Thickness(8)
    };

    public static Border DateNumber(DateOnly date, bool today, int size = 30, FrameworkElement? scope = null) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 2d),
        Background = today ? Theme("AccentFillColorDefaultBrush", scope) : new SolidColorBrush(Colors.Transparent),
        Child = new TextBlock
        {
            Text = date.Day.ToString(),
            FontSize = Math.Max(12, size * 0.50),
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme(today ? "TextOnAccentFillColorPrimaryBrush" : "ScheduleInkBrush", scope),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    public static DateTimeOffset? DateOnlyToPicker(DateOnly? date)
        => date.HasValue ? new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0))) : null;

    public static DateOnly? PickerToDateOnly(DateTimeOffset? value)
        => value.HasValue ? DateOnly.FromDateTime(value.Value.Date) : null;

    public static TimeSpan? TimeOnlyToPicker(TimeOnly? time)
        => time.HasValue ? time.Value.ToTimeSpan() : null;

    public static TimeOnly? PickerToTimeOnly(TimeSpan? value)
        => value.HasValue ? TimeOnly.FromTimeSpan(value.Value) : null;

    public static async Task<bool> ConfirmAsync(FrameworkElement host, string title, string body, string action, LocalizationService i18n)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = host.XamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = action,
            CloseButtonText = i18n.Get("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static TimeZoneInfo GetCanvasTimeZone(AppWindowContext ctx)
        => CanvasTimezoneOptions.ResolveTimeZoneInfo(ctx.Preferences.CanvasTimezone);

    public static string DeadlineTime(CanvasDeadlineDto deadline, AppWindowContext ctx)
    {
        if (deadline.IsAllDay) return ctx.I18n.Get("Common.AllDay");
        return ctx.I18n.FormatTime(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(deadline.DueAtUtc, GetCanvasTimeZone(ctx)).DateTime));
    }

    public static SolidColorBrush BrushFromHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return new SolidColorBrush(fallback);

        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 6)
            {
                var r = Convert.ToByte(s[0..2], 16);
                var g = Convert.ToByte(s[2..4], 16);
                var b = Convert.ToByte(s[4..6], 16);
                return new SolidColorBrush(Color.FromArgb(255, r, g, b));
            }
            if (s.Length == 8)
            {
                var a = Convert.ToByte(s[0..2], 16);
                var r = Convert.ToByte(s[2..4], 16);
                var g = Convert.ToByte(s[4..6], 16);
                var b = Convert.ToByte(s[6..8], 16);
                return new SolidColorBrush(Color.FromArgb(a, r, g, b));
            }
        }
        catch
        {
            // Fall through to fallback color.
        }
        return new SolidColorBrush(fallback);
    }

    public static Color PastelTint(string? hex, byte alpha = 52)
    {
        var baseBrush = BrushFromHex(hex, Color.FromArgb(255, 59, 130, 246));
        var c = baseBrush.Color;
        return Color.FromArgb(alpha, c.R, c.G, c.B);
    }

    public static Brush CalendarMarker(EvaluatedAllDayItemDto item, FrameworkElement scope)
        => IsHighContrast || string.IsNullOrWhiteSpace(item.ColorHex)
            ? Theme("ScheduleMarkerBrush", scope)
            : AccentBrush(item.ColorHex);

    public static Brush CalendarMarker(EvaluatedTimelineItemDto item, FrameworkElement scope)
    {
        if (item.IsGhost) return Theme("ScheduleMarkerBrush", scope);
        if (item.Kind == TimelineItemKind.Exam || IsHighContrast) return Theme("ExamBorderBrush", scope);
        if (item.ColorHex is not { Length: > 0 } color) return Theme("ScheduleMarkerBrush", scope);
        // Keep the chosen calendar colour in a narrow mark. Reduce saturation against the same neutral as the time column.
        var original = AccentBrush(color).Color;
        if (Theme("ScheduleMarkerBrush", scope) is not SolidColorBrush neutral) return AccentBrush(color);
        static byte Blend(byte a, byte b) => (byte)((3 * a + b) / 4);
        var n = neutral.Color;
        return new SolidColorBrush(Color.FromArgb(255, Blend(original.R, n.R), Blend(original.G, n.G), Blend(original.B, n.B)));
    }

    public static SolidColorBrush AccentBrush(string? hex)
        => BrushFromHex(hex, Color.FromArgb(255, 37, 99, 235));

    public static DateOnly? ParseOptionalDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", out var d) ? d : null;
    }

    public static TimeOnly? ParseOptionalTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm", "HH:mm:ss"], out var t))
            return t;
        return null;
    }

    public static Brush WhiteBrush => Theme("BadgeForegroundBrush");
    public static Brush HolidayBg => Theme("HolidayBackgroundBrush");
    public static Brush HolidayFg => Theme("HolidayForegroundBrush");
    public static Brush SubBg => Theme("SubstitutionBackgroundBrush");
    public static Brush SubFg => Theme("SubstitutionForegroundBrush");
    public static Brush ExamBorder => Theme("ExamBorderBrush");
    public static Brush ExamBadgeBg => Theme("ExamBadgeBackgroundBrush");
    public static Brush ExamTintBg => Theme("ExamTintBackgroundBrush");
    public static Brush MovedBadgeBg => Theme("MovedBadgeBackgroundBrush");
    public static Brush CancelledBadgeBg => Theme("CancelledBadgeBackgroundBrush");
    public static Brush NeutralBorder => Theme("CardStrokeColorDefaultBrush");
    public static Brush AmberWarnBg => Theme("WarningBannerBackgroundBrush");
    public static Brush ErrorWarnBg => Theme("ErrorBannerBackgroundBrush");
    public static Brush NeutralLogBg => Theme("NeutralLogBackgroundBrush");
}
