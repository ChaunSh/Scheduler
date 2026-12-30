using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

public sealed partial class EmailGroupRowVm : ObservableObject
{
    public required Guid GroupKey { get; init; }
    public required string Subject { get; init; }
    public required string Sender { get; init; }
    [ObservableProperty] public partial string Meta { get; set; } = string.Empty;
    public required string Summary { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required Guid? TraceId { get; init; }
    public required List<AiProposalDto> Proposals { get; init; }
    public int PendingCount => Proposals.Count;
    public string PendingHint { get; init; } = string.Empty;
    public string BadgeId => $"MailPending_{GroupKey:N}";
    public required bool HasSource { get; init; }
    public required bool HasAudit { get; init; }
    public required bool Busy { get; init; }
    public required bool BatchLocked { get; init; }
    public bool CanSend => HasSource && !Busy && !BatchLocked;
    public bool CanExclude => !Busy && !BatchLocked;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SendText)), NotifyPropertyChangedFor(nameof(SendGlyph))]
    public partial bool Attempted { get; set; }
    public required string FirstSendText { get; init; }
    public required string RetryText { get; init; }
    public string SendText => Attempted ? RetryText : FirstSendText;
    public string SendGlyph => Attempted ? "\uE72C" : "\uE724";
    public required string ExcludeText { get; init; }
    public string SendId => $"SendMail_{GroupKey:N}";
    public string ExcludeId => $"ExcludeMail_{GroupKey:N}";
    public string AutomationId => $"EmailGroup_{GroupKey:N}";
}

public sealed class FilteredMailRowVm
{
    public required Guid MessageId { get; init; }
    public required bool CanRestore { get; init; }
    public required string RestoreText { get; init; }
    public string RestoreId => $"RestoreMail_{MessageId:N}";
    public required string Subject { get; init; }
    public required string Meta { get; init; }
    public required string Reason { get; init; }
}

public sealed partial class AiInboxViewModel : ObservableObject
{
    public static ILookup<Guid?, AiProposalDto> PendingByTrace(IEnumerable<AiProposalDto> proposals)
        => proposals.Where(p => p.SourceType == AiSourceKind.Email && p.TraceId.HasValue &&
                                p.Status == ProposalStatus.Pending).ToLookup(p => p.TraceId);

    // Finding a message never changes the queue, pending counts or the set of unsent mail.
    public (int Count, int Previous, int Next) FindHeaders(string text, int current)
    {
        var query = new LocalSearchQuery(text);
        if (query.IsEmpty) return (0, -1, -1);
        int first = -1, last = -1, previous = -1, next = -1, count = 0;
        for (int i = 0; i < EmailGroups.Count; i++)
        {
            var row = EmailGroups[i];
            if (!query.Matches(row.Subject, row.Sender)) continue;
            if (first < 0) first = i;
            last = i;
            if (i < current) previous = i;
            if (i > current && next < 0) next = i;
            count++;
        }
        return (count, previous < 0 ? last : previous, next < 0 ? first : next);
    }

    public int NextPendingIndex(int current)
    {
        for (var offset = 1; offset <= EmailGroups.Count; offset++)
        {
            var index = (current + offset) % EmailGroups.Count;
            if (EmailGroups[index].PendingCount > 0) return index;
        }
        return -1;
    }

    [ObservableProperty] public partial int PendingCount { get; set; }
    [ObservableProperty] public partial string PendingText { get; set; } = string.Empty;
    [ObservableProperty] public partial string NextPendingHint { get; set; } = string.Empty;
    public RefreshableCollection<EmailGroupRowVm> EmailGroups { get; } = [];
    public ObservableCollection<FilteredMailRowVm> FilteredMails { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLoading))]
    public partial bool IsRefreshing { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLoading)), NotifyPropertyChangedFor(nameof(CanSync))]
    public partial bool IsSyncing { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSendAll)), NotifyPropertyChangedFor(nameof(IsLoading))]
    public partial bool IsBatchRunning { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSendAll))]
    public partial bool HasUnsent { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSendAll))]
    public partial bool IsInboxActive { get; set; } = true;
    [ObservableProperty] public partial bool CanStopBatch { get; set; }
    [ObservableProperty] public partial string BatchProgress { get; set; } = string.Empty;
    [ObservableProperty] public partial string SendAllText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StopBatchText { get; set; } = string.Empty;
    public bool CanSendAll => HasUnsent && !IsBatchRunning && IsInboxActive;
    public bool IsLoading => IsRefreshing || IsSyncing || IsBatchRunning;
    public bool CanSync => !IsSyncing;
    [ObservableProperty] public partial bool IsEmailEmpty { get; set; }
    [ObservableProperty] public partial bool IsFilteredEmpty { get; set; }
    [ObservableProperty] public partial bool HasMoreFiltered { get; set; }
    [ObservableProperty] public partial string SyncMailText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ImportEmlText { get; set; } = string.Empty;
    [ObservableProperty] public partial string RefreshText { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmailTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string FilteredTabText { get; set; } = string.Empty;
    [ObservableProperty] public partial string FilteredNoteText { get; set; } = string.Empty;
    [ObservableProperty] public partial string LoadMoreText { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyEmailText { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyFilteredText { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmailListHeader { get; set; } = string.Empty;
}
