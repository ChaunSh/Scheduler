using Scheduler.Client.Modules;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Scheduler.App.Controls;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Scheduler.Client.Services;
using Scheduler.Client.Validation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Scheduler.App.Views;

public sealed partial class CoursesAndSisPage : UserControl
{
    public CoursesAndSisViewModel Vm { get; } = new();
    public Guid? SelectedTermId { get; private set; }

    private readonly AppWindowContext _ctx;
    private readonly ScheduleEditor _editor;
    private readonly Func<AiInboxPage> _inboxFactory;
    private readonly Window _owner;
    private AiInboxPage Inbox
    {
        get
        {
            var page = _inboxFactory();
            PdfHost.Content ??= page.PdfView;
            return page;
        }
    }
    private string _renderedCulture = string.Empty;
    private bool _suppressTermSelection;
    private bool _sisDialogOpen;

    public CoursesAndSisPage(AppWindowContext ctx, ScheduleEditor editor, Func<AiInboxPage> inbox, Window owner)
    {
        _ctx = ctx;
        _editor = editor;
        _inboxFactory = inbox;
        _owner = owner;
        InitializeComponent();
        ApplyModules();
        UiHelpers.AddSearchShortcut(this, () => CourseSearchBox);

        _ctx.I18n.LanguageChanged += Localize;
        ShowPane(OverviewGrid);
        Localize();
    }

    public void ApplyModules()
    {
        var hasImport = _ctx.Modules.Importers.Any();
        SisImportButton.Visibility = hasImport ? Visibility.Visible : Visibility.Collapsed;
        Vm.ShowEmptyImport = hasImport && Vm.HasSelectedTerm;
        bool mail = _ctx.Modules.Enabled(ModuleIds.Mail);
        PdfButton.Visibility = mail ? Visibility.Visible : Visibility.Collapsed;
        if (!mail)
        {
            ShowPane(OverviewGrid);
            PdfHost.Content = null;
        }
    }

    private void Localize()
    {
        var lang = _ctx.I18n;
        UiHelpers.Label(NewSemButton, lang.Get("Form.CreateSemesterFirst"));
        UiHelpers.Label(BackButton, lang.Get("Term.Overview"));

        Vm.SearchPlaceholder = lang.Get("Term.Search");
        Vm.ResetLabel = lang.Get("Common.ResetFilters");
        Vm.TermsHeader = lang.Get("Entity.Semester");
        Vm.SisImportLabel = lang.Get("Modules.Import");
        Vm.ManualImportLabel = lang.Get("Term.ManualImport");
        Vm.PdfTabLabel = lang.Get("Ai.PdfTab");
        Refresh();
    }

    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 680;
        if (narrow)
        {
            TermsCol.MinWidth = 0;
            TermsCol.MaxWidth = double.PositiveInfinity;
            TermsCol.Width = new GridLength(1, GridUnitType.Star);
            CoursesCol.Width = new GridLength(0);
            TermsRow.Height = new GridLength(Math.Clamp(e.NewSize.Height * .3, 108, 184));
            CoursesRow.Height = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(CoursesPane, 1);
            Grid.SetColumn(CoursesPane, 0);
        }
        else
        {
            TermsCol.MinWidth = 200;
            TermsCol.MaxWidth = 330;
            TermsCol.Width = new GridLength(0.32, GridUnitType.Star);
            CoursesCol.Width = new GridLength(0.68, GridUnitType.Star);
            TermsRow.Height = new GridLength(1, GridUnitType.Star);
            CoursesRow.Height = new GridLength(0);
            Grid.SetRow(CoursesPane, 0);
            Grid.SetColumn(CoursesPane, 1);
        }
    }

    private void OnCourseHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 440;
        Grid.SetColumnSpan(SelectedTermTitleBlock, narrow ? 2 : 1);
        Grid.SetRow(CourseActions, narrow ? 1 : 0);
        Grid.SetColumn(CourseActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(CourseActions, narrow ? 2 : 1);
        CourseActions.Margin = new Thickness(0, narrow ? 6 : 0, 0, 0);
    }

    private void OnCourseSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            RenderCourses();
    }

    private void OnClearCourseSearch(object sender, RoutedEventArgs e)
    {
        CourseSearchBox.Text = string.Empty;
        RenderCourses();
        CourseSearchBox.Focus(FocusState.Keyboard);
    }

    private void ShowPane(FrameworkElement active)
    {
        OverviewGrid.Visibility = ReferenceEquals(active, OverviewGrid) ? Visibility.Visible : Visibility.Collapsed;
        PdfHost.Visibility = ReferenceEquals(active, PdfHost) ? Visibility.Visible : Visibility.Collapsed;
        Vm.IsBackVisible = !ReferenceEquals(active, OverviewGrid);
    }

    public void EnterPage()
    {
        Refresh();
        if (PdfHost.Visibility == Visibility.Visible) _ = Inbox.ReloadAsync(pdfOnly: true);
    }

    public void Refresh()
    {
        _ = RefreshOrderedSemesters();
        RenderCourses();
    }

    private List<SemesterDto> RefreshOrderedSemesters()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var ordered = _ctx.Semesters.OrderByDescending(s => s.StartDate).ToList();
        SelectedTermId = (_ctx.FindSemester(SelectedTermId) ?? ordered.FirstOrDefault(t =>
            t.StartDate <= today && today <= t.EndDate) ?? ordered.FirstOrDefault())?.Id;

        var lang = _ctx.I18n;
        var culture = lang.EffectiveCulture;
        var currentIds = Vm.Semesters.Select(x => (x.Model.Id, x.Model.Name, x.Model.StartDate, x.Model.EndDate, x.Model.WeekStartDay));
        var nextIds = ordered.Select(x => (x.Id, x.Name, x.StartDate, x.EndDate, x.WeekStartDay));
        if (_renderedCulture != culture || !currentIds.SequenceEqual(nextIds))
        {
            _renderedCulture = culture;
            Vm.Semesters.Clear();
            foreach (var sem in ordered)
            {
                Vm.Semesters.Add(new SemesterRowVm
                {
                    Model = sem,
                    Name = sem.Name,
                    DateRange = $"{lang.FormatDate(sem.StartDate)} – {lang.FormatDate(sem.EndDate)}",
                    EditTooltip = lang.Get("Term.Edit"),
                    DeleteTooltip = lang.Get("Common.Delete")
                });
            }
        }

        _suppressTermSelection = true;
        try { TermsList.SelectedIndex = ordered.FindIndex(s => s.Id == SelectedTermId); }
        finally { _suppressTermSelection = false; }
        return ordered;
    }

    private void RenderCourses()
    {
        var lang = _ctx.I18n;
        var term = _ctx.FindSemester(SelectedTermId);
        Vm.HasSelectedTerm = term is not null;
        Vm.ShowEmptyImport = Vm.HasSelectedTerm && _ctx.Modules.Importers.Any();

        var list = _ctx.Courses.Where(c => c.SemesterId == SelectedTermId).OrderBy(c => c.Code).ToList();
        var query = new LocalSearchQuery(CourseSearchBox.Text);
        if (term is not null)
            UiHelpers.Label(SelectedTermTitleBlock, lang.Format("Term.CourseCountLabel", term.Name, term.TotalTeachingWeeks));

        var rows = new List<CourseRowVm>(list.Count);
        foreach (var course in list)
        {
            var (sharedInstructor, slotsSummary) = CourseDisplayFormatter.FormatCourseSummary(course, lang);
            if (!query.Matches(course.Code, course.Title, sharedInstructor, slotsSummary)) continue;
            rows.Add(new CourseRowVm
            {
                Model = course,
                Heading = $"{course.Code}   {course.Title}",
                Instructor = sharedInstructor,
                SlotsSummary = slotsSummary
            });
        }

        Vm.Courses.ReplaceAll(rows);
        var count = query.IsEmpty ? list.Count.ToString() : $"{rows.Count}/{list.Count}";
        Vm.SelectedTermTitle = term is null ? lang.Get("Entity.Course") : $"{term.Name}  ·  {count}";
        Vm.ShowClearSearch = term is not null && !query.IsEmpty;
        Vm.EmptyCoursesMessage = lang.Get(Vm.ShowClearSearch ? "Term.NoMatches" :
            term is null ? "Term.CreateFirstHint" : "Term.EmptyCoursesHint");
        Vm.IsCoursesEmpty = Vm.Courses.Count == 0;
    }

    private static FrameworkElement? FindRowActions(object sender)
        => sender is Grid g ? g.FindName("RowActions") as FrameworkElement : null;

    private void OnTermRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (FindRowActions(sender) is { } actions) actions.Visibility = Visibility.Visible;
    }

    private void OnTermRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.FocusState != FocusState.Unfocused) return;
        if (FindRowActions(sender) is { } actions) actions.Visibility = Visibility.Collapsed;
    }

    private void OnTermRowGotFocus(object sender, RoutedEventArgs e)
    {
        if (FindRowActions(sender) is { } actions) actions.Visibility = Visibility.Visible;
    }

    private void OnTermRowLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject row && XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused)
        {
            for (var cur = focused; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (ReferenceEquals(cur, row)) return;
            }
        }
        if (FindRowActions(sender) is { } actions) actions.Visibility = Visibility.Collapsed;
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => ShowPane(OverviewGrid);

    private async void OnOpenSisWizardClick(object sender, RoutedEventArgs e) => await ShowSisImportDialogAsync();

    private async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) return;
        ShowPane(PdfHost);
        await Inbox.ReloadAsync(pdfOnly: true);
    }

    private async void OnNewSemesterClick(object sender, RoutedEventArgs e) => await ShowSemesterDialogAsync(null);

    private void OnTermSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTermSelection || TermsList.SelectedItem is not SemesterRowVm row) return;
        SelectedTermId = row.Id;
        RenderCourses();
    }

    private async void OnEditSemesterClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SemesterDto sem })
            await ShowSemesterDialogAsync(sem);
    }

    private async void OnDeleteSemesterClick(object sender, RoutedEventArgs e)
    {
        if (_ctx.Api is null || sender is not FrameworkElement { Tag: SemesterDto sem }) return;
        try
        {
            if (!await UiHelpers.ConfirmAsync(this, _ctx.I18n.Get("Common.DeleteTitle"), sem.Name,
                _ctx.I18n.Get("Common.Delete"), _ctx.I18n)) return;
            await _ctx.Api.DeleteSemesterAsync(sem.Id);
            await _ctx.RefreshCacheAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private void OnManualAddCourseClick(object sender, RoutedEventArgs e)
        => _editor.ShowCourseEditor(null, termId: SelectedTermId);

    private void OnCourseItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CourseRowVm row)
            _editor.ShowCourseEditor(row.Model);
    }

    public Task<SemesterDto?> OpenCreateSemesterDialogAsync(XamlRoot root) => ShowSemesterDialogAsync(null, root);

    private async Task<SemesterDto?> ShowSemesterDialogAsync(SemesterDto? existing, XamlRoot? host = null)
    {
        var fromEditor = host is not null;
        host ??= XamlRoot;
        if (_ctx.Api is null || host is null) return null;
        var lang = _ctx.I18n;

        var name = new TextBox { Header = lang.Get("Term.NameLabel"), Text = existing?.Name ?? string.Empty };
        var startPicker = new CalendarDatePicker
        {
            Header = lang.Get("Form.StartDate"),
            Date = UiHelpers.DateOnlyToPicker(existing?.StartDate ?? new DateOnly(DateTime.Today.Year, 9, 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var endPicker = new CalendarDatePicker
        {
            Header = lang.Get("Form.EndDate"),
            Date = UiHelpers.DateOnlyToPicker(existing?.EndDate ?? new DateOnly(DateTime.Today.Year, 12, 5)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var first = new ComboBox { Header = lang.Get("Term.WeekStartLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var day in Enum.GetValues<RustWeekday>()) first.Items.Add(lang.WeekdayShort(day));
        first.SelectedIndex = (int)(existing?.WeekStartDay ?? RustWeekday.Mon);
        var error = new TextBlock { Foreground = UiHelpers.Theme("SystemFillColorCriticalBrush", this), TextWrapping = TextWrapping.Wrap };
        var parsePdf = new CheckBox
        {
            Content = lang.Get("Term.ParsePdfAfterSave"),
            Visibility = _ctx.Modules.Enabled(ModuleIds.Mail) && existing is null && !fromEditor ? Visibility.Visible : Visibility.Collapsed
        };

        UiHelpers.SetAutomation(name, "SemesterName");
        UiHelpers.SetAutomation(startPicker, "SemesterStartPicker");
        UiHelpers.SetAutomation(endPicker, "SemesterEndPicker");
        UiHelpers.SetAutomation(first, "SemesterWeekStart");
        UiHelpers.SetAutomation(parsePdf, "SemesterParsePdf");
        var datesPair = new Grid { ColumnSpacing = 8 };
        datesPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        datesPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        datesPair.Children.Add(startPicker);
        Grid.SetColumn(endPicker, 1);
        datesPair.Children.Add(endPicker);

        var dialog = new ContentDialog
        {
            XamlRoot = host,
            Title = existing?.Name ?? lang.Get("Entity.Semester"),
            PrimaryButtonText = lang.Get("Common.Save"),
            CloseButtonText = lang.Get("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 10, Children = { name, datesPair, first, parsePdf, error } }
        };
        dialog.Opened += (_, _) => name.Focus(FocusState.Programmatic);

        var term = new SemesterDto();
        if (existing is not null) { term.Id = existing.Id; term.Rev = existing.Rev; }
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var sd = UiHelpers.PickerToDateOnly(startPicker.Date);
            var ed = UiHelpers.PickerToDateOnly(endPicker.Date);
            if (string.IsNullOrWhiteSpace(name.Text) || !sd.HasValue || !ed.HasValue || ed.Value < sd.Value)
            {
                args.Cancel = true;
                error.Text = lang.Get("Term.InvalidInput");
                return;
            }
            term.Name = name.Text.Trim();
            term.StartDate = sd.Value;
            term.EndDate = ed.Value;
            term.WeekStartDay = (RustWeekday)first.SelectedIndex;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        try
        {
            term = existing is null ? await _ctx.Api.CreateSemesterAsync(term) : await _ctx.Api.UpdateSemesterAsync(term);
            SelectedTermId = term.Id;
            await _ctx.RefreshCacheAsync();
            if (parsePdf.IsChecked == true && _ctx.Modules.Enabled(ModuleIds.Mail))
            {
                ShowPane(PdfHost);
                await Inbox.ReloadAsync(pdfOnly: true);
                await Inbox.PickAndParsePdfAsync();
            }
            _ctx.Notify(lang.Get("Term.SavedNotice"));
            return term;
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); return null; }
    }

    private async Task ShowSisImportDialogAsync()
    {
        if (XamlRoot is not { } root) return;
        var lang = _ctx.I18n;

        var packages = _ctx.Modules.Importers.Select(m => m.Package).ToArray();
        if (packages.Length == 0) return;
        var adapters = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var pkg in packages) adapters.Items.Add(pkg.Manifest.DisplayName(lang.IsChinese));
        adapters.SelectedIndex = Math.Max(0, Array.FindIndex(packages, p => p.Id == _ctx.Preferences.CourseImporterId));
        PluginPackage Current() => packages[Math.Max(0, adapters.SelectedIndex)];
        UiHelpers.SetAutomation(adapters, "ImportAdapter", lang.Get("Modules.Adapter"));

        var dialog = new ContentDialog { XamlRoot = root };
        dialog.Resources["ContentDialogMaxWidth"] = 740.0;
        dialog.Resources["ContentDialogMaxHeight"] = 760.0;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleBlock = new TextBlock
        {
            Text = lang.Get("Modules.Wizard"),
            Style = UiHelpers.AppStyle("SubtitleTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var closeBtn = UiHelpers.IconButton("\uE711");
        UiHelpers.SetAutomation(closeBtn, "SisDialogCloseButton", lang.Get("Calendar.Close"), alsoToolTip: true);
        closeBtn.Click += (_, _) => dialog.Hide();
        var sourceCaption = UiHelpers.CreateSecondaryText("", true, this);
        sourceCaption.Visibility = Visibility.Collapsed;
        sourceCaption.MaxLines = 1;
        sourceCaption.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(new StackPanel { Spacing = 2, Children = { titleBlock, sourceCaption } });
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        var body = new StackPanel { Spacing = 10 };
        var scroll = new ScrollViewer
        {
            Padding = new Thickness(0, 0, 12, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        var semCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        UiHelpers.SetAutomation(semCombo, "SisSemesterCombo");
        void PopulateSemesters(Guid? preferId)
        {
            semCombo.Items.Clear();
            foreach (var s in _ctx.Semesters.OrderByDescending(x => x.StartDate))
                semCombo.Items.Add(s);
            semCombo.SelectedItem = semCombo.Items.Cast<SemesterDto>().FirstOrDefault(s => s.Id == preferId)
                ?? semCombo.Items.Cast<SemesterDto>().FirstOrDefault();
        }
        PopulateSemesters(SelectedTermId);

        var newSemBtn = new Button { Content = "+", MinWidth = 36 };
        UiHelpers.SetAutomation(newSemBtn, "SisInlineNewSemesterButton", lang.Get("Form.CreateSemesterFirst"), alsoToolTip: true);
        var semRow = new Grid { ColumnSpacing = 8 };
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        semRow.Children.Add(semCombo);
        Grid.SetColumn(newSemBtn, 1);
        semRow.Children.Add(newSemBtn);

        var instructions = new TextBlock
        {
            Text = lang.Get("Sis.Instructions"),
            Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
            Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", this),
            TextWrapping = TextWrapping.Wrap
        };

        var pasteBtn = new Button
        {
            Style = UiHelpers.AppStyle("AccentButtonStyle"),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE77F", FontSize = 14 },
                    new TextBlock { Text = lang.Get("Modules.Paste") }
                }
            }
        };
        UiHelpers.SetAutomation(pasteBtn, "SisPasteButton", lang.Get("Modules.Paste"));

        async Task LaunchSisUrlAsync(string url)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    throw new InvalidOperationException(url);
                if (!await Launcher.LaunchUriAsync(uri))
                    _ctx.Notify(lang.Format("Sis.OpenBrowserFailed", url), true);
            }
            catch (Exception ex)
            {
                _ctx.Notify(lang.Format("Sis.OpenBrowserFailed", ex.Message), true);
            }
        }

        var browserFlyout = new MenuFlyout();
        var presets = new (string Key, string Url)[]
        {
            ("Sis.OpenGzSis", "https://sisp.hkust-gz.edu.cn/gzsisp/signon.html"),
            ("Sis.OpenGzPortal", "https://myportal.hkust-gz.edu.cn/"),
            ("Sis.OpenCwbSis", "https://sisprod.psft.ust.hk/SISPROD/signon.html")
        };
        foreach (var (key, url) in presets)
        {
            var item = new MenuFlyoutItem { Text = lang.Get(key) };
            item.Click += async (_, _) =>
            {
                _ctx.Preferences.SisPortalUrl = url;
                _ctx.SavePreferences();
                await LaunchSisUrlAsync(url);
            };
            browserFlyout.Items.Add(item);
        }

        var openSisBtn = new SplitButton
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE8A7", FontSize = 14 },
                    new TextBlock { Text = lang.Get("Sis.OpenBrowser") }
                }
            },
            Flyout = browserFlyout
        };
        UiHelpers.SetAutomation(openSisBtn, "SisOpenBrowserButton", lang.Get("Sis.OpenBrowser"));
        openSisBtn.Click += async (_, _) => await LaunchSisUrlAsync(_ctx.Preferences.SisPortalUrl);

        var busyRing = new ProgressRing { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed };
        var chooseFile = PluginUi.Button(lang.Get("Modules.Pick"), "ImportChooseFile");
        var fetch = PluginUi.Button(lang.Get("Modules.Fetch"), "ImportOnline", true);
        var logout = PluginUi.Button(lang.Get("Modules.Logout"), "ImportLogout");
        var openPortal = PluginUi.Button(lang.Get("Modules.OpenSchool"), "ImportOpenSchool");
        openPortal.Click += async (_, _) =>
        {
            if (Current().Manifest.Importer?.Portal is { } url) await LaunchSisUrlAsync(url);
        };
        var actionBar = new WrappingButtonPanel
        {
            Spacing = 8, Children = { pasteBtn, chooseFile, fetch, logout, openSisBtn, openPortal, busyRing }
        };

        var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var diagPanel = new StackPanel { Spacing = 4 };
        var previewRowsPanel = new StackPanel { Spacing = 8 };

        var appendRadio = new RadioButton { Content = lang.Get("Sis.Append"), IsChecked = true };
        var replaceRadio = new RadioButton { Content = lang.Get("Sis.Replace") };
        UiHelpers.SetAutomation(appendRadio, "CoursesAndSisAppendRadio");
        UiHelpers.SetAutomation(replaceRadio, "CoursesAndSisReplaceRadio");

        body.Children.Add(new TextBlock { Text = lang.Get("Sis.Step1"), Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle") });
        body.Children.Add(semRow);
        body.Children.Add(new TextBlock { Text = "2. " + lang.Get("Modules.Adapter"), Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle") });
        body.Children.Add(adapters);
        body.Children.Add(instructions);
        body.Children.Add(actionBar);
        body.Children.Add(statusText);
        body.Children.Add(diagPanel);
        body.Children.Add(previewRowsPanel);
        body.Children.Add(new TextBlock { Text = lang.Get("Sis.Step3"), Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle") });
        body.Children.Add(new WrappingButtonPanel { Spacing = 16, Children = { appendRadio, replaceRadio } });

        var footer = new Grid { Padding = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cancelBtn = new Button { Content = lang.Get("Common.Cancel") };
        cancelBtn.Click += (_, _) => dialog.Hide();
        var commitBtn = new Button
        {
            Content = lang.Get("Sis.ImportCommit"),
            Style = UiHelpers.AppStyle("AccentButtonStyle"),
            IsEnabled = false
        };
        UiHelpers.SetAutomation(commitBtn, "SisCommitImportButton");
        var footerRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancelBtn, commitBtn } };
        Grid.SetColumn(footerRight, 1);
        footer.Children.Add(footerRight);
        Grid.SetRow(footer, 2);
        rootGrid.Children.Add(footer);

        dialog.Content = rootGrid;

        var checkRows = new Dictionary<ParsedSlotDraftDto, Func<bool>>();
        SisParsePreviewDto? currentPreview = null;
        long previewVersion = 0;
        CancellationTokenSource? activePreview = null;
        var busy = false;

        void SetBusy(bool value)
        {
            busy = value;
            logout.IsEnabled = !busy;
            logout.Visibility = _ctx.Modules.HasSession(Current()) ? Visibility.Visible : Visibility.Collapsed;
            pasteBtn.IsEnabled = chooseFile.IsEnabled = fetch.IsEnabled = newSemBtn.IsEnabled = !busy;
            semCombo.IsEnabled = adapters.IsEnabled = !busy || activePreview != null;
            busyRing.IsActive = value;
            busyRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            commitBtn.IsEnabled = !busy && checkRows.Count > 0;
        }

        void SetStatus(string text)
        {
            statusText.Text = text;
            statusText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        void InvalidatePreview()
        {
            SetStatus(string.Empty);
            previewVersion++;
            activePreview?.Cancel();
            activePreview = null;
            currentPreview = null;
            sourceCaption.Visibility = Visibility.Collapsed;
            checkRows.Clear();
            diagPanel.Children.Clear();
            previewRowsPanel.Children.Clear();
            scroll.ChangeView(null, 0, null, true);
            SetBusy(false);
        }

        void UpdatePreviewStatus()
        {
            var n = checkRows.Count;
            commitBtn.IsEnabled = !busy && n > 0;
            SetStatus(n > 0 ? lang.Format("Sis.ReviewSlots", n) : lang.Get("Sis.NoSlotsFound"));
        }

        void RenderPreview(SemesterDto sem)
        {
            diagPanel.Children.Clear();
            previewRowsPanel.Children.Clear();
            if (currentPreview is null) return;

            foreach (var d in currentPreview.Diagnostics)
            {
                var message = d.Kind switch
                {
                    SisDiagnosticKind.TbdRoom => lang.Get("Sis.DiagTbdRoom"),
                    SisDiagnosticKind.TbdTime => lang.Get("Sis.DiagTbdTime"),
                    SisDiagnosticKind.InvalidDates => lang.Get("Sis.DiagInvalidDates"),
                    SisDiagnosticKind.OutOfSemesterDateRange => lang.Get("Sis.DiagOutOfTerm"),
                    SisDiagnosticKind.TimeOverlapInPreview => lang.Get("Sis.DiagOverlap"),
                    _ => d.Message
                };
                diagPanel.Children.Add(new InfoBar
                {
                    IsOpen = true,
                    IsClosable = false,
                    Severity = d.Kind is SisDiagnosticKind.InvalidDates or SisDiagnosticKind.TbdTime ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    Message = $"{d.CourseCode} {d.Section}  ·  {message}"
                });
            }

            var rowIndex = 0;
            foreach (var course in currentPreview.Courses)
            {
                var details = string.Join("  ·  ", new[] { course.Status, course.Units, course.Grading, course.Grade }.Where(v => !string.IsNullOrWhiteSpace(v)));
                string Heading() => $"{course.Code} — {course.Title}    {lang.Format("Sis.MeetingCount", course.Slots.Count)}    {details}".TrimEnd();
                var heading = new TextBlock
                {
                    Text = Heading(),
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(2, 8, 0, 2),
                    TextWrapping = TextWrapping.Wrap
                };
                previewRowsPanel.Children.Add(heading);

                foreach (var slot in course.Slots.ToList())
                {
                    var warnReasons = new List<string>();
                    if (slot.IsLocationTbd) warnReasons.Add(lang.Get("Badge.RoomTbd"));
                    if (slot.IsTimeTbd) warnReasons.Add(lang.Get("Badge.TimeTbd"));
                    if (slot.HasOverlap) warnReasons.Add(lang.Get("Sis.DiagOverlap"));
                    var outOfTerm = (slot.StartDate.HasValue && slot.StartDate.Value < sem.StartDate) ||
                        (slot.EndDate.HasValue && slot.EndDate.Value > sem.EndDate);
                    if (outOfTerm) warnReasons.Add(lang.Get("Sis.DiagOutOfTerm"));

                    var warn = warnReasons.Count > 0;
                    var border = new Border
                    {
                        Background = warn ? UiHelpers.Theme("WarningBannerBackgroundBrush", this) : UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                        BorderBrush = warn ? UiHelpers.Theme("SubstitutionForegroundBrush", this) : UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                        BorderThickness = new Thickness(1),
                        CornerRadius = UiHelpers.OverlayRadius,
                        Padding = new Thickness(10, 8, 10, 8)
                    };

                    var outer = new StackPanel { Spacing = 8 };
                    var warnText = UiHelpers.CreateSecondaryText(string.Join(" · ", warnReasons), caption: true, this);
                    warnText.Foreground = UiHelpers.Theme("SubstitutionForegroundBrush", this);
                    warnText.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;

                    var infoText = new TextBlock
                    {
                        Text = $"{slot.Component.DisplayLabel} {slot.Section}  {slot.ClassNbr}\n{slot.Instructor}".Trim(),
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontWeight = FontWeights.SemiBold
                    };

                    var wdPanel = new WrappingButtonPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                    foreach (var w in Enum.GetValues<RustWeekday>())
                    {
                        var wdBtn = new ToggleButton
                        {
                            Content = lang.WeekdayShort(w),
                            IsChecked = slot.Weekdays.Contains(w),
                            Padding = new Thickness(5, 3, 5, 3),
                            MinWidth = 28,
                            CornerRadius = UiHelpers.ControlRadius
                        };
                        wdBtn.Click += (_, _) =>
                        {
                            slot.Weekdays = wdPanel.Children.OfType<ToggleButton>()
                                .Select((b, idx) => (b, idx))
                                .Where(x => x.b.IsChecked == true)
                                .Select(x => (RustWeekday)x.idx)
                                .ToList();
                            slot.IsTimeTbd = slot.Weekdays.Count == 0 || !slot.StartTime.HasValue || !slot.EndTime.HasValue;
                        };
                        wdPanel.Children.Add(wdBtn);
                    }

                    var removeBtn = UiHelpers.IconButton("\uE711", 13);
                    UiHelpers.Label(removeBtn, lang.Get("Common.Delete"));
                    removeBtn.VerticalAlignment = VerticalAlignment.Top;

                    var row1 = CoursePreviewLayout.Row(416, [1, 0],
                        new(infoText, 1, 0, 0), new(wdPanel, 0, 1, 0, 2), new(removeBtn, 0, 0, 1));

                    var stPicker = new QuickTimeInput(lang.Get("Form.StartTime"), slot.StartTime, lang.Get("Form.PickTime"));
                    var etPicker = new QuickTimeInput(lang.Get("Form.EndTime"), slot.EndTime, lang.Get("Form.PickTime"));
                    stPicker.TimeChanged += t => { slot.StartTime = t; slot.IsTimeTbd = slot.Weekdays.Count == 0 || !slot.StartTime.HasValue || !slot.EndTime.HasValue; };
                    etPicker.TimeChanged += t => { slot.EndTime = t; slot.IsTimeTbd = slot.Weekdays.Count == 0 || !slot.StartTime.HasValue || !slot.EndTime.HasValue; };

                    var roomBox = new TextBox
                    {
                        Header = lang.Get("Form.Location"),
                        Text = slot.Location ?? string.Empty,
                        PlaceholderText = lang.Get("Badge.RoomTbd"),
                        VerticalAlignment = VerticalAlignment.Bottom
                    };
                    roomBox.TextChanged += (_, _) => { slot.Location = string.IsNullOrWhiteSpace(roomBox.Text) ? null : roomBox.Text.Trim(); slot.IsLocationTbd = string.IsNullOrWhiteSpace(slot.Location); };

                    var hasAdvanced = outOfTerm
                        || (slot.WeekParity.HasValue && slot.WeekParity != WeekParity.All)
                        || slot.WeekRange is not null
                        || (slot.ExplicitWeeks is { Count: > 0 });
                    var advToggle = new ToggleButton
                    {
                        Content = lang.Get("Form.Advanced"),
                        IsChecked = hasAdvanced,
                        Padding = new Thickness(8, 5, 8, 5),
                        MinHeight = 32,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        CornerRadius = UiHelpers.ControlRadius
                    };

                    advToggle.HorizontalAlignment = HorizontalAlignment.Right;
                    var row2 = CoursePreviewLayout.Row(520, [1, 1],
                        new(stPicker, 1, 0, 0), new(etPicker, 1, 0, 1),
                        new(roomBox, 1.15, 1, 0), new(advToggle, 0, 1, 1));

                    var sdPicker = new CalendarDatePicker
                    {
                        Header = lang.Get("Form.StartDate"),
                        Date = UiHelpers.DateOnlyToPicker(slot.StartDate),
                        PlaceholderText = lang.FormatDate(sem.StartDate),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    var edPicker = new CalendarDatePicker
                    {
                        Header = lang.Get("Form.EndDate"),
                        Date = UiHelpers.DateOnlyToPicker(slot.EndDate),
                        PlaceholderText = lang.FormatDate(sem.EndDate),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    sdPicker.DateChanged += (_, _) => slot.StartDate = UiHelpers.PickerToDateOnly(sdPicker.Date);
                    edPicker.DateChanged += (_, _) => slot.EndDate = UiHelpers.PickerToDateOnly(edPicker.Date);

                    var datePair = CoursePreviewLayout.Row(405, [1],
                        new(sdPicker, 1, 0, 0), new(edPicker, 1, 1, 0));

                    var parity = new ComboBox
                    {
                        Header = lang.Get("Course.ParityLabel"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        ItemsSource = new[] { lang.Get("Sis.AllWeeks"), lang.Get("Badge.OddWeek"), lang.Get("Badge.EvenWeek") },
                        SelectedIndex = (int)(slot.WeekParity ?? WeekParity.All)
                    };
                    var rangeBox = new TextBox
                    {
                        Header = lang.Get("Course.WeekRangeLabel"),
                        PlaceholderText = lang.Get("Sis.WeekRangeHint"),
                        Text = slot.WeekRange is { } r ? $"{r.StartWeek}–{r.EndWeek}" : string.Empty
                    };
                    var weeksBox = new TextBox
                    {
                        Header = lang.Get("Course.SpecificWeeksLabel"),
                        PlaceholderText = lang.Get("Sis.SpecificWeeksHint"),
                        Text = string.Join(", ", slot.ExplicitWeeks ?? [])
                    };

                    var weekRow = CoursePreviewLayout.Row(490, [1, 1],
                        new(parity, 0.9, 0, 0, 2), new(rangeBox, 1, 1, 0), new(weeksBox, 1.1, 1, 1));

                    var advPanel = new StackPanel
                    {
                        Spacing = 8,
                        Visibility = hasAdvanced ? Visibility.Visible : Visibility.Collapsed,
                        Children = { datePair, weekRow }
                    };
                    advToggle.Click += (_, _) =>
                        advPanel.Visibility = advToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

                    void MarkWeeks()
                    {
                        var valid = ScheduleFormValidator.TryParseTeachingWeeks(rangeBox.Text, weeksBox.Text, out var range, out var weeks);
                        var outside = range?.EndWeek > sem.TotalTeachingWeeks || weeks?.Any(w => w > sem.TotalTeachingWeeks) == true;
                        border.Background = !valid || outside || warn ? UiHelpers.Theme("WarningBannerBackgroundBrush", this) : UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this);
                        if (outside)
                        {
                            warnText.Text = lang.Get("Sis.WeekOutsideTerm");
                            warnText.Visibility = Visibility.Visible;
                        }
                        else if (!warn)
                        {
                            warnText.Visibility = Visibility.Collapsed;
                        }
                    }
                    rangeBox.TextChanged += (_, _) => MarkWeeks();
                    weeksBox.TextChanged += (_, _) => MarkWeeks();

                    checkRows[slot] = () =>
                    {
                        var weeksValid = ScheduleFormValidator.TryParseTeachingWeeks(rangeBox.Text, weeksBox.Text, out var range, out var weeks);
                        slot.WeekRange = range;
                        slot.ExplicitWeeks = weeks;
                        slot.WeekParity = (WeekParity)Math.Max(0, parity.SelectedIndex);
                        bool outside = range?.EndWeek > sem.TotalTeachingWeeks || weeks?.Any(w => w > sem.TotalTeachingWeeks) == true;
                        slot.EffectiveStartDate = slot.StartDate ?? sem.StartDate;
                        slot.EffectiveEndDate = slot.EndDate ?? sem.EndDate;
                        var valid = weeksValid && !outside && slot.Weekdays.Count > 0 && slot.StartTime.HasValue &&
                            slot.EndTime.HasValue && slot.StartTime != slot.EndTime &&
                            slot.EffectiveStartDate <= slot.EffectiveEndDate;
                        border.BorderBrush = !valid ? UiHelpers.Theme("DangerTextBrush", this) : warn ? UiHelpers.Theme("SubstitutionForegroundBrush", this) : UiHelpers.Theme("CardStrokeColorDefaultBrush", this);
                        if (!valid)
                        {
                            warnText.Text = lang.Get(outside ? "Sis.WeekOutsideTerm" : "Sis.FixHighlighted");
                            warnText.Foreground = UiHelpers.Theme("DangerTextBrush", this);
                            warnText.Visibility = Visibility.Visible;
                            advToggle.IsChecked = true;
                            advPanel.Visibility = Visibility.Visible;
                        }
                        else if (warn)
                        {
                            warnText.Text = string.Join(" · ", warnReasons);
                            warnText.Foreground = UiHelpers.Theme("SubstitutionForegroundBrush", this);
                            warnText.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            warnText.Text = string.Empty;
                            warnText.Visibility = Visibility.Collapsed;
                        }
                        slot.IsTimeTbd = slot.Weekdays.Count == 0 || !slot.StartTime.HasValue || !slot.EndTime.HasValue;
                        return valid;
                    };

                    removeBtn.Click += (_, _) =>
                    {
                        checkRows.Remove(slot);
                        course.Slots.Remove(slot);
                        course.MeetingCount = course.Slots.Count;
                        heading.Text = Heading();
                        if (course.Slots.Count == 0)
                        {
                            currentPreview.Courses.Remove(course);
                            previewRowsPanel.Children.Remove(heading);
                        }
                        UpdatePreviewStatus();
                        previewRowsPanel.Children.Remove(border);
                    };

                    var rowId = $"SisRow_{rowIndex++}";
                    UiHelpers.SetAutomation(wdPanel, $"{rowId}_Weekday", lang.Get("Course.WeekdayLabel"));
                    stPicker.SetAutomation($"{rowId}_Start", lang.Get("Form.StartTime"));
                    etPicker.SetAutomation($"{rowId}_End", lang.Get("Form.EndTime"));
                    UiHelpers.SetAutomation(roomBox, $"{rowId}_Room", lang.Get("Form.Location"));
                    UiHelpers.SetAutomation(sdPicker, $"{rowId}_From", lang.Get("Form.StartDate"));
                    UiHelpers.SetAutomation(edPicker, $"{rowId}_Until", lang.Get("Form.EndDate"));
                    UiHelpers.SetAutomation(parity, $"{rowId}_Parity", lang.Get("Course.ParityLabel"));
                    UiHelpers.SetAutomation(rangeBox, $"{rowId}_Range", lang.Get("Course.WeekRangeLabel"));
                    UiHelpers.SetAutomation(weeksBox, $"{rowId}_Weeks", lang.Get("Course.SpecificWeeksLabel"));
                    UiHelpers.SetAutomation(removeBtn, $"{rowId}_Remove");

                    outer.Children.Add(row1);
                    outer.Children.Add(row2);
                    outer.Children.Add(advPanel);
                    outer.Children.Add(warnText);
                    border.Child = outer;
                    previewRowsPanel.Children.Add(border);
                }
            }
        }

        void SelectImporter()
        {
            InvalidatePreview();
            var package = Current();
            var spec = package.Manifest.Importer!;
            bool hkust = package.Id == ModuleIds.Hkust;
            bool online = spec.Format == "network";
            pasteBtn.Visibility = chooseFile.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
            fetch.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            instructions.Text = package.Id switch
            {
                ModuleIds.Hkust => lang.Get("Sis.Instructions"),
                ModuleIds.Table => lang.Get("Modules.Header"),
                _ when online => package.Manifest.Summary(lang.IsChinese),
                _ => package.Manifest.Summary(lang.IsChinese) + "\n" +
                     string.Join("  ", CourseDocument.Extensions(spec.Format)),
            };
            if (spec.UseScript && package.Manifest.NetworkHosts.Length > 0)
                instructions.Text += "\n" + PluginUi.NetworkNotice(lang, package.Manifest);
            openSisBtn.Visibility = hkust ? Visibility.Visible : Visibility.Collapsed;
            openPortal.Visibility = spec.Portal == null ? Visibility.Collapsed : Visibility.Visible;
            if (spec.Portal != null) ToolTipService.SetToolTip(openPortal, spec.Portal);
            if (adapters.SelectedIndex >= 0 && _ctx.Preferences.CourseImporterId != package.Id)
            {
                _ctx.Preferences.CourseImporterId = package.Id;
                _ctx.ScheduleSavePreferences();
            }
        }

        async Task ReadAsync(bool file, bool online = false)
        {
            if (busy) return;
            if (semCombo.SelectedItem is not SemesterDto sem || _ctx.Api is not { } api)
            {
                SetStatus(lang.Get(_ctx.Api is null ? "Common.Connecting" : "Form.SemesterRequired"));
                return;
            }
            var package = Current();
            var format = package.Manifest.Importer!.Format;
            if (online != (format == "network")) return;
            var version = previewVersion;
            var hint = lang.Get(format == "hkust" ? "Sis.ClipboardHint" : "Modules.NoClipboard");
            SetBusy(true);
            try
            {
                string? path = null;
                if (file)
                {
                    path = await PluginUi.PickAsync(_owner, CourseDocument.Extensions(format));
                    if (path == null || version != previewVersion) return;
                }
                InvalidatePreview();
                version = previewVersion;
                using var read = activePreview = new CancellationTokenSource();
                SetBusy(true);
                if (package.Manifest.LoginUrl != null && !_ctx.Modules.HasSession(package)
                    && !await PluginLogin.ShowAsync(_ctx, package, read.Token)) return;
                if (version != previewVersion || read.IsCancellationRequested) return;
                SetStatus(lang.Get("Modules.Loading"));
                CourseDocument document;
                if (online)
                    document = CourseDocument.Online();
                else if (path != null)
                    document = await CourseDocument.ReadFileAsync(path, format, read.Token);
                else
                {
                    var clipboard = Clipboard.GetContent();
                    bool html = format is "html" or "hkust";
                    if (!clipboard.Contains(html ? StandardDataFormats.Html : StandardDataFormats.Text))
                    {
                        SetStatus(hint);
                        return;
                    }
                    var content = html ? await clipboard.GetHtmlFormatAsync() : await clipboard.GetTextAsync();
                    if (version != previewVersion) return;
                    document = await Task.Run(() => CourseDocument.FromText(content, format), read.Token);
                }
                if (version != previewVersion) return;
                SetStatus(lang.Get("Modules.Preparing"));
                var result = await new CourseImport(_ctx.Modules).PreviewAsync(package, sem, document,
                    api.PreviewSisAsync, read.Token);
                if (version != previewVersion || (semCombo.SelectedItem as SemesterDto)?.Id != sem.Id ||
                    package != Current() || api != _ctx.Api) return;
                currentPreview = result;
                sourceCaption.Text = $"{sem.Name}  ·  {package.Manifest.DisplayName(lang.IsChinese)}";
                ToolTipService.SetToolTip(sourceCaption, sourceCaption.Text);
                sourceCaption.Visibility = Visibility.Visible;
                RenderPreview(sem);
                UpdatePreviewStatus();
                statusText.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
            }
            catch (Exception ex)
            {
                if (version != previewVersion) return;
                activePreview = null;
                InvalidatePreview();
                SetStatus(ex is DaemonApiException { StatusCode: 400 } ? hint : PluginUi.Message(lang, ex));
            }
            finally
            {
                if (version == previewVersion)
                {
                    activePreview = null;
                    SetBusy(false);
                }
            }
        }

        adapters.SelectionChanged += (_, _) => SelectImporter();
        SelectImporter();
        pasteBtn.Click += async (_, _) => await ReadAsync(false);
        chooseFile.Click += async (_, _) => await ReadAsync(true);
        fetch.Click += async (_, _) => await ReadAsync(false, online: true);
        logout.Click += (_, _) =>
        {
            _ctx.Modules.Logout(Current());
            InvalidatePreview();
            SetStatus(lang.Get("Modules.LoggedOut"));
        };
        var pasteAccel = new KeyboardAccelerator { Key = VirtualKey.V, Modifiers = VirtualKeyModifiers.Control };
        pasteAccel.Invoked += async (_, args) =>
        {
            if (pasteBtn.Visibility != Visibility.Visible || FocusManager.GetFocusedElement(root) is TextBox) return;
            args.Handled = true;
            await ReadAsync(false);
        };
        pasteBtn.KeyboardAccelerators.Add(pasteAccel);

        semCombo.SelectionChanged += (_, _) =>
        {
            if (semCombo.SelectedItem is SemesterDto s)
            {
                SelectedTermId = s.Id;
                TermsList.SelectedIndex = Vm.Semesters.ToList().FindIndex(x => x.Id == s.Id);
            }
            InvalidatePreview();
        };

        var pendingAction = 0; // 0 = none, 1 = create semester, 2 = confirm replace

        newSemBtn.Click += (_, _) =>
        {
            pendingAction = 1;
            dialog.Hide();
        };

        bool committing = false;
        dialog.Closing += (_, e) => e.Cancel = committing;
        async Task<bool> CommitAsync(SemesterDto sem, SisParsePreviewDto preview, Dictionary<Guid, long>? replace)
        {
            if (_ctx.Api is not { } api || !_ctx.Modules.IsCurrent(Current()))
            {
                InvalidatePreview();
                SetStatus(lang.Get("Modules.Error.Changed"));
                return false;
            }

            committing = true;
            closeBtn.IsEnabled = cancelBtn.IsEnabled = scroll.IsEnabled = false;
            SetBusy(true);
            try
            {
                var imported = await api.ImportSisAsync(new SisImportRequestDto
                {
                    SemesterId = sem.Id,
                    ReplaceExisting = replace != null,
                    ExpectedSemesterRev = sem.Rev,
                    ExpectedCourseRevisions = replace,
                    ExpectedModuleDigest = Current().Digest,
                    PreviewOverride = preview
                });
                SelectedTermId = sem.Id;
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Format("Sis.ImportedNotice", imported.Count));
                return true;
            }
            catch (DaemonApiException ex) when (ex.StatusCode is 404 or 409 or 503)
            {
                await _ctx.RefreshCacheAsync();
                PopulateSemesters(sem.Id);
                InvalidatePreview();
                SetStatus(lang.Get(ex.StatusCode == 503 ? "Modules.Error.Changed" : "Modules.StalePreview"));
                return false;
            }
            catch (Exception)
            {
                SetStatus(lang.Get("Modules.SaveFailed"));
                statusText.StartBringIntoView();
                return false;
            }
            finally
            {
                committing = false;
                closeBtn.IsEnabled = cancelBtn.IsEnabled = scroll.IsEnabled = true;
                SetBusy(false);
            }
        }

        commitBtn.Click += async (_, _) =>
        {
            if (busy) return;
            if (semCombo.SelectedItem is not SemesterDto sem)
            {
                _ctx.Notify(lang.Get("Form.SemesterRequired"), true);
                return;
            }
            if (currentPreview is not { } preview || checkRows.Count == 0 || preview.Courses.Any(c => c.Slots.Count == 0))
                return;
            var term = _ctx.FindSemester(sem.Id);
            if (!_ctx.Modules.IsCurrent(Current()) || term == null || term.Rev != sem.Rev ||
                term.StartDate != sem.StartDate || term.EndDate != sem.EndDate || term.WeekStartDay != sem.WeekStartDay)
            {
                InvalidatePreview();
                PopulateSemesters(sem.Id);
                SetStatus(lang.Get("Modules.Error.Changed"));
                return;
            }
            if (!checkRows.Values.Select(check => check()).ToArray().All(ok => ok))
            {
                SetStatus(lang.Get("Sis.FixHighlighted"));
                statusText.StartBringIntoView();
                return;
            }

            if (replaceRadio.IsChecked == true)
            {
                pendingAction = 2;
                dialog.Hide();
                return;
            }

            if (await CommitAsync(sem, preview, null)) dialog.Hide();
        };

        void Resize(XamlRoot r, XamlRootChangedEventArgs? _)
        {
            rootGrid.Width = Math.Clamp(r.Size.Width - 96, 268, 680);
            rootGrid.MaxHeight = Math.Clamp(r.Size.Height - 220, 320, 620);
        }

        if (_sisDialogOpen) return;
        _sisDialogOpen = true;
        Resize(root, null);
        root.Changed += Resize;
        try
        {
            while (true)
            {
                pendingAction = 0;
                await dialog.ShowAsync();
                if (pendingAction == 1)
                {
                    var created = await ShowSemesterDialogAsync(null, root);
                    PopulateSemesters(created?.Id ?? SelectedTermId);
                    continue;
                }
                if (pendingAction == 2 && semCombo.SelectedItem is SemesterDto sem && currentPreview is { } preview)
                {
                    var revisions = _ctx.Courses.Where(c => c.SemesterId == sem.Id).ToDictionary(c => c.Id, c => c.Rev);
                    var confirmed = await UiHelpers.ConfirmAsync(
                        this,
                        lang.Get("Sis.ReplaceConfirmTitle"),
                        $"{sem.Name}  ·  {revisions.Count} → {preview.Courses.Count}",
                        lang.Get("Sis.Replace"),
                        lang);
                    if (confirmed && await CommitAsync(sem, preview, revisions)) break;
                    continue;
                }
                break;
            }
        }
        finally
        {
            ++previewVersion;
            activePreview?.Cancel();
            activePreview = null;
            root.Changed -= Resize;
            _sisDialogOpen = false;
        }
    }
}
