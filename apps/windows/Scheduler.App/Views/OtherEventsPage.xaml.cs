using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;

namespace Scheduler.App.Views;

public sealed partial class OtherEventsPage : UserControl
{
    public OtherEventsViewModel Vm { get; } = new();

    private readonly AppWindowContext _ctx;
    private readonly ScheduleEditor _editor;
    private readonly DispatcherQueueTimer _searchTimer;
    private bool _suppressFilterEvents;

    public OtherEventsPage(AppWindowContext ctx, ScheduleEditor editor)
    {
        _ctx = ctx;
        _editor = editor;
        InitializeComponent();
        UiHelpers.AddSearchShortcut(this, () => QueryBox);

        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(200);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (_, _) => Refresh();

        _ctx.I18n.LanguageChanged += Localize;
        Unloaded += (_, _) => _searchTimer.Stop();
        Localize();
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        Vm.SearchPlaceholder = lang.Get("Other.SearchPlaceholder");
        Vm.ClearFiltersText = lang.Get("Common.ResetFilters");
        Vm.EmptyActionText = lang.Get("Calendar.Add");
        UiHelpers.SetAutomation(QueryBox, "OtherEventsSearchBox", Vm.SearchPlaceholder);
        UiHelpers.SetAutomation(TypeCombo, "OtherEventsTypeFilter", lang.Get("Other.FilterType"));

        var selected = Math.Max(TypeCombo.SelectedIndex, 0);
        _suppressFilterEvents = true;
        try
        {
            TypeCombo.ItemsSource = new[]
            {
                lang.Get("Common.All"),
                lang.Get("Entity.Activity"),
                lang.Get("Entity.PersonalEvent"),
                lang.Get("Entity.Exam"),
                lang.Get("Other.Adjustments")
            };
            TypeCombo.SelectedIndex = selected;
        }
        finally { _suppressFilterEvents = false; }
        Refresh();
    }

    public void Refresh()
    {
        _searchTimer.Stop();
        var lang = _ctx.I18n;
        var query = new LocalSearchQuery(QueryBox.Text);
        var filterIndex = TypeCombo.SelectedIndex;
        var rows = new List<OtherEventRowVm>();

        void Add(int kind, string title, string? location, DateOnly? date, TimeOnly? time, TimeOnly? end, bool recurring, Action open)
        {
            if (filterIndex > 0 && filterIndex != kind) return;

            var type = lang.Get(kind == 1 ? "Entity.Activity" : kind == 2 ? "Entity.PersonalEvent" : "Entity.Exam");
            var when = time.HasValue ? lang.FormatTime(time.Value) : lang.Get("Common.AllDay");
            if (time.HasValue && end.HasValue)
                when += "–" + lang.FormatTime(end.Value);
            var repeat = recurring ? lang.Get("Other.RepeatsSuffix") : string.Empty;
            var dateText = date.HasValue ? lang.FormatDate(date.Value) : string.Empty;
            var locPart = string.IsNullOrWhiteSpace(location) ? string.Empty : $"  ·  {location}";
            var subtitle = $"{type}{repeat}{locPart}";
            if (!query.Matches(title, subtitle, dateText, when, query.DateToken(date))) return;
            rows.Add(new OtherEventRowVm
            {
                Title = title,
                TimeLabel = when,
                DateLabel = dateText,
                Subtitle = subtitle,
                SortDate = date ?? DateOnly.MinValue,
                SortTime = time,
                AutomationName = $"{title}, {dateText} {when}, {subtitle}",
                Open = open
            });
        }

        foreach (var a in _ctx.Activities)
            Add(1, a.Title, a.Location, a.StartDate, a.IsAllDay ? null : a.StartTime, a.EndTime, a.Recurrence != null, () => _editor.ShowActivityEditor(a));
        foreach (var e in _ctx.PersonalEvents)
            Add(2, e.Title, e.Location, e.StartDate, e.IsAllDay ? null : e.StartTime, e.EndTime, e.Recurrence != null, () => _editor.ShowPersonalEventEditor(e));
        foreach (var exam in _ctx.Exams)
            Add(3, exam.Title, exam.Location, exam.ExamDate, exam.StartTime, exam.EndTime, false, () => _editor.ShowExamEditor(exam));

        if (filterIndex is -1 or 0 or 4)
        {
            foreach (var adjustment in _editor.Adjustments())
            {
                var label = $"{adjustment.Title}, {adjustment.Subtitle}";
                if (!query.Matches(label, query.DateToken(adjustment.Date))) continue;
                rows.Add(new OtherEventRowVm
                {
                    Title = adjustment.Title,
                    TimeLabel = lang.Get("Other.Adjustments"),
                    Subtitle = adjustment.Subtitle,
                    SortDate = adjustment.Date,
                    AutomationName = label,
                    Open = () => _editor.ShowAdjustment(adjustment.Kind, adjustment.Id)
                });
            }
        }
        Vm.Items.ReplaceAll(rows.OrderByDescending(x => x.SortDate).ThenBy(x => x.SortTime));

        Vm.HasFilters = filterIndex > 0 || !query.IsEmpty;
        Vm.EmptyMessage = lang.Get(Vm.HasFilters ? "Calendar.NoMatch" : "Other.Empty");
        Vm.IsEmpty = Vm.Items.Count == 0;
    }

    private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 540;
        Grid.SetColumnSpan(QueryBox, compact ? 3 : 1);
        Grid.SetRow(TypeCombo, compact ? 1 : 0);
        Grid.SetRow(NewButton, compact ? 1 : 0);
        Grid.SetColumn(TypeCombo, compact ? 0 : 1);
        Grid.SetColumnSpan(TypeCombo, compact ? 2 : 1);
        TypeCombo.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        TypeCombo.MinWidth = compact ? 0 : 136;
        QueryBox.Margin = new Thickness(0, 0, 0, compact ? 8 : 0);
    }

    private void OnClearFiltersClick(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        try
        {
            QueryBox.Text = string.Empty;
            TypeCombo.SelectedIndex = 0;
        }
        finally { _suppressFilterEvents = false; }
        Refresh();
        QueryBox.Focus(FocusState.Programmatic);
    }

    private void OnQueryTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _searchTimer.Stop();
            _searchTimer.Start();
        }
    }

    private void OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchTimer.Stop();
        Refresh();
    }

    private void OnTypeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_suppressFilterEvents) Refresh();
    }

    private void OnEventItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is OtherEventRowVm row)
            row.Open();
    }

    private void OnEmptyCreateClick(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        switch (TypeCombo.SelectedIndex)
        {
            case 1:
                _editor.ShowActivityEditor(null, today);
                break;
            case 3:
                _editor.ShowExamEditor(null, today);
                break;
            case 4:
                _editor.ShowHolidayAndDayOverrideEditor(today);
                break;
            default:
                _editor.ShowPersonalEventEditor(null, today);
                break;
        }
    }
}
