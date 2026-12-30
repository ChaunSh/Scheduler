using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Scheduler.Client.Validation;
using Windows.Storage.Pickers;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace Scheduler.App.Views;

public sealed partial class CanvasDdlPage : UserControl
{
    public CanvasDdlViewModel Vm { get; } = new();
    public StackPanel Configuration { get; } = new() { Spacing = 12 };

    private readonly AppWindowContext _ctx;
    private readonly Window _ownerWindow;
    private readonly ScheduleEditor _editor;
    private readonly TextBox _urlBox = new() { PlaceholderText = "https://canvas.ust.hk/feeds/calendars/user_xxx.ics" };
    private readonly ComboBox _tzCombo = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _syncBtn = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _fileBtn = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _statusBar = new() { TextWrapping = TextWrapping.Wrap };
    private List<CanvasDeadlineDto> Items => _ctx.CanvasDeadlines;
    private readonly Dictionary<Border, Storyboard> _rowAnimations = [];
    private readonly UISettings _uiSettings = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private DateTimeOffset _lastRefresh;
    private CanvasDeadlineBucket _selectedBucket = CanvasDeadlineBucket.Due;
    private int _activeToggleAnimations;
    private bool _deferredRefresh;
    private bool _importing;
    private bool _suppressTzEvents;

    public CanvasDdlPage(AppWindowContext ctx, Window ownerWindow, ScheduleEditor editor)
    {
        _ctx = ctx;
        _ownerWindow = ownerWindow;
        _editor = editor;
        InitializeComponent();
        UiHelpers.AddSearchShortcut(this, () => SearchBox);

        _searchTimer.Tick += (_, _) => Refresh();
        _statusTimer.Tick += (_, _) =>
        {
            if (_ownerWindow.AppWindow.IsVisible && CanvasDeadlineFilter.HasStatusChange(Items, _lastRefresh, DateTimeOffset.UtcNow))
                Refresh();
        };
        Loaded += (_, _) => { UpdateBucketSelectionVisuals(); _statusTimer.Start(); };
        Unloaded += (_, _) => { _statusTimer.Stop(); _searchTimer.Stop(); };

        _urlBox.Text = ctx.Preferences.CanvasFeedUrl;
        _syncBtn.Style = UiHelpers.AppStyle("AccentButtonStyle");
        _syncBtn.Click += async (_, _) => await SyncUrlAsync();
        _fileBtn.Click += async (_, _) => await ImportIcsFileAsync();
        _tzCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressTzEvents && _tzCombo.SelectedItem is ComboBoxItem { Tag: string id })
                _ctx.SetCanvasTimeZone(id);
        };
        UiHelpers.SetAutomation(_urlBox, "CanvasFeedUrlBox");
        UiHelpers.SetAutomation(_tzCombo, "CanvasTimezoneBox");
        UiHelpers.SetAutomation(_syncBtn, "CanvasSyncUrlButton");
        UiHelpers.SetAutomation(_fileBtn, "CanvasImportIcsButton");

        BuildConfigurationPanel();

        _ctx.I18n.LanguageChanged += Localize;
        ActualThemeChanged += (_, _) => UpdateBucketSelectionVisuals();
        Localize();
    }

    private void BuildConfigurationPanel()
    {
        var row = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        row.Children.Add(_urlBox);
        Grid.SetColumn(_tzCombo, 1);
        row.Children.Add(_tzCombo);
        Grid.SetRow(_syncBtn, 1);
        row.Children.Add(_syncBtn);
        Grid.SetColumn(_fileBtn, 1);
        Grid.SetRow(_fileBtn, 1);
        row.Children.Add(_fileBtn);
        _fileBtn.HorizontalAlignment = _syncBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        row.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 640;
            Grid.SetColumnSpan(_urlBox, compact ? 2 : 1);
            Grid.SetRow(_tzCombo, compact ? 1 : 0);
            Grid.SetColumn(_tzCombo, compact ? 0 : 1);
            Grid.SetColumnSpan(_tzCombo, compact ? 2 : 1);
            Grid.SetRow(_syncBtn, compact ? 2 : 1);
            Grid.SetRow(_fileBtn, compact ? 2 : 1);
        };

        var captionStyle = UiHelpers.AppStyle("CaptionTextBlockStyle");
        if (captionStyle is not null) _statusBar.Style = captionStyle;
        _statusBar.Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", this);

        Configuration.Children.Add(row);
        Configuration.Children.Add(_statusBar);
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        _syncBtn.Content = lang.Get("Canvas.SyncUrl");
        _fileBtn.Content = lang.Get("Canvas.ImportFile");
        _urlBox.Header = lang.Get("Canvas.FeedUrlLabel");
        _tzCombo.Header = lang.Get("Canvas.TimezoneLabel");
        UiHelpers.Label(_tzCombo, lang.Get("Canvas.TimezoneLabel"));
        PopulateTimezoneChoices();
        UiHelpers.Label(_urlBox, lang.Get("Canvas.FeedUrlLabel"));
        _statusBar.Text = lang.Get("Canvas.CompletedProtected");
        Refresh();
    }

    public void Refresh()
    {
        _searchTimer.Stop();
        if (_activeToggleAnimations > 0)
        {
            _deferredRefresh = true;
            return;
        }

        _lastRefresh = DateTimeOffset.UtcNow;
        Vm.Refresh(Items, _selectedBucket, SearchBox.Text, _lastRefresh, _ctx.Preferences.CanvasTimezone, _ctx.I18n);
        UpdateBucketSelectionVisuals();
    }

    private void OnSearchBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 520;
        Grid.SetColumnSpan(ListHeader, compact ? 2 : 1);
        Grid.SetRow(SearchBox, compact ? 1 : 0);
        Grid.SetColumn(SearchBox, compact ? 0 : 1);
        Grid.SetColumnSpan(SearchBox, compact ? 2 : 1);
        SearchBox.Margin = new Thickness(0, compact ? 8 : 0, 0, 0);
    }

    private void OnDeadlineRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid row || row.FindName("TaskActions") is not StackPanel actions ||
            row.FindName("TaskText") is not StackPanel text) return;
        var compact = e.NewSize.Width < 440;
        Grid.SetColumnSpan(text, compact ? 2 : 1);
        Grid.SetRow(actions, compact ? 1 : 0);
        Grid.SetColumn(actions, compact ? 1 : 2);
        Grid.SetColumnSpan(actions, compact ? 2 : 1);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => Refresh();

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        Refresh();
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void UpdateBucketSelectionVisuals()
    {
        var selectedBrush = UiHelpers.Theme("SelectionAccentBorderBrush", this);
        var divider = UiHelpers.Theme("ScheduleDividerBrush", this);
        void SetSelection(Button button, CanvasDeadlineBucket bucket)
        {
            var selected = _selectedBucket == bucket;
            button.BorderBrush = selected ? selectedBrush : divider;
            button.Foreground = UiHelpers.Theme(selected ? "AccentTextFillColorPrimaryBrush" : "ScheduleInkBrush", this);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? _ctx.I18n.Get("Common.Selected") : "");
        }
        SetSelection(DueCardButton, CanvasDeadlineBucket.Due);
        SetSelection(MissedCardButton, CanvasDeadlineBucket.Missed);
        SetSelection(DoneCardButton, CanvasDeadlineBucket.Done);
        OverdueCount.Foreground = UiHelpers.Theme(Vm.MissedCountText == "0" ? "ScheduleSecondaryBrush" : "DangerTextBrush", this);
    }

    private void OnDueBucketClick(object sender, RoutedEventArgs e)
    {
        _selectedBucket = CanvasDeadlineBucket.Due;
        Refresh();
    }

    private void OnMissedBucketClick(object sender, RoutedEventArgs e)
    {
        _selectedBucket = CanvasDeadlineBucket.Missed;
        Refresh();
    }

    private void OnDoneBucketClick(object sender, RoutedEventArgs e)
    {
        _selectedBucket = CanvasDeadlineBucket.Done;
        Refresh();
    }

    private void OnDeadlinesContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Border root) return;
        if (args.InRecycleQueue)
        {
            if (_rowAnimations.Remove(root, out var animation)) animation.Stop();
            return;
        }
        if (args.Item is not CanvasDeadlineItemVm vm) return;
        var subtitleTb = FindSubtitleTextBlock(root);
        if (subtitleTb is not null)
            vm.HasOverflow = !vm.IsExpanded && subtitleTb.IsTextTrimmed;
    }

    private static TextBlock? FindSubtitleTextBlock(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && tb.Tag is CanvasDeadlineItemVm)
                return tb;
            var nested = FindSubtitleTextBlock(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void OnSubtitleLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb && tb.Tag is CanvasDeadlineItemVm vm && !vm.IsExpanded)
            vm.HasOverflow = tb.IsTextTrimmed;
    }

    private void OnSubtitleTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        if (sender.Tag is CanvasDeadlineItemVm vm && !vm.IsExpanded)
            vm.HasOverflow = sender.IsTextTrimmed;
    }

    private void OnToggleExpandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CanvasDeadlineItemVm vm }) return;
        Vm.ToggleDescription(vm);
    }

    private async void OnDeadlineToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not CanvasDeadlineItemVm itemVm) return;
        if (_ctx.Api is not { } api)
        {
            cb.IsChecked = itemVm.IsCompleted;
            _ctx.Notify(_ctx.I18n.Get("Notice.DaemonStopped"), true);
            return;
        }
        var d = itemVm.Model;
        var done = cb.IsChecked == true;
        itemVm.IsSaving = true;
        itemVm.IsCompleted = done;
        var rowBorder = FindAncestorBorder(cb);
        _activeToggleAnimations++;
        try
        {
            var apiTask = api.SetCanvasCompletedAsync(d.Id, done);
            var animTask = PlayToggleAnimationAsync(cb, rowBorder, done);
            await Task.WhenAll(apiTask, animTask);
            d.IsCompleted = done;
            _deferredRefresh = true;
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex)
        {
            itemVm.IsCompleted = d.IsCompleted;
            _ctx.Notify(ex.Message, true);
        }
        finally
        {
            itemVm.IsSaving = false;
            _activeToggleAnimations--;
            if (_activeToggleAnimations == 0 && _deferredRefresh)
            {
                _deferredRefresh = false;
                Refresh();
            }
        }
    }

    private static Border? FindAncestorBorder(DependencyObject child)
    {
        for (var cur = VisualTreeHelper.GetParent(child); cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is Border b) return b;
        }
        return null;
    }

    private async Task PlayToggleAnimationAsync(CheckBox cb, Border? rowBorder, bool done)
    {
        if (!_uiSettings.AnimationsEnabled)
            return;

        var sb = new Storyboard();
        if (cb.RenderTransform is ScaleTransform scale)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sx = new DoubleAnimationUsingKeyFrames();
            sx.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1.0 });
            sx.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), Value = 1.24, EasingFunction = ease });
            sx.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), Value = 1.0, EasingFunction = ease });
            Storyboard.SetTarget(sx, scale);
            Storyboard.SetTargetProperty(sx, "ScaleX");

            var sy = new DoubleAnimationUsingKeyFrames();
            sy.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1.0 });
            sy.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), Value = 1.24, EasingFunction = ease });
            sy.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), Value = 1.0, EasingFunction = ease });
            Storyboard.SetTarget(sy, scale);
            Storyboard.SetTargetProperty(sy, "ScaleY");

            sb.Children.Add(sx);
            sb.Children.Add(sy);
        }

        if (rowBorder is not null)
        {
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                BeginTime = TimeSpan.FromMilliseconds(300),
                Duration = new Duration(TimeSpan.FromMilliseconds(350)),
                EasingFunction = fadeEase
            };
            Storyboard.SetTarget(fade, rowBorder);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);

            if (rowBorder.RenderTransform is TranslateTransform tt)
            {
                var glide = new DoubleAnimation
                {
                    From = 0.0,
                    To = done ? 28.0 : -28.0,
                    BeginTime = TimeSpan.FromMilliseconds(300),
                    Duration = new Duration(TimeSpan.FromMilliseconds(350)),
                    EasingFunction = fadeEase
                };
                Storyboard.SetTarget(glide, tt);
                Storyboard.SetTargetProperty(glide, "X");
                sb.Children.Add(glide);
            }
        }

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sb.Completed += (_, _) => completed.TrySetResult();
        if (rowBorder is not null) _rowAnimations[rowBorder] = sb;
        try
        {
            sb.Begin();
            await Task.WhenAny(completed.Task, Task.Delay(700));
        }
        finally
        {
            if (rowBorder is null || _rowAnimations.GetValueOrDefault(rowBorder) == sb)
            {
                if (rowBorder is not null) _rowAnimations.Remove(rowBorder);
                sb.Stop();
            }
        }
    }

    private void OnEditDeadlineClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CanvasDeadlineDto d })
            _editor.ShowDeadlineEditor(d);
    }

    private void OnRemindersClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: CanvasDeadlineDto d } anchor) return;
        var lang = _ctx.I18n;
        var overrides = _ctx.Preferences.CanvasReminderOverrides;
        var values = overrides.GetValueOrDefault(d.Id) ?? (d.RemindersMinutes.Count > 0 ? d.RemindersMinutes : [1440, 120]);
        var box = new TextBox { Header = lang.Get("Form.RemindersHint"), Text = string.Join(", ", values) };
        var note = UiHelpers.CreateSecondaryText(lang.Get("Canvas.RemindersNote"), caption: true, this);
        var save = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(box, "CanvasReminderMinutesBox");
        UiHelpers.SetAutomation(save, "CanvasSaveReminderButton");
        var flyout = new Flyout { Content = new StackPanel { Width = 280, Spacing = 8, Children = { box, note, save } } };
        save.Click += (_, _) =>
        {
            if (!ScheduleFormValidator.TryParseReminders(box.Text, out var minutes))
            {
                note.Text = lang.Get("Canvas.RemindersInvalid");
                return;
            }
            overrides[d.Id] = minutes;
            _ctx.SavePreferences();
            flyout.Hide();
        };
        flyout.ShowAt(anchor);
    }

    private async void OnDeleteDeadlineClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is null || sender is not FrameworkElement { Tag: CanvasDeadlineDto d }) return;
        try
        {
            if (!await UiHelpers.ConfirmAsync(this, _ctx.I18n.Get("Common.DeleteTitle"), d.Title,
                _ctx.I18n.Get("Common.Delete"), _ctx.I18n)) return;
            await _ctx.Api.DeleteCanvasDeadlineAsync(d.Id);
            await _ctx.RefreshCacheAsync();
            _ctx.Notify(_ctx.I18n.Get("Canvas.DeletedNotice"));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private async void OnImportIcsClick(object sender, RoutedEventArgs e) => await ImportIcsFileAsync();

    private void PopulateTimezoneChoices()
    {
        var current = _ctx.Preferences.CanvasTimezone;
        _suppressTzEvents = true;
        try
        {
            _tzCombo.Items.Clear();
            var choices = CanvasTimezoneOptions.BuildChoices(_ctx.I18n, current);
            ComboBoxItem? match = null;
            foreach (var c in choices)
            {
                var item = new ComboBoxItem { Content = c.Label, Tag = c.Id };
                _tzCombo.Items.Add(item);
                if (string.Equals(c.Id, current.Trim(), StringComparison.OrdinalIgnoreCase))
                    match ??= item;
            }
            _tzCombo.SelectedItem = match ?? _tzCombo.Items.FirstOrDefault();
        }
        finally
        {
            _suppressTzEvents = false;
        }
    }

    private async Task SyncUrlAsync()
    {
        if (_ctx.Api is null) return;
        var url = _urlBox.Text.Trim();
        if (url.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url["webcals://".Length..];
        else if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url["webcal://".Length..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            _ctx.Notify(_ctx.I18n.Get("Canvas.InvalidUrl"), true);
            return;
        }
        if (_importing) return;
        SetImporting(true);
        try
        {
            var r = await _ctx.Maintenance.CanvasAsync(url, _ctx.CanvasTimeZoneId);
            _ctx.Preferences.CanvasFeedUrl = url;
            _ctx.SavePreferences();
            _ctx.Notify(_ctx.I18n.Format("Canvas.Result", r.InsertedCount, r.UpdatedCount, r.UnchangedCount, r.PreservedCompletedCount));
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { SetImporting(false); }
    }

    private void SetImporting(bool busy)
    {
        _importing = Vm.IsLoading = busy;
        _urlBox.IsEnabled = _tzCombo.IsEnabled = _syncBtn.IsEnabled = _fileBtn.IsEnabled = !busy;
    }

    private async Task ImportIcsFileAsync()
    {
        if (_importing || _ctx.Api is null) return;
        SetImporting(true);
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".ics");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var text = await File.ReadAllTextAsync(file.Path);
            var r = await _ctx.Api.SyncCanvasIcsAsync(text, _ctx.CanvasTimeZoneId);
            _ctx.Notify(_ctx.I18n.Format("Canvas.Result", r.InsertedCount, r.UpdatedCount, r.UnchangedCount, r.PreservedCompletedCount));
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally { SetImporting(false); }
    }
}
