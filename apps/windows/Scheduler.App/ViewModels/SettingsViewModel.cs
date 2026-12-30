using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Scheduler.App.ViewModels;

public sealed partial class SettingsCategoryVm : ObservableObject
{
    public required int Index { get; init; }
    public required string Glyph { get; init; }
    public required string LabelKey { get; init; }
    [ObservableProperty] public partial string Label { get; set; } = string.Empty;
    public string AutomationId => $"SettingsCategory_{Index}";
}

public sealed partial class SettingsViewModel : ObservableObject
{
    public ObservableCollection<SettingsCategoryVm> Categories { get; } = [];

    [ObservableProperty] public partial string LanguageHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string AccentHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string DurationHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string AllDayReminderNote { get; set; } = string.Empty;
    [ObservableProperty] public partial string ActiveHoursHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string ActiveStartLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string ActiveEndLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string SaveText { get; set; } = string.Empty;
    [ObservableProperty] public partial string MultimodalNotice { get; set; } = string.Empty;
    [ObservableProperty] public partial string RegionHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string BaseUrlHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string ModelIdHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string LlmPresetHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string ApiKeyHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string ApiKeyStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdvancedOverrideHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string NativePdfLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial string MailSyncHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string MailDaysHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string MailDaysHint { get; set; } = string.Empty;
    [ObservableProperty] public partial string MailHintText { get; set; } = string.Empty;
    [ObservableProperty] public partial string AutoCleanupHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string RetentionHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string CleanNowText { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetVisibleHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetTopMostHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetCompactHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetLockHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string CloseToTrayHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetOpacityHeader { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetOpacityValue { get; set; } = "88%";
    [ObservableProperty] public partial string WidgetUnlockText { get; set; } = string.Empty;
    [ObservableProperty] public partial string WidgetResetPosText { get; set; } = string.Empty;
    [ObservableProperty] public partial string CanvasIntervalHeader { get; set; } = string.Empty;
}
