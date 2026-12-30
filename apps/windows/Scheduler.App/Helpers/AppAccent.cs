using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Scheduler.App.Helpers;

internal static class AppAccent
{
    private static readonly Dictionary<SolidColorBrush, Color> Originals = [];

    public static void Apply(string? hex, ElementTheme currentTheme = ElementTheme.Default)
    {
        foreach (var (brush, color) in Originals)
            brush.Color = color;

        if (string.IsNullOrEmpty(hex) || UiHelpers.IsHighContrast)
            return;

        var accent = UiHelpers.AccentBrush(hex).Color;
        var ink = UiHelpers.ContrastInk(accent);

        void Paint(string key, Color color)
        {
            if (!Application.Current.Resources.TryGetValue(key, out var resource) || resource is not SolidColorBrush brush)
                return;
            Originals.TryAdd(brush, brush.Color);
            brush.Color = Color.FromArgb(Originals[brush].A, color.R, color.G, color.B);
        }

        foreach (var variant in new[] { "Default", "Secondary", "Tertiary" })
            Paint($"AccentFillColor{variant}Brush", accent);
        foreach (var variant in new[] { "Primary", "Secondary", "Tertiary" })
            Paint($"TextOnAccentFillColor{variant}Brush", ink);
        Paint("AccentFillColorSelectedTextBackgroundBrush", accent);
    }

    public static Color Tint(byte opacity, FrameworkElement? scope = null)
    {
        var brush = UiHelpers.Theme("AccentFillColorDefaultBrush", scope) as SolidColorBrush;
        var c = brush?.Color ?? Color.FromArgb(255, 0, 103, 192);
        return Color.FromArgb(opacity, c.R, c.G, c.B);
    }
}
