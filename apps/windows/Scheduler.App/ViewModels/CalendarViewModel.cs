using CommunityToolkit.Mvvm.ComponentModel;

namespace Scheduler.App.ViewModels;

public enum CalendarViewMode { Day, Week, Month, Agenda }

public sealed partial class CalendarViewModel : ObservableObject
{
    private (CalendarViewMode Mode, DateOnly Start, DateOnly End)? _shownPeriod;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLoadingMessage))]
    public partial bool IsLoading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLoadingMessage), nameof(IsZoomVisible))]
    public partial bool HasContent { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsZoomVisible))]
    public partial bool IsTimeline { get; set; } = true;
    [ObservableProperty] public partial bool HasError { get; set; }
    [ObservableProperty] public partial string LoadingLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string RetryLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string ErrorLabel { get; set; } = string.Empty;
    public bool ShowLoadingMessage => IsLoading && !HasContent;
    public bool IsZoomVisible => IsTimeline && HasContent;
    [ObservableProperty] public partial string RangeTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string Subtitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string TodayLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string DayLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string WeekLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string MonthLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string AgendaLabel { get; set; } = string.Empty;

    public void BeginLoad((CalendarViewMode Mode, DateOnly Start, DateOnly End) requested)
    {
        // Only a refresh of the same period can keep its existing cards.
        HasContent = _shownPeriod == requested;
        IsTimeline = requested.Mode is CalendarViewMode.Day or CalendarViewMode.Week;
        HasError = false;
        IsLoading = true;
    }

    public void ShowPeriod((CalendarViewMode Mode, DateOnly Start, DateOnly End) period)
    {
        _shownPeriod = period;
        HasContent = true;
        IsLoading = false;
    }

    public void FailLoad()
    {
        _shownPeriod = null;
        HasContent = false;
        IsLoading = false;
        HasError = true;
    }
}
