using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Scheduler.App.Helpers;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Windows.UI;
using Windows.UI.Text;

namespace Scheduler.App.Controls;

public sealed class MonthViewControl : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly Grid _grid = new();
    private readonly ScrollViewer _scroll;
    private DateOnly _monthAnchor = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private List<EvaluatedDayDto> _days = [];
    private string? _renderedTheme;
    private int _weeks = 6;
    private int _capacity = 1;

    public event Action<EvaluatedDayDto>? DayClicked;
    public event Action<EntityKind, Guid>? BannerEditRequested;
    public event Action<EvaluatedAllDayItemDto>? AllDayEditRequested;
    public Func<EvaluatedAllDayItemDto, Task>? AllDayDeleteRequested { get; set; }
    public event Action<EvaluatedTimelineItemDto>? ItemEditRequested;
    public Func<EvaluatedTimelineItemDto, Task>? ItemDeleteRequested { get; set; }
    public event Action<CanvasDeadlineDto>? DeadlineEditRequested;
    public Func<CanvasDeadlineDto, Task>? DeadlineDeleteRequested { get; set; }

    public MonthViewControl(AppWindowContext ctx)
    {
        _ctx = ctx;
        _grid.MinHeight = 420;
        _scroll = new ScrollViewer
        {
            Content = _grid,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        _scroll.SizeChanged += (_, e) =>
        {
            if (UpdateCapacity(e.NewSize.Height)) Render();
        };
        // A cached view can be filled while detached from a window using another theme.
        Loaded += (_, _) =>
        {
            if (_renderedTheme != UiHelpers.GetThemeDictionaryKey(ActualTheme)) Render();
        };
        ActualThemeChanged += (_, _) => { if (IsLoaded) Render(); };
        Content = _scroll;
    }

    private bool UpdateCapacity(double height)
    {
        _grid.MinHeight = Math.Max(36 + 64 * _weeks, height);
        var previous = _capacity;
        _capacity = MonthLayout.ChipCount(_grid.MinHeight, _weeks);
        return _capacity != previous;
    }

    public void SetMonth(DateOnly monthAnchor, List<EvaluatedDayDto> days)
    {
        var first = new DateOnly(monthAnchor.Year, monthAnchor.Month, 1);
        var changed = first != _monthAnchor;
        _monthAnchor = first;
        _weeks = MonthLayout.WeekCount(first);
        UpdateCapacity(_scroll.ActualHeight);
        _days = days;
        Render();
        if (changed) _scroll.ChangeView(null, 0, null, true);
    }

    public void Render()
    {
        _renderedTheme = UiHelpers.GetThemeDictionaryKey(ActualTheme);
        _grid.Children.Clear();
        _grid.RowDefinitions.Clear();
        _grid.ColumnDefinitions.Clear();

        for (var c = 0; c < 7; c++)
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var r = 0; r < _weeks; r++)
            _grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        RustWeekday[] order = [RustWeekday.Mon, RustWeekday.Tue, RustWeekday.Wed, RustWeekday.Thu, RustWeekday.Fri, RustWeekday.Sat, RustWeekday.Sun];
        for (var c = 0; c < 7; c++)
        {
            var hdr = UiHelpers.CreateSecondaryText(_ctx.I18n.CurrentCultureInfo.DateTimeFormat.GetAbbreviatedDayName(order[c].ToDayOfWeek()), caption: true, this);
            hdr.FontWeight = FontWeights.Normal;
            hdr.Foreground = UiHelpers.Theme("ScheduleWeekdayBrush", this);
            hdr.Margin = new Thickness(12, 8, 8, 8);
            Grid.SetRow(hdr, 0);
            Grid.SetColumn(hdr, c);
            _grid.Children.Add(hdr);
        }

        var map = _days.ToDictionary(d => d.Date);
        var gridStart = RustWeekdayExtensions.StartOfWeekMonday(_monthAnchor);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var subtleStyle = UiHelpers.AppStyle("SubtleButtonStyle");

        for (var cell = 0; cell < _weeks * 7; cell++)
        {
            var date = gridStart.AddDays(cell);
            var row = cell / 7 + 1;
            var col = cell % 7;
            var inMonth = date.Month == _monthAnchor.Month;
            var isToday = date == today;
            map.TryGetValue(date, out var dayDto);

            var border = new Border
            {
                BorderBrush = UiHelpers.Theme("ScheduleDividerBrush", this),
                BorderThickness = new Thickness(col == 0 ? 0 : 1, 1, 0, 0),
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(4, 4, 4, 4),
                Background = isToday
                    ? UiHelpers.Theme("CalendarTodayTintBrush", this)
                    : col > 4
                        ? UiHelpers.Theme("CalendarWeekendTintBrush", this)
                        : new SolidColorBrush(Colors.Transparent)
            };

            var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
            var topRow = new Grid();
            topRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new());
            topRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

            var dateNum = UiHelpers.DateNumber(date, isToday, 26, this);
            if (!inMonth && dateNum.Child is TextBlock dtb)
                dtb.Foreground = UiHelpers.Theme("TextFillColorDisabledBrush", this);
            var dateButton = new Button
            {
                Style = subtleStyle,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Content = dateNum
            };
            dateButton.Click += (_, _) => DayClicked?.Invoke(dayDto ?? new() { Date = date });
            UiHelpers.SetAutomation(dateButton, $"MonthDay_{date.DayNumber}", _ctx.I18n.FormatDate(date), alsoToolTip: true);
            topRow.Children.Add(dateButton);

            if (dayDto is not null)
            {
                var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
                var sub = dayDto.Banners.FirstOrDefault(b => b.Kind == BannerKind.DaySubstitution);
                var hol = dayDto.Banners.FirstOrDefault(b => b.Kind is BannerKind.Holiday or BannerKind.HolidayCancel);
                if (hol is not null)
                    badges.Children.Add(CalendarDetails.BannerButton(this, _ctx, hol, BannerEditRequested, compact: true,
                        openDay: () => DayClicked?.Invoke(dayDto)));
                if (sub is not null)
                    badges.Children.Add(CalendarDetails.BannerButton(this, _ctx, sub, BannerEditRequested, compact: true));
                Grid.SetColumn(badges, 1);
                topRow.Children.Add(badges);
            }
            stack.Children.Add(topRow);

            if (dayDto is not null)
            {
                var count = dayDto.TimelineItems.Count + dayDto.AllDayItems.Count + dayDto.Deadlines.Count;
                if (count > _capacity)
                {
                    var more = new Button
                    {
                        Style = subtleStyle,
                        MinWidth = 0,
                        MinHeight = 0,
                        Padding = new Thickness(4, 0, 4, 0),
                        Content = new TextBlock { Text = $"+{count - _capacity}", Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold }
                    };
                    UiHelpers.SetAutomation(more, $"MonthMore_{date.DayNumber}", _ctx.I18n.Format("Calendar.More", count - _capacity), alsoToolTip: true);
                    more.Click += (_, _) => DayClicked?.Invoke(dayDto);
                    Grid.SetColumn(more, 2);
                    topRow.Children.Add(more);
                }

                void AddChip(string? prefix, string title, Brush marker, object entry, Action onEdit, Func<Task> onDelete, bool dim = false)
                {
                    var content = new Grid { ColumnSpacing = 5 };
                    content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    content.ColumnDefinitions.Add(new());
                    if (!string.IsNullOrEmpty(prefix))
                        content.Children.Add(new TextBlock { Text = prefix, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                            Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this) });
                    var chipText = new TextBlock
                    {
                        Text = title,
                        Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextDecorations = dim ? TextDecorations.Strikethrough : TextDecorations.None,
                        Foreground = UiHelpers.Theme(dim ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
                        FontWeight = dim ? FontWeights.Normal : FontWeights.SemiBold
                    };
                    Grid.SetColumn(chipText, 1);
                    content.Children.Add(chipText);
                    var chip = new Button
                    {
                        Style = subtleStyle,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        MinWidth = 0,
                        MinHeight = 22,
                        Padding = new Thickness(4, 0, 4, 0),
                        CornerRadius = new CornerRadius(1),
                        BorderBrush = marker,
                        BorderThickness = new Thickness(2, 0, 0, 0),
                        Content = content
                    };
                    CalendarDetails.SetAccessibilityLabel(chip, _ctx, entry);
                    ToolTipService.SetToolTip(chip, Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(chip));
                    chip.Click += (_, _) => CalendarDetails.ShowFlyout(chip, _ctx, entry, BannerEditRequested);
                    CalendarDetails.AttachContextMenu(chip, _ctx, onEdit, onDelete,
                        entireCourse: entry is EvaluatedTimelineItemDto { Kind: TimelineItemKind.Course });
                    stack.Children.Add(chip);
                }

                var neutral = UiHelpers.Theme("ScheduleMarkerBrush", this);
                var due = UiHelpers.Theme("DeadlineBadgeBrush", this);
                var visible = MonthLayout.VisibleItems(dayDto, _capacity);
                foreach (var ad in visible.AllDayItems)
                    AddChip(null, ad.Title, neutral, ad, () => AllDayEditRequested?.Invoke(ad),
                        () => AllDayDeleteRequested?.Invoke(ad) ?? Task.CompletedTask);

                var zone = UiHelpers.GetCanvasTimeZone(_ctx);
                foreach (var (item, task) in AgendaFilter.InTimeOrder(visible, zone))
                {
                    if (item != null)
                    {
                        var title = item.Kind == TimelineItemKind.Exam ? $"{_ctx.I18n.Get("Badge.Exam")}  {item.Title}" : item.Title;
                        AddChip(_ctx.I18n.FormatTime(item.StartTime), title, UiHelpers.CalendarMarker(item, this), item,
                            () => ItemEditRequested?.Invoke(item), () => ItemDeleteRequested?.Invoke(item) ?? Task.CompletedTask,
                            item.IsGhost);
                    }
                    else if (task != null)
                    {
                        var dueDate = CanvasDeadlineTime.DueDate(task, zone);
                        var prefix = dueDate == dayDto.Date ? UiHelpers.DeadlineTime(task, _ctx)
                            : dueDate.ToString("M/d", _ctx.I18n.CurrentCultureInfo);
                        AddChip(prefix, $"{_ctx.I18n.Get("Badge.Due")}  {task.Title}", due, task,
                            () => DeadlineEditRequested?.Invoke(task), () => DeadlineDeleteRequested?.Invoke(task) ?? Task.CompletedTask,
                            task.IsCompleted);
                    }
                }
            }

            border.Child = stack;
            Grid.SetRow(border, row);
            Grid.SetColumn(border, col);
            _grid.Children.Add(border);
        }
    }
}
