using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Scheduler.App.Helpers;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Windows.UI.Text;

namespace Scheduler.App.Controls;

public sealed class AgendaViewControl : UserControl
{
    private readonly AppWindowContext _ctx;
    private readonly Grid _root = new() { Padding = new Thickness(16, 12, 16, 4) };
    private readonly StackPanel _filterBar = new() { Spacing = 2 };
    private readonly DropDownButton _filters = new();
    private bool _expanded;
    private bool _wide;
    private readonly StackPanel _contentStack = new() { Spacing = 12 };

    private readonly ScrollViewer _scroll = new() { Padding = new Thickness(0, 0, 12, 16) };
    private readonly ItemsRepeater _list = new();
    private readonly TextBox _search = new() { MaxLength = 160, MinWidth = 0 };
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _reset = new();
    private readonly DispatcherQueueTimer _searchTimer;
    private AgendaFilter _filter = new();
    private List<EvaluatedDayDto> _days = [];
    private string? _renderedTheme;

    public event Action<EntityKind, Guid>? BannerEditRequested;
    public event Action<EvaluatedAllDayItemDto>? AllDayEditRequested;
    public Func<EvaluatedAllDayItemDto, Task>? AllDayDeleteRequested { get; set; }
    public event Action<EvaluatedTimelineItemDto>? ItemEditRequested;
    public Func<EvaluatedTimelineItemDto, Task>? ItemDeleteRequested { get; set; }
    public event Action<ExamDto>? ExamEditRequested;
    public Func<ExamDto, Task>? ExamDeleteRequested { get; set; }
    public event Action<CanvasDeadlineDto>? DeadlineEditRequested;
    public Func<CanvasDeadlineDto, Task>? DeadlineDeleteRequested { get; set; }
    public Func<CanvasDeadlineDto, bool, Task<bool>>? DeadlineToggled { get; set; }
    public event Action? NewEventRequested;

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

    public AgendaViewControl(AppWindowContext ctx, DataTemplate dayTemplate)
    {
        _ctx = ctx;
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var tools = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition());
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _filters.Flyout = new Flyout { Content = _filterBar };
        tools.Children.Add(_filters);
        Grid.SetColumn(_search, 1);
        tools.Children.Add(_search);
        _summary.Style = UiHelpers.AppStyle("CaptionTextBlockStyle");
        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        Grid.SetColumn(_summary, 2);
        tools.Children.Add(_summary);
        Grid.SetColumn(_reset, 3);
        _reset.Style = UiHelpers.AppStyle("SubtleButtonStyle");
        _reset.Click += (_, _) => ResetFilters();
        tools.Children.Add(_reset);
        tools.SizeChanged += (_, e) => _summary.Visibility = e.NewSize.Width < 480 ? Visibility.Collapsed : Visibility.Visible;
        _search.SizeChanged += (_, _) => UpdateSearchHint();
        _root.Children.Add(tools);
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(150);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (_, _) => ApplyFilters();
        _search.TextChanged += (_, _) =>
        {
            _searchTimer.Stop();
            if (_search.Text != _filter.Query) _searchTimer.Start();
        };
        Unloaded += (_, _) => _searchTimer.Stop();


        // Realize only the visible days. A recycled group must not keep buttons for old entities.
        _list.ItemTemplate = dayTemplate;
        _list.ElementPrepared += (sender, args) =>
        {
            var group = (StackPanel)args.Element;
            group.Children.Clear();
            BuildDay(group, (EvaluatedDayDto)sender.ItemsSourceView.GetAt(args.Index));
        };
        _list.ElementClearing += (_, args) => ((StackPanel)args.Element).Children.Clear();
        _scroll.Content = _contentStack;
        _scroll.SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 740;
            if (wide == _wide) return;
            _wide = wide;
            Render();
        };
        Grid.SetRow(_scroll, 1);
        _root.Children.Add(_scroll);

        // A cached view can be filled while detached from a window using another theme.
        Loaded += (_, _) =>
        {
            if (_renderedTheme != UiHelpers.GetThemeDictionaryKey(ActualTheme)) Render();
        };
        ActualThemeChanged += (_, _) => { if (IsLoaded) Render(); };
        RebuildFilterBar();
        Content = _root;
    }

    public void FocusSearch()
    {
        _search.Focus(FocusState.Keyboard);
        _search.SelectAll();
    }

    private void ApplyFilters()
    {
        _searchTimer.Stop();
        _filter = _filter with { Query = _search.Text };
        _scroll.ChangeView(null, 0, null, true);
        Render();
    }

    private void ResetFilters()
    {
        _filter = new();
        _search.Text = "";
        RebuildFilterBar();
        ApplyFilters();
        FocusSearch();
    }

    private void UpdateSearchHint() =>
        _search.PlaceholderText = _ctx.I18n.Get(_search.ActualWidth < 430 ? "Calendar.SearchShort" : "Calendar.Search");

    public void RebuildFilterBar()
    {
        var lang = _ctx.I18n;
        UiHelpers.SetAutomation(_search, "AgendaSearch", lang.Get("Calendar.Search"), alsoToolTip: true);
        UpdateSearchHint();
        _reset.Content = lang.Get("Common.ResetFilters");
        UiHelpers.SetAutomation(_reset, "AgendaReset", lang.Get("Common.ResetFilters"));
        UiHelpers.SetAutomation(_filters, "AgendaFilters", lang.Get("Other.FilterType"));
        _filterBar.Children.Clear();
        AddFilter("Entity.Course", _filter.Courses, v => _filter = _filter with { Courses = v });
        AddFilter("Entity.Exam", _filter.Exams, v => _filter = _filter with { Exams = v });
        AddFilter("Entity.Activity", _filter.Activities, v => _filter = _filter with { Activities = v });
        AddFilter("Entity.PersonalEvent", _filter.Personal, v => _filter = _filter with { Personal = v });
        AddFilter("Entity.CanvasDeadline", _filter.Deadlines, v => _filter = _filter with { Deadlines = v });
        AddFilter("Calendar.Banners", _filter.Banners, v => _filter = _filter with { Banners = v });
        UpdateFilterLabel();
    }

    private void UpdateFilterLabel()
    {
        var count = _filterBar.Children.OfType<CheckBox>().Count(c => c.IsChecked == true);
        _filters.Content = count == 6 ? _ctx.I18n.Get("Calendar.AllTypes") : _ctx.I18n.Format("Calendar.FilterCount", count);
    }

    private void AddFilter(string key, bool initial, Action<bool> setter)
    {
        var tb = new CheckBox
        {
            Content = _ctx.I18n.Get(key),
            IsChecked = initial,
            CornerRadius = UiHelpers.ControlRadius,
            MinWidth = 128
        };
        UiHelpers.SetAutomation(tb, $"AgendaFilter_{key.Replace('.', '_')}", _ctx.I18n.Get(key));
        tb.Click += (_, _) =>
        {
            setter(tb.IsChecked == true);
            UpdateFilterLabel();
            ApplyFilters();
        };
        _filterBar.Children.Add(tb);
    }

    public void SetDays(List<EvaluatedDayDto> days)
    {
        if (_days.FirstOrDefault()?.Date != days.FirstOrDefault()?.Date)
            _scroll.ChangeView(null, 0, null, true);
        _days = days;
        _filter = _filter with { Query = _search.Text };
        Render();
    }

    public void Render()
    {
        _renderedTheme = UiHelpers.GetThemeDictionaryKey(ActualTheme);
        _contentStack.Children.Clear();
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var lang = _ctx.I18n;

        var visibleDays = _filter.Apply(_days);
        _summary.Text = lang.Format("Calendar.Matches", visibleDays.Sum(AgendaFilter.Count));
        _reset.Visibility = _filter.IsFiltered ? Visibility.Visible : Visibility.Collapsed;
        var upcomingExams = _filter.Exams && !_filter.IsSearching
            ? AgendaSummary.UpcomingExams(_ctx.Exams, _days, now).ToList() : [];
        var pendingDdls = _filter.Deadlines && !_filter.IsSearching
            ? visibleDays.SelectMany(d => d.Deadlines).Where(d => !d.IsCompleted).OrderBy(d => d.DueAtUtc).Take(5).ToList() : [];
        if (upcomingExams.Count + pendingDdls.Count > 0)
        {
            var preview = new StackPanel { Spacing = 2 };
            foreach (var ex in upcomingExams)
            {
                var diff = ex.ExamDate.DayNumber - today.DayNumber;
                var cd = diff == 0 ? lang.Get("Common.CountdownToday") : lang.Format("Common.CountdownDays", diff);
                var examBtn = AgendaRow(lang.FormatTime(ex.StartTime), lang.FormatMonthDay(ex.ExamDate), ex.Title,
                    string.Join("  ·  ", new[] { lang.Get("Entity.Exam"), cd, ex.Location }.Where(t => !string.IsNullOrWhiteSpace(t))),
                    UiHelpers.Theme("ExamBorderBrush", this));
                CalendarDetails.SetAccessibilityLabel(examBtn, _ctx, ex);
                examBtn.Click += (_, _) => CalendarDetails.ShowFlyout(examBtn, _ctx, ex);
                CalendarDetails.AttachContextMenu(examBtn, _ctx, () => ExamEditRequested?.Invoke(ex),
                    () => ExamDeleteRequested?.Invoke(ex) ?? Task.CompletedTask);
                preview.Children.Add(examBtn);
            }
            foreach (var ddl in pendingDdls) preview.Children.Add(BuildDeadlineRow(ddl, null));
            var summary = new Expander
            {
                IsExpanded = _expanded,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Header = lang.Get("Calendar.Upcoming"),
                Content = preview,
                Padding = new Thickness(0, 4, 0, 4)
            };
            UiHelpers.SetAutomation(summary, "AgendaOverview", lang.Get("Calendar.Upcoming"));
            summary.Expanding += (_, _) => _expanded = true;
            summary.Collapsed += (_, _) => _expanded = false;
            _contentStack.Children.Add(summary);
        }

        _list.ItemsSource = visibleDays;
        if (visibleDays.Count > 0) _contentStack.Children.Add(_list);

        if (_contentStack.Children.Count == 0)
        {
            var hasFilters = _filter.IsFiltered;
            var empty = new StackPanel { Spacing = 12, Margin = new Thickness(0, 48, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(new FontIcon { Glyph = "\uE787", FontSize = 36, Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this), HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock
            {
                Text = lang.Get(hasFilters ? "Calendar.NoMatch" : "Calendar.Empty"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this),
                Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle")
            });
            var addBtn = new Button
            {
                Content = lang.Get(hasFilters ? "Common.ResetFilters" : "Calendar.Add"),
                Style = UiHelpers.AppStyle("AccentButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            UiHelpers.SetAutomation(addBtn, hasFilters ? "AgendaClearFiltersButton" : "AgendaAddButton");
            addBtn.Click += (_, _) =>
            {
                if (!hasFilters) { NewEventRequested?.Invoke(); return; }
                ResetFilters();
            };
            empty.Children.Add(addBtn);
            _contentStack.Children.Add(empty);
        }
    }

    private Button AgendaRow(string when, string? until, string title, string? detail, Brush marker,
        bool inactive = false, bool timeRange = false, bool hasToggle = false)
    {
        var line = new Grid
        {
            ColumnSpacing = 12,
            // Leave the same room as the task checkbox so the metadata stays aligned.
            Margin = new Thickness(0, 0, _wide && !hasToggle ? 24 : 0, 0)
        };
        var range = _wide && timeRange;
        line.ColumnDefinitions.Add(new() { Width = new GridLength(_wide ? 112 : 64) });
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new());
        var times = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        times.Children.Add(new TextBlock
        {
            Text = range ? $"{when} – {until}" : when, FontWeight = FontWeights.SemiBold,
            Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
            Foreground = UiHelpers.Theme(inactive ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
            TextWrapping = TextWrapping.Wrap
        });
        if (!range && !string.IsNullOrWhiteSpace(until))
            times.Children.Add(new TextBlock { Text = until, Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this), TextWrapping = TextWrapping.Wrap });
        line.Children.Add(times);

        var rule = new Border
        {
            Width = 3, CornerRadius = new CornerRadius(2), Background = marker,
            Height = _wide || string.IsNullOrWhiteSpace(detail) ? 20 : 32, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(rule, 1);
        line.Children.Add(rule);
        var content = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Foreground = UiHelpers.Theme(inactive ? "ScheduleSecondaryBrush" : "ScheduleInkBrush", this),
            TextDecorations = inactive ? TextDecorations.Strikethrough : TextDecorations.None
        });
        if (_wide)
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var metadata = new TextBlock
            {
                Text = detail, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, Foreground = UiHelpers.Theme("ScheduleSecondaryBrush", this)
            };
            if (_wide)
            {
                Grid.SetColumn(metadata, 3);
                line.Children.Add(metadata);
            }
            else content.Children.Add(metadata);
        }
        Grid.SetColumn(content, 2);
        line.Children.Add(content);
        return new Button
        {
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, _wide ? 5 : 8, 8, _wide ? 5 : 8), MinHeight = _wide ? 40 : 44, Content = line
        };
    }

    private void BuildDay(StackPanel group, EvaluatedDayDto day)
    {
        var lang = _ctx.I18n;
        var weekday = lang.CurrentCultureInfo.DateTimeFormat.GetAbbreviatedDayName(day.Date.DayOfWeek);
        var date = day.Date.Year == DateTime.Today.Year ? lang.FormatMonthDay(day.Date)
            : day.Date.ToString(lang.IsChinese ? "yyyy年M月d日" : "MMM d, yyyy", lang.CurrentCultureInfo);
        group.Children.Add(new Border { Height = 1, Background = UiHelpers.Theme("ScheduleDividerBrush", this) });
        var heading = new TextBlock
        {
            Text = $"{date}  {weekday}", FontSize = 16, FontWeight = FontWeights.SemiBold,
            Foreground = UiHelpers.Theme(day.Date == DateOnly.FromDateTime(DateTime.Today)
                ? "AccentTextFillColorPrimaryBrush" : "ScheduleInkBrush", this),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, _wide ? 9 : 14, 0, 6)
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        if (_wide)
        {
            var section = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 10, 0, 0) };
            section.ColumnDefinitions.Add(new() { Width = new GridLength(148) });
            section.ColumnDefinitions.Add(new());
            section.Children.Add(heading);
            group.Children.Add(section);
            group = new StackPanel();
            Grid.SetColumn(group, 1);
            section.Children.Add(group);
        }
        else group.Children.Add(heading);

        foreach (var banner in day.Banners)
            group.Children.Add(CalendarDetails.BannerButton(this, _ctx, banner, BannerEditRequested));

        foreach (var ad in day.AllDayItems)
        {
            var btn = AgendaRow(lang.Get("Common.AllDay"), null, ad.Title, ad.Location,
                UiHelpers.Theme("ScheduleMarkerBrush", this));
            CalendarDetails.SetAccessibilityLabel(btn, _ctx, ad);
            btn.Click += (_, _) => CalendarDetails.ShowFlyout(btn, _ctx, ad);
            CalendarDetails.AttachContextMenu(btn, _ctx, () => AllDayEditRequested?.Invoke(ad),
                () => AllDayDeleteRequested?.Invoke(ad) ?? Task.CompletedTask);
            group.Children.Add(btn);
        }
        foreach (var (it, task) in AgendaFilter.InTimeOrder(day, UiHelpers.GetCanvasTimeZone(_ctx)))
        {
            if (it is null)
            {
                if (task != null) group.Children.Add(BuildDeadlineRow(task, day.Date));
                continue;
            }
            var kind = it.Kind switch
            {
                TimelineItemKind.Exam => lang.Get("Entity.Exam"),
                TimelineItemKind.Activity => lang.Get("Entity.Activity"),
                TimelineItemKind.PersonalEvent => lang.Get("Entity.PersonalEvent"),
                _ => null
            };
            var state = it.GhostReason switch
            {
                MovedOutGhost moved => lang.Format("Badge.MovedTo", lang.FormatMonthDay(moved.NewDate)),
                CancelledGhost or HolidayCancelledGhost => lang.Get("Badge.Cancelled"),
                SubstitutedOutGhost => lang.Get("Badge.Moved"),
                _ => it.IsMovedIn ? lang.Get("Badge.Moved") : null
            };
            var metadata = string.Join("  ·  ", new[] { state, kind, it.Location, it.CourseCode, it.Subtitle }
                .Where(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, it.Title, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            var rowBtn = AgendaRow(lang.FormatTime(it.StartTime), it.EndsAtMidnight ? "24:00" : lang.FormatTime(it.EndTime),
                it.Title, metadata, UiHelpers.CalendarMarker(it, this), it.IsGhost, timeRange: true);
            CalendarDetails.SetAccessibilityLabel(rowBtn, _ctx, it);
            rowBtn.Click += (_, _) => CalendarDetails.ShowFlyout(rowBtn, _ctx, it, BannerEditRequested);
            CalendarDetails.AttachContextMenu(rowBtn, _ctx, () => ItemEditRequested?.Invoke(it),
                () => ItemDeleteRequested?.Invoke(it) ?? Task.CompletedTask, entireCourse: it.Kind == TimelineItemKind.Course);
            group.Children.Add(rowBtn);
        }
    }

    private Grid BuildDeadlineRow(CanvasDeadlineDto ddl, DateOnly? displayDate)
    {
        var lang = _ctx.I18n;
        var dueDate = CanvasDeadlineTime.DueDate(ddl, UiHelpers.GetCanvasTimeZone(_ctx));
        var time = UiHelpers.DeadlineTime(ddl, _ctx);
        var scopePrefix = displayDate is null ? "Summary" : "Day";
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cb = new CheckBox
        {
            IsChecked = ddl.IsCompleted, MinWidth = 0, Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        UiHelpers.SetAutomation(cb, $"Agenda{scopePrefix}Toggle_{ddl.Id:N}", lang.Format("Canvas.ToggleDeadlineAria", ddl.Title));
        cb.Click += async (_, _) => await ToggleDeadlineAsync(cb, ddl);

        var tag = string.IsNullOrWhiteSpace(ddl.CourseTag) ? "" : $"  ·  {ddl.CourseTag}";
        var due = displayDate == dueDate ? null : lang.FormatMonthDay(dueDate);
        var textBtn = AgendaRow(time, due, ddl.Title, lang.Get("Entity.CanvasDeadline") + tag,
            UiHelpers.Theme("ScheduleMarkerBrush", this), ddl.IsCompleted, hasToggle: true);
        CalendarDetails.SetAccessibilityLabel(textBtn, _ctx, ddl, $"Agenda{scopePrefix}_");
        textBtn.Click += (_, _) => CalendarDetails.ShowFlyout(row, _ctx, ddl);
        CalendarDetails.AttachContextMenu(row, _ctx, () => DeadlineEditRequested?.Invoke(ddl),
            () => DeadlineDeleteRequested?.Invoke(ddl) ?? Task.CompletedTask);
        Grid.SetColumn(cb, 1);
        row.Children.Add(textBtn);
        row.Children.Add(cb);
        return row;
    }
}
