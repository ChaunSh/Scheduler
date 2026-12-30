using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Scheduler.Client.Models;
using Windows.UI.Text;

namespace Scheduler.App.Helpers;

public static class XamlHelpers
{
    public static InfoBarSeverity NoticeSeverity(bool error) => error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
    public static TextDecorations CompletionDecoration(bool done) => done ? TextDecorations.Strikethrough : TextDecorations.None;
    public static Brush LogBackground(LogLevel level) => UiHelpers.Theme(level switch
    {
        LogLevel.Error => "ErrorBannerBackgroundBrush",
        LogLevel.Warn => "WarningBannerBackgroundBrush",
        _ => "NeutralLogBackgroundBrush"
    });

    public static Visibility BoolToVis(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility InvertBoolToVis(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    public static bool Not(bool value) => !value;
    public static Visibility StringToVis(string? value) => string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility IntToVis(int value) => value > 0 ? Visibility.Visible : Visibility.Collapsed;
}
