using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Scheduler.App.Helpers;
using Scheduler.App.Interop;
using Scheduler.Client.Models;
using Scheduler.Client.Widget;
using Windows.UI;
using Windows.UI.Text;
using WinRT.Interop;

namespace Scheduler.App.Widget;

public sealed class DesktopWidgetWindow : Window
{
    private const int ExpandedWidth = 348;
    private const int ExpandedHeight = 450;
    private const int CompactWidth = 316;
    private const int CompactHeight = 160;

    private readonly AppWindowContext _ctx;
    private readonly DispatcherQueueTimer _refreshTimer;
    private readonly nint _hwnd;

    private readonly Border _outerCard;
    private readonly TextBlock _headerDateText = new() { Style = UiHelpers.AppStyle("BodyTextBlockStyle"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _lockedPill = new();
    private readonly TextBlock _lockedPillText = new() { Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold };
    private readonly ToggleButton _pinBtn = new();
    private readonly Button _compactBtn = new();
    private readonly Button _opacityBtn = new();
    private readonly ToggleButton _lockBtn = new();
    private readonly Button _closeBtn = new();
    private readonly StackPanel _bodyPanel = new() { Spacing = 8 };
    private readonly ScrollViewer _bodyScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Slider _opacitySlider;
    private readonly TextBlock _opacityPctText = new() { Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), VerticalAlignment = VerticalAlignment.Center };

    private readonly Button _openMainBtn = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _resetPosBtn = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _opacityLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private long _snapshotVersion;
    private WidgetSnapshot? _lastSnapshot;
    private bool _isDragging;
    private Win32Point _dragStartCursor;
    private Win32Rect _dragStartRect;
    private bool _suppressUiEvents;

    public event Action? OpenMainWindowRequested;
    public event Action? VisibilityOrStateChanged;

    public DesktopWidgetWindow(AppWindowContext ctx)
    {
        _ctx = ctx;
        Title = ctx.I18n.Get("Widget.Title");
        _hwnd = WindowNative.GetWindowHandle(this);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = _ctx.Preferences.WidgetAlwaysOnTop;
        }

        // Respect system Light / Dark / High Contrast theme instead of forcing dark colors.
        _outerCard = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(12, 12, 12, 12)
        };
        _outerCard.ActualThemeChanged += (_, _) =>
        {
            ApplySurfaceBrushes();
            if (_lastSnapshot is not null) RenderSnapshot(_lastSnapshot);
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 8), Background = new SolidColorBrush(Colors.Transparent) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.PointerPressed += OnDragPointerPressed;
        headerGrid.PointerMoved += OnDragPointerMoved;
        headerGrid.PointerReleased += OnDragPointerReleased;
        headerGrid.PointerCanceled += (_, _) => _isDragging = false;
        headerGrid.PointerCaptureLost += OnDragPointerCaptureLost;

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(_headerDateText);

        _lockedPill.CornerRadius = UiHelpers.ControlRadius;
        _lockedPill.Padding = new Thickness(4, 2, 4, 2);
        _lockedPill.Visibility = Visibility.Collapsed;
        _lockedPill.Child = _lockedPillText;
        titleRow.Children.Add(_lockedPill);
        headerGrid.Children.Add(titleRow);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        StyleIconToggle(_pinBtn, "\uE718");
        UiHelpers.SetAutomation(_pinBtn, "WidgetPinButton");
        _pinBtn.Click += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _ctx.Preferences.WidgetAlwaysOnTop = _pinBtn.IsChecked == true;
            _ctx.SavePreferences();
            ApplyWindowBehavior();
            VisibilityOrStateChanged?.Invoke();
        };

        StyleIconButton(_compactBtn, "\uE70E");
        UiHelpers.SetAutomation(_compactBtn, "WidgetCompactButton");
        _compactBtn.Click += (_, _) =>
        {
            _ctx.Preferences.WidgetCompactMode = !_ctx.Preferences.WidgetCompactMode;
            _ctx.SavePreferences();
            ApplyWindowSize();
            ApplyLocalizationAndChrome();
            if (_lastSnapshot is not null) RenderSnapshot(_lastSnapshot);
            VisibilityOrStateChanged?.Invoke();
        };

        _opacitySlider = new Slider
        {
            Minimum = Win32WidgetStyleHelper.MinOpacity * 100.0,
            Maximum = Win32WidgetStyleHelper.MaxOpacity * 100.0,
            Value = Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100.0,
            Width = 172
        };
        UiHelpers.SetAutomation(_opacitySlider, "WidgetOpacitySlider", _ctx.I18n.Get("Widget.Opacity"));
        _opacitySlider.ValueChanged += (_, e) =>
        {
            if (_suppressUiEvents) return;
            _ctx.Preferences.WidgetOpacity = Win32WidgetStyleHelper.ClampOpacity(e.NewValue / 100.0);
            _opacityPctText.Text = $"{(int)Math.Round(_ctx.Preferences.WidgetOpacity * 100)}%";
            _ctx.ScheduleSavePreferences();
            ApplyOpacity();
            VisibilityOrStateChanged?.Invoke();
        };

        StyleIconButton(_opacityBtn, "\uE793");
        UiHelpers.SetAutomation(_opacityBtn, "WidgetOpacityButton");
        _opacityBtn.Flyout = BuildOpacityFlyout();

        StyleIconToggle(_lockBtn, "\uE72E");
        UiHelpers.SetAutomation(_lockBtn, "WidgetLockButton");
        _lockBtn.Click += (_, _) =>
        {
            if (_suppressUiEvents) return;
            SetLockedClickThrough(_lockBtn.IsChecked == true);
        };

        StyleIconButton(_closeBtn, "\uE711");
        UiHelpers.SetAutomation(_closeBtn, "WidgetCloseButton");
        _closeBtn.Click += (_, _) => HideWidget();

        controls.Children.Add(_pinBtn);
        controls.Children.Add(_compactBtn);
        controls.Children.Add(_opacityBtn);
        controls.Children.Add(_lockBtn);
        controls.Children.Add(_closeBtn);
        Grid.SetColumn(controls, 1);
        headerGrid.Children.Add(controls);

        Grid.SetRow(headerGrid, 0);
        rootGrid.Children.Add(headerGrid);

        _bodyScroll.Content = _bodyPanel;
        Grid.SetRow(_bodyScroll, 1);
        rootGrid.Children.Add(_bodyScroll);

        _outerCard.Child = rootGrid;
        Content = _outerCard;

        ApplySurfaceBrushes();
        Win32WidgetInterop.ApplyBorderlessToolWindowStyle(_hwnd);
        ApplyWindowSize();
        ApplyWindowBehavior();
        ApplyLocalizationAndChrome();

        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(30);
        _refreshTimer.Tick += async (_, _) =>
        {
            if (_ctx.Preferences.WidgetVisible)
                await ReloadSnapshotAsync();
        };
        _ctx.StateRefreshed += OnContextStateRefreshed;
        _ctx.I18n.LanguageChanged += OnLanguageChanged;

        Closed += (_, _) =>
        {
            ++_snapshotVersion;
            _refreshTimer.Stop();
            _ctx.StateRefreshed -= OnContextStateRefreshed;
            _ctx.I18n.LanguageChanged -= OnLanguageChanged;
        };
    }

    private void ApplySurfaceBrushes()
    {
        _outerCard.Background = UiHelpers.Theme("WidgetSurfaceBackgroundBrush", _outerCard);
        _outerCard.BorderBrush = UiHelpers.Theme("WidgetSurfaceBorderBrush", _outerCard);
        _lockedPill.Background = UiHelpers.Theme("SubstitutionForegroundBrush", _outerCard);
        _lockedPillText.Foreground = UiHelpers.Theme("BadgeForegroundBrush", _outerCard);
    }

    private Flyout BuildOpacityFlyout()
    {
        UiHelpers.SetAutomation(_openMainBtn, "WidgetOpenMainButton");
        _openMainBtn.Click += (_, _) =>
        {
            _opacityBtn.Flyout?.Hide();
            OpenMainWindowRequested?.Invoke();
        };

        UiHelpers.SetAutomation(_resetPosBtn, "WidgetResetPositionButton");
        _resetPosBtn.Click += (_, _) =>
        {
            _opacityBtn.Flyout?.Hide();
            ResetPosition();
        };

        _opacityPctText.Text = $"{(int)Math.Round(Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100)}%";

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _opacityLabel.Style = UiHelpers.AppStyle("CaptionTextBlockStyle");
        row.Children.Add(_opacityLabel);
        row.Children.Add(_opacityPctText);

        var sp = new StackPanel { Spacing = 8, Width = 192 };
        sp.Children.Add(row);
        sp.Children.Add(_opacitySlider);
        sp.Children.Add(_openMainBtn);
        sp.Children.Add(_resetPosBtn);
        return new Flyout { Content = sp };
    }

    private void OnContextStateRefreshed()
    {
        if (_ctx.Preferences.WidgetVisible)
            _ = ReloadSnapshotAsync();
    }

    private void OnLanguageChanged()
    {
        ApplyLocalizationAndChrome();
        if (_lastSnapshot is not null) RenderSnapshot(_lastSnapshot);
    }

    public void ShowWidget()
    {
        if (!_ctx.Preferences.WidgetVisible)
        {
            _ctx.Preferences.WidgetVisible = true;
            _ctx.SavePreferences();
        }
        ApplyWindowSize();
        ApplyWindowBehavior();
        ApplyLocalizationAndChrome();
        AppWindow.Show();
        _refreshTimer.Start();
        _ = ReloadSnapshotAsync();
        VisibilityOrStateChanged?.Invoke();
    }

    public void HideWidget()
    {
        _ctx.Preferences.WidgetVisible = false;
        _ctx.SavePreferences();
        ++_snapshotVersion;
        _refreshTimer.Stop();
        AppWindow.Hide();
        VisibilityOrStateChanged?.Invoke();
    }

    public void SetLockedClickThrough(bool locked)
    {
        _ctx.Preferences.WidgetLockedClickThrough = locked;
        _ctx.SavePreferences();
        ApplyWindowBehavior();
        ApplyLocalizationAndChrome();
        _ctx.Notify(_ctx.I18n.Get(locked ? "Widget.LockedHint" : "Widget.UnlockedHint"), false);
        VisibilityOrStateChanged?.Invoke();
    }

    public void ApplyExternalPreferences()
    {
        ApplyWindowSize();
        ApplyWindowBehavior();
        ApplyLocalizationAndChrome();
        if (_ctx.Preferences.WidgetVisible)
        {
            if (!AppWindow.IsVisible) AppWindow.Show();
            if (_lastSnapshot is not null) RenderSnapshot(_lastSnapshot);
            if (!_refreshTimer.IsRunning)
            {
                _refreshTimer.Start();
                _ = ReloadSnapshotAsync();
            }
        }
        else
        {
            ++_snapshotVersion;
            _refreshTimer.Stop();
            AppWindow.Hide();
        }
        VisibilityOrStateChanged?.Invoke();
    }

    public void ResetPosition()
    {
        _ctx.Preferences.WidgetX = null;
        _ctx.Preferences.WidgetY = null;
        _ctx.SavePreferences();
        ApplyWindowSize();
    }

    private void ApplyWindowSize()
    {
        var w = _ctx.Preferences.WidgetCompactMode ? CompactWidth : ExpandedWidth;
        var h = _ctx.Preferences.WidgetCompactMode ? CompactHeight : ExpandedHeight;
        Win32WidgetInterop.MoveAndResizeLogical(_hwnd, _ctx.Preferences.WidgetX, _ctx.Preferences.WidgetY, w, h);
    }

    private void ApplyWindowBehavior()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = _ctx.Preferences.WidgetAlwaysOnTop;

        Win32WidgetInterop.ApplyTopMost(_hwnd, _ctx.Preferences.WidgetAlwaysOnTop);
        ApplyOpacity();
    }

    public void ApplyOpacity()
    {
        var wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        _opacitySlider.Value = Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100;
        _opacityPctText.Text = $"{(int)Math.Round(_opacitySlider.Value)}%";
        _suppressUiEvents = wasSuppressed;
        Win32WidgetInterop.ApplyClickThroughAndOpacity(
            _hwnd,
            _ctx.Preferences.WidgetLockedClickThrough,
            _ctx.Preferences.WidgetOpacity);
    }

    private void ApplyLocalizationAndChrome()
    {
        _suppressUiEvents = true;
        try
        {
            _pinBtn.IsChecked = _ctx.Preferences.WidgetAlwaysOnTop;
            _lockBtn.IsChecked = _ctx.Preferences.WidgetLockedClickThrough;
            _opacitySlider.Value = Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100.0;
            _opacityPctText.Text = $"{(int)Math.Round(Win32WidgetStyleHelper.ClampOpacity(_ctx.Preferences.WidgetOpacity) * 100)}%";
            ((FontIcon)_lockBtn.Content).Glyph = _ctx.Preferences.WidgetLockedClickThrough ? "\uE72E" : "\uE785";
            ((FontIcon)_compactBtn.Content).Glyph = _ctx.Preferences.WidgetCompactMode ? "\uE70D" : "\uE70E";
            _lockedPillText.Text = _ctx.I18n.Get("Widget.LockedBadge");
            _lockedPill.Visibility = _ctx.Preferences.WidgetLockedClickThrough ? Visibility.Visible : Visibility.Collapsed;

            UiHelpers.Label(_pinBtn, _ctx.I18n.Get("Widget.AlwaysOnTop"));
            UiHelpers.Label(_compactBtn, _ctx.I18n.Get(_ctx.Preferences.WidgetCompactMode ? "Widget.ExpandedMode" : "Widget.CompactMode"));
            _openMainBtn.Content = _ctx.I18n.Get("Tray.OpenMain");
            _resetPosBtn.Content = _ctx.I18n.Get("Widget.ResetPosition");
            _opacityLabel.Text = _ctx.I18n.Get("Widget.Opacity");
            UiHelpers.SetAutomation(_opacitySlider, name: _opacityLabel.Text);
            UiHelpers.Label(_opacityBtn, _opacityLabel.Text);
            UiHelpers.Label(_lockBtn, _ctx.I18n.Get(_ctx.Preferences.WidgetLockedClickThrough ? "Widget.Unlock" : "Widget.LockClickThrough"));
            UiHelpers.Label(_closeBtn, _ctx.I18n.Get("Calendar.Close"));

            var today = DateOnly.FromDateTime(DateTime.Today);
            _headerDateText.Text = $"{_ctx.I18n.FormatMonthDay(today)} · {_ctx.I18n.WeekdayLetter(RustWeekdayExtensions.FromDateOnly(today))}";
            Title = _ctx.I18n.Get("Widget.Title");
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private async Task ReloadSnapshotAsync()
    {
        if (_ctx.Api is not { } api || !_ctx.Preferences.WidgetVisible) return;
        try
        {
            var version = ++_snapshotVersion;
            var now = DateTimeOffset.Now;
            var today = DateOnly.FromDateTime(now.DateTime);
            var days = await _ctx.ReadBackgroundRangeAsync(today, today.AddDays(14));
            if (version != _snapshotVersion || api != _ctx.Api) return;
            var snapshot = WidgetSnapshotBuilder.Build(now, days, UiHelpers.GetCanvasTimeZone(_ctx));
            if (snapshot.HasSameContent(_lastSnapshot)) return;
            _lastSnapshot = snapshot;
            RenderSnapshot(snapshot);
        }
        catch
        {
            // Keep last rendered state visible across transient daemon disconnects.
        }
    }

    private void RenderSnapshot(WidgetSnapshot snap)
    {
        ApplySurfaceBrushes();
        _headerDateText.Text = $"{_ctx.I18n.FormatMonthDay(snap.Today)} · {_ctx.I18n.WeekdayLetter(RustWeekdayExtensions.FromDateOnly(snap.Today))}";
        _bodyPanel.Children.Clear();

        foreach (var b in snap.TodayBanners)
        {
            var isSub = b.Kind == BannerKind.DaySubstitution;
            var text = isSub
                ? _ctx.I18n.Format("Badge.SubBanner", b.TargetWeekday.HasValue ? _ctx.I18n.WeekdayShort(b.TargetWeekday.Value) : b.Label)
                : _ctx.I18n.Format("Badge.HolidayBanner", b.Label);
            _bodyPanel.Children.Add(new Border
            {
                Background = UiHelpers.Theme(isSub ? "SubstitutionBackgroundBrush" : "HolidayBackgroundBrush", _outerCard),
                CornerRadius = UiHelpers.ControlRadius,
                Padding = new Thickness(8, 4, 8, 4),
                Child = new TextBlock
                {
                    Text = text,
                    Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = UiHelpers.Theme(isSub ? "SubstitutionForegroundBrush" : "HolidayForegroundBrush", _outerCard),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            });
        }

        if (_ctx.Preferences.WidgetCompactMode)
        {
            RenderCompactMode(snap);
            return;
        }

        _bodyPanel.Children.Add(MakeSectionLabel(_ctx.I18n.Get("Widget.RemainingClasses")));
        if (snap.RemainingClasses.Count == 0)
            _bodyPanel.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Widget.NoRemainingClasses"), caption: true, _outerCard));
        else
            foreach (var cls in snap.RemainingClasses)
                _bodyPanel.Children.Add(BuildClassCard(cls));

        _bodyPanel.Children.Add(MakeSectionLabel(_ctx.I18n.Get("Widget.UpcomingExamsAndDdls")));
        if (snap.UpcomingExamsAndDdls.Count == 0)
            _bodyPanel.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Widget.NoUpcomingExamsOrDdls"), caption: true, _outerCard));
        else
            foreach (var urgent in snap.UpcomingExamsAndDdls)
                _bodyPanel.Children.Add(BuildUrgentRow(urgent));
    }

    private void RenderCompactMode(WidgetSnapshot snap)
    {
        if (snap.PrimaryCompactClass is { } cls)
            _bodyPanel.Children.Add(BuildClassCard(cls));
        else
            _bodyPanel.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Widget.NoRemainingClasses"), caption: true, _outerCard));

        if (snap.PrimaryCompactUrgent is { } urgent)
            _bodyPanel.Children.Add(BuildUrgentRow(urgent));
        else
            _bodyPanel.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Widget.NoUpcomingExamsOrDdls"), caption: true, _outerCard));
    }

    private Border BuildClassCard(WidgetClassItem cls)
    {
        var accent = cls.IsOngoing
            ? UiHelpers.Theme("AccentFillColorDefaultBrush", _outerCard)
            : new SolidColorBrush(UiHelpers.PastelTint(cls.ColorHex, 200));

        var card = new Border
        {
            Background = cls.IsOngoing
                ? new SolidColorBrush(AppAccent.Tint(36, _outerCard))
                : UiHelpers.Theme("NeutralLogBackgroundBrush", _outerCard),
            BorderBrush = accent,
            BorderThickness = new Thickness(cls.IsOngoing ? 4 : 2, 1, 1, 1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(8, 8, 8, 8)
        };

        var sp = new StackPanel { Spacing = 4 };
        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        top.Children.Add(new TextBlock
        {
            Text = cls.Title,
            Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (cls.IsMovedIn)
        {
            badges.Children.Add(new Border
            {
                Background = UiHelpers.Theme("MovedBadgeBackgroundBrush", _outerCard),
                CornerRadius = UiHelpers.ControlRadius,
                Padding = new Thickness(4, 0, 4, 0),
                Child = new TextBlock { Text = _ctx.I18n.Get("Badge.Moved"), Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold, Foreground = UiHelpers.Theme("BadgeForegroundBrush", _outerCard) }
            });
        }
        badges.Children.Add(new TextBlock
        {
            Text = FormatClassTimingBadge(cls),
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            Foreground = UiHelpers.Theme(cls.IsOngoing ? "AccentFillColorDefaultBrush" : "TextFillColorSecondaryBrush", _outerCard),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(badges, 1);
        top.Children.Add(badges);
        sp.Children.Add(top);

        var detail = $"{_ctx.I18n.FormatTime(cls.StartTime)}–{(cls.EndsAtMidnight ? "24:00" : _ctx.I18n.FormatTime(cls.EndTime))}" + (string.IsNullOrWhiteSpace(cls.Location) ? string.Empty : $" · {cls.Location}");
        var detailTb = UiHelpers.CreateSecondaryText(detail, caption: true, _outerCard);
        detailTb.TextTrimming = TextTrimming.CharacterEllipsis;
        sp.Children.Add(detailTb);

        card.Child = sp;
        return card;
    }

    private Border BuildUrgentRow(WidgetUrgentItem item)
    {
        var cd = item.DaysUntil == 0
            ? _ctx.I18n.Get("Common.CountdownToday")
            : _ctx.I18n.Format("Common.CountdownDays", item.DaysUntil);

        if (item.IsExam)
        {
            var card = new Border
            {
                Background = UiHelpers.Theme("ExamTintBackgroundBrush", _outerCard),
                BorderBrush = UiHelpers.Theme("ExamBorderBrush", _outerCard),
                BorderThickness = new Thickness(3, 1, 1, 1),
                CornerRadius = UiHelpers.OverlayRadius,
                Padding = new Thickness(8, 4, 8, 4)
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new Border
            {
                Background = UiHelpers.Theme("ExamBadgeBackgroundBrush", _outerCard),
                CornerRadius = UiHelpers.ControlRadius,
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = _ctx.I18n.Get("Badge.Exam"), Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold, Foreground = UiHelpers.Theme("BadgeForegroundBrush", _outerCard) }
            });

            var txt = new TextBlock
            {
                Text = item.Title,
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(txt, 1);
            row.Children.Add(txt);

            var cdTb = new TextBlock
            {
                Text = $"{cd} · {_ctx.I18n.FormatMonthDay(item.Date)}",
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold,
                Foreground = UiHelpers.Theme("ExamBorderBrush", _outerCard),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(cdTb, 2);
            row.Children.Add(cdTb);
            card.Child = row;
            return card;
        }

        var ddlCard = new Border
        {
            Background = UiHelpers.Theme(item.IsCompleted ? "CompletedDeadlineBrush" : "DeadlineBackgroundBrush", _outerCard),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", _outerCard),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(8, 4, 8, 4)
        };
        var ddlGrid = new Grid { ColumnSpacing = 8 };
        ddlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ddlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var cb = new CheckBox
        {
            IsChecked = item.IsCompleted,
            MinWidth = 0,
            Padding = new Thickness(4, 0, 0, 0),
            Content = new TextBlock
            {
                Text = item.Title,
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                Foreground = UiHelpers.Theme(item.IsCompleted ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush", _outerCard),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = item.IsCompleted ? TextDecorations.Strikethrough : TextDecorations.None
            }
        };
        UiHelpers.SetAutomation(cb, $"WidgetToggle_{item.EntityId:N}", _ctx.I18n.Format("Canvas.ToggleDeadlineAria", item.Title));
        cb.Click += async (_, _) =>
        {
            if (_ctx.Api is null)
            {
                cb.IsChecked = item.IsCompleted;
                _ctx.Notify(_ctx.I18n.Get("Notice.DaemonStopped"), true);
                return;
            }
            var nextDone = cb.IsChecked == true;
            try
            {
                cb.IsEnabled = false;
                await _ctx.Api.SetCanvasCompletedAsync(item.EntityId, nextDone);
                await _ctx.RefreshCacheAsync();
            }
            catch (Exception ex)
            {
                cb.IsChecked = item.IsCompleted;
                _ctx.Notify(ex.Message, true);
            }
            finally { cb.IsEnabled = true; }
        };
        ddlGrid.Children.Add(cb);

        var dueTb = UiHelpers.CreateSecondaryText($"{cd} · {_ctx.I18n.FormatMonthDay(item.Date)}", caption: true, _outerCard);
        dueTb.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(dueTb, 1);
        ddlGrid.Children.Add(dueTb);

        ddlCard.Child = ddlGrid;
        return ddlCard;
    }

    private string FormatClassTimingBadge(WidgetClassItem cls)
    {
        if (cls.IsOngoing)
            return _ctx.I18n.Format("Widget.Ongoing", cls.EndsAtMidnight ? "24:00" : _ctx.I18n.FormatTime(cls.EndTime));
        if (cls.MinutesRemainingOrUntilStart >= 60)
            return _ctx.I18n.Format("Widget.StartsInHours", cls.MinutesRemainingOrUntilStart / 60, cls.MinutesRemainingOrUntilStart % 60);
        return _ctx.I18n.Format("Widget.StartsIn", cls.MinutesRemainingOrUntilStart);
    }

    private TextBlock MakeSectionLabel(string text)
    {
        var tb = UiHelpers.CreateSecondaryText(text, caption: true, _outerCard);
        tb.FontWeight = FontWeights.SemiBold;
        tb.Margin = new Thickness(4, 4, 0, 0);
        return tb;
    }

    private static void StyleIconButton(Button btn, string glyph)
    {
        btn.Style = UiHelpers.AppStyle("SubtleButtonStyle");
        StyleTool(btn, glyph);
    }

    private static void StyleIconToggle(ToggleButton btn, string glyph) => StyleTool(btn, glyph);

    private static void StyleTool(ContentControl btn, string glyph)
    {
        btn.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        btn.Padding = new Thickness(4);
        btn.Width = btn.Height = 28;
        btn.MinWidth = btn.MinHeight = 0;
        btn.CornerRadius = UiHelpers.ControlRadius;
        btn.BorderThickness = new Thickness(0);
    }

    private void OnDragPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_ctx.Preferences.WidgetLockedClickThrough) return;
        if (!e.GetCurrentPoint(_outerCard).Properties.IsLeftButtonPressed) return;
        if (!Win32WidgetInterop.GetCursorPos(out _dragStartCursor)) return;
        if (!Win32WidgetInterop.GetWindowRect(_hwnd, out _dragStartRect)) return;
        _isDragging = true;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnDragPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        if (!Win32WidgetInterop.GetCursorPos(out var cur)) return;
        var nextX = _dragStartRect.Left + (cur.X - _dragStartCursor.X);
        var nextY = _dragStartRect.Top + (cur.Y - _dragStartCursor.Y);
        Win32WidgetInterop.MoveWindowPosition(_hwnd, nextX, nextY);
    }

    private void OnDragPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        SaveCurrentWidgetPosition();
    }

    private void OnDragPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        SaveCurrentWidgetPosition();
    }

    private void SaveCurrentWidgetPosition()
    {
        if (Win32WidgetInterop.GetWindowRect(_hwnd, out var rect))
        {
            _ctx.Preferences.WidgetX = rect.Left;
            _ctx.Preferences.WidgetY = rect.Top;
            _ctx.SavePreferences();
        }
    }
}
