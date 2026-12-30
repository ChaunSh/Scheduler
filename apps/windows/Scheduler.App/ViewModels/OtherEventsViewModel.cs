using CommunityToolkit.Mvvm.ComponentModel;

namespace Scheduler.App.ViewModels;

public sealed class OtherEventRowVm
{
    public required string Title { get; init; }
    public required string TimeLabel { get; init; }
    public string DateLabel { get; init; } = string.Empty;
    public required string Subtitle { get; init; }
    public required DateOnly SortDate { get; init; }
    public TimeOnly? SortTime { get; init; }
    public required string AutomationName { get; init; }
    public required Action Open { get; init; }
}

public sealed partial class OtherEventsViewModel : ObservableObject
{
    public RefreshableCollection<OtherEventRowVm> Items { get; } = [];

    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial bool HasFilters { get; set; }
    [ObservableProperty] public partial string ClearFiltersText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SearchPlaceholder { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyActionText { get; set; } = string.Empty;
}
