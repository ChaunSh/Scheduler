using Scheduler.Client.Modules;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.Services;
using Scheduler.App.ViewModels;
using Scheduler.App.Views;
using Scheduler.App.Widget;
using Scheduler.Client.Localization;
using Scheduler.Client.Services;
using Scheduler.Client.Widget;
using Windows.Graphics;

namespace Scheduler.App;

public sealed partial class MainWindow : Window, IDisposable
{
    private const double DefaultWidthDip = 1240;
    private const double DefaultHeightDip = 800;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    public MainWindowViewModel Vm { get; } = new();

    private readonly AppWindowContext _ctx;
    private readonly NotificationSchedulerService _notifier;
    private readonly ScheduleEditor _editor;
    private readonly CalendarPage _calendarPage;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _noticeStopwatch = new();
    private double _noticeDurationMs;

    private AiInboxPage? _aiInboxPage;
    private CoursesAndSisPage? _coursesPage;
    private CanvasDdlPage? _canvasPage;
    private OtherEventsPage? _otherPage;
    private SettingsPage? _settingsPage;
    private DesktopWidgetWindow? _widgetWindow;
    private SystemTrayService? _trayService;

    private bool _suppressLangEvent;
    private bool _suppressWidgetUiEvents;
    private bool _disposed;
    private readonly DesktopLifetime _lifetime = new();
    private bool _suppressNavReload;
    private bool _pendingVisibleRefresh;
    private bool _isInitialized;

    public MainWindow()
    {
        InitializeComponent();
        ApplyInitialWindowSize();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        _ctx = new AppWindowContext(DispatcherQueue);
        AppAccent.Apply(_ctx.Preferences.AccentHex, Shell.ActualTheme);
        Shell.ActualThemeChanged += (_, _) => AppAccent.Apply(_ctx.Preferences.AccentHex, Shell.ActualTheme);

        _noticeTimer.Tick += (_, _) =>
        {
            if (Vm.IsNoticeError || !Vm.IsNoticeOpen)
            {
                _noticeTimer.Stop();
                _noticeStopwatch.Stop();
                return;
            }
            var remaining = _noticeDurationMs > 0
                ? Math.Max(0.0, 1.0 - (_noticeStopwatch.Elapsed.TotalMilliseconds / _noticeDurationMs))
                : 0.0;
            Vm.NoticeProgress = remaining * 100.0;
            if (remaining <= 0.0)
            {
                _noticeTimer.Stop();
                _noticeStopwatch.Stop();
                Vm.IsNoticeOpen = false;
            }
        };

        _notifier = new NotificationSchedulerService(_ctx, DispatcherQueue);
        _editor = new ScheduleEditor(_ctx, Shell);
        _calendarPage = new CalendarPage(_ctx, _editor);
        ActionsStaging.Children.Remove(GlobalActions);
        _calendarPage.SetActions(GlobalActions);

        GhostToggle.IsOn = _ctx.Preferences.ShowGhostItems;
        _suppressLangEvent = true;
        QuickLangCombo.SelectedIndex = (int)_ctx.Preferences.LanguageMode;
        _suppressLangEvent = false;

        _editor.CreateTermAsync = root => EnsureCoursesPage().OpenCreateSemesterDialogAsync(root);

        _ctx.StateRefreshed += () =>
        {
            UpdateBadges();
            if (!AppWindow.IsVisible)
            {
                _pendingVisibleRefresh = true;
                return;
            }
            if (ReferenceEquals(PageHost.Content, _calendarPage)) _ = _calendarPage.ReloadAsync();
            else if (ReferenceEquals(PageHost.Content, _coursesPage)) _coursesPage?.Refresh();
            else if (ReferenceEquals(PageHost.Content, _otherPage)) _otherPage?.Refresh();
            else if (ReferenceEquals(PageHost.Content, _canvasPage)) _canvasPage?.Refresh();
        };
        _ctx.StatusMessage += ShowNotice;
        _ctx.ConnectionStateChanged += UpdateConnectionBanner;
        _ctx.RequestOpenAiTrace += async traceId =>
        {
            if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
            try
            {
                _suppressNavReload = true;
                try { RootNav.SelectedItem = NavSettings; }
                finally { _suppressNavReload = false; }
                var settings = EnsureSettingsPage();
                PageHost.Content = settings;
                UpdateHeading();
                await settings.FocusTraceAsync(traceId);
            }
            catch (Exception ex) { ShowNotice(ex.Message, true); }
        };
        _ctx.I18n.LanguageChanged += ApplyLocalization;
        _ctx.Modules.Changed += ApplyModules;
        _notifier.FallbackToastRaised += (title, body) =>
            DispatcherQueue.TryEnqueue(() => ShowNotice($"{title} — {body}", false));

        _trayService = new SystemTrayService(_ctx.I18n, () => new TrayStateSnapshot(
            _ctx.Preferences.WidgetVisible,
            _ctx.Preferences.WidgetLockedClickThrough,
            _ctx.Preferences.WidgetAlwaysOnTop,
            _ctx.Preferences.WidgetCompactMode,
            _ctx.Preferences.CloseToTray,
            _ctx.Modules.Enabled(ModuleIds.Widget)));
        _trayService.OpenMainWindowRequested += () => EnqueueWhileRunning(RestoreMainWindow);
        _trayService.ToggleWidgetRequested += () => EnqueueWhileRunning(ToggleWidgetVisibility);
        _trayService.ToggleLockRequested += () => EnqueueWhileRunning(() => SetWidgetLocked(true));
        _trayService.QuickUnlockWidgetRequested += () => EnqueueWhileRunning(() => SetWidgetLocked(false));
        _trayService.ToggleTopMostRequested += () => EnqueueWhileRunning(() =>
        {
            _ctx.Preferences.WidgetAlwaysOnTop = !_ctx.Preferences.WidgetAlwaysOnTop;
            _ctx.SavePreferences();
            _widgetWindow?.ApplyExternalPreferences();
            SyncWidgetControls();
            _trayService?.UpdateTooltip();
        });
        _trayService.ToggleCompactRequested += () => EnqueueWhileRunning(() =>
        {
            _ctx.Preferences.WidgetCompactMode = !_ctx.Preferences.WidgetCompactMode;
            _ctx.SavePreferences();
            _widgetWindow?.ApplyExternalPreferences();
            SyncWidgetControls();
        });
        _trayService.ToggleCloseToTrayRequested += () => EnqueueWhileRunning(() =>
        {
            _ctx.Preferences.CloseToTray = !_ctx.Preferences.CloseToTray;
            _ctx.SavePreferences();
            _settingsPage?.SyncWidgetControls();
        });
        _trayService.RefreshRequested += () => EnqueueWhileRunning(async () =>
        {
            try
            {
                await _ctx.RefreshCacheAsync();
                if (_lifetime.IsExiting) return;
                await RefreshIndependentPageAsync();
            }
            catch (Exception ex) { ShowNotice(ex.Message, true); }
        });
        _trayService.ExitApplicationRequested += () => EnqueueWhileRunning(ExitApplication);

        AppWindow.Closing += (_, args) =>
        {
            if (_lifetime.ShouldHideToTray(_ctx.Preferences.CloseToTray, () => _trayService?.EnsureAvailable() == true))
            {
                args.Cancel = true;
                _noticeTimer.Stop();
                _noticeStopwatch.Stop();
                AppWindow.Hide();
            }
        };

        // Closing can be cancelled for the tray. Only Closed ends the WinUI lifetime.
        // Let the close callbacks unwind even if another hidden window keeps the loop alive.
        var queue = DispatcherQueue;
        var application = Application.Current;
        Closed += (_, _) => _lifetime.CompleteExit(Dispose, () =>
        {
            if (!queue.TryEnqueue(application.Exit)) application.Exit();
        });

        ApplyLocalization();
        ApplyModules();
        PageHost.Content = _calendarPage;
        RootNav.SelectedItem = NavCalendar;
        UpdateHeading();
        UpdateNavDisplaySpacing();
        _isInitialized = true;
        _ = BootstrapAsync();
    }

    private void EnqueueWhileRunning(Action action) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_lifetime.IsExiting) action();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isInitialized = false;
        _ctx.Modules.Changed -= ApplyModules;
        try
        {
            _noticeTimer.Stop();
            _noticeStopwatch.Stop();
            _widgetWindow?.Close();
        }
        finally
        {
            _widgetWindow = null;
            _trayService?.Dispose();
            _trayService = null;
            _notifier.Dispose();
            _ctx.DisposeSync();
        }
    }

    private void ApplyInitialWindowSize()
    {
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;

        var widthPx = (int)Math.Ceiling(DefaultWidthDip * scale);
        var heightPx = (int)Math.Ceiling(DefaultHeightDip * scale);

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (area is not null)
        {
            var work = area.WorkArea;
            widthPx = Math.Min(widthPx, Math.Max(640, work.Width - 40));
            heightPx = Math.Min(heightPx, Math.Max(480, work.Height - 40));
        }

        AppWindow.Resize(new SizeInt32(widthPx, heightPx));
    }

    private AiInboxPage EnsureAiInboxPage() => _aiInboxPage ??= new AiInboxPage(_ctx, this);

    private CoursesAndSisPage EnsureCoursesPage() => _coursesPage ??= new CoursesAndSisPage(_ctx, _editor, EnsureAiInboxPage, this);

    private CanvasDdlPage EnsureCanvasPage() => _canvasPage ??= new CanvasDdlPage(_ctx, this, _editor);

    private OtherEventsPage EnsureOtherPage() => _otherPage ??= new OtherEventsPage(_ctx, _editor);

    private SettingsPage EnsureSettingsPage()
    {
        if (_settingsPage is not null) return _settingsPage;
        _settingsPage = new SettingsPage(_ctx, this, EnsureCanvasPage, () => new SyncAndConflictsPage(_ctx), () => new LogsAndAuditPage(_ctx));
        _settingsPage.OpacityChanged += () =>
        {
            SyncWidgetControls();
            _widgetWindow?.ApplyOpacity();
        };
        _settingsPage.PreferencesChanged += () =>
        {
            SyncWidgetControls();
            if (_ctx.Preferences.WidgetVisible) EnsureWidgetWindow();
            _widgetWindow?.ApplyExternalPreferences();
            _trayService?.UpdateTooltip();
        };
        return _settingsPage;
    }

    private async Task BootstrapAsync()
    {
        Vm.IsBusy = true;
        try
        {
            await _ctx.InitializeAsync();
            if (_disposed) return;
            _notifier.Start();
            await RefreshIndependentPageAsync();
            if (!_disposed && _ctx.Preferences.WidgetVisible)
            {
                EnsureWidgetWindow();
                _widgetWindow?.ShowWidget();
            }
        }
        catch (Exception ex)
        {
            Vm.ConnectionErrorMessage = ex.Message;
            Vm.IsConnectionError = true;
        }
        finally
        {
            Vm.IsBusy = false;
            UpdateConnectionBanner();
        }
    }

    private async void OnRetryConnectionClick(object sender, RoutedEventArgs e)
    {
        Vm.IsBusy = true;
        RetryConnectionButton.IsEnabled = false;
        try
        {
            await _ctx.ReconnectAsync();
            if (_disposed) return;
            _notifier.Start();
            if (_ctx.Preferences.WidgetVisible && _widgetWindow is null)
            {
                EnsureWidgetWindow();
                _widgetWindow?.ShowWidget();
            }
            await RefreshIndependentPageAsync();
            Vm.IsConnectionError = false;
            ShowNotice(_ctx.I18n.Get("Common.Connected"), false);
        }
        catch (Exception ex)
        {
            Vm.ConnectionErrorMessage = ex.Message;
            Vm.IsConnectionError = true;
        }
        finally
        {
            RetryConnectionButton.IsEnabled = true;
            Vm.IsBusy = false;
            UpdateConnectionBanner();
        }
    }

    private void UpdateConnectionBanner()
    {
        if (!string.IsNullOrWhiteSpace(_ctx.LastConnectionError))
        {
            Vm.ConnectionErrorTitle = _ctx.I18n.Get("Common.Error");
            Vm.ConnectionErrorMessage = _ctx.LastConnectionError;
            Vm.IsConnectionError = true;
        }
        else if (_ctx.IsReady && !_ctx.IsConnecting)
        {
            Vm.IsConnectionError = false;
        }
    }

    private void ApplyLocalization()
    {
        LocalizePluginNavigation();
        NavCalendar.Content = _ctx.I18n.Get("Nav.Calendar");
        NavAiInbox.Content = _ctx.I18n.Get("Nav.AiInbox");
        UpdateBadges();
        NavCourses.Content = _ctx.I18n.Get("Nav.Courses");
        NavCanvas.Content = _ctx.I18n.Get("Nav.CanvasDdl");
        NavOther.Content = _ctx.I18n.Get("Nav.Other");
        NavSettings.Content = _ctx.I18n.Get("Nav.Settings");

        UiHelpers.SetAutomation(NavCalendar, "NavCalendar", NavCalendar.Content?.ToString());
        UiHelpers.SetAutomation(NavAiInbox, "NavAiInbox", NavAiInbox.Content?.ToString());
        UiHelpers.SetAutomation(NavCourses, "NavCourses", NavCourses.Content?.ToString());
        UiHelpers.SetAutomation(NavCanvas, "NavCanvas", NavCanvas.Content?.ToString());
        UiHelpers.SetAutomation(NavOther, "NavOther", NavOther.Content?.ToString());
        UiHelpers.SetAutomation(NavSettings, "NavSettings", NavSettings.Content?.ToString());

        Vm.ConnectionErrorTitle = _ctx.I18n.Get("Common.Error");
        Vm.RetryButtonText = _ctx.I18n.Get("Common.Retry");

        QuickLangCombo.Header = _ctx.I18n.Get("Settings.Language");
        SystemLanguage.Content = _ctx.I18n.Get("Settings.LangSystem");
        _suppressLangEvent = true;
        QuickLangCombo.SelectedIndex = (int)_ctx.I18n.Mode;
        _suppressLangEvent = false;

        NewLabel.Text = _ctx.I18n.Get("Common.New");
        UiHelpers.SetAutomation(NewMenuButton, "CalendarNewMenuButton", NewLabel.Text);
        ToolTipService.SetToolTip(NewMenuButton, NewLabel.Text);
        NewCourseMenuItem.Text = _ctx.I18n.Get("Entity.Course");
        NewExamMenuItem.Text = _ctx.I18n.Get("Entity.Exam");
        NewActivityMenuItem.Text = _ctx.I18n.Get("Entity.Activity");
        NewPersonalMenuItem.Text = _ctx.I18n.Get("Entity.PersonalEvent");
        NewHolidayMenuItem.Text = _ctx.I18n.Get("Entity.DayOverride");
        GhostToggle.OnContent = _ctx.I18n.Get("Common.ShowGhosts");
        GhostToggle.OffContent = _ctx.I18n.Get("Common.ShowGhosts");
        UiHelpers.Label(WidgetMenuButton, _ctx.I18n.Get("Widget.Toggle"));
        UiHelpers.Label(DisplayButton, _ctx.I18n.Get("Calendar.Options"));
        UiHelpers.SetAutomation(WidgetOpacitySlider, name: _ctx.I18n.Get("Widget.Opacity"));
        UiHelpers.SetAutomation(GhostToggle, name: _ctx.I18n.Get("Common.ShowGhosts"));
        WidgetVisibleToggle.Header = _ctx.I18n.Get("Widget.ShowHide");
        WidgetUnlockBtn.Content = _ctx.I18n.Get("Widget.Unlock");
        WidgetLockToggle.Header = _ctx.I18n.Get("Widget.LockClickThrough");
        WidgetTopMostToggle.Header = _ctx.I18n.Get("Widget.AlwaysOnTop");
        WidgetCompactToggle.Header = _ctx.I18n.Get("Widget.CompactMode");
        WidgetResetPosBtn.Content = _ctx.I18n.Get("Widget.ResetPosition");
        WidgetOpacityLabel.Text = $"{_ctx.I18n.Get("Widget.Opacity")}: {(int)Math.Round(Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100)}%";
        UpdateHeading();

        _trayService?.UpdateTooltip();
        _calendarPage.ApplyLocalization();
    }

    private readonly List<NavigationViewItem> _pluginNavigation = [];
    private readonly NavigationViewItemSeparator _pluginSeparator = new();
    private readonly Dictionary<string, PluginRoute> _pluginRoutes = new(StringComparer.Ordinal);

    private void ApplyModules()
    {
        if (_disposed) return;
        bool mail = _ctx.Modules.Enabled(ModuleIds.Mail);
        bool canvas = _ctx.Modules.Enabled(ModuleIds.Canvas);
        bool widget = _ctx.Modules.Enabled(ModuleIds.Widget);
        NavAiInbox.Visibility = mail ? Visibility.Visible : Visibility.Collapsed;
        NavCanvas.Visibility = canvas ? Visibility.Visible : Visibility.Collapsed;
        WidgetMenuButton.Visibility = widget ? Visibility.Visible : Visibility.Collapsed;
        if (!mail) _aiInboxPage?.SuspendModule();
        _ctx.Maintenance.ApplyModules();
        _settingsPage?.ApplyModules();
        _coursesPage?.ApplyModules();

        if (PageHost.Content is PluginSurfacePage || (!mail && PageHost.Content is AiInboxPage)
            || (!canvas && PageHost.Content is CanvasDdlPage))
            RootNav.SelectedItem = NavCalendar;
        foreach (var entry in _pluginNavigation) RootNav.MenuItems.Remove(entry);
        if (_pluginNavigation.Count > 0) RootNav.MenuItems.Remove(_pluginSeparator);
        _pluginNavigation.Clear();
        _pluginRoutes.Clear();
        foreach (var route in _ctx.Modules.Routes)
        {
            if (_pluginNavigation.Count == 0) RootNav.MenuItems.Add(_pluginSeparator);
            var item = new NavigationViewItem
            {
                Tag = route.Tag, Content = route.Label(_ctx.I18n.IsChinese),
                Icon = new FontIcon { Glyph = PluginUi.Glyph(route.Page.Icon) },
            };
            _pluginNavigation.Add(item);
            _pluginRoutes.Add(route.Tag, route);
            RootNav.MenuItems.Add(item);
        }
        LocalizePluginNavigation();
        UpdateBadges();
        if (!widget)
        {
            WidgetMenuButton.Flyout?.Hide();
            _widgetWindow?.Close();
        }
        else if (_ctx.IsReady && _ctx.Preferences.WidgetVisible && _widgetWindow == null)
        {
            EnsureWidgetWindow();
            _widgetWindow?.ShowWidget();
        }
        SyncWidgetControls();
        _trayService?.UpdateTooltip();
        if (_ctx.IsReady) _ = _ctx.RefreshCacheAsync();
    }

    private void LocalizePluginNavigation()
    {
        foreach (var item in _pluginNavigation)
        {
            if (item.Tag is not string tag || !_pluginRoutes.TryGetValue(tag, out var route)) continue;
            var title = route.Label(_ctx.I18n.IsChinese);
            var plugin = route.Module.Manifest.DisplayName(_ctx.I18n.IsChinese);
            item.Content = title;
            UiHelpers.SetAutomation(item, tag, $"{title} · {plugin}", alsoToolTip: true);
        }
    }

    private PluginSurfacePage? OpenPluginPage(string? tag)
    {
        if (tag == null || !_pluginRoutes.TryGetValue(tag, out var route) ||
            !_ctx.Modules.IsCurrent(route.Module.Package)) return null;
        return new PluginSurfacePage(_ctx, route);
    }

    private void UpdateBadges()
    {
        Vm.PendingPdfCount = _ctx.Modules.Enabled(ModuleIds.Mail) ? _ctx.PendingPdfCount : 0;
        Vm.PendingProposalCount = _ctx.Modules.Enabled(ModuleIds.Mail) ? _ctx.PendingProposalCount : 0;
        UiHelpers.SetAutomation(AiBadge, name: _ctx.I18n.Format("Ai.PendingHint", Vm.PendingProposalCount), alsoToolTip: true);
        Vm.UpcomingDdlCount = _ctx.Modules.Enabled(ModuleIds.Canvas) ? _ctx.UpcomingDdlCount : 0;
        Vm.PendingConflictCount = _ctx.PendingConflictCount;
    }

    private void ShowNotice(string message, bool error)
    {
        if (_lifetime.IsExiting || string.IsNullOrWhiteSpace(message)) return;
        _noticeTimer.Stop();
        _noticeStopwatch.Stop();
        Vm.NoticeTitle = error ? _ctx.I18n.Get("Common.ErrorTitle") : "Scheduler";
        Vm.NoticeMessage = message;
        Vm.IsNoticeError = error;
        Vm.NoticeProgress = 100.0;
        Vm.IsNoticeOpen = true;

        if (!error)
        {
            _noticeDurationMs = Math.Max(1, _ctx.Preferences.NotificationSeconds) * 1000.0;
            _noticeStopwatch.Reset();
            if (AppWindow.IsVisible)
            {
                _noticeStopwatch.Start();
                _noticeTimer.Start();
            }
        }
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _noticeTimer.Stop();
        _noticeStopwatch.Stop();
        Vm.NoticeProgress = 0;
    }

    private void UpdateHeading()
    {
        var item = RootNav.SelectedItem as NavigationViewItem;
        Vm.IsPageHeadingVisible = item is not null && item != NavCalendar;
        Vm.PageHeadingText = item?.Content?.ToString() ?? string.Empty;
    }

    private void UpdateNavDisplaySpacing()
    {
        var isMinimal = RootNav.DisplayMode == NavigationViewDisplayMode.Minimal;
        NoticeHost.Margin = new Thickness(isMinimal ? 56 : 16, 4, 16, 0);
        PageHeading.Margin = isMinimal ? new Thickness(56, 12, 16, 0) : new Thickness(20, 12, 16, 0);
        _calendarPage.SetMinimalNavPadding(isMinimal);
    }

    private void OnNavDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
        => UpdateNavDisplaySpacing();

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var mode = width < 560 ? NavigationViewPaneDisplayMode.LeftMinimal :
            width < 1080 ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        var compactActions = width < 640;
        RootNav.PaneTitle = mode == NavigationViewPaneDisplayMode.Left ? Title : string.Empty;
        NewLabel.Visibility = NewChevron.Visibility = compactActions ? Visibility.Collapsed : Visibility.Visible;
        GlobalActions.Spacing = compactActions ? 2 : 8;
        NewMenuButton.Padding = compactActions ? new Thickness(9, 6, 9, 6) : new Thickness(11, 5, 11, 6);
        if (RootNav.PaneDisplayMode != mode)
        {
            RootNav.PaneDisplayMode = mode;
            RootNav.IsPaneOpen = mode == NavigationViewPaneDisplayMode.Left;
        }
        UpdateNavDisplaySpacing();
    }

    // These pages fetch details not included in the desktop snapshot.
    private async Task RefreshIndependentPageAsync()
    {
        if (ReferenceEquals(PageHost.Content, _aiInboxPage)) await _aiInboxPage.ReloadAsync();
        else if (ReferenceEquals(PageHost.Content, _settingsPage)) await _settingsPage.ReloadAsync();
    }

    private async void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_isInitialized || _suppressNavReload) return;
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        UserControl? next = tag switch
        {
            "calendar" => _calendarPage,
            "ai_inbox" when _ctx.Modules.Enabled(ModuleIds.Mail) => EnsureAiInboxPage(),
            "courses" => EnsureCoursesPage(),
            "canvas_ddl" when _ctx.Modules.Enabled(ModuleIds.Canvas) => EnsureCanvasPage(),
            "other" => EnsureOtherPage(),
            "settings" => EnsureSettingsPage(),
            _ => OpenPluginPage(tag)
        };
        if (next is null || ReferenceEquals(PageHost.Content, next)) return;
        UpdateHeading();
        PageHost.Content = next;
        try
        {
            if (ReferenceEquals(next, _coursesPage)) _coursesPage.EnterPage();
            else if (ReferenceEquals(next, _calendarPage)) await _calendarPage.ReloadAsync();
            else if (ReferenceEquals(next, _canvasPage)) _canvasPage.Refresh();
            else if (ReferenceEquals(next, _otherPage)) _otherPage.Refresh();
            else await RefreshIndependentPageAsync();
        }
        catch (Exception ex) { ShowNotice(ex.Message, true); }
    }

    private async void OnGhostToggleToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _ctx.Preferences.ShowGhostItems = GhostToggle.IsOn;
        _ctx.ScheduleSavePreferences();
        try { await _calendarPage.ReloadAsync(); }
        catch (Exception ex) { ShowNotice(ex.Message, true); }
    }

    private void OnQuickLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressLangEvent) return;
        var mode = QuickLangCombo.SelectedIndex switch
        {
            1 => LanguageMode.ZhCn,
            2 => LanguageMode.EnUs,
            _ => LanguageMode.FollowSystem
        };
        _ctx.I18n.SetLanguage(mode);
    }

    private DateOnly? SelectedDate => ReferenceEquals(PageHost.Content, _calendarPage) ? _calendarPage.AnchorDate : null;

    private void OnNewCourseClick(object sender, RoutedEventArgs e) => _editor.ShowCourseEditor(null, termId: ReferenceEquals(PageHost.Content, _coursesPage) ? _coursesPage.SelectedTermId : null);
    private void OnNewExamClick(object sender, RoutedEventArgs e) => _editor.ShowExamEditor(null, SelectedDate);
    private void OnNewActivityClick(object sender, RoutedEventArgs e) => _editor.ShowActivityEditor(null, SelectedDate);
    private void OnNewPersonalClick(object sender, RoutedEventArgs e) => _editor.ShowPersonalEventEditor(null, SelectedDate);
    private void OnNewHolidayClick(object sender, RoutedEventArgs e) => _editor.ShowHolidayAndDayOverrideEditor(SelectedDate);

    private void EnsureWidgetWindow()
    {
        if (_lifetime.IsExiting || _widgetWindow is not null || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        _widgetWindow = new DesktopWidgetWindow(_ctx);
        _widgetWindow.Closed += (_, _) =>
        {
            _widgetWindow = null;
            if (_disposed || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
            _ctx.Preferences.WidgetVisible = false;
            _ctx.SavePreferences();
            SyncWidgetControls();
            _settingsPage?.SyncWidgetControls();
            _trayService?.UpdateTooltip();
        };
        _widgetWindow.OpenMainWindowRequested += () => EnqueueWhileRunning(RestoreMainWindow);
        _widgetWindow.VisibilityOrStateChanged += () => EnqueueWhileRunning(() =>
        {
            SyncWidgetControls();
            _trayService?.UpdateTooltip();
            _settingsPage?.SyncWidgetControls();
        });
    }

    private void SyncWidgetControls()
    {
        _suppressWidgetUiEvents = true;
        try
        {
            WidgetVisibleToggle.IsOn = _ctx.Preferences.WidgetVisible;
            WidgetLockToggle.IsOn = _ctx.Preferences.WidgetLockedClickThrough;
            WidgetTopMostToggle.IsOn = _ctx.Preferences.WidgetAlwaysOnTop;
            WidgetCompactToggle.IsOn = _ctx.Preferences.WidgetCompactMode;
            WidgetUnlockBtn.IsEnabled = _ctx.Preferences.WidgetLockedClickThrough;
            var pct = (int)Math.Round(Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100);
            WidgetOpacitySlider.Value = pct;
            WidgetOpacityLabel.Text = $"{_ctx.I18n.Get("Widget.Opacity")}: {pct}%";
        }
        finally
        {
            _suppressWidgetUiEvents = false;
        }
    }

    private void RestoreMainWindow()
    {
        AppWindow.Show();
        Activate();
        if (Vm.IsNoticeOpen && !Vm.IsNoticeError)
        {
            var elapsed = _noticeStopwatch.Elapsed.TotalMilliseconds;
            if (elapsed >= _noticeDurationMs)
            {
                _noticeTimer.Stop();
                _noticeStopwatch.Stop();
                Vm.IsNoticeOpen = false;
                Vm.NoticeProgress = 0;
            }
            else if (!_noticeTimer.IsEnabled)
            {
                _noticeStopwatch.Start();
                _noticeTimer.Start();
            }
        }
        if (_pendingVisibleRefresh)
        {
            _pendingVisibleRefresh = false;
            if (ReferenceEquals(PageHost.Content, _calendarPage)) _ = _calendarPage.ReloadAsync();
            else if (ReferenceEquals(PageHost.Content, _coursesPage)) _coursesPage?.Refresh();
            else if (ReferenceEquals(PageHost.Content, _otherPage)) _otherPage?.Refresh();
            else if (ReferenceEquals(PageHost.Content, _canvasPage)) _canvasPage?.Refresh();
        }
    }

    private void ToggleWidgetVisibility()
    {
        EnsureWidgetWindow();
        if (_ctx.Preferences.WidgetVisible) _widgetWindow?.HideWidget();
        else _widgetWindow?.ShowWidget();
        SyncWidgetControls();
        _trayService?.UpdateTooltip();
    }

    private void SetWidgetLocked(bool locked)
    {
        EnsureWidgetWindow();
        _widgetWindow?.SetLockedClickThrough(locked);
        SyncWidgetControls();
        _trayService?.UpdateTooltip();
    }

    private void ExitApplication()
    {
        if (_lifetime.TryRequestExit()) Close();
    }

    private void OnWidgetVisibleToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressWidgetUiEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        EnsureWidgetWindow();
        if (WidgetVisibleToggle.IsOn) _widgetWindow?.ShowWidget();
        else _widgetWindow?.HideWidget();
        SyncWidgetControls();
        _trayService?.UpdateTooltip();
    }

    private void OnWidgetQuickUnlockClick(object sender, RoutedEventArgs e) => SetWidgetLocked(false);

    private void OnWidgetLockToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressWidgetUiEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        SetWidgetLocked(WidgetLockToggle.IsOn);
    }

    private void OnWidgetTopMostToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressWidgetUiEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        _ctx.Preferences.WidgetAlwaysOnTop = WidgetTopMostToggle.IsOn;
        _ctx.SavePreferences();
        _widgetWindow?.ApplyExternalPreferences();
        _trayService?.UpdateTooltip();
    }

    private void OnWidgetCompactToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressWidgetUiEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        _ctx.Preferences.WidgetCompactMode = WidgetCompactToggle.IsOn;
        _ctx.SavePreferences();
        _widgetWindow?.ApplyExternalPreferences();
        _trayService?.UpdateTooltip();
    }

    private void OnWidgetOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressWidgetUiEvents || !_ctx.Modules.Enabled(ModuleIds.Widget)) return;
        _ctx.Preferences.WidgetOpacity = Win32WidgetStyleHelper.ClampOpacity(e.NewValue / 100.0);
        _settingsPage?.SyncWidgetControls();
        _ctx.ScheduleSavePreferences();
        WidgetOpacityLabel.Text = $"{_ctx.I18n.Get("Widget.Opacity")}: {(int)Math.Round(_ctx.Preferences.WidgetOpacity * 100)}%";
        _widgetWindow?.ApplyOpacity();
    }

    private void OnWidgetResetPosClick(object sender, RoutedEventArgs e)
    {
        EnsureWidgetWindow();
        _widgetWindow?.ResetPosition();
    }
}
