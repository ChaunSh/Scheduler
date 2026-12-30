using Scheduler.Client.Modules;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Scheduler.Client.Widget;

namespace Scheduler.App.Views;

public sealed partial class SettingsPage : UserControl
{
    private const int ModulesIndex = 8;
    private const int SyncIndex = 6;
    private const int LogsIndex = 7;

    public SettingsViewModel Vm { get; } = new();
    public event Action? PreferencesChanged;
    public event Action? OpacityChanged;

    private readonly AppWindowContext _ctx;
    private readonly Func<SyncAndConflictsPage> _syncFactory;
    private readonly Func<LogsAndAuditPage> _logsFactory;
    private readonly Window _owner;
    private readonly Func<CanvasDdlPage> _canvasFactory;
    private ModulesView? _modules;
    private MailAccountsControl? _accounts;
    private readonly int[] _intervalChoices = [0, 5, 15, 30, 60, 120];
    private static readonly LlmPresetKind[] PresetValues = Enum.GetValues<LlmPresetKind>();
    private readonly ComboBoxItem _systemLangItem = new();

    private SyncAndConflictsPage? _sync;
    private LogsAndAuditPage? _logs;
    private int _selectedCategory;
    private bool _openingTrace;
    private bool _configured;
    private bool _loadingModel;
    private bool _cleaning;
    private Scheduler.Client.Services.DaemonApiClient? _loadedModelApi;
    private LlmPresetKind? _appliedPreset;
    private string? _appliedRegionKind;
    private bool _hasApiKey;
    private bool _suppressWidgetEvents;
    private bool _suppressCategoryEvents;
    private bool _suppressLangEvents;
    private bool _suppressIntervalEvents;
    private bool _isReady;

    public SettingsPage(
        AppWindowContext ctx,
        Window owner,
        Func<CanvasDdlPage> canvasFactory,
        Func<SyncAndConflictsPage> syncFactory,
        Func<LogsAndAuditPage> logsFactory)
    {
        _ctx = ctx;
        _owner = owner;
        _canvasFactory = canvasFactory;
        _syncFactory = syncFactory;
        _logsFactory = logsFactory;
        InitializeComponent();

        BuildCategories();

        var accent = new ColorField(ctx.I18n, "Settings.Accent", ctx.Preferences.AccentHex, "Color.System", showHeader: false);
        accent.Changed += value =>
        {
            ctx.Preferences.AccentHex = value;
            AppAccent.Apply(value, ActualTheme);
            ctx.SavePreferences();
        };
        AccentHost.Children.Add(accent);

        SecondsBox.Value = ctx.Preferences.NotificationSeconds;
        ActiveStartBox.Value = ctx.Preferences.ActiveStartHour;
        ActiveEndBox.Value = ctx.Preferences.ActiveEndHour;

        LangCombo.Items.Add(_systemLangItem);
        LangCombo.Items.Add(ctx.I18n.Get("Settings.LangZh"));
        LangCombo.Items.Add(ctx.I18n.Get("Settings.LangEn"));

        foreach (var k in PresetValues) PresetCombo.Items.Add(k);
        RegionCombo.Items.Add("INTERNATIONAL");
        RegionCombo.Items.Add("CHINA_MAINLAND");
        RegionCombo.Items.Add("US_HOSTING");
        RegionCombo.SelectedIndex = 0;

        MailDaysBox.Value = ctx.Preferences.MailRetentionDays;

        AutoCleanupSwitch.IsOn = ctx.Preferences.AutoCleanup;
        _suppressWidgetEvents = true;
        RetentionCombo.Items.Add(7);
        RetentionCombo.Items.Add(14);
        RetentionCombo.Items.Add(30);
        RetentionCombo.SelectedItem = ctx.Preferences.RetentionDays;
        if (RetentionCombo.SelectedItem is null) RetentionCombo.SelectedIndex = 1;
        _suppressWidgetEvents = false;

        MailIntervalCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressIntervalEvents || MailIntervalCombo.SelectedIndex < 0) return;
            _ctx.Preferences.AutoMailMinutes = _intervalChoices[MailIntervalCombo.SelectedIndex];
            _ctx.SavePreferences();
        };
        CanvasIntervalCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressIntervalEvents || CanvasIntervalCombo.SelectedIndex < 0) return;
            _ctx.Preferences.AutoCanvasMinutes = _intervalChoices[CanvasIntervalCombo.SelectedIndex];
            _ctx.SavePreferences();
        };

        _ctx.I18n.LanguageChanged += Localize;

        Localize();
        SyncWidgetControls();
        SelectCategory(0, triggerReload: false);
        _isReady = true;
    }

    private void BuildCategories()
    {
        (int Index, string Glyph, string Key)[] defs =
        [
            (0, "\uE713", "Settings.General"),
            (ModulesIndex, "\uE74C", "Modules.Title"),
            (1, "\uE99A", "Settings.ModelTab"),
            (2, "\uE715", "Settings.MailTab"),
            (3, "\uE74D", "Settings.CacheTab"),
            (4, "\uE8A9", "Settings.WidgetTab"),
            (5, "\uE787", "Canvas.Tab"),
            (6, "\uE895", "Settings.SyncTab"),
            (7, "\uE9D9", "Settings.LogTab")
        ];
        Vm.Categories.Clear();
        foreach (var (index, glyph, key) in defs)
        {
            if (index is 1 or 2 or 3 && !_ctx.Modules.Enabled(ModuleIds.Mail)) continue;
            if (index == 4 && !_ctx.Modules.Enabled(ModuleIds.Widget)) continue;
            if (index == 5 && !_ctx.Modules.Enabled(ModuleIds.Canvas)) continue;
            Vm.Categories.Add(new SettingsCategoryVm
            {
                Index = index,
                Glyph = glyph,
                LabelKey = key,
                Label = _ctx.I18n.Get(key)
            });
        }
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        foreach (var c in Vm.Categories) c.Label = lang.Get(c.LabelKey);

        Vm.LanguageHeader = lang.Get("Settings.Language");
        Vm.AccentHeader = lang.Get("Settings.Accent");
        Vm.DurationHeader = lang.Get("Settings.Duration");
        Vm.AllDayReminderNote = lang.Get("Settings.AllDayReminderNote");
        Vm.ActiveHoursHeader = lang.Get("Settings.ActiveHoursHeader");
        Vm.ActiveStartLabel = lang.Get("Settings.ActiveStartLabel");
        Vm.ActiveEndLabel = lang.Get("Settings.ActiveEndLabel");
        Vm.SaveText = lang.Get("Common.Save");
        Vm.MultimodalNotice = lang.Get("Ai.MultimodalRequired");
        Vm.RegionHeader = lang.Get("Settings.Region");
        Vm.BaseUrlHeader = lang.Get("Settings.BaseUrl");
        Vm.ModelIdHeader = lang.Get("Settings.ModelId");
        UiHelpers.SetAutomation(CategoryCombo, name: lang.Get("Settings.Category"));
        UiHelpers.SetAutomation(CategoryList, name: lang.Get("Settings.Category"));
        Vm.LlmPresetHeader = lang.Get("Settings.LlmSection");
        Vm.ApiKeyHeader = lang.Get("Settings.ApiKeyHeader");
        if (_configured)
            Vm.ApiKeyStatus = lang.Get(_hasApiKey ? "Settings.ApiKeyConfigured" : "Settings.ApiKeyNotConfigured");
        Vm.AdvancedOverrideHeader = lang.Get("Settings.AdvancedOverride");
        Vm.NativePdfLabel = lang.Get("Settings.NativePdfLabel");
        Vm.MailSyncHeader = lang.Get("Settings.MailSyncHeader");
        Vm.MailHintText = lang.Get("Settings.MailHint");
        Vm.MailDaysHeader = lang.Get("Settings.MailDaysHeader");
        Vm.MailDaysHint = lang.Get("Settings.MailDaysHint");
        Vm.AutoCleanupHeader = lang.Get("Settings.AutoCleanupHeader");
        Vm.RetentionHeader = lang.Get("Settings.RetentionDays");
        Vm.CleanNowText = lang.Get("Settings.CleanNow");
        Vm.WidgetVisibleHeader = lang.Get("Widget.ShowHide");
        Vm.WidgetTopMostHeader = lang.Get("Widget.AlwaysOnTop");
        Vm.WidgetCompactHeader = lang.Get("Widget.CompactMode");
        Vm.WidgetLockHeader = lang.Get("Widget.LockClickThrough");
        Vm.CloseToTrayHeader = lang.Get("Tray.CloseToTray");
        Vm.WidgetOpacityHeader = lang.Get("Widget.Opacity");
        Vm.WidgetUnlockText = lang.Get("Widget.Unlock");
        Vm.WidgetResetPosText = lang.Get("Widget.ResetPosition");
        Vm.CanvasIntervalHeader = lang.Get("Settings.CanvasIntervalHeader");

        _suppressLangEvents = true;
        _systemLangItem.Content = lang.Get("Settings.LangSystem");
        LangCombo.SelectedIndex = (int)lang.Mode;
        _suppressLangEvents = false;

        _suppressIntervalEvents = true;
        var intervalLabels = _intervalChoices
            .Select(m => m == 0 ? lang.Get("Settings.IntervalOff") : lang.Format("Settings.IntervalMinutes", m))
            .ToArray();
        MailIntervalCombo.ItemsSource = intervalLabels;
        MailIntervalCombo.SelectedIndex = Math.Max(0, Array.IndexOf(_intervalChoices, _ctx.Preferences.AutoMailMinutes));
        CanvasIntervalCombo.ItemsSource = intervalLabels;
        CanvasIntervalCombo.SelectedIndex = Math.Max(0, Array.IndexOf(_intervalChoices, _ctx.Preferences.AutoCanvasMinutes));
        _suppressIntervalEvents = false;
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var narrow = width < 640;
        if (narrow)
        {
            RailCol.Width = new GridLength(0);
            RootGrid.ColumnSpacing = 0;
            RootGrid.RowSpacing = 12;
            CategoryList.Visibility = Visibility.Collapsed;
            CategoryCombo.Visibility = Visibility.Visible;
            Grid.SetColumn(ContentHost, 0);
            Grid.SetColumnSpan(ContentHost, 2);
        }
        else
        {
            RailCol.Width = new GridLength(width < 840 ? 200 : 220);
            RootGrid.ColumnSpacing = width < 840 ? 16 : 24;
            RootGrid.RowSpacing = 0;
            CategoryList.Visibility = Visibility.Visible;
            CategoryCombo.Visibility = Visibility.Collapsed;
            Grid.SetColumn(ContentHost, 1);
            Grid.SetColumnSpan(ContentHost, 1);
        }
    }

    private void OnCategoryListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressCategoryEvents || CategoryList.SelectedIndex < 0) return;
        if (CategoryList.SelectedItem is SettingsCategoryVm item) SelectCategory(item.Index, triggerReload: true);
    }

    private void OnCategoryComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressCategoryEvents || CategoryCombo.SelectedIndex < 0) return;
        if (CategoryCombo.SelectedItem is SettingsCategoryVm item) SelectCategory(item.Index, triggerReload: true);
    }

    public void ApplyModules()
    {
        _suppressCategoryEvents = true;
        BuildCategories();
        _suppressCategoryEvents = false;
        if (!_ctx.Modules.Enabled(ModuleIds.Mail))
        {
            ApiKeyBox.Password = string.Empty;
            _configured = false;
        }
        _sync?.ApplyModules();
        _logs?.ApplyModules();
        SelectCategory(_selectedCategory, triggerReload: false);
    }

    private void SelectCategory(int index, bool triggerReload)
    {
        var selected = Vm.Categories.FirstOrDefault(c => c.Index == index) ?? Vm.Categories.First();
        index = selected.Index;
        _selectedCategory = index;
        _suppressCategoryEvents = true;
        CategoryList.SelectedItem = selected;
        CategoryCombo.SelectedItem = selected;
        _suppressCategoryEvents = false;

        if (index == ModulesIndex && _modules is null)
        {
            _modules = new ModulesView(_ctx, _owner, id => SelectCategory(id switch
            {
                ModuleIds.Mail => 2,
                ModuleIds.Canvas => 5,
                ModuleIds.Widget => 4,
                ModuleIds.Tablink => SyncIndex,
                _ => ModulesIndex
            }, triggerReload: true));
            ModuleHost.Content = _modules;
        }
        if (index == 5 && CanvasConfigHost.Content is null)
            CanvasConfigHost.Content = _canvasFactory().Configuration;
        if (index == 2 && _accounts is null)
        {
            _accounts = new MailAccountsControl(_ctx);
            MailAccountsHost.Content = _accounts;
        }

        ModuleHost.Visibility = index == ModulesIndex ? Visibility.Visible : Visibility.Collapsed;

        GeneralPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        MailPanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        CachePanel.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        WidgetPanel.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        CanvasPanel.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        SyncHost.Visibility = index == SyncIndex ? Visibility.Visible : Visibility.Collapsed;
        LogsHost.Visibility = index == LogsIndex ? Visibility.Visible : Visibility.Collapsed;

        if (index == SyncIndex && _sync is null)
        {
            _sync = _syncFactory();
            SyncHost.Content = _sync;
        }
        else if (index == LogsIndex && _logs is null)
        {
            _logs = _logsFactory();
            LogsHost.Content = _logs;
        }
        if (triggerReload) _ = ReloadAsync();
    }

    private void OnLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressLangEvents) return;
        var mode = LangCombo.SelectedIndex switch
        {
            1 => LanguageMode.ZhCn,
            2 => LanguageMode.EnUs,
            _ => LanguageMode.FollowSystem
        };
        _ctx.I18n.SetLanguage(mode);
    }

    private void OnMailDaysChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isReady) return;
        var prefs = _ctx.Preferences;
        if (double.IsFinite(args.NewValue)) prefs.MailRetentionDays = (int)Math.Round(args.NewValue);
        if (args.NewValue != prefs.MailRetentionDays) sender.Value = prefs.MailRetentionDays;
        _ctx.ScheduleSavePreferences();
    }

    private void OnSecondsChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isReady) return;
        var snapped = double.IsFinite(args.NewValue)
            ? Math.Clamp((int)Math.Round(args.NewValue), 1, 60)
            : _ctx.Preferences.NotificationSeconds;
        if (Math.Abs(sender.Value - snapped) > 0.01 || !double.IsFinite(sender.Value))
            sender.Value = snapped;
        if (_ctx.Preferences.NotificationSeconds == snapped) return;
        _ctx.Preferences.NotificationSeconds = snapped;
        _ctx.ScheduleSavePreferences();
    }

    private void OnSaveHoursClick(object sender, RoutedEventArgs e)
    {
        if (!double.IsFinite(ActiveStartBox.Value) || !double.IsFinite(ActiveEndBox.Value))
        {
            _ctx.Notify(_ctx.I18n.Get("Settings.InvalidHours"), true);
            return;
        }
        var start = (int)Math.Round(ActiveStartBox.Value);
        var end = (int)Math.Round(ActiveEndBox.Value);
        if (start is < 0 or > 22 || end > 24 || end < start + 2)
        {
            _ctx.Notify(_ctx.I18n.Get("Settings.InvalidHours"), true);
            return;
        }
        _ctx.Preferences.ActiveStartHour = start;
        _ctx.Preferences.ActiveEndHour = end;
        _ctx.SavePreferences();
        _ctx.Notify(_ctx.I18n.Get("Settings.HoursSaved"));
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _loadingModel || !_configured || PresetCombo.SelectedIndex < 0) return;
        var preset = PresetValues[PresetCombo.SelectedIndex];
        var regionKind = RegionCombo.SelectedItem as string ?? "INTERNATIONAL";
        if (preset == _appliedPreset && string.Equals(regionKind, _appliedRegionKind, StringComparison.Ordinal))
            return;
        _appliedPreset = preset;
        _appliedRegionKind = regionKind;
        var reg = regionKind switch
        {
            "CHINA_MAINLAND" => RegionEndpointValue.ChinaMainland,
            "US_HOSTING" => RegionEndpointValue.UsHosting,
            _ => RegionEndpointValue.International
        };
        var cfg = LlmProviderConfigDto.FromPreset(preset, reg);
        BaseUrlBox.Text = cfg.BaseUrl;
        ModelBox.Text = cfg.ModelId;
        NativePdfCheck.IsChecked = cfg.SupportsNativePdf;
        NativePdfCheck.IsEnabled = preset == LlmPresetKind.Custom;
    }

    private async void OnSaveLlmClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is null || !_configured || !ModelPanel.IsEnabled) return;
        var preset = PresetCombo.SelectedIndex >= 0 ? PresetValues[PresetCombo.SelectedIndex] : LlmPresetKind.Gemini;
        var reg = (RegionCombo.SelectedItem as string) switch
        {
            "CHINA_MAINLAND" => RegionEndpointValue.ChinaMainland,
            "US_HOSTING" => RegionEndpointValue.UsHosting,
            _ => RegionEndpointValue.International
        };
        var cfg = LlmProviderConfigDto.FromPreset(preset, reg);
        if (!string.IsNullOrWhiteSpace(BaseUrlBox.Text)) cfg.BaseUrl = BaseUrlBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(ModelBox.Text)) cfg.ModelId = ModelBox.Text.Trim();
        cfg.SupportsNativePdf = NativePdfCheck.IsChecked == true;
        cfg.SupportsVision = true;

        try
        {
            ModelPanel.IsEnabled = false;
            var key = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? null : ApiKeyBox.Password;
            await _ctx.Api.SetProviderConfigAsync(cfg, key);
            ApiKeyBox.Password = string.Empty;
            if (key is not null)
            {
                _hasApiKey = true;
                Vm.ApiKeyStatus = _ctx.I18n.Get("Settings.ApiKeyConfigured");
            }
            _ctx.Notify(_ctx.I18n.Get("Settings.LlmSaved"));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { ModelPanel.IsEnabled = true; }
    }

    private void OnAutoCleanupToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressWidgetEvents || !IsLoaded) return;
        _ctx.Preferences.AutoCleanup = AutoCleanupSwitch.IsOn;
        _ctx.SavePreferences();
    }

    private void OnRetentionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressWidgetEvents || RetentionCombo.SelectedItem is not int days) return;
        _ctx.Preferences.RetentionDays = days;
        _ctx.SavePreferences();
    }

    private async void OnCleanNowClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is null) return;
        var days = (int)(RetentionCombo.SelectedItem ?? 14);
        if (_cleaning || XamlRoot is null) return;
        _cleaning = true;
        try
        {
            var lang = _ctx.I18n;
            if (!await UiHelpers.ConfirmAsync(this, Vm.CleanNowText, lang.Format("Settings.ConfirmCleanup", days),
                Vm.CleanNowText, lang)) return;
            var r = await _ctx.Maintenance.CleanupAsync(days);
            _ctx.Notify(_ctx.I18n.Format("Settings.CleanupResult", r.DeletedSystemLogs, r.DeletedAiTraces, r.DeletedCacheFiles));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { _cleaning = false; }
    }

    private void OnWidgetSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressWidgetEvents) return;
        if (ReferenceEquals(sender, CloseToTraySwitch))
            _ctx.Preferences.CloseToTray = CloseToTraySwitch.IsOn;
        else
        {
            if (!_ctx.Modules.Enabled(ModuleIds.Widget)) return;
            _ctx.Preferences.WidgetVisible = WidgetVisibleSwitch.IsOn;
            _ctx.Preferences.WidgetAlwaysOnTop = WidgetTopMostSwitch.IsOn;
            _ctx.Preferences.WidgetLockedClickThrough = WidgetLockSwitch.IsOn;
            _ctx.Preferences.WidgetCompactMode = WidgetCompactSwitch.IsOn;
        }
        _ctx.SavePreferences();
        PreferencesChanged?.Invoke();
    }

    private void OnWidgetOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_isReady || _suppressWidgetEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        _ctx.Preferences.WidgetOpacity = Win32WidgetStyleHelper.ClampOpacity(e.NewValue / 100.0);
        Vm.WidgetOpacityValue = $"{(int)Math.Round(_ctx.Preferences.WidgetOpacity * 100)}%";
        _ctx.ScheduleSavePreferences();
        OpacityChanged?.Invoke();
    }

    private void OnWidgetUnlockClick(object sender, RoutedEventArgs e)
    {
        _ctx.Preferences.WidgetLockedClickThrough = false;
        _ctx.SavePreferences();
        SyncWidgetControls();
        PreferencesChanged?.Invoke();
    }

    private void OnWidgetResetPosClick(object sender, RoutedEventArgs e)
    {
        _ctx.Preferences.WidgetX = null;
        _ctx.Preferences.WidgetY = null;
        _ctx.SavePreferences();
        PreferencesChanged?.Invoke();
    }

    public void SyncWidgetControls()
    {
        _suppressWidgetEvents = true;
        try
        {
            WidgetVisibleSwitch.IsOn = _ctx.Preferences.WidgetVisible;
            WidgetTopMostSwitch.IsOn = _ctx.Preferences.WidgetAlwaysOnTop;
            WidgetLockSwitch.IsOn = _ctx.Preferences.WidgetLockedClickThrough;
            WidgetCompactSwitch.IsOn = _ctx.Preferences.WidgetCompactMode;
            CloseToTraySwitch.IsOn = _ctx.Preferences.CloseToTray;
            WidgetUnlockButton.IsEnabled = _ctx.Preferences.WidgetLockedClickThrough;
            var pct = (int)Math.Round(Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100);
            WidgetOpacitySlider.Value = pct;
            Vm.WidgetOpacityValue = $"{pct}%";
        }
        finally
        {
            _suppressWidgetEvents = false;
        }
    }

    public async Task FocusTraceAsync(Guid id)
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
        _openingTrace = true;
        try
        {
            SelectCategory(LogsIndex, triggerReload: false);
            if (_logs is not null) await _logs.FocusTraceAsync(id);
        }
        finally { _openingTrace = false; }
    }

    public async Task ReloadAsync()
    {
        if (_ctx.Api is not { } api) return;
        SyncWidgetControls();
        try
        {
            switch (_selectedCategory)
            {
                case 1 when (!_configured || _loadedModelApi != api) && !_loadingModel:
                    _loadingModel = true;
                    _configured = false;
                    ModelPanel.IsEnabled = false;
                    try
                    {
                        var cfg = await api.GetProviderConfigAsync();
                        if (_ctx.Api != api || !_ctx.Modules.Enabled(ModuleIds.Mail)) return;
                        PresetCombo.SelectedIndex = Math.Max(0, Array.IndexOf(PresetValues, cfg.Preset));
                        RegionCombo.SelectedIndex = cfg.Region.Kind switch
                        {
                            "CHINA_MAINLAND" => 1,
                            "US_HOSTING" => 2,
                            _ => 0
                        };
                        _appliedPreset = cfg.Preset;
                        _appliedRegionKind = RegionCombo.SelectedItem as string;
                        _hasApiKey = cfg.HasApiKey;
                        _loadedModelApi = api;
                        BaseUrlBox.Text = cfg.BaseUrl ?? string.Empty;
                        ModelBox.Text = cfg.ModelId ?? string.Empty;
                        NativePdfCheck.IsChecked = cfg.SupportsNativePdf;
                        NativePdfCheck.IsEnabled = cfg.Preset == LlmPresetKind.Custom;
                        Vm.ApiKeyStatus = _ctx.I18n.Get(_hasApiKey ? "Settings.ApiKeyConfigured" : "Settings.ApiKeyNotConfigured");
                        var presetDefaults = LlmProviderConfigDto.FromPreset(cfg.Preset, cfg.Region);
                        AdvancedOverrideExpander.IsExpanded = cfg.Preset == LlmPresetKind.Custom
                            || !string.Equals(cfg.BaseUrl, presetDefaults.BaseUrl, StringComparison.Ordinal)
                            || !string.Equals(cfg.ModelId, presetDefaults.ModelId, StringComparison.Ordinal);
                        _configured = true;
                    }
                    finally
                    {
                        _loadingModel = false;
                        ModelPanel.IsEnabled = _configured && _loadedModelApi == _ctx.Api;
                    }
                    break;
                case 2 when _accounts != null && _ctx.Modules.Enabled(ModuleIds.Mail):
                    await _accounts.ReloadAsync();
                    break;
                case SyncIndex when _sync is not null:
                    await _sync.ReloadAsync();
                    break;
                case LogsIndex when _logs is not null && !_openingTrace:
                    await _logs.ReloadAsync();
                    break;
            }
        }
        catch (Exception ex) { if (api == _ctx.Api) _ctx.Notify(ex.Message, true); }
    }
}
