using CommunityToolkit.Mvvm.ComponentModel;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

public sealed class SystemLogItemVm
{
    public required string Text { get; init; }
    public required LogLevel Level { get; init; }
}

public sealed class AiTraceItemVm
{
    public required Guid TraceId { get; init; }
    public required string Title { get; init; }
    public required string Meta { get; init; }
    public required string SourceRef { get; init; }
    public string AutomationId => $"AiTraceItem_{TraceId:N}";
}

public sealed partial class LogsAndAuditViewModel : ObservableObject
{
    public RefreshableCollection<SystemLogItemVm> SystemLogs { get; } = [];
    public RefreshableCollection<AiTraceItemVm> AiTraces { get; } = [];

    [ObservableProperty] public partial bool IsSystemLoading { get; set; }
    [ObservableProperty] public partial bool IsSystemEmpty { get; set; }
    [ObservableProperty] public partial bool IsAiLoading { get; set; }
    [ObservableProperty] public partial bool IsAiEmpty { get; set; }
    [ObservableProperty] public partial int SelectedTabIndex { get; set; }
    [ObservableProperty] public partial string SystemTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string AiTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string RefreshText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SystemSearchPlaceholder { get; set; } = string.Empty;
    [ObservableProperty] public partial string AiSearchPlaceholder { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string TraceHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string SystemPromptLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string UserPromptLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string SchemaLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string RawResponseLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string ReasoningLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string PromptTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string FilesTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ResponseTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SystemPromptText { get; set; } = string.Empty;
    [ObservableProperty] public partial string UserPromptText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SchemaText { get; set; } = string.Empty;
    [ObservableProperty] public partial string RawResponseText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ReasoningText { get; set; } = string.Empty;
}
