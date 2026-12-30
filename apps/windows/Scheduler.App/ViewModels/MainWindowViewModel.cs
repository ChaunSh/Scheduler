using CommunityToolkit.Mvvm.ComponentModel;

namespace Scheduler.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsConnectionError { get; set; }
    [ObservableProperty] public partial string ConnectionErrorTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string ConnectionErrorMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string RetryButtonText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsNoticeOpen { get; set; }
    [ObservableProperty] public partial string NoticeTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string NoticeMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsNoticeError { get; set; }
    [ObservableProperty] public partial double NoticeProgress { get; set; } = 100.0;
    [ObservableProperty] public partial int PendingPdfCount { get; set; }
    [ObservableProperty] public partial int PendingProposalCount { get; set; }
    [ObservableProperty] public partial int UpcomingDdlCount { get; set; }
    [ObservableProperty] public partial int PendingConflictCount { get; set; }
    [ObservableProperty] public partial string PageHeadingText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsPageHeadingVisible { get; set; }
}
