using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Scheduler.App.Helpers;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace Scheduler.App.Controls;

public sealed class TimelineViewControl : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly Grid _root = new();
    private readonly Grid _headerRow = new();
    private readonly Border _overflowBanner = new();
    private readonly TextBlock _overflowText = new();
    private readonly ScrollViewer _scrollViewer = new();
    private readonly TimelineSchedulePanel _panel = new();
    private readonly TranslateTransform _timeOffset = new();
    private readonly TranslateTransform _clockOffset = new();
    private readonly TranslateTransform _allDayOffset = new();

    // Only the date columns pan. The hour labels still scroll vertically with their grid lines.
    public void SetHorizontalOffset(double offset)
        => _timeOffset.X = _clockOffset.X = _allDayOffset.X = Math.Max(0, offset);
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };

    private readonly List<Rectangle> _halfHours = [];
    private readonly List<(Grid Host, EvaluatedTimelineItemDto Item)> _cards = [];
    private readonly List<DayColumn> _columns = [];
    private sealed record DayColumn(
        IReadOnlyList<EvaluatedTimelineItemDto> Items,
        IReadOnlyList<TimedDeadlineGroup> Deadlines,
        List<FrameworkElement> Cards);
    private double? _pendingOffset;
    private DateOnly _renderDate;
    private List<EvaluatedDayDto> _days = [];
    private string? _renderedTheme;
    private double _pixelsPerHour = TimelineLayoutCalculator.DefaultPixelsPerHour;

    public event Action<EntityKind, Guid>? BannerEditRequested;
    public event Action<EvaluatedAllDayItemDto>? AllDayEditRequested;
    public Func<EvaluatedAllDayItemDto, Task>? AllDayDeleteRequested { get; set; }
    public event Action<EvaluatedTimelineItemDto>? ItemEditRequested;
    public Func<EvaluatedTimelineItemDto, Task>? ItemDeleteRequested { get; set; }
    public event Action<CanvasDeadlineDto>? DeadlineEditRequested;
    public Func<CanvasDeadlineDto, Task>? DeadlineDeleteRequested { get; set; }
    public Func<CanvasDeadlineDto, bool, Task<bool>>? DeadlineToggled { get; set; }
    public event Action<EvaluatedDayDto>? DayHeaderClicked;
    public event Action<double>? ZoomChanged;

    public double PixelsPerHour
    {
        get => _pixelsPerHour;
        set => ApplyZoom(value, _scrollViewer.ViewportHeight / 2);
    }

    private void ApplyZoom(double value, double anchorY)
    {
        var next = TimelineLayoutCalculator.ClampZoom(value);
        if (Math.Abs(next - _pixelsPerHour) < 0.05) return;
        var previous = _pixelsPerHour;
        _pixelsPerHour = next;
        if (_days.Count == 0) return;

        _pendingOffset = TimelineLayoutCalculator.ZoomOffset(
            _pendingOffset ?? _scrollViewer.VerticalOffset, anchorY, previous, next);
        var oldWindow = _panel.WindowSpec;
        _panel.WindowSpec = oldWindow with { PixelsPerHour = next };
        UpdateLanes();
        if ((previous >= 60) != (next >= 60))
            foreach (var line in _halfHours)
                line.Visibility = next >= 60 ? Visibility.Visible : Visibility.Collapsed;

        // Preserve buttons, focus and context menus. Only text crossing a density threshold changes.
        foreach (var (host, item) in _cards)
        {
            var layout = GetCardLayout(item, _panel.WindowSpec);
            if (layout != GetCardLayout(item, oldWindow))
                host.Children[1] = BuildCardContent(item, _renderDate, layout);
        }
        _panel.InvalidateMeasure();
        UpdateClock();
    }

    private static (bool Compact, int TitleLines, int DetailLines) GetCardLayout(EvaluatedTimelineItemDto item, TimelineWindow window)
    {
        var height = TimelineLayoutCalculator.ComputeCardRect(item.StartTime, item.EndTime, 0, 1, 0, 100, window).Height;
        return TimelineLayoutCalculator.CardLayout(height, item.Kind == TimelineItemKind.Exam || item.IsMovedIn || item.GhostReason is not null);
    }

    public TimelineViewControl(AppWindowContext ctx)
    {
        _ctx = ctx;

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _overflowBanner.Padding = new Thickness(12, 4, 12, 4);
        _overflowBanner.CornerRadius = UiHelpers.ControlRadius;
        _overflowBanner.Margin = new Thickness(0, 0, 0, 4);
        _overflowBanner.Visibility = Visibility.Collapsed;
        _overflowText.Style = UiHelpers.AppStyle("CaptionTextBlockStyle");
        _overflowBanner.Child = _overflowText;
        Grid.SetRow(_overflowBanner, 0);
        _root.Children.Add(_overflowBanner);

        Grid.SetRow(_headerRow, 1);
        _headerRow.Margin = new Thickness(0, 4, 0, 0);
        _panel.SizeChanged += (_, e) =>
        {
            if (_pendingOffset is { } offset)
            {
                _pendingOffset = null;
                _scrollViewer.ChangeView(null, offset, null, true);
            }
            SyncHeaderColumnWidths(e.NewSize.Width);
        };
        _root.Children.Add(_headerRow);

        _scrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _scrollViewer.HorizontalScrollMode = ScrollMode.Disabled;
        _scrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _scrollViewer.Content = _panel;
        _panel.PointerWheelChanged += OnScrollPointerWheelChanged;
        Grid.SetRow(_scrollViewer, 2);
        _root.Children.Add(_scrollViewer);

        _panel.Background = new SolidColorBrush(Colors.Transparent);
        _panel.TimeRail.RenderTransform = _timeOffset;
        UiHelpers.SetAutomation(_panel.TimeRail, "TimelineHours");
        _clock.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) => { UpdateClock(); _clock.Start(); };
        Unloaded += (_, _) => _clock.Stop();
        // A cached view can be filled while detached from a window using another theme.
        Loaded += (_, _) =>
        {
            if (_renderedTheme != UiHelpers.GetThemeDictionaryKey(ActualTheme)) Render();
        };
        ActualThemeChanged += (_, _) => { if (IsLoaded) Render(); };
        Content = _root;
    }

    private async Task ToggleDeadlineAsync(CheckBox box, CanvasDeadlineDto item)
    {
        box.IsEnabled = false;
        try
        {
            if (DeadlineToggled is null || !await DeadlineToggled(item, box.IsChecked == true))
                box.IsChecked = item.IsCompleted;
        }
        finally { box.IsEnabled = true; }
    }

    private void UpdateClock()
    {
        if (_days.Count == 0) return;
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        if (_renderDate != today) { Render(); return; }
        var y = TimelineLayoutCalculator.ComputeCurrentTimeY(TimeOnly.FromDateTime(now), _panel.WindowSpec);
        var column = _days.FindIndex(d => d.Date == today);
        var visible = y.HasValue && column >= 0;
        if (_panel.ShowNowLine == visible && (!visible || (_panel.NowColumnIndex == column && _panel.CurrentTimeY == y))) return;
        _panel.NowColumnIndex = column;
        _panel.ShowNowLine = visible;
        _panel.CurrentTimeY = y ?? 0;
        _panel.InvalidateArrange();
    }

    public void SetDays(List<EvaluatedDayDto> days)
    {
        _days = days;
        Render();
    }

    public void Render()
    {
        _renderedTheme = UiHelpers.GetThemeDictionaryKey(ActualTheme);
        _headerRow.Children.Clear();
        _headerRow.ColumnDefinitions.Clear();
        _headerRow.RowDefinitions.Clear();
        _panel.Children.Clear();
        _panel.TimeRail.Children.Clear();
        _cards.Clear();
        _columns.Clear();
        _halfHours.Clear();
        _pendingOffset = null;
        _overflowBanner.Visibility = Visibility.Collapsed;

        if (_days.Count == 0) return;

        var canvasTz = UiHelpers.GetCanvasTimeZone(_ctx);
        var window = TimelineLayoutCalculator.ComputeVisibleWindow(
            _days,
            _ctx.Preferences.ActiveStartHour,
            _ctx.Preferences.ActiveEndHour,
            _pixelsPerHour,
            canvasTz);
        _panel.WindowSpec = window;
        _panel.DayColumnCount = _days.Count;

        _overflowBanner.Background = UiHelpers.Theme("WarningBannerBackgroundBrush", this);
        if (window.HasEarlyOverflow || window.HasLateOverflow)
        {
            var parts = new List<string>();
            if (window.HasEarlyOverflow) parts.Add($"{_ctx.I18n.Get("Badge.EarlyOverflow")} ({window.VisibleStartHour:00}:00)");
            if (window.HasLateOverflow) parts.Add($"{_ctx.I18n.Get("Badge.LateOverflow")} ({window.VisibleEndHour:00}:00)");
            _overflowText.Text = string.Join(" · ", parts);
            _overflowBanner.Visibility = Visibility.Visible;
        }
        else
        {
            _overflowBanner.Visibility = Visibility.Collapsed;
        }

        _headerRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TimelineSchedulePanel.TimeGutterWidth) });
        var today = DateOnly.FromDateTime(DateTime.Today);
        _renderDate = today;

        var clockIcon = new FontIcon
        {
            Glyph = "\uE823",
            FontSize = 15,
            Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var paper = UiHelpers.Theme("CalendarPanelBrush", this);
        var clockFrame = new Border { Child = clockIcon, Background = paper, RenderTransform = _clockOffset };
        Canvas.SetZIndex(clockFrame, 2);
        _headerRow.Children.Add(clockFrame);

        var dividerBrush = UiHelpers.Theme("ScheduleDividerBrush", this);
        var allDayFrame = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 1),
            BorderBrush = dividerBrush,
            IsHitTestVisible = false
        };
        Grid.SetRow(allDayFrame, 1);
        Grid.SetColumn(allDayFrame, 0);
        Grid.SetColumnSpan(allDayFrame, _days.Count + 1);
        var hasAllDay = _days.Any(d => d.AllDayItems.Count != 0 || d.Banners.Count != 0 || d.Deadlines.Any(t => t.IsAllDay));
        if (hasAllDay) _headerRow.Children.Add(allDayFrame);

        var allDayGutter = new TextBlock
        {
            Text = _ctx.I18n.Get("Common.AllDay"),
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
            Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 6, 8, 6),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (hasAllDay)
        {
            var caption = new Border
            {
                Child = allDayGutter, Background = paper, RenderTransform = _allDayOffset,
                BorderBrush = dividerBrush, BorderThickness = new Thickness(0, 1, 0, 1)
            };
            Grid.SetRow(caption, 1);
            Canvas.SetZIndex(caption, 2);
            _headerRow.Children.Add(caption);
        }

        _panel.ShowNowLine = false;
        _panel.NowColumnIndex = -1;

        for (var col = 0; col < _days.Count; col++)
        {
            var day = _days[col];
            _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var isToday = day.Date == today;
            var weekend = day.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var tintBrush = isToday
                ? UiHelpers.Theme("CalendarTodayTintBrush", this)
                : weekend ? UiHelpers.Theme("CalendarWeekendTintBrush", this) : null;

            var layer = new Border
            {
                BorderThickness = new Thickness(1, 0, 0, 0),
                BorderBrush = dividerBrush,
                Background = tintBrush,
                IsHitTestVisible = false
            };
            layer.SetValue(TimelineSchedulePanel.IsDayLayerProperty, true);
            TimelineSchedulePanel.SetColumnIndex(layer, col);
            _panel.Children.Add(layer);

            var dateHeader = BuildDayDateHeader(day, isToday);
            Grid.SetRow(dateHeader, 0);
            Grid.SetColumn(dateHeader, col + 1);
            _headerRow.Children.Add(dateHeader);

            if (!hasAllDay) continue;
            var allDayCell = new Border
            {
                BorderThickness = new Thickness(1, 0, 0, 0),
                BorderBrush = dividerBrush,
                Background = tintBrush,
                MinHeight = 30,
                Padding = new Thickness(4, 4, 4, 4),
                Child = BuildAllDayCell(day)
            };
            Grid.SetRow(allDayCell, 1);
            Grid.SetColumn(allDayCell, col + 1);
            _headerRow.Children.Add(allDayCell);
        }

        var lineBrush = dividerBrush;
        var labelBrush = UiHelpers.Theme("ScheduleSecondaryBrush", this);
        for (var h = window.VisibleStartHour; h <= window.VisibleEndHour; h++)
        {
            var offset = h - window.VisibleStartHour;
            var line = new Rectangle { Height = 1, Fill = lineBrush, Opacity = 0.95, IsHitTestVisible = false };
            TimelineSchedulePanel.SetIsGridLayer(line, true);
            TimelineSchedulePanel.SetDragTop(line, offset);
            _panel.Children.Add(line);

            if (h < window.VisibleEndHour)
            {
                var half = new Rectangle
                {
                    Fill = lineBrush, Height = 1, Opacity = 0.4, IsHitTestVisible = false,
                    Visibility = window.PixelsPerHour >= 60 ? Visibility.Visible : Visibility.Collapsed
                };
                TimelineSchedulePanel.SetIsGridLayer(half, true);
                TimelineSchedulePanel.SetDragTop(half, offset + 0.5);
                _halfHours.Add(half);
                _panel.Children.Add(half);
                var tb = new TextBlock
                {
                    Text = $"{h:00}:00",
                    Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                    Foreground = labelBrush,
                    Width = TimelineSchedulePanel.TimeGutterWidth - 6,
                    TextAlignment = TextAlignment.Right,
                    IsHitTestVisible = false
                };
                _panel.TimeRail.Children.Add(tb);
            }
        }

        for (var col = 0; col < _days.Count; col++)
        {
            var day = _days[col];
            var deadlineGroups = TimelineLayoutCalculator.GroupTimedDeadlines(day.Deadlines, canvasTz);
            var column = new DayColumn(day.TimelineItems, deadlineGroups, []);
            _columns.Add(column);

            for (var i = 0; i < day.TimelineItems.Count; i++)
            {
                var item = day.TimelineItems[i];
                var card = BuildTimelineCard(item, today);
                TimelineSchedulePanel.SetColumnIndex(card, col);
                TimelineSchedulePanel.SetStartTime(card, item.StartTime);
                TimelineSchedulePanel.SetEndTime(card, item.EndTime);
                column.Cards.Add(card);
                _panel.Children.Add(card);
            }

            for (var g = 0; g < deadlineGroups.Count; g++)
            {
                var group = deadlineGroups[g];
                FrameworkElement card = group.Deadlines.Count == 1
                    ? BuildTimedDeadlineCard(group)
                    : BuildTimedDeadlineGroupCard(day.Date, group);
                TimelineSchedulePanel.SetIsDeadlineCard(card, true);
                TimelineSchedulePanel.SetColumnIndex(card, col);
                TimelineSchedulePanel.SetStartTime(card, group.SlotStartTime);
                TimelineSchedulePanel.SetEndTime(card, group.SlotEndTime);
                column.Cards.Add(card);
                _panel.Children.Add(card);
            }
        }

        UpdateLanes();
        var nowLine = BuildNowLine();
        TimelineSchedulePanel.SetIsNowLine(nowLine, true);
        _panel.Children.Add(nowLine);
        _panel.TimeRail.Background = paper;
        _panel.Children.Add(_panel.TimeRail);
        UpdateClock();
        SyncHeaderColumnWidths(_panel.ActualWidth);

        _panel.InvalidateMeasure();
        _panel.InvalidateArrange();
    }

    private void UpdateLanes()
    {
        foreach (var column in _columns)
        {
            var (items, deadlines) = TimelineLayoutCalculator.AssignDayLanes(
                column.Items, column.Deadlines, _panel.WindowSpec);
            for (var i = 0; i < column.Cards.Count; i++)
            {
                var card = column.Cards[i];
                var (lane, count) = i < items.Count ? items[i] : deadlines[i - items.Count];
                if (TimelineSchedulePanel.GetLaneIndex(card) != lane)
                    TimelineSchedulePanel.SetLaneIndex(card, lane);
                if (TimelineSchedulePanel.GetTotalLanes(card) != count)
                    TimelineSchedulePanel.SetTotalLanes(card, count);
            }
        }
    }

    private void SyncHeaderColumnWidths(double panelWidth)
    {
        if (_days.Count == 0 || _headerRow.ColumnDefinitions.Count != _days.Count + 1)
            return;

        if (double.IsFinite(panelWidth) && panelWidth > 0)
        {
            var colWidth = TimelineLayoutCalculator.ComputeDayColumnWidth(panelWidth, _days.Count, TimelineSchedulePanel.TimeGutterWidth);
            for (var col = 0; col < _days.Count; col++)
                _headerRow.ColumnDefinitions[col + 1].Width = new GridLength(colWidth, GridUnitType.Pixel);
            _headerRow.HorizontalAlignment = HorizontalAlignment.Left;
            _headerRow.Width = TimelineSchedulePanel.TimeGutterWidth + _days.Count * colWidth;
            _headerRow.Margin = new Thickness(0, 4, 0, 0);
            return;
        }

        for (var col = 0; col < _days.Count; col++)
            _headerRow.ColumnDefinitions[col + 1].Width = new GridLength(1, GridUnitType.Star);
        _headerRow.HorizontalAlignment = HorizontalAlignment.Stretch;
        _headerRow.Width = double.NaN;
        _headerRow.Margin = new Thickness(0, 4, 0, 0);
    }

    private Button BuildDayDateHeader(EvaluatedDayDto day, bool isToday)
    {
        var subtleStyle = UiHelpers.AppStyle("SubtleButtonStyle");
        var titleBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0,
            Margin = new Thickness(4, 0, 4, 4),
            Style = subtleStyle,
            Padding = new Thickness(4),
            CornerRadius = UiHelpers.OverlayRadius
        };
        titleBtn.Click += (_, _) => DayHeaderClicked?.Invoke(day);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        var wdLabel = UiHelpers.CreateSecondaryText(_ctx.I18n.CurrentCultureInfo.DateTimeFormat.GetAbbreviatedDayName(day.Date.DayOfWeek), caption: true, this);
        wdLabel.FontWeight = FontWeights.Normal;
        wdLabel.Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this);
        wdLabel.VerticalAlignment = VerticalAlignment.Center;
        wdLabel.HorizontalAlignment = HorizontalAlignment.Center;
        titleRow.Children.Add(wdLabel);
        var dateNum = UiHelpers.DateNumber(day.Date, isToday, 30, this);
        dateNum.HorizontalAlignment = HorizontalAlignment.Center;
        titleRow.Children.Add(dateNum);
        titleBtn.Content = titleRow;
        var week = _ctx.Semesters.Select(s => s.WeekIndexForDate(day.Date)).FirstOrDefault(w => w.HasValue);
        UiHelpers.SetAutomation(titleBtn, $"DayHeader_{day.Date.DayNumber}");
        UiHelpers.Label(titleBtn, _ctx.I18n.FormatDate(day.Date) + (week.HasValue ? " · " + _ctx.I18n.Format("Badge.TeachingWeek", week.Value) : string.Empty));
        return titleBtn;
    }

    private StackPanel BuildAllDayCell(EvaluatedDayDto day)
    {
        var stack = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var subtleStyle = UiHelpers.AppStyle("SubtleButtonStyle");
        var allDayDeadlines = day.Deadlines.Where(d => d.IsAllDay).OrderBy(d => d.IsCompleted).ToList();

        const int limit = 3;
        foreach (var banner in day.Banners.Take(limit))
            stack.Children.Add(CalendarDetails.BannerButton(this, _ctx, banner, BannerEditRequested));

        foreach (var ad in day.AllDayItems.Take(Math.Max(0, limit - day.Banners.Count)))
        {
            var chip = new Button
            {
                Background = UiHelpers.Theme("NeutralLogBackgroundBrush", this),
                BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                BorderThickness = new Thickness(1),
                CornerRadius = UiHelpers.ControlRadius,
                Padding = new Thickness(4, 2, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinWidth = 0,
                MinHeight = 24,
                Content = new TextBlock { Text = ad.Title, Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            CalendarDetails.SetAccessibilityLabel(chip, _ctx, ad);
            chip.Click += (_, _) => CalendarDetails.ShowFlyout(chip, _ctx, ad);
            CalendarDetails.AttachContextMenu(chip, _ctx, () => AllDayEditRequested?.Invoke(ad), () => AllDayDeleteRequested?.Invoke(ad) ?? Task.CompletedTask);
            stack.Children.Add(chip);
        }

        foreach (var ddl in allDayDeadlines.Take(Math.Max(0, limit - day.Banners.Count - day.AllDayItems.Count)))
        {
            var row = BuildDeadlineChipBorder(ddl, ddl.Title, showLeftAccent: false);
            stack.Children.Add(row);
        }

        var more = day.Banners.Count + day.AllDayItems.Count + allDayDeadlines.Count - limit;
        if (more > 0)
        {
            var btn = new Button { Content = $"+{more}", Padding = new Thickness(8, 2, 8, 2), MinWidth = 0, MinHeight = 24, HorizontalAlignment = HorizontalAlignment.Left };
            UiHelpers.SetAutomation(btn, $"DayMore_{day.Date.DayNumber}", _ctx.I18n.Format("Calendar.More", more), alsoToolTip: true);
            btn.Click += (_, _) => DayHeaderClicked?.Invoke(day);
            stack.Children.Add(btn);
        }
        return stack;
    }

    private Border BuildDeadlineChipBorder(CanvasDeadlineDto ddl, string label, bool showLeftAccent,
        string? automationPrefix = null, TimedDeadlineGroup? timedGroup = null)
    {
        var subtleStyle = UiHelpers.AppStyle("SubtleButtonStyle");
        var row = new Border
        {
            Background = UiHelpers.Theme(ddl.IsCompleted ? "CompletedDeadlineBrush" : "DeadlineBackgroundBrush", this),
            CornerRadius = UiHelpers.ControlRadius,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(4, 2, 4, 2),
            BorderBrush = showLeftAccent
                ? UiHelpers.Theme(ddl.IsCompleted ? "CardStrokeColorDefaultBrush" : "DeadlineBadgeBrush", this)
                : null,
            BorderThickness = showLeftAccent ? new Thickness(3, 0, 0, 0) : new Thickness(0)
        };
        var inner = new Grid { ColumnSpacing = 4 };
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cb = new CheckBox
        {
            IsChecked = ddl.IsCompleted,
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var prefix = automationPrefix ?? "TimelineToggle_";
        UiHelpers.SetAutomation(cb, $"{prefix}{ddl.Id:N}", _ctx.I18n.Format("Canvas.ToggleDeadlineAria", ddl.Title));
        cb.Click += async (_, _) => await ToggleDeadlineAsync(cb, ddl);

        var textBtn = new Button
        {
            Style = subtleStyle,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(2, 0, 2, 0),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new TextBlock
            {
                Text = label,
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiHelpers.Theme(ddl.IsCompleted ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
                TextDecorations = ddl.IsCompleted ? TextDecorations.Strikethrough : TextDecorations.None
            }
        };
        if (timedGroup is not null)
        {
            row.SizeChanged += (_, e) =>
            {
                var narrow = e.NewSize.Width < 84;
                cb.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
                inner.ColumnSpacing = narrow ? 0 : 4;
                row.Padding = narrow ? new Thickness(0) : new Thickness(4, 2, 4, 2);
                ((TextBlock)textBtn.Content).Text = e.NewSize.Width < 124 ? ddl.Title : label;
            };
        }
        textBtn.Click += (_, _) =>
        {
            if (timedGroup is not null && cb.Visibility == Visibility.Collapsed)
                ShowDeadlineGroupFlyout(textBtn, timedGroup);
            else CalendarDetails.ShowFlyout(row, _ctx, ddl);
        };
        Grid.SetColumn(textBtn, 1);
        inner.Children.Add(cb);
        inner.Children.Add(textBtn);
        row.Child = inner;
        CalendarDetails.SetAccessibilityLabel(textBtn, _ctx, ddl);
        ToolTipService.SetToolTip(textBtn, AutomationProperties.GetName(textBtn));
        CalendarDetails.AttachContextMenu(row, _ctx, () => DeadlineEditRequested?.Invoke(ddl), () => DeadlineDeleteRequested?.Invoke(ddl) ?? Task.CompletedTask);
        return row;
    }

    private Border BuildTimedDeadlineCard(TimedDeadlineGroup group)
    {
        var ddl = group.Deadlines[0];
        return BuildDeadlineChipBorder(ddl, $"{_ctx.I18n.FormatTime(group.DueTime)}  {ddl.Title}",
            showLeftAccent: true, automationPrefix: "TimelineTimedToggle_", timedGroup: group);
    }

    private Button BuildTimedDeadlineGroupCard(DateOnly date, TimedDeadlineGroup group)
    {
        var allDone = group.Deadlines.All(d => d.IsCompleted);
        var timeLabel = _ctx.I18n.FormatTime(group.DueTime);
        var label = _ctx.I18n.Format("Calendar.DeadlineGroup", timeLabel, group.Deadlines.Count);

        var inner = new Grid { ColumnSpacing = 4, Padding = new Thickness(6, 2, 6, 2) };
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            Glyph = allDone ? "\uE73E" : "\uE762",
            FontSize = 12,
            Foreground = UiHelpers.Theme(allDone ? "TextFillColorSecondaryBrush" : "DeadlineBadgeBrush", this),
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new TextBlock
        {
            Text = label,
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiHelpers.Theme(allDone ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
            TextDecorations = allDone ? TextDecorations.Strikethrough : TextDecorations.None
        };
        Grid.SetColumn(text, 1);
        inner.Children.Add(icon);
        inner.Children.Add(text);

        var border = new Border
        {
            Background = UiHelpers.Theme(allDone ? "CompletedDeadlineBrush" : "DeadlineBackgroundBrush", this),
            BorderBrush = UiHelpers.Theme(allDone ? "CardStrokeColorDefaultBrush" : "DeadlineBadgeBrush", this),
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = UiHelpers.ControlRadius,
            Child = inner
        };

        var button = new Button
        {
            Content = border,
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var summary = string.Join("\n",
            new[] { _ctx.I18n.Format("Calendar.DeadlineGroupTitle", timeLabel, group.Deadlines.Count) }
                .Concat(group.Deadlines.Take(5).Select(d => $"• {d.Title}")));
        UiHelpers.SetAutomation(
            button,
            $"TimelineDeadlineGroup_{date.DayNumber}_{group.DueTime.Hour:00}{group.DueTime.Minute:00}",
            summary,
            alsoToolTip: true);
        button.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 84;
            inner.Padding = narrow ? new Thickness(2, 0, 2, 0) : new Thickness(6, 2, 6, 2);
            text.Text = narrow ? $"×{group.Deadlines.Count}" : label;
        };
        button.Click += (_, _) => ShowDeadlineGroupFlyout(button, group);
        return button;
    }

    private void ShowDeadlineGroupFlyout(Button anchor, TimedDeadlineGroup group)
    {
        if (anchor.XamlRoot is null) return;

        var flyout = new Flyout();
        var root = new StackPanel
        {
            MinWidth = 280,
            MaxWidth = 360,
            Spacing = 8
        };
        root.Children.Add(new TextBlock
        {
            Text = _ctx.I18n.Format("Calendar.DeadlineGroupTitle", _ctx.I18n.FormatTime(group.DueTime), group.Deadlines.Count),
            Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle"),
            FontWeight = FontWeights.SemiBold
        });

        var list = new StackPanel { Spacing = 4 };
        var subtleStyle = UiHelpers.AppStyle("SubtleButtonStyle");
        foreach (var ddl in group.Deadlines)
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var cb = new CheckBox
            {
                IsChecked = ddl.IsCompleted,
                MinWidth = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            UiHelpers.SetAutomation(cb, $"TimelineGroupToggle_{ddl.Id:N}", _ctx.I18n.Format("Canvas.ToggleDeadlineAria", ddl.Title));
            cb.Click += async (_, _) =>
            {
                await ToggleDeadlineAsync(cb, ddl);
                flyout.Hide();
            };

            var label = string.IsNullOrWhiteSpace(ddl.CourseTag)
                ? ddl.Title
                : $"{ddl.Title}  [{ddl.CourseTag}]";
            var textBtn = new Button
            {
                Style = subtleStyle,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(4, 2, 4, 2),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new TextBlock
                {
                    Text = label,
                    Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = UiHelpers.Theme(ddl.IsCompleted ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
                    TextDecorations = ddl.IsCompleted ? TextDecorations.Strikethrough : TextDecorations.None
                }
            };
            textBtn.Click += (_, _) =>
            {
                flyout.Hide();
                CalendarDetails.ShowFlyout(anchor, _ctx, ddl);
            };
            Grid.SetColumn(textBtn, 1);
            row.Children.Add(cb);
            row.Children.Add(textBtn);
            CalendarDetails.SetAccessibilityLabel(textBtn, _ctx, ddl);
            CalendarDetails.AttachContextMenu(row, _ctx, () =>
            {
                flyout.Hide();
                DeadlineEditRequested?.Invoke(ddl);
            }, async () =>
            {
                flyout.Hide();
                if (DeadlineDeleteRequested is not null)
                    await DeadlineDeleteRequested(ddl);
            });
            list.Children.Add(row);
        }

        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list
        });

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private Button BuildTimelineCard(EvaluatedTimelineItemDto item, DateOnly today)
    {
        var cardGrid = new Grid { CornerRadius = new CornerRadius(6) };

        var isExam = item.Kind == TimelineItemKind.Exam;
        var isCourse = item.Kind == TimelineItemKind.Course;

        var bg = UiHelpers.Theme(isExam ? "ExamTintBackgroundBrush" : "ScheduleEventBrush", this);

        if (item.IsGhost)
        {
            var dashed = new Rectangle
            {
                RadiusX = 6,
                RadiusY = 6,
                Stroke = UiHelpers.Theme("ScheduleMarkerBrush", this),
                StrokeThickness = 1,
                StrokeDashArray = [3, 4],
                Fill = UiHelpers.Theme("NeutralLogBackgroundBrush", this),
                IsHitTestVisible = false
            };
            cardGrid.Children.Add(dashed);
        }
        else
        {
            cardGrid.Children.Add(new Border
            {
                Background = bg,
                BorderBrush = UiHelpers.CalendarMarker(item, this),
                BorderThickness = UiHelpers.IsHighContrast ? new Thickness(3, 1, 1, 1) : new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(5),
                IsHitTestVisible = false
            });
        }

        _cards.Add((cardGrid, item));
        cardGrid.Children.Add(BuildCardContent(item, today, GetCardLayout(item, _panel.WindowSpec)));
        var button = new Button
        {
            Content = cardGrid,
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        CalendarDetails.SetAccessibilityLabel(button, _ctx, item);
        ToolTipService.SetToolTip(button, AutomationProperties.GetName(button));
        button.Click += (_, _) => CalendarDetails.ShowFlyout(button, _ctx, item, BannerEditRequested);
        CalendarDetails.AttachContextMenu(button, _ctx, () => ItemEditRequested?.Invoke(item),
            () => ItemDeleteRequested?.Invoke(item) ?? Task.CompletedTask, entireCourse: isCourse);
        return button;
    }

    private StackPanel BuildCardContent(EvaluatedTimelineItemDto item, DateOnly today,
        (bool Compact, int TitleLines, int DetailLines) layout)
    {
        var (compact, titleLines, detailLines) = layout;
        var isExam = item.Kind == TimelineItemKind.Exam;
        var content = new StackPanel
        {
            Padding = new Thickness(9, compact ? 0 : 4, 4, 0), Spacing = 1,
            VerticalAlignment = compact ? VerticalAlignment.Center : VerticalAlignment.Top
        };

        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (isExam)
        {
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Get("Badge.Exam")));
            var delta = item.Date.DayNumber - today.DayNumber;
            var cd = delta == 0
                ? _ctx.I18n.Get("Common.CountdownToday")
                : delta > 0
                    ? _ctx.I18n.Format("Common.CountdownDays", delta)
                    : _ctx.I18n.Format("Common.CountdownPast", -delta);
            badgeRow.Children.Add(new TextBlock
            {
                Text = cd,
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold,
                Foreground = UiHelpers.Theme("ExamBorderBrush", this),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (item.IsMovedIn)
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Get("Badge.Moved")));
        if (item.GhostReason is CancelledGhost)
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Get("Badge.Cancelled")));
        else if (item.GhostReason is MovedOutGhost mo)
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Format("Badge.MovedTo", _ctx.I18n.FormatMonthDay(mo.NewDate))));
        else if (item.GhostReason is HolidayCancelledGhost)
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Get("Badge.HolidayShort")));
        else if (item.GhostReason is SubstitutedOutGhost)
            badgeRow.Children.Add(MakeBadge(_ctx.I18n.Get("Badge.Moved")));

        var inlineStatus = compact || detailLines == 0;
        var prefix = isExam && inlineStatus ? _ctx.I18n.Get("Badge.Exam") + "  " : "";

        var title = new TextBlock
        {
            Text = prefix + item.Title,
            FontWeight = FontWeights.SemiBold,
            Style = UiHelpers.AppStyle(compact ? "CaptionTextBlockStyle" : "BodyTextBlockStyle"),
            Foreground = UiHelpers.Theme(item.IsGhost ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = titleLines,
            TextDecorations = item.IsGhost ? TextDecorations.Strikethrough : TextDecorations.None
        };
        content.Children.Add(title);

        var time = item.TimeRange;
        var room = item.Location;
        TextBlock? timeBlock = null;
        if (detailLines > 0 || (!compact && isExam))
        {
            timeBlock = UiHelpers.CreateSecondaryText(time, caption: true, this);
            timeBlock.Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this);
            timeBlock.TextWrapping = TextWrapping.NoWrap;
            timeBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(timeBlock);
        }
        if (detailLines == 2 && !string.IsNullOrWhiteSpace(room))
        {
            var roomBlock = UiHelpers.CreateSecondaryText(room, caption: true, this);
            roomBlock.Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this);
            roomBlock.TextWrapping = TextWrapping.NoWrap;
            roomBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(roomBlock);
        }

        if (!(isExam && inlineStatus) && !compact && badgeRow.Children.Count > 0) content.Children.Add(badgeRow);

        // A multi-lane week card may be only a few characters wide. Keep the title and
        // room readable, with the exact range available from its tooltip and details.
        content.SizeChanged += (_, e) =>
        {
            var width = e.NewSize.Width;
            var narrow = width < 84;
            content.Padding = new Thickness(narrow ? 6 : 9, compact ? 0 : 4, narrow ? 2 : 4, 0);
            title.Text = narrow ? item.Title : prefix + item.Title;
            title.Style = UiHelpers.AppStyle(compact || narrow ? "CaptionTextBlockStyle" : "BodyTextBlockStyle");
            if (!(isExam && inlineStatus) && !compact && badgeRow.Children.Count > 0)
            {
                badgeRow.Visibility = width < 60 ? Visibility.Collapsed : Visibility.Visible;
                if (isExam) badgeRow.Children[1].Visibility = width < 120 ? Visibility.Collapsed : Visibility.Visible;
            }
            if (timeBlock is null) return;
            timeBlock.Text = narrow ? _ctx.I18n.FormatTime(item.StartTime)
                : detailLines == 1 && width >= 138 && !string.IsNullOrWhiteSpace(room) ? $"{time} · {room}" : time;
        };
        return content;
    }

    private Border MakeBadge(string text) => new()
    {
        Padding = new Thickness(0),
        Child = new TextBlock
        {
            Text = text,
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this),
            HorizontalAlignment = HorizontalAlignment.Center
        }
    };

    private Grid BuildNowLine()
    {
        var brush = UiHelpers.Theme("CalendarNowLineBrush", this);
        var g = new Grid { IsHitTestVisible = false };
        g.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = brush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        });
        g.Children.Add(new Rectangle
        {
            Height = 2,
            Margin = new Thickness(6, 0, 0, 0),
            Fill = brush,
            VerticalAlignment = VerticalAlignment.Center
        });
        return g;
    }

    private void OnScrollPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        var delta = e.GetCurrentPoint(_scrollViewer).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;
        var next = TimelineLayoutCalculator.ClampZoom(_pixelsPerHour + (delta > 0 ? 8 : -8));
        if (Math.Abs(next - _pixelsPerHour) < 0.05) return;
        ApplyZoom(next, e.GetCurrentPoint(_scrollViewer).Position.Y);
        ZoomChanged?.Invoke(next);
    }
}
