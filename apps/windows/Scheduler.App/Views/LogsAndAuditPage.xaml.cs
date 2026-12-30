using Scheduler.Client.Modules;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Models;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Scheduler.App.Views;

public sealed partial class LogsAndAuditPage : UserControl
{
    public LogsAndAuditViewModel Vm { get; } = new();

    private readonly AppWindowContext _ctx;
    private readonly DispatcherQueueTimer _sysSearchTimer;
    private readonly DispatcherQueueTimer _aiSearchTimer;
    private int _traceVersion;
    private int _systemVersion;
    private int _listVersion;
    private Guid? _requestedTrace;
    private AiInvocationRecordDto? _record;
    private int _previewVersion;
    private bool _previewStarted;
    private bool _isInitializingFilters = true;

    public LogsAndAuditPage(AppWindowContext ctx)
    {
        _ctx = ctx;
        InitializeComponent();
        UiHelpers.AddSearchShortcut(this, () => ReferenceEquals(MainTabs.SelectedItem, AiTabItem) ? AiSearchBox : SystemSearchBox);

        _sysSearchTimer = DispatcherQueue.CreateTimer();
        _sysSearchTimer.Interval = TimeSpan.FromMilliseconds(200);
        _sysSearchTimer.IsRepeating = false;
        _sysSearchTimer.Tick += async (_, _) => await ReloadSystemLogsAsync();

        _aiSearchTimer = DispatcherQueue.CreateTimer();
        _aiSearchTimer.Interval = TimeSpan.FromMilliseconds(200);
        _aiSearchTimer.IsRepeating = false;
        _aiSearchTimer.Tick += async (_, _) => await ReloadAiTracesAsync();

        PopulateFilters();
        _isInitializingFilters = false;

        _ctx.I18n.LanguageChanged += Localize;
        ActualThemeChanged += OnThemeChanged;
        Unloaded += (_, _) =>
        {
            _sysSearchTimer.Stop();
            _aiSearchTimer.Stop();
            ++_systemVersion;
            ++_listVersion;
            Vm.IsSystemLoading = false;
            Vm.IsAiLoading = false;
            ClearDetail();
        };
        Localize();
        ApplyModules();
    }

    private void PopulateFilters()
    {
        LevelFilterCombo.Items.Clear();
        LevelFilterCombo.Items.Add("ALL");
        LevelFilterCombo.Items.Add("DEBUG");
        LevelFilterCombo.Items.Add("INFO");
        LevelFilterCombo.Items.Add("WARN");
        LevelFilterCombo.Items.Add("ERROR");
        LevelFilterCombo.SelectedIndex = 0;

        SourceFilterCombo.Items.Clear();
        SourceFilterCombo.Items.Add("ALL");
        SourceFilterCombo.Items.Add("EMAIL");
        SourceFilterCombo.Items.Add("ACADEMIC_CALENDAR_PDF");
        SourceFilterCombo.SelectedIndex = 0;
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        Vm.SystemTabText = lang.Get("Log.SystemTab");
        Vm.AiTabText = lang.Get("Log.AiTraceTab");
        Vm.RefreshText = lang.Get("Common.Refresh");
        Vm.SystemSearchPlaceholder = lang.Get("Log.SearchSystemPlaceholder");
        Vm.AiSearchPlaceholder = lang.Get("Log.SearchAiPlaceholder");
        Vm.EmptyMessage = lang.Get("Common.NoItems");
        Vm.PromptTabText = lang.Get("Log.PromptSent");
        Vm.FilesTabText = lang.Get("Log.AttachedFiles");
        Vm.ResponseTabText = lang.Get("Log.RawResponse");
        Vm.SystemPromptLabel = lang.Get("Log.SystemPrompt");
        Vm.UserPromptLabel = lang.Get("Log.UserPrompt");
        Vm.SchemaLabel = lang.Get("Log.Schema");
        Vm.RawResponseLabel = lang.Get("Log.RawResponseJson");
        Vm.ReasoningLabel = lang.Get("Log.Reasoning");
    }

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        if (SystemLogsPanel.Visibility == Visibility.Visible && Vm.SystemLogs.Count > 0)
        {
            var copy = Vm.SystemLogs.ToList();
            Vm.SystemLogs.ReplaceAll(copy);
        }
    }

    public void ApplyModules()
    {
        bool mail = _ctx.Modules.Enabled(ModuleIds.Mail);
        if (!mail)
        {
            _aiSearchTimer.Stop();
            ++_listVersion;
            _requestedTrace = null;
            if (MainTabs.SelectedItem == AiTabItem) MainTabs.SelectedItem = SystemTabItem;
            ClearDetail();
        }
        AiTabItem.Visibility = mail ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task ReloadAsync()
    {
        if (ReferenceEquals(MainTabs.SelectedItem, AiTabItem)) await ReloadAiTracesAsync();
        else await ReloadSystemLogsAsync();
    }

    public async Task FocusTraceAsync(Guid traceId)
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
        _aiSearchTimer.Stop();
        _isInitializingFilters = true;
        try
        {
            MainTabs.SelectedItem = AiTabItem;
            _requestedTrace = traceId;
            SourceFilterCombo.SelectedIndex = 0;
            AiSearchBox.Text = string.Empty;
        }
        finally { _isInitializingFilters = false; }
        await ReloadAiTracesAsync();
    }

    private void OnMainTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (SystemLogsPanel is null || AiTracesPanel is null) return;
        var isAi = ReferenceEquals(sender.SelectedItem, AiTabItem);
        SystemLogsPanel.Visibility = isAi ? Visibility.Collapsed : Visibility.Visible;
        AiTracesPanel.Visibility = isAi ? Visibility.Visible : Visibility.Collapsed;
        if (!_isInitializingFilters && IsLoaded)
        {
            if (!isAi) ClearDetail();
            _ = ReloadAsync();
        }
    }

    private void OnDetailTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PromptDetailScroll is null || FilesDetailScroll is null || ResponseDetailScroll is null || FilesPanel is null) return;
        PromptDetailScroll.Visibility = ReferenceEquals(sender.SelectedItem, PromptTabItem) ? Visibility.Visible : Visibility.Collapsed;
        FilesDetailScroll.Visibility = ReferenceEquals(sender.SelectedItem, FilesTabItem) ? Visibility.Visible : Visibility.Collapsed;
        ResponseDetailScroll.Visibility = ReferenceEquals(sender.SelectedItem, ResponseTabItem) ? Visibility.Visible : Visibility.Collapsed;
        if (FilesDetailScroll.Visibility == Visibility.Visible) _ = LoadPreviewsAsync();
        else ResetPreviews();
    }

    private void OnAiSplitSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 720;
        if (narrow)
        {
            TraceListCol.Width = new GridLength(1, GridUnitType.Star);
            TraceDetailCol.Width = new GridLength(0);
            TraceListRow.Height = new GridLength(220);
            TraceDetailRow.Height = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(TraceDetailHost, 1);
            Grid.SetColumn(TraceDetailHost, 0);
        }
        else
        {
            TraceListCol.Width = new GridLength(320);
            TraceDetailCol.Width = new GridLength(1, GridUnitType.Star);
            TraceListRow.Height = new GridLength(1, GridUnitType.Star);
            TraceDetailRow.Height = new GridLength(0);
            Grid.SetRow(TraceDetailHost, 0);
            Grid.SetColumn(TraceDetailHost, 1);
        }
    }

    private async void OnSystemFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializingFilters) await ReloadSystemLogsAsync();
    }

    private void OnSystemSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _sysSearchTimer.Stop();
            _sysSearchTimer.Start();
        }
    }

    private async void OnSystemSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _sysSearchTimer.Stop();
        await ReloadSystemLogsAsync();
    }

    private async void OnSystemRefreshClick(object sender, RoutedEventArgs e) => await ReloadSystemLogsAsync();

    private async void OnAiFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializingFilters) await ReloadAiTracesAsync();
    }

    private void OnAiSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _aiSearchTimer.Stop();
            _aiSearchTimer.Start();
        }
    }

    private async void OnAiSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _aiSearchTimer.Stop();
        await ReloadAiTracesAsync();
    }

    private async void OnAiRefreshClick(object sender, RoutedEventArgs e) => await ReloadAiTracesAsync();

    private async void OnTraceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AiTracesList.SelectedItem is AiTraceItemVm item)
            await LoadTraceDetailAsync(item.TraceId);
    }

    private async Task ReloadSystemLogsAsync()
    {
        if (_ctx.Api is null) return;
        var version = ++_systemVersion;
        Vm.IsSystemLoading = true;
        try
        {
            var lvl = LevelFilterCombo.SelectedItem as string;
            var logs = await _ctx.Api.GetSystemLogsAsync(lvl == "ALL" ? null : lvl, null, SystemSearchBox.Text, 200);
            if (version != _systemVersion) return;
            Vm.SystemLogs.ReplaceAll(logs.Select(entry => new SystemLogItemVm
            {
                Text = $"[{_ctx.I18n.FormatDateTime(entry.CreatedAt)}] [{entry.Level}] [{entry.Module}]  {entry.Message}",
                Level = entry.Level
            }));
            Vm.IsSystemEmpty = Vm.SystemLogs.Count == 0;
        }
        catch (Exception ex) { if (version == _systemVersion) _ctx.Notify(ex.Message, true); }
        finally { if (version == _systemVersion) Vm.IsSystemLoading = false; }
    }

    private async Task ReloadAiTracesAsync()
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
        if (_ctx.Api is null) return;
        var list = ++_listVersion;
        Vm.IsAiLoading = true;
        try
        {
            var detail = _traceVersion;
            var src = SourceFilterCombo.SelectedItem as string;
            var traces = await _ctx.Api.GetAiLogsAsync(src == "ALL" ? null : src, AiSearchBox.Text, 100);
            if (list != _listVersion) return;

            Vm.AiTraces.ReplaceAll(traces.Select(t => new AiTraceItemVm
            {
                TraceId = t.TraceId,
                Title = $"{t.Preset} / {t.ModelId}  ({t.HttpStatus?.ToString() ?? "-"})",
                Meta = _ctx.I18n.Format("Log.TraceMeta", t.SourceKind, t.LatencyMs, t.TotalTokens ?? 0, t.FileCount),
                SourceRef = t.SourceRef
            }));
            Vm.IsAiEmpty = Vm.AiTraces.Count == 0;

            if (detail != _traceVersion) return;
            var targetId = _requestedTrace ?? traces.FirstOrDefault()?.TraceId;
            if (targetId.HasValue)
            {
                var match = Vm.AiTraces.FirstOrDefault(x => x.TraceId == targetId.Value);
                if (match is not null) AiTracesList.SelectedItem = match;
                else await LoadTraceDetailAsync(targetId.Value);
            }
            else
            {
                ClearDetail();
            }
        }
        catch (Exception ex) { if (list == _listVersion) _ctx.Notify(ex.Message, true); }
        finally { if (list == _listVersion) Vm.IsAiLoading = false; }
    }

    private void ClearDetail()
    {
        ++_traceVersion;
        _record = null;
        Vm.TraceHeader = string.Empty;
        Vm.SystemPromptText = string.Empty;
        Vm.UserPromptText = string.Empty;
        Vm.SchemaText = string.Empty;
        Vm.RawResponseText = string.Empty;
        Vm.ReasoningText = string.Empty;
        ResetPreviews();
    }

    private void ResetPreviews()
    {
        ++_previewVersion;
        _previewStarted = false;
        FilesPanel.Children.Clear();
    }

    private async Task LoadTraceDetailAsync(Guid traceId)
    {
        if (_ctx.Api is not { } api) return;
        _requestedTrace = null;
        ClearDetail();
        var version = _traceVersion;
        try
        {
            var rec = await api.GetAiLogDetailAsync(traceId);
            if (version != _traceVersion || api != _ctx.Api) return;
            _record = rec;

            Vm.TraceHeader = $"{rec.Preset} ({rec.Protocol}) · {rec.ModelId} · HTTP {rec.HttpStatus} · {rec.LatencyMs}ms · Tokens {rec.PromptTokens}/{rec.CompletionTokens}/{rec.TotalTokens} · {rec.ValidationStatus}\n{rec.EndpointUrlRedacted}";
            Vm.SystemPromptText = rec.SystemPrompt;
            Vm.UserPromptText = rec.UserPrompt;
            Vm.SchemaText = rec.SchemaJson;
            Vm.RawResponseText = rec.RawResponseBody;
            Vm.ReasoningText = rec.ReasoningContent ?? _ctx.I18n.Get("Common.None");

            if (FilesDetailScroll.Visibility == Visibility.Visible) await LoadPreviewsAsync();
        }
        catch (Exception ex) { if (version == _traceVersion && api == _ctx.Api) _ctx.Notify(ex.Message, true); }
    }

    private async Task LoadPreviewsAsync()
    {
        if (_previewStarted || _record is not { } rec || _ctx.Api is not { } api) return;
        _previewStarted = true;
        var version = _previewVersion;
        try
        {
            if (rec.Files.Count == 0)
            {
                FilesPanel.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Log.NoFilesAttached"), false, this));
                return;
            }

            foreach (var f in rec.Files)
            {
                var card = new Border
                {
                    BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                    Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                    BorderThickness = new Thickness(1),
                    CornerRadius = UiHelpers.OverlayRadius,
                    Padding = new Thickness(12)
                };
                var sp = new StackPanel { Spacing = 8 };
                sp.Children.Add(new TextBlock { Text = $"#{f.Ordinal}  {f.OriginalName}  ({f.Role})  ·  {f.MimeType}  ·  {f.ByteSize:N0} B", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                var sha = UiHelpers.CreateSecondaryText($"SHA-256: {f.Sha256Hex}", caption: true, this);
                sha.FontFamily = new FontFamily("Consolas");
                sp.Children.Add(sha);

                try
                {
                    if (!f.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                        !f.MimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        card.Child = sp;
                        FilesPanel.Children.Add(card);
                        continue;
                    }
                    var (bytes, contentType) = await api.GetAiLogFileBytesAsync(rec.TraceId, f.FileId);
                    if (version != _previewVersion || api != _ctx.Api) return;
                    if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ras = new InMemoryRandomAccessStream();
                        await ras.WriteAsync(bytes.AsBuffer());
                        ras.Seek(0);
                        var bmp = new BitmapImage { DecodePixelHeight = 640 };
                        await bmp.SetSourceAsync(ras);
                        var img = new Image { Source = bmp, MaxHeight = 280, Stretch = Stretch.Uniform };
                        UiHelpers.SetAutomation(img, name: _ctx.I18n.Format("Log.ImagePreviewAlt", f.OriginalName));
                        sp.Children.Add(img);
                    }
                    else if (contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        using var ras = new InMemoryRandomAccessStream();
                        await ras.WriteAsync(bytes.AsBuffer());
                        ras.Seek(0);
                        var pdf = await PdfDocument.LoadFromStreamAsync(ras);
                        if (pdf.PageCount > 0)
                        {
                            using var p0 = pdf.GetPage(0);
                            using var imgRas = new InMemoryRandomAccessStream();
                            await p0.RenderToStreamAsync(imgRas);
                            imgRas.Seek(0);
                            var bmp = new BitmapImage { DecodePixelHeight = 640 };
                            await bmp.SetSourceAsync(imgRas);
                            sp.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Format("Log.PdfPageCount", pdf.PageCount), caption: true, this));
                            var img = new Image { Source = bmp, MaxHeight = 320, Stretch = Stretch.Uniform };
                            UiHelpers.SetAutomation(img, name: _ctx.I18n.Format("Log.PdfPreviewAlt", f.OriginalName, pdf.PageCount));
                            sp.Children.Add(img);
                        }
                    }
                }
                catch
                {
                    sp.Children.Add(UiHelpers.CreateSecondaryText(_ctx.I18n.Get("Log.PreviewUnavailable"), caption: true, this));
                }

                if (version != _previewVersion || api != _ctx.Api) return;
                card.Child = sp;
                FilesPanel.Children.Add(card);
            }
        }
        catch (Exception ex) { if (version == _previewVersion && api == _ctx.Api) _ctx.Notify(ex.Message, true); }
    }
}
