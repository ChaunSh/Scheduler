using CommunityToolkit.Mvvm.ComponentModel;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;

namespace Scheduler.App.ViewModels;

public sealed partial class CanvasDeadlineItemVm : ObservableObject
{
    public required CanvasDeadlineDto Model { get; init; }
    public Guid Id => Model.Id;
    public required string Title { get; init; }
    public string DueText { get; init; } = string.Empty;
    public required string Subtitle { get; init; }

    [ObservableProperty]
    public partial bool IsCompleted { get; set; }

    [ObservableProperty] public partial bool IsSaving { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(MaxSubtitleLines), nameof(ShowExpandButton), nameof(ExpandButtonText))]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowExpandButton))]
    public partial bool HasOverflow { get; set; }

    public string ExpandLabel { get; init; } = string.Empty;
    public string CollapseLabel { get; init; } = string.Empty;

    public int MaxSubtitleLines => IsExpanded ? 0 : 2;
    public bool ShowExpandButton => IsExpanded || HasOverflow;
    public string ExpandButtonText => IsExpanded ? CollapseLabel : ExpandLabel;

    public required string ToggleAutomationName { get; init; }
    public required string EditAutomationName { get; init; }
    public required string ReminderAutomationName { get; init; }
    public required string DeleteAutomationName { get; init; }
    public string ToggleAutomationId => $"DeadlineToggle_{Id:N}";
    public string ExpandAutomationId => $"DeadlineExpand_{Id:N}";
    public string EditAutomationId => $"DeadlineEdit_{Id:N}";
    public string ReminderAutomationId => $"DeadlineReminder_{Id:N}";
    public string DeleteAutomationId => $"DeadlineDelete_{Id:N}";
    public string RowAutomationId => $"DeadlineRow_{Id:N}";
}

public sealed partial class CanvasDdlViewModel : ObservableObject
{
    public RefreshableCollection<CanvasDeadlineItemVm> Items { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoading { get; set; }
    public bool IsEmpty => !IsLoading && Items.Count == 0;

    public CanvasDdlViewModel()
    {
        Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
    }

    [ObservableProperty] public partial string DueCountText { get; set; } = "0";
    [ObservableProperty] public partial string MissedCountText { get; set; } = "0";
    [ObservableProperty] public partial string DoneCountText { get; set; } = "0";
    [ObservableProperty] public partial string DueLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string MissedLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string DoneLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string DueAutomationName { get; set; } = string.Empty;
    [ObservableProperty] public partial string MissedAutomationName { get; set; } = string.Empty;
    [ObservableProperty] public partial string DoneAutomationName { get; set; } = string.Empty;
    [ObservableProperty] public partial string ListHeading { get; set; } = string.Empty;
    [ObservableProperty] public partial string TimeZoneLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string SearchPlaceholder { get; set; } = string.Empty;
    [ObservableProperty] public partial string ClearSearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CanClearSearch { get; set; }
    [ObservableProperty] public partial string EmptyMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyActionText { get; set; } = string.Empty;
    [ObservableProperty] public partial string LoadingText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ShowImportAction { get; set; }

    private readonly HashSet<Guid> _expandedIds = [];

    public void ToggleDescription(CanvasDeadlineItemVm row)
    {
        row.IsExpanded = !row.IsExpanded;
        if (row.IsExpanded) _expandedIds.Add(row.Id);
        else _expandedIds.Remove(row.Id);
    }

    public void Refresh(IReadOnlyList<CanvasDeadlineDto> deadlines, CanvasDeadlineBucket bucket,
        string? query, DateTimeOffset now, string? configuredZone, LocalizationService lang)
    {
        DueLabel = lang.Get("Canvas.BucketDue");
        MissedLabel = lang.Get("Canvas.BucketMissed");
        DoneLabel = lang.Get("Canvas.BucketDone");
        EmptyActionText = lang.Get("Canvas.ImportFile");
        LoadingText = lang.Get("Common.Loading");
        SearchPlaceholder = lang.Get("Canvas.Search");
        ClearSearchText = lang.Get("Canvas.ClearSearch");
        var liveIds = deadlines.Select(d => d.Id).ToHashSet();
        _expandedIds.RemoveWhere(id => !liveIds.Contains(id));

        var zone = CanvasTimezoneOptions.ResolveTimeZoneInfo(configuredZone);
        var (dueCount, missedCount, doneCount, filtered) = CanvasDeadlineFilter.FilterAndSort(deadlines, bucket, now, query, zone);
        DueCountText = dueCount.ToString();
        MissedCountText = missedCount.ToString();
        DoneCountText = doneCount.ToString();
        DueAutomationName = lang.Format("Canvas.ListHeading", DueLabel, dueCount);
        MissedAutomationName = lang.Format("Canvas.ListHeading", MissedLabel, missedCount);
        DoneAutomationName = lang.Format("Canvas.ListHeading", DoneLabel, doneCount);
        ShowImportAction = deadlines.Count == 0;
        CanClearSearch = !string.IsNullOrWhiteSpace(query) && deadlines.Count > 0;
        var label = bucket switch
        {
            CanvasDeadlineBucket.Due => DueLabel,
            CanvasDeadlineBucket.Missed => MissedLabel,
            _ => DoneLabel
        };
        ListHeading = lang.Format("Canvas.ListHeading", label, filtered.Count);
        TimeZoneLabel = lang.Format("Canvas.TimezoneInfo", CanvasTimezoneOptions.ResolveIanaId(configuredZone));

        var rows = new List<CanvasDeadlineItemVm>(filtered.Count);
        foreach (var d in filtered)
        {
            var dueDate = CanvasDeadlineTime.DueDate(d, zone);
            var displayPart = d.DisplayDate.HasValue && d.DisplayDate.Value != dueDate
                ? $"  ·  {lang.Get("Canvas.CalendarDisplayShort")} {lang.FormatDate(d.DisplayDate.Value)}"
                : string.Empty;
            var tagPart = string.IsNullOrWhiteSpace(d.CourseTag) ? string.Empty : $"  ·  {d.CourseTag}";
            var time = d.IsAllDay ? lang.Get("Common.AllDay") : lang.FormatTime(TimelineLayoutCalculator.ResolveDeadlineLocalTime(d, zone));
            var dueText = $"{lang.FormatDate(dueDate)}  {time}{displayPart}{tagPart}";

            rows.Add(new CanvasDeadlineItemVm
            {
                Model = d,
                Title = d.Title,
                DueText = dueText,
                Subtitle = d.Description?.Trim() ?? string.Empty,
                IsCompleted = d.IsCompleted,
                IsExpanded = !string.IsNullOrWhiteSpace(d.Description) && _expandedIds.Contains(d.Id),
                ExpandLabel = lang.Get("Canvas.Expand"),
                CollapseLabel = lang.Get("Canvas.Collapse"),
                ToggleAutomationName = $"{lang.Format("Canvas.ToggleDeadlineAria", d.Title)}, {dueText}",
                EditAutomationName = $"{lang.Get("Calendar.EditEvent")} · {d.Title}",
                ReminderAutomationName = $"{lang.Get("Canvas.SetReminders")} · {d.Title}",
                DeleteAutomationName = $"{lang.Get("Common.Delete")} · {d.Title}"
            });
        }

        EmptyMessage = deadlines.Count == 0
            ? lang.Get("Canvas.Empty")
            : CanClearSearch ? lang.Format("Canvas.NoMatch", label)
            : bucket switch
            {
                CanvasDeadlineBucket.Due => lang.Get("Canvas.EmptyDue"),
                CanvasDeadlineBucket.Missed => lang.Get("Canvas.EmptyMissed"),
                _ => lang.Get("Canvas.EmptyDone")
            };
        Items.ReplaceAll(rows);
    }
}
