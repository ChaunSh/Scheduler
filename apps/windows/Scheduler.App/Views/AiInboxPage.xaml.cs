using Scheduler.Client.Modules;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Models;
using Scheduler.Client.Validation;
using Windows.Data.Pdf;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI.Text;
using WinRT.Interop;

namespace Scheduler.App.Views;

public sealed partial class AiInboxPage : UserControl
{
    public AiInboxViewModel Vm { get; } = new();
    public FrameworkElement PdfView { get; }

    private readonly AppWindowContext _ctx;
    private readonly Window _ownerWindow;

    private readonly Image _pdfImage = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _pdfPageLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _pdfRulesPanel = new() { Spacing = 8 };
    private readonly Grid _previewCalendarGrid = new();
    private readonly TextBlock _previewMonthLabel = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _sources = new() { MinWidth = 180, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _pdfBtn = new();
    private readonly Button _openPdfOnlyBtn = new();
    private readonly Button _pdfRefreshBtn = new();
    private readonly Button _prevPgBtn = UiHelpers.IconButton("\uE76B");
    private readonly Button _nextPgBtn = UiHelpers.IconButton("\uE76C");
    private readonly Button _prevMonthBtn = UiHelpers.IconButton("\uE76B");
    private readonly Button _nextMonthBtn = UiHelpers.IconButton("\uE76C");
    private readonly TextBlock _previewCalHeading = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private readonly HashSet<Guid> _reviewing = [];
    private int _filterVersion;
    private int _filterOffset;
    private int _previewVersion;
    private int _reloadVersion;
    private int _pdfReloadVersion;
    private List<InboxMessageDto> _messages = [];
    private readonly HashSet<Guid> _mailOperations = [];
    private MailBatch? _batch;
    private Dictionary<Guid, EmailGroupRowVm> _batchRows = [];
    private List<AiProposalDto> _pdfPending = [];
    private int _documentVersion;
    private int _pageRenderVersion;
    private PdfDocument? _pdfDoc;
    private InMemoryRandomAccessStream? _pdfStream;
    private Guid? _selectedEmailGroupKey;
    private EmailGroupRowVm? _displayedGroup;
    private Guid? _selectedTrace;
    private Guid? _loadedTrace;
    private bool _bindingSources;
    private bool _choosingPdf;
    private List<AiLoggedFileDto> _pageFiles = [];
    private uint _currentPdfPage;
    private DateOnly _previewMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private List<AiProposalDto> _allPending = [];

    private int _contentVersion;
    private const int MaxContentCacheEntries = 40;
    private readonly Dictionary<Guid, InboxMessageContentDto> _contentCache = [];
    private readonly Queue<Guid> _contentCacheOrder = [];
    private bool _showOriginalForCurrent;
    private uint PageCount => _pdfDoc?.PageCount ?? (uint)_pageFiles.Count;
    private IEnumerable<AiProposalDto> PdfRules => _pdfPending.Where(p =>
        p.SourceType == AiSourceKind.AcademicCalendarPdf && (p.TraceId ?? p.Id) == _selectedTrace);

    public AiInboxPage(AppWindowContext ctx, Window ownerWindow)
    {
        _ctx = ctx;
        _ownerWindow = ownerWindow;
        InitializeComponent();
        UiHelpers.AddFindShortcut(this, FocusMailFind);

        PdfView = BuildPdfView();
        Vm.IsSyncing = _ctx.Maintenance.IsMailSyncing;
        _ctx.MailSyncStateChanged += async () =>
        {
            Vm.IsSyncing = _ctx.Maintenance.IsMailSyncing;
            if (IsLoaded && !Vm.IsSyncing) await ReloadAsync();
        };
        _ctx.I18n.LanguageChanged += Localize;
        Unloaded += (_, _) =>
        {
            CloseMailFind();
            ResetDocument();
            _contentCache.Clear();
            _contentCacheOrder.Clear();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (EmailQueueList.SelectedItem is EmailGroupRowVm selectedGroup)
                ShowEmailGroupDetail(selectedGroup);
        };
        PdfView.ActualThemeChanged += async (_, _) =>
        {
            if (PdfView.Visibility != Visibility.Visible) return;
            RenderPdfRules();
            await RenderPreviewCalendarAsync();
        };
        Localize();
    }

    private Grid BuildPdfView()
    {
        _pdfBtn.Style = UiHelpers.AppStyle("AccentButtonStyle");
        _pdfBtn.Click += async (_, _) => await PickAndParsePdfAsync();
        _openPdfOnlyBtn.Click += async (_, _) => await PickPdfForLocalPreviewAsync();
        _pdfRefreshBtn.Click += async (_, _) => await ReloadAsync(pdfOnly: true);
        _prevPgBtn.Click += async (_, _) => { if (PageCount > 0 && _currentPdfPage > 0) await RenderPdfPageAsync(_currentPdfPage - 1); };
        _nextPgBtn.Click += async (_, _) => { if (_currentPdfPage + 1 < PageCount) await RenderPdfPageAsync(_currentPdfPage + 1); };
        _prevMonthBtn.Click += async (_, _) => { _previewMonth = _previewMonth.AddMonths(-1); await RenderPreviewCalendarAsync(); };
        _nextMonthBtn.Click += async (_, _) => { _previewMonth = _previewMonth.AddMonths(1); await RenderPreviewCalendarAsync(); };

        UiHelpers.SetAutomation(_pdfBtn, "PdfParseButton");
        UiHelpers.SetAutomation(_openPdfOnlyBtn, "PdfPreviewLocalButton");
        UiHelpers.SetAutomation(_pdfRefreshBtn, "PdfRefreshButton");
        UiHelpers.SetAutomation(_prevPgBtn, "PdfPrevPageButton");
        UiHelpers.SetAutomation(_nextPgBtn, "PdfNextPageButton");
        UiHelpers.SetAutomation(_prevMonthBtn, "PdfPrevMonthButton");
        UiHelpers.SetAutomation(_nextMonthBtn, "PdfNextMonthButton");
        UiHelpers.SetAutomation(_pdfImage, "PdfPagePreviewImage");

        _sources.SelectionChanged += async (_, _) =>
        {
            if (_bindingSources || _sources.SelectedItem is not ComboBoxItem { Tag: Guid trace } || trace == _selectedTrace) return;
            _selectedTrace = trace;
            await ShowPdfSourceAsync(true);
        };

        var pdfViewerCard = new Border
        {
            Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(8)
        };
        var pdfViewerGrid = new Grid { RowSpacing = 8 };
        pdfViewerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pdfViewerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var navRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _prevPgBtn, _pdfPageLabel, _nextPgBtn, _sources } };
        pdfViewerGrid.Children.Add(new ScrollViewer { HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = navRow });
        var imgScroll = new ScrollViewer { Content = _pdfImage, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(imgScroll, 1);
        pdfViewerGrid.Children.Add(imgScroll);
        pdfViewerCard.Child = pdfViewerGrid;

        var rulesScroll = new ScrollViewer { Content = _pdfRulesPanel, Padding = new Thickness(0, 0, 8, 8) };

        var topSplit = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        topSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        topSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topSplit.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        topSplit.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        topSplit.Children.Add(pdfViewerCard);
        Grid.SetColumn(rulesScroll, 1);
        topSplit.Children.Add(rulesScroll);
        topSplit.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 720;
            if (narrow)
            {
                topSplit.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                topSplit.ColumnDefinitions[1].Width = new GridLength(0);
                topSplit.RowDefinitions[0].Height = new GridLength(280);
                topSplit.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(rulesScroll, 1);
                Grid.SetColumn(rulesScroll, 0);
            }
            else
            {
                topSplit.ColumnDefinitions[0].Width = new GridLength(1.1, GridUnitType.Star);
                topSplit.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
                topSplit.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                topSplit.RowDefinitions[1].Height = new GridLength(0);
                Grid.SetRow(rulesScroll, 0);
                Grid.SetColumn(rulesScroll, 1);
            }
        };

        var prevCalCard = new Border
        {
            Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(12)
        };
        var calRoot = new Grid { RowSpacing = 8 };
        calRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        calRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var calHdr = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _previewCalHeading, _prevMonthBtn, _previewMonthLabel, _nextMonthBtn } };
        calRoot.Children.Add(calHdr);
        Grid.SetRow(_previewCalendarGrid, 1);
        calRoot.Children.Add(_previewCalendarGrid);
        prevCalCard.Child = calRoot;

        var pdfRoot = new Grid { RowSpacing = 12 };
        pdfRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.15, GridUnitType.Star) });
        pdfRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.85, GridUnitType.Star) });
        pdfRoot.Children.Add(topSplit);
        Grid.SetRow(prevCalCard, 1);
        pdfRoot.Children.Add(prevCalCard);

        var review = new Grid { RowSpacing = 8 };
        review.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        review.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        review.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _pdfBtn, _openPdfOnlyBtn, _pdfRefreshBtn } });
        Grid.SetRow(pdfRoot, 1);
        review.Children.Add(pdfRoot);
        return review;
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        Vm.SyncMailText = lang.Get("Ai.SyncMail");
        Vm.SendAllText = lang.Get("Ai.SendAll");
        Vm.StopBatchText = lang.Get("Ai.StopBatch");
        Vm.ImportEmlText = lang.Get("Ai.ImportEml");
        Vm.RefreshText = lang.Get("Common.Refresh");
        Vm.EmailTabText = lang.Get("Ai.EmailTab");
        Vm.FilteredTabText = lang.Get("Ai.Filtered");
        Vm.FilteredNoteText = lang.Get("Ai.FilteredNote");
        Vm.LoadMoreText = lang.Get("Common.LoadMore");
        Vm.EmptyEmailText = lang.Get("Ai.NoPendingEmails");
        Vm.EmptyFilteredText = lang.Get("Ai.NoFilteredMail");
        UiHelpers.SetAutomation(FindMailButton, "MailFind", lang.Get("Ai.Find"), alsoToolTip: true);
        UiHelpers.SetAutomation(FindMailBox, "MailFindInput", lang.Get("Ai.FindHeaders"), alsoToolTip: true);
        UiHelpers.SetAutomation(PreviousMatch, "MailPreviousMatch", lang.Get("Ai.FindPrevious"), alsoToolTip: true);
        UiHelpers.SetAutomation(NextMatch, "MailNextMatch", lang.Get("Ai.FindNext"), alsoToolTip: true);
        FindMailBox.PlaceholderText = lang.Get("Ai.FindHeaders");

        UiHelpers.SetAutomation(_sources, "PdfSourceCombo", lang.Get("Ai.PdfSource"));
        _pdfBtn.Content = lang.Get("Ai.ParsePdf");
        _pdfRefreshBtn.Content = lang.Get("Common.Refresh");
        _openPdfOnlyBtn.Content = lang.Get("Ai.PreviewLocalPdf");
        _previewCalHeading.Text = lang.Get("Ai.PreviewCalendar");
        UiHelpers.Label(_prevPgBtn, lang.Get("Ai.PrevPage"));
        UiHelpers.Label(_nextPgBtn, lang.Get("Ai.NextPage"));
        UiHelpers.Label(_prevMonthBtn, lang.Get("Calendar.Previous"));
        UiHelpers.Label(_nextMonthBtn, lang.Get("Calendar.Next"));
        UiHelpers.SetAutomation(_pdfImage, "PdfPagePreviewImage", lang.Get("Ai.PdfPreviewAlt"));
        RenderEmailProposals();
    }

    private void OnEmailSplitSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 580;
        if (narrow)
        {
            EmailQueueCol.MaxWidth = double.PositiveInfinity;
            EmailQueueCol.Width = new GridLength(1, GridUnitType.Star);
            EmailDetailCol.Width = new GridLength(0);
            EmailQueueRow.Height = new GridLength(220);
            EmailDetailRow.Height = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(EmailDetailPane, 1);
            Grid.SetColumn(EmailDetailPane, 0);
        }
        else
        {
            EmailQueueCol.MaxWidth = 380;
            EmailQueueCol.Width = new GridLength(0.36, GridUnitType.Star);
            EmailDetailCol.Width = new GridLength(0.64, GridUnitType.Star);
            EmailQueueRow.Height = new GridLength(1, GridUnitType.Star);
            EmailDetailRow.Height = new GridLength(0);
            Grid.SetRow(EmailDetailPane, 0);
            Grid.SetColumn(EmailDetailPane, 1);
        }
        if (narrow != (e.PreviousSize.Width < 580))
            DispatcherQueue.TryEnqueue(ShowSelectedMail);
    }

    private void ShowSelectedMail()
    {
        if (EmailQueueList.IsLoaded && EmailQueueList.SelectedItem is EmailGroupRowVm item)
            EmailQueueList.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
    }

    private async void OnMailTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (EmailTabRoot is null || FilteredPanel is null) return;
        var isFiltered = ReferenceEquals(sender.SelectedItem, FilteredTabItem);
        Vm.IsInboxActive = !isFiltered;
        EmailTabRoot.Visibility = isFiltered ? Visibility.Collapsed : Visibility.Visible;
        FilteredPanel.Visibility = isFiltered ? Visibility.Visible : Visibility.Collapsed;
        if (isFiltered) await LoadFilteredAsync(true);
    }

    private async void OnSyncMailClick(object sender, RoutedEventArgs e) => await SyncAllMailAsync();
    private async void OnImportEmlClick(object sender, RoutedEventArgs e) => await PickAndIngestEmlAsync();
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async void OnLoadMoreFilteredClick(object sender, RoutedEventArgs e) => await LoadFilteredAsync(false);

    private void OnEmailSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EmailQueueList.SelectedItem is EmailGroupRowVm row)
        {
            if (_selectedEmailGroupKey != row.GroupKey)
                _showOriginalForCurrent = false;
            _selectedEmailGroupKey = row.GroupKey;
            ShowEmailGroupDetail(row);
        }
    }

    private async Task LoadFilteredAsync(bool reset)
    {
        if (_ctx.Api is null) return;
        var version = ++_filterVersion;
        MoreFilteredButton.IsEnabled = false;
        try
        {
            const int size = 50;
            var offset = reset ? 0 : _filterOffset;
            var page = await _ctx.Api.ListFilteredMailAsync(offset, size + 1);
            if (version != _filterVersion) return;
            if (reset) Vm.FilteredMails.Clear();
            var lang = _ctx.I18n;
            foreach (var mail in page.Take(size))
            {
                var mailbox = mail.Email ?? (Guid.TryParse(mail.AccountId, out _)
                    ? lang.Get("Ai.RemovedMailbox")
                    : lang.Get("Ai.ManualImport"));
                var reason = mail.Field switch
                {
                    "manual" => lang.Get("Ai.ReasonManual"),
                    "sender" => lang.Get("Ai.ReasonSender"),
                    "subject" => lang.Get("Ai.ReasonSubject"),
                    "legacy_unmatched" => lang.Get("Ai.ReasonLegacyUnmatched"),
                    _ => lang.Get("Ai.ReasonLegacy")
                };
                Vm.FilteredMails.Add(new FilteredMailRowVm
                {
                    MessageId = mail.MessageId,
                    CanRestore = mail.Field == "manual",
                    RestoreText = lang.Get("Ai.Restore"),
                    Subject = string.IsNullOrWhiteSpace(mail.Subject) ? lang.Get("Ai.NoSubject") : mail.Subject,
                    Meta = $"{mail.Sender}  →  {mailbox}     {lang.FormatDateTime(mail.ProcessedAt)}",
                    Reason = $"{reason}   {mail.MatchedRule}"
                });
            }
            _filterOffset = offset + Math.Min(size, page.Count);
            Vm.HasMoreFiltered = page.Count > size;
            Vm.IsFilteredEmpty = Vm.FilteredMails.Count == 0;
        }
        catch (Exception ex) { if (version == _filterVersion) _ctx.Notify(ex.Message, true); }
        finally { if (version == _filterVersion) MoreFilteredButton.IsEnabled = true; }
    }

    public void SuspendModule() => _batch?.Stop();

    public async Task ReloadAsync(bool pdfOnly = false)
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
        if (_ctx.Api is null) return;
        var version = pdfOnly ? ++_pdfReloadVersion : ++_reloadVersion;
        bool Current() => version == (pdfOnly ? _pdfReloadVersion : _reloadVersion);
        if (!pdfOnly)
        {
            Vm.IsSyncing = _ctx.Maintenance.IsMailSyncing;
            Vm.IsRefreshing = true;
        }
        try
        {
            if (!pdfOnly && ReferenceEquals(MailTabs.SelectedItem, FilteredTabItem))
                await LoadFilteredAsync(true);
            if (!Current()) return;
            if (!pdfOnly)
            {
                var inbox = _ctx.Api.ListInboxMessagesAsync();
                var pending = _ctx.Api.ListAiProposalsAsync("PENDING");
                await Task.WhenAll(inbox, pending);
                if (!Current()) return;
                _messages = await inbox;
                _allPending = await pending;
                var validIds = _messages.Select(m => m.MessageId).ToHashSet();
                foreach (var staleId in _contentCache.Keys.Where(id => !validIds.Contains(id)).ToList())
                    _contentCache.Remove(staleId);
                RenderEmailProposals();
            }
            else
            {
                var proposals = await _ctx.Api.ListAiProposalsAsync("PENDING");
                if (!Current()) return;
                _pdfPending = proposals;
                var previous = _selectedTrace;
                var docs = proposals.Where(p => p.SourceType == AiSourceKind.AcademicCalendarPdf)
                    .GroupBy(p => p.TraceId ?? p.Id).Select(g => g.First()).OrderByDescending(p => p.CreatedAt).ToList();
                _bindingSources = true;
                try
                {
                    _sources.Items.Clear();
                    foreach (var doc in docs)
                    {
                        var key = doc.TraceId ?? doc.Id;
                        _sources.Items.Add(new ComboBoxItem { Tag = key, Content = $"{doc.SourceRef} · {_ctx.I18n.FormatDateTime(doc.CreatedAt)}" });
                    }
                    var selected = docs.FirstOrDefault(p => (p.TraceId ?? p.Id) == previous) ?? docs.FirstOrDefault();
                    _selectedTrace = selected?.TraceId ?? selected?.Id;
                    _sources.SelectedIndex = selected is null ? -1 : docs.IndexOf(selected);
                    _sources.Visibility = docs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                }
                finally { _bindingSources = false; }
                await ShowPdfSourceAsync(previous != _selectedTrace);
            }
        }
        catch (Exception ex) { if (Current()) _ctx.Notify(ex.Message, true); }
        finally { if (!pdfOnly && Current()) Vm.IsRefreshing = false; }
    }

    private bool FocusMailFind()
    {
        if (!Vm.IsInboxActive || !IsLoaded) return false;
        FindMailButton.IsChecked = true;
        FindMailBar.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!FindMailBox.IsLoaded || FindMailBar.Visibility != Visibility.Visible) return;
            FindMailBox.Focus(FocusState.Keyboard);
            FindMailBox.SelectAll();
        });
        return true;
    }

    private void CloseMailFind()
    {
        FindMailButton.IsChecked = false;
        FindMailBox.Text = "";
        FindMailBar.Visibility = Visibility.Collapsed;
    }

    private void OnFindMailClick(object sender, RoutedEventArgs e)
    {
        if (FindMailButton.IsChecked == true) FocusMailFind();
        else CloseMailFind();
    }

    private void OnFindMailChanged(object sender, TextChangedEventArgs e) => UpdateFindCount();

    private void UpdateFindCount()
    {
        var count = Vm.FindHeaders(FindMailBox.Text, EmailQueueList.SelectedIndex).Count;
        PreviousMatch.IsEnabled = NextMatch.IsEnabled = count > 0;
        Vm.EmailListHeader = string.IsNullOrWhiteSpace(FindMailBox.Text)
            ? _ctx.I18n.Format("Ai.EmailListHeader", Vm.EmailGroups.Count)
            : _ctx.I18n.Format("Ai.FindCount", count);
    }

    private void OnFindMailKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            SelectMatch(forward: true);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            CloseMailFind();
            FindMailButton.Focus(FocusState.Keyboard);
        }
    }

    private void OnMailMatchClick(object sender, RoutedEventArgs e) => SelectMatch(ReferenceEquals(sender, NextMatch));

    private void SelectMatch(bool forward)
    {
        var matches = Vm.FindHeaders(FindMailBox.Text, EmailQueueList.SelectedIndex);
        var index = forward ? matches.Next : matches.Previous;
        if (index < 0) return;
        EmailQueueList.SelectedIndex = index;
        ShowSelectedMail();
        EmailDetailScroll.ChangeView(null, 0, null, true);
    }

    private void OnNextPendingClick(object sender, RoutedEventArgs e)
    {
        var next = Vm.NextPendingIndex(EmailQueueList.SelectedIndex);
        if (next < 0) return;
        _showOriginalForCurrent = false;
        if (next == EmailQueueList.SelectedIndex) ShowEmailGroupDetail(Vm.EmailGroups[next]);
        else EmailQueueList.SelectedIndex = next;
        ShowSelectedMail();
        EmailDetailScroll.ChangeView(null, 0, null, true);
    }

    private void RenderEmailProposals()
    {
        var lang = _ctx.I18n;
        var pending = AiInboxViewModel.PendingByTrace(_allPending);
        var rows = new List<EmailGroupRowVm>(_messages.Count);
        foreach (var mail in _messages)
        {
            var items = pending[mail.TraceId].ToList();
            var conflicts = items.Sum(x => x.Conflicts.Count);
            var busy = mail.Sending || _mailOperations.Contains(mail.MessageId);
            var meta = busy ? lang.Get("Ai.ProcessingMail")
                : !mail.TraceId.HasValue ? lang.Get(mail.Attempted ? "Ai.MailFailed" : "Ai.NotSent")
                : items.Count == 0 ? lang.Get("Ai.Parsed")
                : conflicts > 0 ? lang.Format("Ai.EmailGroupMetaConflicts", items.Count, conflicts)
                : lang.Format("Ai.EmailGroupMeta", items.Count);
            rows.Add(new EmailGroupRowVm
            {
                GroupKey = mail.MessageId,
                Subject = string.IsNullOrWhiteSpace(mail.Subject) ? lang.Get("Ai.NoSubject") : mail.Subject,
                Sender = string.IsNullOrWhiteSpace(mail.Sender) ? lang.Get("Ai.UnknownSender") : mail.Sender,
                Meta = meta,
                Summary = mail.Summary,
                CreatedAt = mail.ProcessedAt,
                TraceId = mail.TraceId,
                HasSource = mail.HasSource,
                HasAudit = mail.HasAudit,
                Busy = busy,
                BatchLocked = Vm.IsBatchRunning,
                Attempted = mail.Attempted || mail.TraceId.HasValue,
                FirstSendText = lang.Get("Ai.Send"),
                RetryText = lang.Get("Ai.Resend"),
                ExcludeText = lang.Get("Ai.Exclude"),
                PendingHint = lang.Format("Ai.PendingHint", items.Count),
                Proposals = items
            });
        }
        Vm.HasUnsent = _mailOperations.Count == 0 && _messages.Any(MailBatch.Eligible);
        _batchRows = Vm.IsBatchRunning ? rows.ToDictionary(r => r.GroupKey) : [];
        Vm.EmailGroups.ReplaceAll(rows);
        Vm.PendingCount = rows.Sum(row => row.PendingCount);
        Vm.PendingText = lang.Format("Ai.EmailGroupMeta", Vm.PendingCount);
        Vm.NextPendingHint = lang.Get("Ai.NextPending");
        UpdateFindCount();
        Vm.IsEmailEmpty = Vm.EmailGroups.Count == 0;

        if (Vm.EmailGroups.Count == 0)
        {
            _selectedEmailGroupKey = null;
            _displayedGroup = null;
            EmailDetailPanel.Children.Clear();
            return;
        }

        var selectedIdx = _selectedEmailGroupKey.HasValue
            ? Vm.EmailGroups.ToList().FindIndex(r => r.GroupKey == _selectedEmailGroupKey.Value)
            : -1;
        if (selectedIdx < 0) selectedIdx = 0;

        var selected = Vm.EmailGroups[selectedIdx];
        _selectedEmailGroupKey = selected.GroupKey;
        EmailQueueList.SelectedIndex = selectedIdx;
        if (!ReferenceEquals(_displayedGroup, selected)) ShowEmailGroupDetail(selected);
    }

    private void ShowEmailGroupDetail(EmailGroupRowVm group)
    {
        _displayedGroup = group;
        _contentVersion++;
        var lang = _ctx.I18n;
        EmailDetailPanel.Children.Clear();

        var headerSp = new StackPanel { Spacing = 8 };
        headerSp.Children.Add(new TextBlock
        {
            Text = group.Subject,
            FontWeight = FontWeights.SemiBold,
            Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        var senderMeta = UiHelpers.CreateSecondaryText(
            $"{lang.Format("Ai.SenderLabel", group.Sender)}  ·  {lang.FormatDateTime(group.CreatedAt)}",
            caption: true,
            this);
        senderMeta.IsTextSelectionEnabled = true;
        headerSp.Children.Add(senderMeta);

        if (!string.IsNullOrWhiteSpace(group.Summary))
        {
            headerSp.Children.Add(new TextBlock
            {
                Text = group.Summary,
                Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var send = new Button
        {
            Content = group.SendText,
            IsEnabled = group.CanSend,
            Style = UiHelpers.AppStyle("AccentButtonStyle")
        };
        var sendHint = !group.HasSource ? "Ai.SourceUnavailable"
            : group.Attempted ? "Ai.ResendHint" : "Ai.SendHint";
        ToolTipService.SetToolTip(send, lang.Get(sendHint));
        UiHelpers.SetAutomation(send, "MailDetailSendButton", group.SendText);
        send.Click += async (_, _) => await ProcessMessageAsync(group, false);

        var exclude = new Button { Content = group.ExcludeText, IsEnabled = group.CanExclude };
        UiHelpers.SetAutomation(exclude, "MailDetailExcludeButton", group.ExcludeText);
        exclude.Click += async (_, _) => await ProcessMessageAsync(group, true);

        actions.Children.Add(send);
        actions.Children.Add(exclude);

        if (group.HasAudit && group.TraceId.HasValue)
        {
            var traceBtn = new Button { Content = lang.Get("Ai.OpenTrace") };
            UiHelpers.SetAutomation(traceBtn, $"OpenTrace_{group.GroupKey:N}");
            traceBtn.Click += (_, _) => _ctx.JumpToAiTrace(group.TraceId.Value);
            actions.Children.Add(traceBtn);
        }

        headerSp.Children.Add(actions);
        EmailDetailPanel.Children.Add(headerSp);

        EmailDetailPanel.Children.Add(new Border
        {
            Height = 1,
            Background = UiHelpers.Theme("CardStrokeColorDefaultBrush", this)
        });

        var contentHost = new StackPanel { Spacing = 12 };

        void RenderProposalsView()
        {
            _contentVersion++;
            contentHost.Children.Clear();
            foreach (var p in group.Proposals)
                contentHost.Children.Add(BuildEmailProposalCard(p));
        }

        void RenderOriginalView()
        {
            contentHost.Children.Clear();
            _ = LoadAndRenderOriginalEmailAsync(group, contentHost);
        }

        if (group.Proposals.Count > 0)
        {
            var modeBar = new SelectorBar();
            UiHelpers.SetAutomation(modeBar, "MailDetailModeSelectorBar", lang.Get("Ai.ProposalsTab"));
            var proposalsItem = new SelectorBarItem
            {
                Text = lang.Format("Ai.ProposalsTabCount", group.Proposals.Count),
                IsSelected = !_showOriginalForCurrent
            };
            var originalItem = new SelectorBarItem
            {
                Text = lang.Get("Ai.OriginalMailTab"),
                IsSelected = _showOriginalForCurrent
            };
            UiHelpers.SetAutomation(proposalsItem, "MailDetailProposalsTab");
            UiHelpers.SetAutomation(originalItem, "MailDetailOriginalTab");
            modeBar.Items.Add(proposalsItem);
            modeBar.Items.Add(originalItem);

            var suppressMode = false;
            modeBar.SelectionChanged += (_, _) =>
            {
                if (suppressMode) return;
                _showOriginalForCurrent = ReferenceEquals(modeBar.SelectedItem, originalItem);
                if (_showOriginalForCurrent) RenderOriginalView();
                else RenderProposalsView();
            };

            EmailDetailPanel.Children.Add(modeBar);
            EmailDetailPanel.Children.Add(contentHost);

            suppressMode = true;
            modeBar.SelectedItem = _showOriginalForCurrent ? originalItem : proposalsItem;
            suppressMode = false;

            if (_showOriginalForCurrent) RenderOriginalView();
            else RenderProposalsView();
        }
        else
        {
            EmailDetailPanel.Children.Add(new TextBlock
            {
                Text = lang.Get("Ai.OriginalMailTab"),
                Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle")
            });
            EmailDetailPanel.Children.Add(contentHost);
            RenderOriginalView();
        }
    }

    private async Task LoadAndRenderOriginalEmailAsync(EmailGroupRowVm group, StackPanel host)
    {
        var version = ++_contentVersion;
        var lang = _ctx.I18n;

        if (!group.HasSource)
        {
            host.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Informational,
                Message = lang.Get("Ai.SourceUnavailable")
            });
            return;
        }

        if (_contentCache.TryGetValue(group.GroupKey, out var cached))
        {
            RenderOriginalEmail(cached, host, version);
            return;
        }

        if (_ctx.Api is null) return;

        var loadingRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        loadingRow.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
        loadingRow.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Common.Loading"), caption: true, this));
        host.Children.Add(loadingRow);

        try
        {
            var content = await _ctx.Api.GetInboxMessageContentAsync(group.GroupKey);
            if (version != _contentVersion || _selectedEmailGroupKey != group.GroupKey || !host.IsLoaded)
                return;
            if (!_contentCache.ContainsKey(group.GroupKey))
            {
                while (_contentCache.Count >= MaxContentCacheEntries && _contentCacheOrder.TryDequeue(out var oldest))
                    _contentCache.Remove(oldest);
                _contentCacheOrder.Enqueue(group.GroupKey);
            }
            _contentCache[group.GroupKey] = content;
            host.Children.Clear();
            RenderOriginalEmail(content, host, version);
        }
        catch (Exception ex)
        {
            if (version != _contentVersion || _selectedEmailGroupKey != group.GroupKey || !host.IsLoaded)
                return;
            host.Children.Clear();
            host.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Error,
                Message = ex.Message
            });
        }
    }

    private void RenderOriginalEmail(InboxMessageContentDto content, StackPanel host, int version)
    {
        var lang = _ctx.I18n;
        var metaSp = new StackPanel { Spacing = 2 };
        if (content.To.Count > 0)
        {
            var toTb = UiHelpers.CreateSecondaryText(lang.Format("Ai.ToLabel", string.Join(", ", content.To)), caption: true, this);
            toTb.IsTextSelectionEnabled = true;
            metaSp.Children.Add(toTb);
        }
        if (content.Cc.Count > 0)
        {
            var ccTb = UiHelpers.CreateSecondaryText(lang.Format("Ai.CcLabel", string.Join(", ", content.Cc)), caption: true, this);
            ccTb.IsTextSelectionEnabled = true;
            metaSp.Children.Add(ccTb);
        }
        if (!string.IsNullOrWhiteSpace(content.Date) && DateTimeOffset.TryParse(content.Date, out var parsedDate))
        {
            var dtTb = UiHelpers.CreateSecondaryText(lang.FormatDateTime(parsedDate), caption: true, this);
            dtTb.IsTextSelectionEnabled = true;
            metaSp.Children.Add(dtTb);
        }
        if (metaSp.Children.Count > 0)
            host.Children.Add(metaSp);

        if (content.Attachments.Count > 0)
        {
            var attSp = new StackPanel { Spacing = 4 };
            attSp.Children.Add(UiHelpers.CreateSecondaryText(lang.Format("Ai.AttachmentsLabel", content.Attachments.Count), caption: true, this));
            var chips = new StackPanel { Spacing = 4 };
            foreach (var att in content.Attachments)
            {
                var sizeText = att.ByteSize >= 1024 * 1024
                    ? $"{att.ByteSize / (1024.0 * 1024.0):F1} MB"
                    : att.ByteSize >= 1024
                        ? $"{att.ByteSize / 1024.0:F1} KB"
                        : $"{att.ByteSize} B";
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = att.IsImage ? "\uEB9F" : "\uE723", FontSize = 13, Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", this) },
                        new TextBlock { Text = $"{att.Name} ({sizeText})", Style = UiHelpers.AppStyle("CaptionTextBlockStyle"), IsTextSelectionEnabled = true }
                    }
                };
                chips.Children.Add(new Border
                {
                    Background = UiHelpers.Theme("LayerFillColorDefaultBrush", this),
                    BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                    BorderThickness = new Thickness(1),
                    CornerRadius = UiHelpers.ControlRadius,
                    Padding = new Thickness(8, 4, 8, 4),
                    Child = row
                });
            }
            attSp.Children.Add(chips);
            host.Children.Add(attSp);
        }

        var bodyStack = new StackPanel { Spacing = 8 };
        if (string.IsNullOrWhiteSpace(content.BodyText))
        {
            bodyStack.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Ai.EmptyEmailBody"), caption: false, this));
        }
        else
        {
            bodyStack.Children.Add(new TextBlock
            {
                Text = content.BodyText,
                Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            if (content.IsTruncated)
                bodyStack.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Ai.EmailBodyTruncated"), caption: true, this));
        }

        var bodyCard = new Border
        {
            Background = UiHelpers.Theme("LayerFillColorDefaultBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.ControlRadius,
            Padding = new Thickness(14, 12, 14, 12),
            Child = bodyStack
        };
        UiHelpers.SetAutomation(bodyCard, "MailOriginalBodyCard");
        host.Children.Add(bodyCard);

        var previewImages = content.Attachments.Where(a => a.IsImage && a.ByteSize <= 4 * 1024 * 1024).Take(6).ToList();
        if (previewImages.Count > 0 && _ctx.Api is not null)
        {
            var imgPanel = new StackPanel { Spacing = 8 };
            host.Children.Add(imgPanel);
            _ = LoadInlineImagePreviewsAsync(content.MessageId, previewImages, imgPanel, version);
        }
    }

    private async Task LoadInlineImagePreviewsAsync(
        Guid messageId,
        List<InboxMessageAttachmentDto> images,
        StackPanel imgPanel,
        int version)
    {
        if (_ctx.Api is null) return;
        foreach (var att in images)
        {
            if (version != _contentVersion || _selectedEmailGroupKey != messageId || !imgPanel.IsLoaded)
                return;
            try
            {
                var (bytes, _) = await _ctx.Api.GetInboxMessageAttachmentBytesAsync(messageId, att.Index);
                if (version != _contentVersion || _selectedEmailGroupKey != messageId || !imgPanel.IsLoaded)
                    return;
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bmp = new BitmapImage { DecodePixelHeight = 840 };
                await bmp.SetSourceAsync(stream);
                if (version != _contentVersion || _selectedEmailGroupKey != messageId || !imgPanel.IsLoaded)
                    return;
                var img = new Image
                {
                    Source = bmp,
                    MaxHeight = 420,
                    Stretch = Stretch.Uniform
                };
                UiHelpers.SetAutomation(img, $"MailAttachmentImage_{att.Index}", att.Name);
                imgPanel.Children.Add(new Border
                {
                    Background = UiHelpers.Theme("LayerFillColorDefaultBrush", this),
                    BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                    BorderThickness = new Thickness(1),
                    CornerRadius = UiHelpers.ControlRadius,
                    Padding = new Thickness(8),
                    Child = new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            img,
                            UiHelpers.CreateSecondaryText(att.Name, caption: true, this)
                        }
                    }
                });
            }
            catch
            {
                // Skip undecodable image attachments silently without breaking body display.
            }
        }
    }

    private string ActionTypeLabel(ProposalActionPayload action)
    {
        var lang = _ctx.I18n;
        return action switch
        {
            CreateExamProposalAction => lang.Get("Entity.Exam"),
            CreateActivityProposalAction => lang.Get("Entity.Activity"),
            CreatePersonalEventProposalAction => lang.Get("Entity.PersonalEvent"),
            SingleClassOverrideProposalAction { Kind: CancelInstanceOverride } => lang.Get("Form.CancelThisClass"),
            SingleClassOverrideProposalAction { Kind: RescheduleInstanceOverride } => lang.Get("Form.RescheduleThisClass"),
            SingleClassOverrideProposalAction { Kind: ModifyLocationInstanceOverride } => lang.Get("Form.ChangeRoomThisClass"),
            SingleClassOverrideProposalAction => lang.Get("Form.SingleClassOverride"),
            _ => lang.Get("Entity.PersonalEvent")
        };
    }

    private Border BuildEmailProposalCard(AiProposalDto p)
    {
        var lang = _ctx.I18n;
        var cardBody = new StackPanel { Spacing = 10 };

        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        tagRow.Children.Add(new Border
        {
            Background = UiHelpers.Theme("SubtleFillColorSecondaryBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.ControlRadius,
            Padding = new Thickness(8, 2, 8, 2),
            Child = new TextBlock
            {
                Text = ActionTypeLabel(p.Action),
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold
            }
        });
        cardBody.Children.Add(tagRow);

        if (!string.IsNullOrWhiteSpace(p.EvidenceQuote))
        {
            var quote = UiHelpers.CreateSecondaryText($"“{p.EvidenceQuote}”", caption: true, this);
            quote.FontStyle = FontStyle.Italic;
            quote.IsTextSelectionEnabled = true;
            cardBody.Children.Add(quote);
        }

        var conflicts = new StackPanel { Spacing = 4 };
        cardBody.Children.Add(conflicts);
        void Warn(string message, bool invalid = false)
        {
            conflicts.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = invalid ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                Message = invalid ? message : $"{lang.Get("Ai.ConflictWarning")}  {message}"
            });
        }
        foreach (var c in p.Conflicts)
            Warn($"{lang.FormatDate(c.Date)} {lang.FormatTime(c.StartTime)}–{lang.FormatTime(c.EndTime)} · {c.ConflictingTitle}");

        var draft = JsonSerializer.Deserialize<ProposalActionPayload>(
            JsonSerializer.Serialize(p.Action, DaemonJson.Options), DaemonJson.Options)!;
        Func<ProposalActionPayload> buildEdited = () => draft;
        var approveBtn = new Button { Content = lang.Get("Ai.Approve"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        var editApproveBtn = new Button { Content = lang.Get("Ai.EditAndApprove"), IsEnabled = false };

        void MarkDirty()
        {
            approveBtn.IsEnabled = false;
            editApproveBtn.IsEnabled = true;
        }

        TextBox TextField(string key, string? value)
        {
            var box = new TextBox { Header = lang.Get(key), Text = value ?? string.Empty };
            UiHelpers.SetAutomation(box, $"Proposal_{key}_{p.Id:N}");
            box.TextChanged += (_, _) => MarkDirty();
            cardBody.Children.Add(box);
            return box;
        }

        void EditSchedule(string? title, DateOnly? date, TimeOnly? start, TimeOnly? end, string? location,
            bool allDay, Action<string, DateOnly, TimeOnly?, TimeOnly?, string?> apply, Guid? movedSlot = null)
        {
            var titleBox = title is null ? null : TextField("Form.Title", title);
            var datePicker = new CalendarDatePicker { Header = lang.Get("Form.StartDate"), Date = UiHelpers.DateOnlyToPicker(date), HorizontalAlignment = HorizontalAlignment.Stretch };
            UiHelpers.SetAutomation(datePicker, $"ProposalDate_{p.Id:N}");
            cardBody.Children.Add(datePicker);
            TimePicker? stPicker = null;
            TimePicker? etPicker = null;
            if (!allDay)
            {
                stPicker = new TimePicker { Header = lang.Get("Form.StartTime"), ClockIdentifier = "24HourClock", SelectedTime = UiHelpers.TimeOnlyToPicker(start), HorizontalAlignment = HorizontalAlignment.Stretch };
                etPicker = new TimePicker { Header = lang.Get("Form.EndTime"), ClockIdentifier = "24HourClock", SelectedTime = UiHelpers.TimeOnlyToPicker(end), HorizontalAlignment = HorizontalAlignment.Stretch };
                UiHelpers.SetAutomation(stPicker, $"ProposalStart_{p.Id:N}");
                UiHelpers.SetAutomation(etPicker, $"ProposalEnd_{p.Id:N}");
                cardBody.Children.Add(stPicker);
                cardBody.Children.Add(etPicker);
            }
            var locBox = TextField("Form.Location", location);

            var version = 0;
            async Task CheckSlotAsync()
            {
                MarkDirty();
                var current = ++version;
                conflicts.Children.Clear();
                if (UiHelpers.PickerToDateOnly(datePicker.Date) is not { } d)
                {
                    Warn(lang.Get("Form.InvalidDate"), true);
                    return;
                }
                if (allDay) return;
                if (UiHelpers.PickerToTimeOnly(stPicker!.SelectedTime) is not { } st ||
                    UiHelpers.PickerToTimeOnly(etPicker!.SelectedTime) is not { } et || st == et)
                {
                    Warn(lang.Get("Form.InvalidTime"), true);
                    return;
                }
                try
                {
                    await Task.Delay(200);
                    if (current != version || !datePicker.IsLoaded || _ctx.Api is null) return;
                    var days = await _ctx.Api.EvaluateRangeAsync(d, et < st && et != TimeOnly.MinValue ? d.AddDays(1) : d, includeGhosts: false);
                    if (current != version || !datePicker.IsLoaded) return;
                    foreach (var day in days)
                    {
                        var from = day.Date == d ? st : TimeOnly.MinValue;
                        var to = day.Date == d && et < st ? TimeOnly.MaxValue : et;
                        foreach (var hit in day.TimelineItems.Where(it => it.StartTime < to && from < it.EndTime))
                        {
                            if (movedSlot is not null && hit.SlotId == movedSlot && draft is SingleClassOverrideProposalAction move &&
                                move.OriginalDate == hit.OriginalDate) continue;
                            Warn($"{lang.FormatMonthDay(day.Date)} {hit.TimeRange}  {hit.Title}");
                        }
                    }
                }
                catch (Exception ex) { if (current == version) Warn(ex.Message, true); }
            }

            datePicker.DateChanged += async (_, _) => await CheckSlotAsync();
            if (!allDay)
            {
                stPicker!.SelectedTimeChanged += async (_, _) => await CheckSlotAsync();
                etPicker!.SelectedTimeChanged += async (_, _) => await CheckSlotAsync();
            }

            buildEdited = () =>
            {
                if (titleBox is not null && string.IsNullOrWhiteSpace(titleBox.Text))
                    throw new InvalidOperationException(lang.Get("Ai.EnterTitle"));
                var d = UiHelpers.PickerToDateOnly(datePicker.Date) ?? throw new InvalidOperationException(lang.Get("Form.InvalidDate"));
                var st = allDay ? null : UiHelpers.PickerToTimeOnly(stPicker!.SelectedTime);
                var et = allDay ? null : UiHelpers.PickerToTimeOnly(etPicker!.SelectedTime);
                if (!allDay && (!st.HasValue || !et.HasValue || st == et)) throw new InvalidOperationException(lang.Get("Form.InvalidTime"));
                apply(titleBox?.Text.Trim() ?? string.Empty, d, st, et, string.IsNullOrWhiteSpace(locBox.Text) ? null : locBox.Text.Trim());
                return draft;
            };
        }

        switch (draft)
        {
            case CreateExamProposalAction { Exam: var exam }:
                EditSchedule(exam.Title, exam.ExamDate, exam.StartTime, exam.EndTime, exam.Location, false,
                    (title, d, st, et, loc) => (exam.Title, exam.ExamDate, exam.StartTime, exam.EndTime, exam.Location) = (title, d, st!.Value, et!.Value, loc));
                break;
            case CreateActivityProposalAction { Activity: var act }:
                EditSchedule(act.Title, act.StartDate, act.StartTime, act.EndTime, act.Location, act.IsAllDay,
                    (title, d, st, et, loc) => (act.Title, act.StartDate, act.StartTime, act.EndTime, act.Location) = (title, d, st, et, loc));
                break;
            case CreatePersonalEventProposalAction { Event: var ev }:
                EditSchedule(ev.Title, ev.StartDate, ev.StartTime, ev.EndTime, ev.Location, ev.IsAllDay,
                    (title, d, st, et, loc) => (ev.Title, ev.StartDate, ev.StartTime, ev.EndTime, ev.Location) = (title, d, st, et, loc));
                break;
            case SingleClassOverrideProposalAction ov:
                cardBody.Children.Add(new TextBlock { Text = $"{ov.CourseCodeHint}  {ov.SectionHint}  ·  {ActionTypeLabel(ov)}", TextWrapping = TextWrapping.Wrap });
                var originalPicker = new CalendarDatePicker { Header = lang.Get("Ai.OriginalClassDate"), Date = UiHelpers.DateOnlyToPicker(ov.OriginalDate), HorizontalAlignment = HorizontalAlignment.Stretch };
                UiHelpers.SetAutomation(originalPicker, $"ProposalOriginal_{p.Id:N}");
                originalPicker.DateChanged += (_, _) => MarkDirty();
                cardBody.Children.Add(originalPicker);
                if (ov.Kind is RescheduleInstanceOverride change)
                    EditSchedule(null, change.NewDate, change.NewStartTime, change.NewEndTime, change.NewLocation, false,
                        (_, d, st, et, loc) => (change.NewDate, change.NewStartTime, change.NewEndTime, change.NewLocation) = (d, st!.Value, et!.Value, loc), ov.SlotId);
                var buildSchedule = buildEdited;
                var room = ov.Kind is ModifyLocationInstanceOverride move ? TextField("Form.Location", move.NewLocation) : null;
                buildEdited = () =>
                {
                    ov.OriginalDate = UiHelpers.PickerToDateOnly(originalPicker.Date)
                        ?? throw new InvalidOperationException(lang.Get("Form.InvalidDate"));
                    if (ov.Kind is ModifyLocationInstanceOverride relocation && room is not null)
                    {
                        if (string.IsNullOrWhiteSpace(room.Text)) throw new InvalidOperationException(lang.Get("Form.Location"));
                        relocation.NewLocation = room.Text.Trim();
                    }
                    return buildSchedule();
                };
                break;
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        approveBtn.Click += async (_, _) => await ReviewProposalAsync(p.Id, "approve", null);
        editApproveBtn.Click += async (_, _) =>
        {
            try { await ReviewProposalAsync(p.Id, "edit-approve", buildEdited()); }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        };
        var rejectBtn = new Button { Content = lang.Get("Ai.Reject") };
        UiHelpers.SetAutomation(approveBtn, $"Approve_{p.Id:N}");
        UiHelpers.SetAutomation(editApproveBtn, $"ApproveEdited_{p.Id:N}");
        UiHelpers.SetAutomation(rejectBtn, $"Reject_{p.Id:N}");
        rejectBtn.Click += async (_, _) => await ReviewProposalAsync(p.Id, "reject", null);
        actions.Children.Add(approveBtn);
        actions.Children.Add(editApproveBtn);
        actions.Children.Add(rejectBtn);
        cardBody.Children.Add(actions);

        return new Border
        {
            Background = UiHelpers.Theme("LayerFillColorDefaultBrush", this),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
            BorderThickness = new Thickness(1),
            CornerRadius = UiHelpers.OverlayRadius,
            Padding = new Thickness(12),
            Child = cardBody
        };
    }

    private void RenderPdfRules()
    {
        _pdfRulesPanel.Children.Clear();
        var lang = _ctx.I18n;
        var items = PdfRules.ToList();
        if (items.Count == 0)
        {
            _pdfRulesPanel.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Ai.NoPendingPdfRules"), false, this));
            return;
        }
        foreach (var p in items)
        {
            var isSub = p.Action is AcademicCalendarRuleProposalAction { DayOverride.Kind: DaySubstitutionDayOverride };
            var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
            if (p.Action is AcademicCalendarRuleProposalAction rule)
            {
                var day = rule.DayOverride?.TargetDate ?? rule.Holiday?.StartDate;
                var label = rule.Holiday?.Name ?? rule.DayOverride?.Label;
                sp.Children.Add(new TextBlock { Text = $"{(day.HasValue ? lang.FormatDate(day.Value) : string.Empty)}   {label}", TextWrapping = TextWrapping.Wrap });
            }
            sp.Children.Add(new TextBlock { Text = $"P.{p.PdfPageNumber ?? 1} · {p.SourceSummary}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(p.EvidenceQuote))
                sp.Children.Add(UiHelpers.CreateSecondaryText(p.EvidenceQuote, caption: true, this));

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            var appBtn = new Button { Content = lang.Get("Ai.Approve") };
            UiHelpers.SetAutomation(appBtn, $"ApproveRule_{p.Id:N}");
            appBtn.Click += async (_, _) => await ReviewProposalAsync(p.Id, "approve", null);
            var rejBtn = new Button { Content = lang.Get("Ai.Reject") };
            UiHelpers.SetAutomation(rejBtn, $"RejectRule_{p.Id:N}");
            rejBtn.Click += async (_, _) => await ReviewProposalAsync(p.Id, "reject", null);
            btnRow.Children.Add(appBtn);
            btnRow.Children.Add(rejBtn);
            if (p.TraceId.HasValue)
            {
                var trBtn = new Button { Content = lang.Get("Ai.TraceShort") };
                UiHelpers.SetAutomation(trBtn, $"RuleTrace_{p.Id:N}");
                trBtn.Click += (_, _) => _ctx.JumpToAiTrace(p.TraceId.Value);
                btnRow.Children.Add(trBtn);
            }

            // Semantic jump button wraps the rule text so keyboard Tab/Enter navigates PDF page.
            var jumpBtn = new Button
            {
                Style = UiHelpers.AppStyle("SubtleButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(4),
                Content = sp
            };
            UiHelpers.SetAutomation(jumpBtn, $"JumpToRule_{p.Id:N}");
            UiHelpers.Label(jumpBtn, lang.Format("Ai.JumpToPdfPage", p.PdfPageNumber ?? 1));
            jumpBtn.Click += async (_, _) =>
            {
                if (p.PdfPageNumber is > 0 && p.PdfPageNumber <= PageCount)
                    await RenderPdfPageAsync((uint)(p.PdfPageNumber.Value - 1));
            };

            var card = new Border
            {
                Background = isSub ? UiHelpers.Theme("SubstitutionBackgroundBrush", this) : UiHelpers.Theme("HolidayBackgroundBrush", this),
                CornerRadius = UiHelpers.OverlayRadius,
                Padding = new Thickness(12, 8, 12, 8),
                Child = new StackPanel { Spacing = 4, Children = { jumpBtn, btnRow } }
            };
            _pdfRulesPanel.Children.Add(card);
        }
    }

    private async Task RenderPreviewCalendarAsync()
    {
        if (_ctx.Api is null) return;
        _previewMonthLabel.Text = _previewMonth.ToString("Y", _ctx.I18n.CurrentCultureInfo);
        var start = new DateOnly(_previewMonth.Year, _previewMonth.Month, 1);
        var end = start.AddDays(DateTime.DaysInMonth(_previewMonth.Year, _previewMonth.Month) - 1);
        var version = ++_previewVersion;
        List<EvaluatedDayDto> existing;
        try { existing = await _ctx.Api.EvaluateRangeAsync(start, end, includeGhosts: false); }
        catch (Exception ex) { if (version == _previewVersion) _ctx.Notify(ex.Message, true); return; }
        if (version != _previewVersion) return;
        var previewMap = ScheduleFormValidator.BuildCalendarPdfPreview(
            _previewMonth.Year, _previewMonth.Month, existing, PdfRules, _ctx.I18n);

        _previewCalendarGrid.Children.Clear();
        _previewCalendarGrid.ColumnDefinitions.Clear();
        _previewCalendarGrid.RowDefinitions.Clear();
        for (var c = 0; c < 7; c++) _previewCalendarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r < 6; r++) _previewCalendarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var gridStart = RustWeekdayExtensions.StartOfWeekMonday(start);
        for (var i = 0; i < 42; i++)
        {
            var d = gridStart.AddDays(i);
            previewMap.TryGetValue(d, out var info);
            var bg = info?.Status switch
            {
                PreviewDayStatus.ProposedHolidayGreen or PreviewDayStatus.ExistingHoliday => UiHelpers.Theme("HolidayBackgroundBrush", this),
                PreviewDayStatus.ProposedSubstitutionAmber or PreviewDayStatus.ExistingSubstitution => UiHelpers.Theme("SubstitutionBackgroundBrush", this),
                _ => UiHelpers.Theme("NeutralLogBackgroundBrush", this)
            };
            var inMonth = d.Month == _previewMonth.Month;
            var dayNum = new TextBlock
            {
                Text = d.Day.ToString(),
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold,
                Foreground = UiHelpers.Theme(inMonth ? "TextFillColorPrimaryBrush" : "TextFillColorDisabledBrush", this)
            };
            var badge = new TextBlock
            {
                Text = info?.BadgeText ?? string.Empty,
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                Foreground = info?.Status is PreviewDayStatus.ProposedHolidayGreen or PreviewDayStatus.ExistingHoliday
                    ? UiHelpers.Theme("HolidayForegroundBrush", this)
                    : info?.Status is PreviewDayStatus.ProposedSubstitutionAmber or PreviewDayStatus.ExistingSubstitution
                        ? UiHelpers.Theme("SubstitutionForegroundBrush", this)
                        : UiHelpers.Theme("TextFillColorSecondaryBrush", this),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var cell = new Border
            {
                Background = bg,
                CornerRadius = UiHelpers.ControlRadius,
                Margin = new Thickness(2),
                Padding = new Thickness(4, 2, 4, 2),
                Child = new StackPanel { Children = { dayNum, badge } }
            };
            Grid.SetRow(cell, i / 7);
            Grid.SetColumn(cell, i % 7);
            _previewCalendarGrid.Children.Add(cell);
        }
    }

    private async Task ReviewProposalAsync(Guid id, string verb, ProposalActionPayload? edited)
    {
        if (_ctx.Api is null || !_reviewing.Add(id)) return;
        try
        {
            var pdf = PdfRules.Any(item => item.Id == id);
            if (verb == "approve") await _ctx.Api.ApproveProposalAsync(id);
            else if (verb == "edit-approve" && edited is not null) await _ctx.Api.EditApproveProposalAsync(id, edited);
            else if (verb == "reject") await _ctx.Api.RejectProposalAsync(id);
            else return;
            await _ctx.RefreshCacheAsync();
            await ReloadAsync(pdfOnly: pdf);
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { _reviewing.Remove(id); }
    }

    private static void ShowRowActions(FrameworkElement row, bool visible)
    {
        if (row.FindName("MailRowActions") is StackPanel actions)
            actions.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMailPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => ShowRowActions((FrameworkElement)sender, true);

    private void OnMailPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => ShowRowActions((FrameworkElement)sender, false);

    private void OnMailRowRecycled(FrameworkElement sender, DataContextChangedEventArgs args)
        => ShowRowActions(sender, false);

    private async void OnSendMailClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EmailGroupRowVm row }) await ProcessMessageAsync(row, false);
    }

    private async void OnRestoreMailClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FilteredMailRowVm { CanRestore: true } row } ||
            _ctx.Api is null || !_mailOperations.Add(row.MessageId)) return;
        try
        {
            await _ctx.Api.RestoreMailAsync(row.MessageId);
            _selectedEmailGroupKey = row.MessageId;
            await _ctx.RefreshCacheAsync();
            _ctx.Notify(_ctx.I18n.Get("Ai.Restored"));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally
        {
            _mailOperations.Remove(row.MessageId);
            await ReloadAsync();
        }
    }

    private async void OnExcludeMailClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EmailGroupRowVm row }) await ProcessMessageAsync(row, true);
    }

    private void OnStopBatchClick(object sender, RoutedEventArgs e)
    {
        _batch?.Stop();
        Vm.CanStopBatch = false;
        Vm.BatchProgress = _ctx.I18n.Get("Ai.StoppingBatch");
    }

    private async void OnSendAllClick(object sender, RoutedEventArgs e)
    {
        var api = _ctx.Api;
        if (api is null || _batch != null || !Vm.CanSendAll || _mailOperations.Count != 0) return;
        var lang = _ctx.I18n;
        var batch = new MailBatch(_messages);
        if (batch.Count == 0) return;
        _batch = batch;
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = lang.Format("Ai.BatchTitle", batch.Count),
                Content = lang.Get("Ai.BatchHint"),
                PrimaryButtonText = Vm.SendAllText,
                CloseButtonText = lang.Get("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || api != _ctx.Api) return;
            Vm.IsBatchRunning = true;
            Vm.CanStopBatch = true;
            RenderEmailProposals();
            await batch.RunAsync(
                id => api.SendMailToAiAsync(id),
                (index, id) =>
                {
                    Vm.BatchProgress = lang.Format("Ai.BatchProgress", index, batch.Count);
                    if (_batchRows.TryGetValue(id, out var row)) row.Meta = lang.Get("Ai.ProcessingMail");
                },
                (id, success) =>
                {
                    if (!_batchRows.TryGetValue(id, out var row)) return;
                    row.Attempted = true;
                    row.Meta = lang.Get(success ? "Ai.Parsed" : "Ai.MailFailed");
                });
            var status = lang.Format("Ai.BatchDone", batch.Succeeded, batch.Failed, batch.Skipped, batch.Remaining);
            if (batch.LastError != null) status += "  " + batch.LastError;
            _ctx.Notify(status, batch.Failed > 0);
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally
        {
            _batch = null;
            if (Vm.IsBatchRunning)
            {
                Vm.IsBatchRunning = false;
                Vm.CanStopBatch = false;
                _batchRows.Clear();
                await ReloadAsync();
            }
        }
    }

    private async Task ProcessMessageAsync(EmailGroupRowVm row, bool exclude)
    {
        var api = _ctx.Api;
        if (api is null || _batch != null || (exclude ? !row.CanExclude : !row.CanSend) || !_mailOperations.Add(row.GroupKey)) return;
        var lang = _ctx.I18n;
        var acted = false;
        try
        {
            if (!exclude && row.Proposals.Count > 0)
            {
                if (XamlRoot is null) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = row.Subject,
                    Content = lang.Get("Ai.ConfirmResend"),
                    PrimaryButtonText = row.SendText,
                    CloseButtonText = lang.Get("Common.Cancel"),
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            acted = true;
            if (!exclude) _selectedEmailGroupKey = row.GroupKey;
            RenderEmailProposals();
            if (exclude)
            {
                await api.ExcludeMailAsync(row.GroupKey);
                _ctx.Notify(lang.Get("Ai.Excluded"));
            }
            else
            {
                var result = row.Attempted
                    ? await api.RetryMailAsync(row.GroupKey)
                    : await api.SendMailToAiAsync(row.GroupKey);
                _ctx.Notify(result.Proposals.Count == 0
                    ? lang.Get("Ai.NoSchedules") : lang.Format("Ai.CreatedProposals", result.Proposals.Count));
            }
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally
        {
            _mailOperations.Remove(row.GroupKey);
            if (acted) await ReloadAsync();
        }
    }

    private async Task SyncAllMailAsync()
    {
        if (_ctx.Api is null || Vm.IsSyncing) return;
        try
        {
            var summary = await _ctx.Maintenance.MailAsync();
            _ctx.Notify(_ctx.I18n.Format("Ai.SyncedMailCount", summary.AccountCount, summary.SyncedCount, summary.ExcludedCount));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private async Task PickAndIngestEmlAsync()
    {
        if (_ctx.Api is null) return;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".eml");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var accounts = await _ctx.Api.ListMailAccountsAsync();
            var lang = _ctx.I18n;
            var options = new ComboBox { Header = lang.Get("Ai.ApplyMailboxFilter"), HorizontalAlignment = HorizontalAlignment.Stretch };
            UiHelpers.SetAutomation(options, "ImportMailAccount");
            foreach (var account in accounts) options.Items.Add(account.Email);
            if (accounts.Count == 0) options.Items.Add(lang.Get("Ai.DefaultRules"));
            options.SelectedIndex = 0;
            if (XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = file.Name,
                CloseButtonText = lang.Get("Common.Cancel"),
                PrimaryButtonText = lang.Get("Ai.ImportEml"),
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children = { options, new TextBlock { TextWrapping = TextWrapping.Wrap, Text = lang.Get("Ai.IngestConfirmBody") } }
                }
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            var key = accounts.Count > 0 ? accounts[options.SelectedIndex].Id.ToString() : "manual-import";
            var raw = await File.ReadAllBytesAsync(file.Path);
            var result = await _ctx.Api.ImportEmlAsync(raw, key);
            if (!result.IsFiltered) _selectedEmailGroupKey = result.MessageId;
            await ReloadAsync();
            MailTabs.SelectedItem = result.IsFiltered ? FilteredTabItem : EmailTabItem;
            _ctx.Notify(lang.Get(result.IsFiltered ? "Ai.FilteredBeforeAi" : "Ai.Imported"));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private void ResetDocument()
    {
        ++_documentVersion;
        ++_pageRenderVersion;
        _loadedTrace = null;
        _pdfDoc = null;
        _pdfStream?.Dispose();
        _pdfStream = null;
        _pageFiles.Clear();
        _pdfPageLabel.Text = string.Empty;
        _pdfImage.Source = null;
        _currentPdfPage = 0;
    }

    private async Task ShowPdfSourceAsync(bool jump)
    {
        RenderPdfRules();
        if (jump && PdfRules.FirstOrDefault()?.Action is AcademicCalendarRuleProposalAction rule &&
            (rule.DayOverride?.TargetDate ?? rule.Holiday?.StartDate) is { } date)
            _previewMonth = new(date.Year, date.Month, 1);
        _ = RenderPreviewCalendarAsync();
        if (_selectedTrace == _loadedTrace && PageCount > 0) return;
        ResetDocument();
        var version = _documentVersion;
        if (_ctx.Api is null || PdfRules.FirstOrDefault()?.TraceId is not { } trace) return;
        try
        {
            var log = await _ctx.Api.GetAiLogDetailAsync(trace);
            if (version != _documentVersion) return;
            if (log.Files.FirstOrDefault(f => f.Role == AiFileRole.CalendarNativePdf) is { } pdf)
            {
                var (bytes, _) = await _ctx.Api.GetAiLogFileBytesAsync(trace, pdf.FileId);
                if (version != _documentVersion) return;
                var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var doc = await PdfDocument.LoadFromStreamAsync(stream);
                if (version != _documentVersion)
                {
                    stream.Dispose();
                    return;
                }
                _pdfStream = stream;
                _pdfDoc = doc;
            }
            else _pageFiles = log.Files.Where(f => f.Role == AiFileRole.CalendarPagePng).OrderBy(f => f.Ordinal).ToList();
            if (PageCount == 0) throw new InvalidDataException();
            _loadedTrace = trace;
            await RenderPdfPageAsync(0);
        }
        catch
        {
            if (version == _documentVersion)
                _pdfPageLabel.Text = _ctx.I18n.Get("Ai.SourceUnavailable");
        }
    }

    public Task PickAndParsePdfAsync() => ChoosePdfAsync(true);
    private Task PickPdfForLocalPreviewAsync() => ChoosePdfAsync(false);

    private async Task ChoosePdfAsync(bool parse)
    {
        if (_choosingPdf || (parse && _ctx.Api is null)) return;
        _choosingPdf = true;
        _pdfBtn.IsEnabled = false;
        _openPdfOnlyBtn.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var document = await PdfDocument.LoadFromFileAsync(file);
            Guid? trace = null;
            if (parse && _ctx.Api is { } api)
            {
                var bytes = await File.ReadAllBytesAsync(file.Path);
                var res = await api.ParseCalendarPdfAsync(file.Name, bytes);
                if (res.Proposals.Count > 0)
                {
                    trace = res.TraceId;
                    if (res.Proposals[0].Action is AcademicCalendarRuleProposalAction rule &&
                        (rule.DayOverride?.TargetDate ?? rule.Holiday?.StartDate) is { } date)
                        _previewMonth = new(date.Year, date.Month, 1);
                }
                _ctx.Notify(_ctx.I18n.Format("Ai.ParsedRulesCount", res.Proposals.Count));
                await _ctx.RefreshCacheAsync();
            }
            ResetDocument();
            _pdfDoc = document;
            _loadedTrace = _selectedTrace = trace;
            _sources.SelectedIndex = -1;
            _pdfRulesPanel.Children.Clear();
            await RenderPdfPageAsync(0);
            if (trace is not null) await ReloadAsync(pdfOnly: true);
            else _ = RenderPreviewCalendarAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally
        {
            _choosingPdf = false;
            _pdfBtn.IsEnabled = true;
            _openPdfOnlyBtn.IsEnabled = true;
        }
    }

    private async Task RenderPdfPageAsync(uint pageIndex)
    {
        if (pageIndex >= PageCount) return;
        var render = ++_pageRenderVersion;
        try
        {
            using var ras = new InMemoryRandomAccessStream();
            if (_pdfDoc is not null)
            {
                using var page = _pdfDoc.GetPage(pageIndex);
                await page.RenderToStreamAsync(ras);
            }
            else if (_ctx.Api is not null && _loadedTrace.HasValue)
            {
                var file = _pageFiles[(int)pageIndex];
                var (bytes, _) = await _ctx.Api.GetAiLogFileBytesAsync(_loadedTrace.Value, file.FileId);
                if (render != _pageRenderVersion) return;
                await ras.WriteAsync(bytes.AsBuffer());
            }
            ras.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            if (render != _pageRenderVersion) return;
            _currentPdfPage = pageIndex;
            _pdfPageLabel.Text = $"{pageIndex + 1} / {PageCount}";
            _pdfImage.Source = bmp;
        }
        catch (Exception ex) { if (render == _pageRenderVersion) _ctx.Notify(ex.Message, true); }
    }
}
