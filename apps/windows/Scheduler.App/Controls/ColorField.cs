using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Scheduler.App.Helpers;
using Scheduler.Client.Localization;

namespace Scheduler.App.Controls;

internal sealed class ColorField : UserControl
{
    private static readonly string[] Palette = ["#2563EB", "#0891B2", "#059669", "#65A30D", "#D97706", "#DC2626", "#DB2777", "#7C3AED"];
    private readonly Ellipse _sample = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _value = new();
    private readonly Button _pickerButton;
    private readonly LocalizationService _lang;
    private readonly string _titleKey;
    private readonly string _fallback;
    private Flyout? _activeFlyout;

    public string? Value { get; private set; }
    public event Action<string?>? Changed;

    public ColorField(LocalizationService lang, string title, string? initial, string fallback, string? automationPrefix = null, bool compact = false, bool showHeader = true)
    {
        var id = automationPrefix ?? title;
        _lang = lang;
        _titleKey = title;
        _fallback = fallback;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var hex in Palette)
        {
            var swatch = new Button
            {
                Style = UiHelpers.AppStyle("SubtleButtonStyle"),
                MinWidth = 0,
                MinHeight = 0,
                Width = 32,
                Height = 32,
                Padding = new Thickness(4),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new Ellipse
                {
                    Width = 20,
                    Height = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = UiHelpers.AccentBrush(hex)
                }
            };
            UiHelpers.SetAutomation(swatch, $"{id}_Swatch_{hex[1..]}", hex, alsoToolTip: true);
            swatch.Click += (_, _) => Set(hex);
            row.Children.Add(swatch);
        }

        _pickerButton = new Button
        {
            Content = compact
                ? new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { _sample, new FontIcon { Glyph = "\uE70D", FontSize = 11, VerticalAlignment = VerticalAlignment.Center } }
                }
                : new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _sample, _value, new FontIcon { Glyph = "\uE70D", FontSize = 12, VerticalAlignment = VerticalAlignment.Center } }
                }
        };
        if (compact)
        {
            _pickerButton.Padding = new Thickness(8, 6, 8, 6);
            _pickerButton.MinHeight = 32;
        }
        UiHelpers.SetAutomation(_pickerButton, $"{id}_Choose");

        var reset = UiHelpers.IconButton("\uE777");
        UiHelpers.Label(reset, lang.Get(fallback));
        UiHelpers.SetAutomation(reset, $"{id}_Reset");
        reset.Click += (_, _) =>
        {
            Set(null);
            if (compact) _activeFlyout?.Hide();
        };
        if (compact)
        {
            foreach (var child in row.Children.OfType<Button>())
                child.Click += (_, _) => _activeFlyout?.Hide();
        }

        _pickerButton.Click += (_, _) =>
        {
            var currentColor = (_sample.Fill as SolidColorBrush)?.Color ?? Windows.UI.Color.FromArgb(255, 37, 99, 235);
            var picker = new ColorPicker { IsAlphaEnabled = false, Color = currentColor };
            var apply = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
            UiHelpers.SetAutomation(picker, $"{id}_Picker", lang.Get(title));
            UiHelpers.SetAutomation(apply, $"{id}_Apply");
            var flyoutPanel = new StackPanel { Spacing = 8 };
            if (compact)
                flyoutPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { row, reset } });
            flyoutPanel.Children.Add(picker);
            flyoutPanel.Children.Add(apply);
            var flyout = new Flyout { Content = flyoutPanel };
            _activeFlyout = flyout;
            flyout.Closing += (_, _) =>
            {
                if (compact)
                {
                    if (row.Parent is Panel p) p.Children.Remove(row);
                    if (reset.Parent is Panel p2) p2.Children.Remove(reset);
                }
                if (ReferenceEquals(_activeFlyout, flyout))
                    _activeFlyout = null;
            };
            apply.Click += (_, _) =>
            {
                var c = picker.Color;
                Set($"#{c.R:X2}{c.G:X2}{c.B:X2}");
                flyout.Hide();
            };
            flyout.ShowAt(_pickerButton);
        };

        var header = new TextBlock { Text = lang.Get(title) };
        void Localize()
        {
            header.Text = lang.Get(title);
            UiHelpers.Label(reset, lang.Get(fallback));
            Update();
        }
        Loaded += (_, _) =>
        {
            lang.LanguageChanged += Localize;
            ActualThemeChanged += OnThemeChanged;
            Localize();
        };
        Unloaded += (_, _) =>
        {
            lang.LanguageChanged -= Localize;
            ActualThemeChanged -= OnThemeChanged;
        };

        var panel = new StackPanel { Spacing = 4 };
        if (compact)
        {
            panel.Children.Add(_pickerButton);
        }
        else
        {
            if (showHeader) panel.Children.Add(header);
            panel.Children.Add(row);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _pickerButton, reset } });
        }
        Content = panel;
        Value = initial;
        Update();
    }

    private void OnThemeChanged(FrameworkElement sender, object args) => Update();

    private void Set(string? value)
    {
        Value = value;
        Changed?.Invoke(value);
        Update();
    }

    private void Update()
    {
        var display = Value ?? _lang.Get(_fallback);
        _value.Text = display;
        _sample.Fill = Value is null ? UiHelpers.Theme("AccentFillColorDefaultBrush", this) : UiHelpers.AccentBrush(Value);
        UiHelpers.SetAutomation(_pickerButton, name: $"{_lang.Get(_titleKey)}: {display}", alsoToolTip: true);
    }
}
