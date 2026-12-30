using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Windows.UI.ViewManagement;

namespace Scheduler.App.Views;

public sealed partial class CalendarPage : UserControl
{
    public CalendarViewModel Vm { get; } = new();
    public DateOnly AnchorDate => _anchorDate;

    private readonly AppWindowContext _ctx;
    private readonly ScheduleEditor _editor;
    private readonly TimelineViewControl _timelineView;
    private readonly MonthViewControl _monthView;
    private readonly AgendaViewControl _agendaView;
    private readonly DispatcherTimer _zoomRenderTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly UISettings _uiSettings = new();

    private CancellationTokenSource? _loading;
    private Storyboard? _transitionStoryboard;
    private CalendarViewMode _mode = CalendarViewMode.Week;
    private DateOnly _anchorDate = DateOnly.FromDateTime(DateTime.Today);
    private int _monthItemCount;
    private double _pendingPixelsPerHour;
    private bool _suppressZoomEvent;
    private bool _isReady;
    private bool _focusAgendaSearch;
    private Flyout? _dateFlyout;
    private (CalendarViewMode Mode, DateOnly Anchor, double Width)? _lastViewport;
    private double? _pendingHorizontalOffset;

    public CalendarPage(AppWindowContext ctx, ScheduleEditor editor)
    {
        _ctx = ctx;
        _editor = editor;
        InitializeComponent();

        _timelineView = new TimelineViewControl(ctx) { PixelsPerHour = ctx.Preferences.TimelinePixelsPerHour };
        _monthView = new MonthViewControl(ctx);
        _agendaView = new AgendaViewControl(ctx, (DataTemplate)Resources["AgendaDayTemplate"]);
        _timelineView.BannerEditRequested += _editor.ShowAdjustment;
        _monthView.BannerEditRequested += _editor.ShowAdjustment;
        _agendaView.BannerEditRequested += _editor.ShowAdjustment;

        _timelineView.ItemEditRequested += item => _editor.ShowTimelineItem(item);
        _timelineView.ItemDeleteRequested = DeleteTimelineItemAsync;
        _timelineView.DayHeaderClicked += SelectDay;
        _timelineView.DeadlineToggled = OnDeadlineToggled;
        _timelineView.DeadlineEditRequested += ddl => _editor.ShowDeadlineEditor(ddl);
        _timelineView.DeadlineDeleteRequested = DeleteDeadlineAsync;
        _timelineView.AllDayEditRequested += _editor.ShowAllDayItem;
        _timelineView.AllDayDeleteRequested = DeleteAllDayItemAsync;
        _timelineView.ZoomChanged += v =>
        {
            _zoomRenderTimer.Stop();
            _ctx.Preferences.TimelinePixelsPerHour = v;
            _ctx.ScheduleSavePreferences();
            _suppressZoomEvent = true;
            ZoomSlider.Value = v;
            _suppressZoomEvent = false;
        };

        _monthView.DayClicked += SelectDay;
        _monthView.ItemEditRequested += item => _editor.ShowTimelineItem(item);
        _monthView.ItemDeleteRequested = DeleteTimelineItemAsync;
        _monthView.DeadlineEditRequested += ddl => _editor.ShowDeadlineEditor(ddl);
        _monthView.DeadlineDeleteRequested = DeleteDeadlineAsync;
        _monthView.AllDayEditRequested += _editor.ShowAllDayItem;
        _monthView.AllDayDeleteRequested = DeleteAllDayItemAsync;

        _agendaView.AllDayEditRequested += _editor.ShowAllDayItem;
        _agendaView.AllDayDeleteRequested = DeleteAllDayItemAsync;
        _agendaView.ItemEditRequested += item => _editor.ShowTimelineItem(item);
        _agendaView.ItemDeleteRequested = DeleteTimelineItemAsync;
        _agendaView.ExamEditRequested += exam => _editor.ShowExamEditor(exam);
        _agendaView.ExamDeleteRequested = DeleteExamAsync;
        _agendaView.DeadlineEditRequested += ddl => _editor.ShowDeadlineEditor(ddl);
        _agendaView.DeadlineDeleteRequested = DeleteDeadlineAsync;
        _agendaView.DeadlineToggled = OnDeadlineToggled;
        _agendaView.NewEventRequested += () => _editor.ShowPersonalEventEditor(null, _anchorDate);

        _suppressZoomEvent = true;
        ZoomSlider.Minimum = TimelineLayoutCalculator.MinPixelsPerHour;
        ZoomSlider.Maximum = TimelineLayoutCalculator.MaxPixelsPerHour;
        ZoomSlider.Value = ctx.Preferences.TimelinePixelsPerHour;
        _suppressZoomEvent = false;

        _zoomRenderTimer.Tick += (_, _) =>
        {
            _zoomRenderTimer.Stop();
            _timelineView.PixelsPerHour = _pendingPixelsPerHour;
        };

        CalendarScrollViewer.ViewChanged += (_, _) => UpdateTimeRail();
        ViewHost.SizeChanged += (_, _) => ApplyPendingScroll();
        ApplyLocalization();
        UpdateCalendarViewportWidth();
        Unloaded += (_, _) =>
        {
            _loading?.Cancel();
            _zoomRenderTimer.Stop();
            _transitionStoryboard?.Stop();
            _dateFlyout?.Hide();
            _focusAgendaSearch = false;
        };
        _isReady = true;
    }

    public void SetActions(FrameworkElement actions)
    {
        if (actions.Parent is Panel oldParent && !ReferenceEquals(oldParent, ActionsHost))
            oldParent.Children.Remove(actions);
        if (!ActionsHost.Children.Contains(actions))
            ActionsHost.Children.Add(actions);
    }

    public void SetMinimalNavPadding(bool isMinimal)
    {
        TitleStack.Margin = isMinimal ? new Thickness(40, 0, 0, 0) : new Thickness(0);
    }

    private void OnCalendarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width == e.PreviousSize.Width) return;
        // Use the outer width so changing the content padding cannot toggle a breakpoint.
        var width = e.NewSize.Width;
        var compact = width < 920;
        var narrow = width < 548;
        var stacked = width < 344;
        var tiny = width < 320;
        RootGrid.Padding = narrow ? new Thickness(12, 10, 12, 12) : new Thickness(20, 16, 20, 16);
        RootGrid.RowSpacing = narrow ? 8 : 12;
        ToolbarGrid.ColumnSpacing = narrow ? 4 : 8;
        // The title absorbs changes in date, term and item count. Navigation stays at the right edge.
        DateTitle.FontSize = narrow ? 19 : 24;
        Grid.SetColumnSpan(TitleStack, stacked ? 4 : compact ? 2 : 1);

        Grid.SetRow(ActionsHost, stacked ? 1 : 0);
        Grid.SetColumn(ActionsHost, stacked ? 0 : compact ? 2 : 1);
        Grid.SetColumnSpan(ActionsHost, stacked ? 4 : compact ? 2 : 1);
        ActionsHost.Margin = new Thickness(0, stacked ? 4 : 0, 0, 0);
        ActionsHost.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        Grid.SetRow(NavRow, stacked ? 2 : compact ? 1 : 0);
        Grid.SetColumn(NavRow, tiny ? 0 : compact ? 2 : 3);
        Grid.SetColumnSpan(NavRow, tiny ? 4 : compact ? 2 : 1);
        NavRow.Margin = new Thickness(0, compact ? 6 : 0, 0, 0);

        ModeSegmented.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        ModeSegmented.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetColumn(ModeSegmented, compact ? 0 : 2);
        Grid.SetRow(ModeSegmented, compact ? 1 : 0);
        Grid.SetColumnSpan(ModeSegmented, compact ? 2 : 1);
        ModeSegmented.Margin = new Thickness(0, compact ? 6 : 0, 0, 0);
        CompactMode.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        CompactMode.HorizontalAlignment = tiny ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Grid.SetColumn(CompactMode, tiny ? 2 : 0);
        Grid.SetRow(CompactMode, tiny ? 1 : stacked ? 2 : 1);
        CompactMode.Margin = new Thickness(0, tiny ? 4 : 6, 0, 0);
    }

    private void OnZoomValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_isReady || _suppressZoomEvent) return;
        _pendingPixelsPerHour = e.NewValue;
        _ctx.Preferences.TimelinePixelsPerHour = e.NewValue;
        _ctx.ScheduleSavePreferences();
        if (!_zoomRenderTimer.IsEnabled)
            _zoomRenderTimer.Start();
    }

    private async void OnPrevClick(object sender, RoutedEventArgs e) { StepAnchor(-1); await ReloadAsync(-1); }
    private async void OnNextClick(object sender, RoutedEventArgs e) { StepAnchor(1); await ReloadAsync(1); }
    private async void OnTodayClick(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var dir = today.CompareTo(_anchorDate);
        _anchorDate = today;
        await ReloadAsync(dir);
    }

    private void OnCompactModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isReady && CompactMode.SelectedIndex >= 0 && ModeSegmented.SelectedIndex != CompactMode.SelectedIndex)
            ModeSegmented.SelectedIndex = CompactMode.SelectedIndex;
    }

    private async void OnModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || ModeSegmented.SelectedIndex < 0) return;
        CompactMode.SelectedIndex = ModeSegmented.SelectedIndex;
        if ((int)_mode == ModeSegmented.SelectedIndex) return;
        var dir = ModeSegmented.SelectedIndex > (int)_mode ? 1 : -1;
        _mode = (CalendarViewMode)ModeSegmented.SelectedIndex;
        if (_mode != CalendarViewMode.Agenda) _focusAgendaSearch = false;
        await ReloadAsync(dir);
    }

    private void OnSearchInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_mode == CalendarViewMode.Agenda && Vm.HasContent)
        {
            _agendaView.FocusSearch();
            return;
        }
        _focusAgendaSearch = true;
        if (_mode != CalendarViewMode.Agenda)
            ModeSegmented.SelectedIndex = (int)CalendarViewMode.Agenda;
        else if (Vm.HasError)
            RetryButton.Focus(FocusState.Keyboard);
    }

    private void OnJumpInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ShowDatePicker();
    }

    private void OnJumpClick(object sender, RoutedEventArgs e) => ShowDatePicker();

    private void ShowDatePicker()
    {
        if (_dateFlyout is not null) return;
        var date = UiHelpers.DateOnlyToPicker(_anchorDate)!.Value;
        var picker = new CalendarView
        {
            FirstDayOfWeek = Windows.Globalization.DayOfWeek.Monday,
            Language = _ctx.I18n.EffectiveCulture
        };
        UiHelpers.SetAutomation(picker, "CalendarJumpPicker", _ctx.I18n.Get("Calendar.Jump"));
        if (date < picker.MinDate) picker.MinDate = date;
        if (date > picker.MaxDate) picker.MaxDate = date;
        picker.SelectedDates.Add(date);
        picker.SetDisplayDate(date);
        var flyout = new Flyout { Content = picker };
        _dateFlyout = flyout;
        flyout.Closed += (_, _) => _dateFlyout = null;
        picker.SelectedDatesChanged += async (_, e) =>
        {
            if (e.AddedDates.Count == 0 || _dateFlyout != flyout) return;
            var target = DateOnly.FromDateTime(e.AddedDates[0].Date);
            if (target == _anchorDate) return;
            flyout.Hide();
            var direction = target.CompareTo(_anchorDate);
            _anchorDate = target;
            await ReloadAsync(direction);
        };
        flyout.ShowAt(DateButton);
    }

    private async void OnPrevAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; StepAnchor(-1); await ReloadAsync(-1); }
    private async void OnNextAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; StepAnchor(1); await ReloadAsync(1); }
    private async void OnTodayAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var dir = today.CompareTo(_anchorDate);
        _anchorDate = today;
        await ReloadAsync(dir);
    }
    private void OnModeDayAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; ModeSegmented.SelectedIndex = 0; }
    private void OnModeWeekAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; ModeSegmented.SelectedIndex = 1; }
    private void OnModeMonthAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; ModeSegmented.SelectedIndex = 2; }
    private void OnModeAgendaAccelInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; ModeSegmented.SelectedIndex = 3; }

    private void SelectDay(EvaluatedDayDto day)
    {
        if (_mode != CalendarViewMode.Month || day.Date.Month == _anchorDate.Month)
        {
            _anchorDate = day.Date;
            UpdateHeading();
        }
        _editor.ShowDaySummary(day);
    }

    public void ApplyLocalization()
    {
        var lang = _ctx.I18n;
        Vm.TodayLabel = lang.Get("Common.Today");
        Vm.DayLabel = lang.Get("View.Day");
        Vm.WeekLabel = lang.Get("View.Week");
        Vm.MonthLabel = lang.Get("View.Month");
        Vm.AgendaLabel = lang.Get("View.Agenda");
        Vm.LoadingLabel = lang.Get("Common.Loading");
        Vm.RetryLabel = lang.Get("Common.Retry");
        Vm.ErrorLabel = lang.Get("Calendar.LoadFailed");
        ToolTipService.SetToolTip(DateButton, lang.Get("Calendar.Jump"));
        UiHelpers.Label(PrevButton, lang.Get("Calendar.Previous"));
        UiHelpers.Label(NextButton, lang.Get("Calendar.Next"));
        UiHelpers.Label(CompactMode, lang.Get("Calendar.ViewMode"));
        UiHelpers.Label(ZoomSlider, lang.Get("Calendar.Zoom"));
        UiHelpers.Label(ZoomButton, lang.Get("Calendar.Zoom"));
        ZoomHeading.Text = lang.Get("Common.Zoom");
        UpdateHeading();
        _agendaView.RebuildFilterBar();
        if (_mode == CalendarViewMode.Month) _monthView.Render();
        else if (_mode == CalendarViewMode.Agenda) _agendaView.Render();
        else _timelineView.Render();
    }

    private double CurrentModeMinWidth => _mode switch
    {
        CalendarViewMode.Week => 700,
        CalendarViewMode.Month => 680,
        _ => 0
    };

    private void OnCalendarScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateCalendarViewportWidth(e.NewSize.Width);

    private void UpdateCalendarViewportWidth(double availableWidth = -1)
    {
        var viewport = availableWidth > 0 ? availableWidth : CalendarScrollViewer.ActualWidth;
        if (viewport <= 0) return;
        var gutter = _mode == CalendarViewMode.Week ? TimelineSchedulePanel.TimeGutterWidth : 0;
        var weekday = RustWeekdayExtensions.FromDateOnly(_anchorDate).DaysSinceMonday();
        var (hostWidth, offset) = TimelineLayoutCalculator.FitSevenDays(viewport, CurrentModeMinWidth, gutter, weekday);
        var scroll = !double.IsNaN(hostWidth);
        var nextVisibility = scroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        var nextMode = scroll ? ScrollMode.Enabled : ScrollMode.Disabled;

        if (CalendarScrollViewer.HorizontalScrollBarVisibility != nextVisibility)
            CalendarScrollViewer.HorizontalScrollBarVisibility = nextVisibility;
        if (CalendarScrollViewer.HorizontalScrollMode != nextMode)
            CalendarScrollViewer.HorizontalScrollMode = nextMode;

        // Never recenter a manually scrolled week just because the cache was refreshed.
        if (_lastViewport == (_mode, _anchorDate, viewport)) return;
        _lastViewport = (_mode, _anchorDate, viewport);
        _pendingHorizontalOffset = offset;
        if (!ViewHost.Width.Equals(hostWidth)) ViewHost.Width = hostWidth;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyPendingScroll);
    }

    private void ApplyPendingScroll()
    {
        if (_pendingHorizontalOffset is not double offset || !CalendarScrollViewer.IsLoaded) return;
        if (offset > 0 && CalendarScrollViewer.ScrollableWidth + 1 < offset) return;
        _pendingHorizontalOffset = null;
        CalendarScrollViewer.ChangeView(offset, null, null, true);
        UpdateTimeRail();
    }

    private void UpdateTimeRail()
        => _timelineView.SetHorizontalOffset(_mode == CalendarViewMode.Week ? CalendarScrollViewer.HorizontalOffset : 0);

    private void StepAnchor(int direction)
    {
        _anchorDate = _mode switch
        {
            CalendarViewMode.Day => _anchorDate.AddDays(direction),
            CalendarViewMode.Week => _anchorDate.AddDays(direction * 7),
            CalendarViewMode.Month => _anchorDate.AddMonths(direction),
            _ => _anchorDate.AddDays(direction * 31)
        };
    }

    private (DateOnly Start, DateOnly End) Period()
    {
        var monday = RustWeekdayExtensions.StartOfWeekMonday(_anchorDate);
        var first = new DateOnly(_anchorDate.Year, _anchorDate.Month, 1);
        var gridStart = RustWeekdayExtensions.StartOfWeekMonday(first);
        return _mode switch
        {
            CalendarViewMode.Day => (_anchorDate, _anchorDate),
            CalendarViewMode.Week => (monday, monday.AddDays(6)),
            CalendarViewMode.Month => (gridStart, gridStart.AddDays(41)),
            _ => (_anchorDate, _anchorDate.AddDays(30))
        };
    }

    private void UpdateHeading()
    {
        var (start, end) = Period();
        var lang = _ctx.I18n;
        var culture = CultureInfo.GetCultureInfo(lang.EffectiveCulture);
        var day = _mode == CalendarViewMode.Day;
        Vm.RangeTitle = day
            ? $"{_anchorDate.ToString(lang.IsChinese ? "M月d日" : "MMM d", culture)}  {culture.DateTimeFormat.GetAbbreviatedDayName(_anchorDate.DayOfWeek)}"
            : _anchorDate.ToString(lang.IsChinese ? "yyyy年M月" : "MMMM yyyy", culture);
        UiHelpers.SetAutomation(DateButton, name: $"{lang.FormatDate(_anchorDate)}, {lang.Get("Calendar.Jump")}");
        var format = lang.IsChinese ? "M月d日" : "MMM d";
        var range = _mode switch
        {
            CalendarViewMode.Day => lang.FormatDate(_anchorDate),
            CalendarViewMode.Month => Vm.HasContent ? lang.Format("Calendar.Items", _monthItemCount) : string.Empty,
            _ => $"{start.ToString(format, culture)} – {end.ToString(format, culture)}"
        };
        var term = _ctx.Semesters.FirstOrDefault(s => s.WeekIndexForDate(_anchorDate).HasValue);
        Vm.Subtitle = term is null || range.Length == 0 ? range : $"{range}   ·   {term.Name}   ·   {lang.Format("Badge.TeachingWeek", term.WeekIndexForDate(_anchorDate)!.Value)}";
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await ReloadAsync();

    public async Task ReloadAsync(int slideDirection = 0)
    {
        _loading?.Cancel();
        var (start, end) = Period();
        var requested = (_mode, start, end);
        Vm.BeginLoad(requested);
        if (_ctx.Api is not { } api)
        {
            Vm.FailLoad();
            UpdateHeading();
            _ctx.Notify(_ctx.I18n.Get("Notice.DaemonStopped"), true);
            return;
        }
        UpdateHeading();
        using var source = new CancellationTokenSource();
        _loading = source;
        try
        {
            var ghosts = _ctx.Preferences.ShowGhostItems;
            var days = await api.EvaluateRangeAsync(start, end, includeGhosts: ghosts, ghostsInLanes: ghosts,
                canvasTzid: _ctx.CanvasTimeZoneId, ct: source.Token);
            if (source.IsCancellationRequested) return;
            if (api != _ctx.Api)
            {
                Vm.FailLoad();
                UpdateHeading();
                return;
            }
            UpdateCalendarViewportWidth();
            if (_mode == CalendarViewMode.Month)
            {
                _monthView.SetMonth(_anchorDate, days);
                _monthItemCount = days.Where(d => d.Date.Month == _anchorDate.Month)
                    .Sum(d => d.TimelineItems.Count(it => !it.IsGhost) + d.AllDayItems.Count + d.Deadlines.Count);
            }
            else if (_mode == CalendarViewMode.Agenda) _agendaView.SetDays(days);
            else _timelineView.SetDays(days);

            UserControl view = _mode switch
            {
                CalendarViewMode.Month => _monthView,
                CalendarViewMode.Agenda => _agendaView,
                _ => _timelineView
            };
            if (!ViewHost.Children.Contains(view))
            {
                ViewHost.Children.Clear();
                ViewHost.Children.Add(view);
            }
            Vm.ShowPeriod(requested);
            UpdateHeading();
            if (_focusAgendaSearch && _mode == CalendarViewMode.Agenda)
            {
                _focusAgendaSearch = false;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_agendaView.IsLoaded && Vm.HasContent && _mode == CalendarViewMode.Agenda)
                        _agendaView.FocusSearch();
                });
            }
            if (slideDirection != 0 && _uiSettings.AnimationsEnabled)
                PlaySlideTransition(slideDirection);
        }
        catch (Exception) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (api == _ctx.Api) _ctx.Notify(ex.Message, true);
            Vm.FailLoad();
            UpdateHeading();
        }
        finally
        {
            if (_loading == source)
            {
                _loading = null;
                Vm.IsLoading = false;
            }
        }
    }

    private void PlaySlideTransition(int direction)
    {
        _transitionStoryboard?.Stop();
        ViewSlideTransform.X = 0;
        ViewHost.Opacity = 1;

        var slide = new DoubleAnimation
        {
            From = direction > 0 ? 56.0 : -56.0,
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, ViewSlideTransform);
        Storyboard.SetTargetProperty(slide, "X");

        var fade = new DoubleAnimation
        {
            From = 0.35,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, ViewHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(slide);
        sb.Children.Add(fade);
        _transitionStoryboard = sb;
        sb.Begin();
    }

    private async Task<bool> OnDeadlineToggled(CanvasDeadlineDto ddl, bool isCompleted)
    {
        if (_ctx.Api is null) return false;
        try
        {
            await _ctx.Api.SetCanvasCompletedAsync(ddl.Id, isCompleted);
            ddl.IsCompleted = isCompleted;
            await _ctx.RefreshCacheAsync();
            return true;
        }
        catch (Exception ex)
        {
            _ctx.Notify(ex.Message, true);
            return false;
        }
    }

    private async Task ConfirmAndDeleteAsync(string title, bool isSeries, Func<Task> deleteAction)
    {
        if (_ctx.Api is null) return;
        var message = isSeries ? $"{title}\n{_ctx.I18n.Get("Common.DeleteHint")}" : title;
        try
        {
            if (!await UiHelpers.ConfirmAsync(this, _ctx.I18n.Get("Common.DeleteTitle"), message, _ctx.I18n.Get("Common.Delete"), _ctx.I18n))
                return;
            await deleteAction();
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex)
        {
            _ctx.Notify(ex.Message, true);
        }
    }

    private Task DeleteTimelineItemAsync(EvaluatedTimelineItemDto item)
    {
        if (_ctx.Api is null) return Task.CompletedTask;
        return item.Kind switch
        {
            TimelineItemKind.Course => ConfirmAndDeleteAsync(item.Title, true, () => _ctx.Api.DeleteCourseAsync(item.EntityId)),
            TimelineItemKind.Exam => ConfirmAndDeleteAsync(item.Title, false, () => _ctx.Api.DeleteExamAsync(item.EntityId)),
            TimelineItemKind.Activity => ConfirmAndDeleteAsync(
                item.Title,
                _ctx.Activities.FirstOrDefault(a => a.Id == item.EntityId)?.Recurrence != null,
                () => _ctx.Api.DeleteActivityAsync(item.EntityId)),
            TimelineItemKind.PersonalEvent => ConfirmAndDeleteAsync(
                item.Title,
                _ctx.PersonalEvents.FirstOrDefault(p => p.Id == item.EntityId)?.Recurrence != null,
                () => _ctx.Api.DeletePersonalEventAsync(item.EntityId)),
            _ => Task.CompletedTask
        };
    }

    private Task DeleteAllDayItemAsync(EvaluatedAllDayItemDto item)
    {
        if (_ctx.Api is null) return Task.CompletedTask;
        return item.Kind switch
        {
            TimelineItemKind.Activity => ConfirmAndDeleteAsync(
                item.Title,
                _ctx.Activities.FirstOrDefault(a => a.Id == item.EntityId)?.Recurrence != null,
                () => _ctx.Api.DeleteActivityAsync(item.EntityId)),
            TimelineItemKind.PersonalEvent => ConfirmAndDeleteAsync(
                item.Title,
                _ctx.PersonalEvents.FirstOrDefault(p => p.Id == item.EntityId)?.Recurrence != null,
                () => _ctx.Api.DeletePersonalEventAsync(item.EntityId)),
            _ => Task.CompletedTask
        };
    }

    private Task DeleteExamAsync(ExamDto exam)
        => _ctx.Api is null ? Task.CompletedTask : ConfirmAndDeleteAsync(exam.Title, false, () => _ctx.Api.DeleteExamAsync(exam.Id));

    private Task DeleteDeadlineAsync(CanvasDeadlineDto ddl)
        => _ctx.Api is null ? Task.CompletedTask : ConfirmAndDeleteAsync(ddl.Title, false, () => _ctx.Api.DeleteCanvasDeadlineAsync(ddl.Id));
}
