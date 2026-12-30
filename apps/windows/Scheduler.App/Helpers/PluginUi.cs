using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Scheduler.Client.Localization;
using Scheduler.Client.Modules;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Scheduler.App.Helpers;

internal static class PluginUi
{
    public static string Glyph(string icon) => icon switch
    {
        "calendar" => "\uE787", "book" => "\uE8F1", "clock" => "\uE823",
        "list" => "\uE8FD", "star" => "\uE734", "calculator" => "\uE8EF",
        _ => "\uE8A5",
    };

    public static string Message(LocalizationService lang, Exception error)
    {
        if (error is not PluginException ex) return lang.Get("Modules.Error.Default");
        string message = lang.Get($"Modules.Error.{ex.Code}");
        return ex.Row == null ? message : lang.Format("Modules.Error.Row", ex.Row.Value, message);
    }

    public static async Task<string?> PickAsync(Window owner, string[] extensions)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static TextBlock Text(string text, string style = "BodyTextBlockStyle") =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = UiHelpers.AppStyle(style) };

    public static string NetworkNotice(LocalizationService lang, PluginManifest manifest) =>
        lang.Format("Modules.NetworkNotice", string.Join("\n", manifest.NetworkHosts))
        + (manifest.LoginUrl == null ? "" : "\n" + lang.Format("Modules.LoginNotice",
            manifest.LoginUrl, string.Join(" · ", manifest.AllowedHosts)));

    public static Button Button(string label, string id, bool accent = false)
    {
        var button = new Button { Content = label, MinHeight = 34 };
        if (accent) button.Style = UiHelpers.AppStyle("AccentButtonStyle");
        UiHelpers.SetAutomation(button, id, label);
        return button;
    }

    public static async Task<bool> ShowSettingsAsync(AppWindowContext ctx, FrameworkElement host, PluginPackage package)
    {
        if (!ctx.Modules.IsCurrent(package) || host.XamlRoot == null) return false;
        var lang = ctx.I18n;
        var content = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 10, 4) };
        Dictionary<string, string>? values = null;
        try { values = ctx.Modules.GetSettings(package); }
        catch (PluginException ex) when (ex.Code == "Settings")
        {
            content.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Message = lang.Get("Modules.RepairSettings")
            });
        }
        var fields = new PluginFields(package.Manifest.Settings, lang.IsChinese, content, values);
        var error = Text("");
        error.Foreground = UiHelpers.Theme("SystemFillColorCriticalBrush", host);
        error.Visibility = Visibility.Collapsed;
        content.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Modules.DataNotice"), true, host));
        if (package.Manifest.NetworkHosts.Length > 0)
            content.Children.Add(Text(NetworkNotice(lang, package.Manifest)));
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            Title = package.Manifest.DisplayName(lang.IsChinese), XamlRoot = host.XamlRoot,
            Content = new ScrollViewer { Content = content, MaxHeight = Math.Clamp(host.XamlRoot.Size.Height - 240, 140, 520) },
            PrimaryButtonText = lang.Get("Common.Save"), CloseButtonText = lang.Get("Common.Cancel"),
            SecondaryButtonText = lang.Get("Modules.Reset"), DefaultButton = ContentDialogButton.Primary,
        };
        dialog.SecondaryButtonClick += (_, e) => { e.Cancel = true; fields.Reset(); error.Visibility = Visibility.Collapsed; };
        dialog.PrimaryButtonClick += (_, e) =>
        {
            try { ctx.Modules.SaveSettings(package, fields.Read()); }
            catch (Exception ex)
            {
                e.Cancel = true;
                error.Text = Message(lang, ex);
                error.Visibility = Visibility.Visible;
                error.StartBringIntoView();
            }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}

/// <summary>Only these host-created controls can appear in an extension form.</summary>
internal sealed class PluginFields
{
    private readonly Dictionary<string, Func<string>> _inputs = new(StringComparer.Ordinal);
    private readonly List<Action> _reset = [];

    public PluginFields(PluginField[] fields, bool zh, Panel host, IReadOnlyDictionary<string, string>? values = null)
    {
        foreach (var field in fields)
        {
            string label = zh && field.LabelZh != null ? field.LabelZh : field.Label;
            string initial = values?.GetValueOrDefault(field.Key) ?? field.Default;
            Control control;
            if (field.Type == "choice")
            {
                var box = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = field.Choices, SelectedItem = initial };
                _inputs.Add(field.Key, () => box.SelectedItem as string ?? "");
                _reset.Add(() => box.SelectedItem = field.Default);
                control = box;
            }
            else if (field.Type == "toggle")
            {
                var toggle = new ToggleSwitch { Header = label, IsOn = initial == "true" };
                _inputs.Add(field.Key, () => toggle.IsOn ? "true" : "false");
                _reset.Add(() => toggle.IsOn = field.Default == "true");
                control = toggle;
            }
            else
            {
                bool multi = field.Type == "multiline";
                var text = new TextBox
                {
                    Header = label, Text = initial, MaxLength = field.MaxLength, AcceptsReturn = multi,
                    TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MinHeight = multi ? 100 : 32, MaxHeight = multi ? 220 : double.PositiveInfinity,
                    IsSpellCheckEnabled = false,
                };
                _inputs.Add(field.Key, () => text.Text);
                _reset.Add(() => text.Text = field.Default);
                control = text;
            }
            UiHelpers.SetAutomation(control, "PluginField_" + field.Key, label);
            host.Children.Add(control);
        }
    }

    public Dictionary<string, string> Read() => _inputs.ToDictionary(k => k.Key, v => v.Value(), StringComparer.Ordinal);
    public void Reset() { foreach (var action in _reset) action(); }
}
