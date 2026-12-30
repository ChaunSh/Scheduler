using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Scheduler.App.Helpers;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Scheduler.Client.Services;
using Scheduler.Client.Validation;
using Windows.System;
using Windows.UI.Text;

namespace Scheduler.App.Controls;

/// <summary>Hosts the schedule forms in one modal dialog, retaining drafts across child dialogs.</summary>
public sealed class ScheduleEditor : UserControl
{
    private enum NewEventKind { Personal, Activity, Exam, Course, Holiday }

    private sealed class QuickEventDraft
    {
        public string Title { get; set; } = string.Empty;
        public DateOnly? Date { get; set; }
        public TimeOnly? StartTime { get; set; }
        public TimeOnly? EndTime { get; set; }
        public string? Location { get; set; }
        public string? Notes { get; set; }
        public bool IsAllDay { get; set; }
        public Guid? TermId { get; set; }
    }

    private readonly FrameworkElement _host;
    private readonly ContentDialog _dialog = new();
    private readonly AppWindowContext _ctx;
    private readonly Grid _root = new();
    private readonly TextBlock _headerTitle = new() { Style = UiHelpers.AppStyle("SubtitleTextBlockStyle"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ScrollViewer _scroll = new()
    {
        Padding = new Thickness(0, 0, 12, 8),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly Grid _actions = new() { Padding = new Thickness(0, 12, 0, 0) };
    private readonly Button _close = UiHelpers.IconButton("\uE711");
    private readonly StackPanel _body = new() { Spacing = 10 };

    private Task? _showing;
    private bool _childOpen;
    private ComboBox? _semesterBox;
    private int _section;
    private bool _suppressTypeSwitch;
    private QuickEventDraft? _newDraft;

    public Func<XamlRoot, Task<SemesterDto?>>? CreateTermAsync { get; set; }

    public ScheduleEditor(AppWindowContext ctx, FrameworkElement host)
    {
        _ctx = ctx;
        _host = host;

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerTitle.VerticalAlignment = VerticalAlignment.Center;
        hdr.Children.Add(_headerTitle);

        _close.Click += (_, _) => _dialog.Hide();
        UiHelpers.SetAutomation(_close, "EditorCloseButton", _ctx.I18n.Get("Calendar.Close"), alsoToolTip: true);
        Grid.SetColumn(_close, 1);
        hdr.Children.Add(_close);
        Grid.SetRow(hdr, 0);
        _root.Children.Add(hdr);

        _scroll.Content = _body;
        Grid.SetRow(_scroll, 1);
        _root.Children.Add(_scroll);

        Grid.SetRow(_actions, 2);
        _root.Children.Add(_actions);

        _ctx.I18n.LanguageChanged += () => UiHelpers.Label(_close, _ctx.I18n.Get("Calendar.Close"));
        Content = _root;
        _dialog.Content = this;
    }

    private void BeginSection(bool preserveDraft = false)
    {
        _section++;
        _semesterBox = null;
        if (!preserveDraft) _newDraft = null;
        _actions.Children.Clear();
        _body.Children.Clear();
        _scroll.ChangeView(null, 0, null, true);
        if (_showing is null) _host.DispatcherQueue.TryEnqueue(async () => await PresentAsync());
    }

    private async Task PresentAsync()
    {
        if (_showing is not null || _childOpen || _host.XamlRoot is not { } root) return;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _showing = closed.Task;
        void Resize(XamlRoot r, XamlRootChangedEventArgs? args)
        {
            Width = Math.Clamp(r.Size.Width - 112, 320, 488);
            MaxHeight = Math.Clamp(r.Size.Height - 220, 300, 620);
        }
        try
        {
            if (_dialog.XamlRoot is null) _dialog.XamlRoot = root;
            Resize(root, null);
            root.Changed += Resize;
            await _dialog.ShowAsync();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
        finally
        {
            root.Changed -= Resize;
            _showing = null;
            closed.TrySetResult();
        }
    }

    private async Task<T> ChildAsync<T>(Func<Task<T>> show)
    {
        if (_childOpen || _showing is null) throw new InvalidOperationException();
        _childOpen = true;
        var parent = _showing;
        try
        {
            _dialog.Hide();
            await parent;
            return await show();
        }
        finally
        {
            _childOpen = false;
            _ = PresentAsync();
        }
    }

    private async void AddTerm(object sender, RoutedEventArgs args)
    {
        if (CreateTermAsync is null || _semesterBox is null) return;
        try
        {
            var term = await ChildAsync(() => CreateTermAsync(_host.XamlRoot));
            if (term is null) return;
            _semesterBox.Items.Add(term);
            _semesterBox.SelectedItem = term;
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private static Grid Pair(FrameworkElement left, FrameworkElement right, double leftStars = 1, double rightStars = 1)
    {
        var pair = new Grid { ColumnSpacing = 8 };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftStars, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(rightStars, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        pair.Children.Add(left);
        pair.Children.Add(right);
        return pair;
    }

    private CalendarDatePicker MakeDatePicker(string header, DateOnly? value, string? placeholder = null) => new()
    {
        Language = _ctx.I18n.EffectiveCulture,
        Header = header,
        Date = UiHelpers.DateOnlyToPicker(value),
        PlaceholderText = placeholder ?? header,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private QuickTimeInput MakeQuickTime(string header, TimeOnly? value)
        => new(header, value, _ctx.I18n.Get("Form.PickTime"));

    private StackPanel TimePair(QuickTimeInput start, QuickTimeInput end)
    {
        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle")
        };
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        void Refresh(TimeOnly? _)
        {
            var error = start.SelectedTime is null || end.SelectedTime is null || start.SelectedTime == end.SelectedTime;
            var nextDay = end.SelectedTime < start.SelectedTime;
            hint.Visibility = error || nextDay ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = error ? _ctx.I18n.Get("Form.InvalidTime") : nextDay ? _ctx.I18n.Get("Form.Overnight") : string.Empty;
            hint.Foreground = UiHelpers.Theme(error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush", this);
        }
        start.TimeChanged += Refresh;
        end.TimeChanged += Refresh;
        Refresh(null);
        return new StackPanel { Spacing = 4, Children = { Pair(start, end), hint } };
    }

    private static NumberBox MakeIntBox(string header, double value, double min = 1, double max = 365) => new()
    {
        Header = header,
        Value = value,
        Minimum = min,
        Maximum = max,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private void FocusDeferred(Control target)
    {
        var section = _section;
        _host.DispatcherQueue.TryEnqueue(() =>
        {
            if (_section == section && target.IsLoaded)
                target.Focus(FocusState.Programmatic);
        });
    }

    private void SetFooterActions(Button saveBtn, Action onSave, Button? deleteBtn = null)
    {
        if (deleteBtn?.Parent is Panel oldDelParent)
            oldDelParent.Children.Remove(deleteBtn);
        if (saveBtn.Parent is Panel oldSaveParent)
            oldSaveParent.Children.Remove(saveBtn);

        _actions.Children.Clear();
        _actions.ColumnDefinitions.Clear();
        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (deleteBtn is not null)
            _actions.Children.Add(deleteBtn);

        var cancelBtn = new Button { Content = _ctx.I18n.Get("Common.Cancel") };
        UiHelpers.SetAutomation(cancelBtn, "EditorCancelButton");
        cancelBtn.Click += (_, _) => _dialog.Hide();

        saveBtn.Click += (_, _) => onSave();
        var accel = new KeyboardAccelerator { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control };
        accel.Invoked += (_, args) =>
        {
            args.Handled = true;
            if (saveBtn.IsEnabled)
                onSave();
        };
        saveBtn.KeyboardAccelerators.Add(accel);
        ToolTipService.SetToolTip(saveBtn, "Ctrl+Enter");

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancelBtn, saveBtn } };
        Grid.SetColumn(right, 1);
        _actions.Children.Add(right);
    }

    private (Grid Bar, Dictionary<RustWeekday, ToggleButton> Buttons) BuildWeekdayChipBar(
        string idPrefix,
        HashSet<RustWeekday> initial,
        bool singleSelect,
        Action onChange)
    {
        var lang = _ctx.I18n;
        var grid = new Grid { ColumnSpacing = 4 };
        var buttons = new Dictionary<RustWeekday, ToggleButton>();
        var allWds = Enum.GetValues<RustWeekday>();
        var suppress = false;

        for (var i = 0; i < allWds.Length; i++)
        {
            var wd = allWds[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var btn = new ToggleButton
            {
                Content = lang.WeekdayShort(wd),
                IsChecked = initial.Contains(wd),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0,
                Padding = new Thickness(4, 5, 4, 5),
                CornerRadius = UiHelpers.ControlRadius
            };
            UiHelpers.SetAutomation(btn, $"{idPrefix}_{wd}", lang.WeekdayShort(wd));
            btn.Click += (_, _) =>
            {
                if (suppress) return;
                if (singleSelect)
                {
                    suppress = true;
                    foreach (var kv in buttons)
                        kv.Value.IsChecked = kv.Key == wd;
                    suppress = false;
                }
                onChange();
            };
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
            buttons[wd] = btn;
        }
        return (grid, buttons);
    }

    private WrappingButtonPanel BuildDurationChips(
        QuickTimeInput start,
        QuickTimeInput end,
        (string Label, int Minutes)[] presets,
        string idPrefix)
    {
        var row = new WrappingButtonPanel { Spacing = 4 };
        var endEditedManually = false;
        var preservedSpan = TimeSpan.FromMinutes(60);
        if (start.SelectedTime is { } s0 && end.SelectedTime is { } e0)
        {
            preservedSpan = e0.ToTimeSpan() - s0.ToTimeSpan();
            if (preservedSpan <= TimeSpan.Zero) preservedSpan += TimeSpan.FromDays(1);
        }

        end.TimeEdited += () => endEditedManually = true;
        start.TimeChanged += newStart =>
        {
            if (endEditedManually || !newStart.HasValue) return;
            end.SelectedTime = newStart.Value.Add(preservedSpan);
        };

        foreach (var (label, minutes) in presets)
        {
            var pill = new Button
            {
                Style = UiHelpers.AppStyle("SubtleButtonStyle"),
                Content = label,
                Padding = new Thickness(8, 3, 8, 3),
                MinWidth = 0,
                MinHeight = 24
            };
            UiHelpers.SetAutomation(pill, $"{idPrefix}_Dur_{minutes}", label);
            pill.Click += (_, _) =>
            {
                if (start.SelectedTime is not { } st) return;
                preservedSpan = TimeSpan.FromMinutes(minutes);
                endEditedManually = false;
                end.SelectedTime = st.Add(preservedSpan);
            };
            row.Children.Add(pill);
        }
        return row;
    }

    private (StackPanel Host, TextBox Box) BuildReminderField(
        string idPrefix,
        List<int> initial,
        (string Label, int Minutes)[] presets)
    {
        var lang = _ctx.I18n;
        var box = new TextBox
        {
            Header = lang.Get("Form.RemindersHint"),
            Text = string.Join(",", initial)
        };
        UiHelpers.SetAutomation(box, idPrefix);

        var chips = new WrappingButtonPanel { Spacing = 4 };
        var offBtn = new Button
        {
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            Content = lang.Get("Form.ReminderOff"),
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 24
        };
        UiHelpers.SetAutomation(offBtn, $"{idPrefix}_Off", lang.Get("Form.ReminderOff"));
        offBtn.Click += (_, _) => box.Text = string.Empty;
        chips.Children.Add(offBtn);

        foreach (var (label, minutes) in presets)
        {
            var chip = new Button
            {
                Style = UiHelpers.AppStyle("SubtleButtonStyle"),
                Content = label,
                Padding = new Thickness(8, 3, 8, 3),
                MinWidth = 0,
                MinHeight = 24
            };
            UiHelpers.SetAutomation(chip, $"{idPrefix}_{minutes}", label);
            chip.Click += (_, _) =>
            {
                if (!ValidateReminders(box, out var list)) return;
                if (!list.Remove(minutes)) list.Add(minutes);
                box.Text = string.Join(",", list.OrderByDescending(x => x));
            };
            chips.Children.Add(chip);
        }

        return (new StackPanel { Spacing = 4, Children = { box, chips } }, box);
    }

    private SelectorBar BuildNewTypeSwitcher(NewEventKind current, Func<QuickEventDraft> captureDraft)
    {
        var lang = _ctx.I18n;
        var bar = new SelectorBar();
        UiHelpers.SetAutomation(bar, "EditorNewTypeSelectorBar");

        var items = new (NewEventKind Kind, string Label, string Id)[]
        {
            (NewEventKind.Personal, lang.Get("Entity.PersonalEvent"), "NewTypePersonal"),
            (NewEventKind.Activity, lang.Get("Entity.Activity"), "NewTypeActivity"),
            (NewEventKind.Exam, lang.Get("Entity.Exam"), "NewTypeExam"),
            (NewEventKind.Course, lang.Get("Entity.Course"), "NewTypeCourse"),
            (NewEventKind.Holiday, lang.Get("Entity.DayOverride"), "NewTypeHoliday")
        };

        SelectorBarItem? selected = null;
        foreach (var (kind, label, id) in items)
        {
            var item = new SelectorBarItem { Text = label, Tag = kind, Padding = new Thickness(8, 6, 8, 6) };
            UiHelpers.SetAutomation(item, id);
            bar.Items.Add(item);
            if (kind == current) selected = item;
        }

        _suppressTypeSwitch = true;
        bar.SelectedItem = selected;
        _suppressTypeSwitch = false;

        bar.SelectionChanged += (_, _) =>
        {
            if (_suppressTypeSwitch || bar.SelectedItem is not SelectorBarItem { Tag: NewEventKind next } || next == current)
                return;
            var draft = captureDraft();
            _newDraft = draft;
            switch (next)
            {
                case NewEventKind.Personal:
                    ShowPersonalEventEditor(null, draft.Date, draft.StartTime, draft.EndTime);
                    break;
                case NewEventKind.Activity:
                    ShowActivityEditor(null, draft.Date, draft.StartTime, draft.EndTime);
                    break;
                case NewEventKind.Exam:
                    ShowExamEditor(null, draft.Date, draft.StartTime, draft.EndTime);
                    break;
                case NewEventKind.Course:
                    ShowCourseEditor(null, termId: draft.TermId);
                    break;
                case NewEventKind.Holiday:
                    ShowHolidayAndDayOverrideEditor(draft.Date);
                    break;
            }
        };

        return bar;
    }

    private bool ValidateDate(CalendarDatePicker picker, bool optional = false)
    {
        if (optional || UiHelpers.PickerToDateOnly(picker.Date).HasValue) return true;
        _ctx.Notify(_ctx.I18n.Get("Form.InvalidDate"), true);
        picker.Focus(FocusState.Programmatic);
        return false;
    }

    private bool ValidateReminders(TextBox box, out List<int> minutes)
    {
        if (ScheduleFormValidator.TryParseReminders(box.Text, out minutes)) return true;
        _ctx.Notify(_ctx.I18n.Get("Canvas.RemindersInvalid"), true);
        box.Focus(FocusState.Programmatic);
        return false;
    }

    private bool ValidateQuickTimes(QuickTimeInput start, QuickTimeInput end)
    {
        if (start.SelectedTime is { } st && end.SelectedTime is { } et && st != et)
            return true;
        _ctx.Notify(_ctx.I18n.Get("Form.InvalidTime"), true);
        if (start.SelectedTime is null) start.FocusInput();
        else end.FocusInput();
        return false;
    }

    private async Task DeleteAsync(string label, Func<Task> delete, bool series = false, string? action = null)
    {
        try
        {
            var message = series ? $"{label}\n{_ctx.I18n.Get("Common.DeleteHint")}" : label;
            if (!await ChildAsync(() => UiHelpers.ConfirmAsync(_host, action ?? _ctx.I18n.Get("Common.DeleteTitle"),
                message, action ?? _ctx.I18n.Get("Common.Delete"), _ctx.I18n))) return;
            var section = _section;
            await delete();
            await _ctx.RefreshCacheAsync();
            if (_section == section) _dialog.Hide();
        }
        catch (Exception ex) { _ctx.Notify(ex.Message, true); }
    }

    private Button UndoButton(string id, string key, string label, Func<DaemonApiClient, Task> undo)
    {
        var action = _ctx.I18n.Get(key);
        var button = new Button { Content = new TextBlock { Text = action, TextWrapping = TextWrapping.Wrap } };
        UiHelpers.SetAutomation(button, id, action);
        button.Click += async (_, _) =>
        {
            if (_ctx.Api is not { } api) return;
            button.IsEnabled = false;
            try { await DeleteAsync(label, () => undo(api), action: action); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    public IEnumerable<ScheduleAdjustment> Adjustments() => ScheduleAdjustment.Build(_ctx.I18n,
        _ctx.Holidays, _ctx.DayOverrides, _ctx.InstanceOverrides, _ctx.RecurrenceExceptions,
        _ctx.Courses, _ctx.Activities, _ctx.PersonalEvents);

    public void ShowAdjustment(EntityKind kind, Guid id)
    {
        switch (kind)
        {
            case EntityKind.Holiday when _ctx.Holidays.Find(h => h.Id == id) is { } holiday:
                ShowHolidayAndDayOverrideEditor(holiday: holiday);
                return;
            case EntityKind.CalendarDayOverride when _ctx.DayOverrides.Find(d => d.Id == id) is { } day:
                ShowHolidayAndDayOverrideEditor(rule: day);
                return;
            case EntityKind.CourseInstanceOverride when _ctx.InstanceOverrides.Find(i => i.Id == id) is { } instance:
                var course = _ctx.Courses.Find(c => c.Slots.Any(s => s.Id == instance.SlotId));
                if (course is null) break;
                ShowCourseEditor(course, instance.SlotId, instance.OriginalDate, adjustment: instance);
                return;
            case EntityKind.RecurrenceException when _ctx.RecurrenceExceptions.Find(e => e.Id == id) is { } entry:
                if (entry.OwnerKind == RecurrenceOwnerKind.Activity &&
                    _ctx.Activities.Find(a => a.Id == entry.OwnerId) is { Recurrence: not null } activity)
                {
                    ShowActivityEditor(activity, occurrenceDate: entry.OccurrenceDate);
                    return;
                }
                if (entry.OwnerKind == RecurrenceOwnerKind.PersonalEvent &&
                    _ctx.PersonalEvents.Find(p => p.Id == entry.OwnerId) is { Recurrence: not null } personal)
                {
                    ShowPersonalEventEditor(personal, occurrenceDate: entry.OccurrenceDate);
                    return;
                }
                break;
        }
        _ctx.Notify(_ctx.I18n.Get("Common.NoItems"), true);
    }

    public void ShowAllDayItem(EvaluatedAllDayItemDto item)
    {
        if (item.Kind == TimelineItemKind.Activity && _ctx.Activities.FirstOrDefault(a => a.Id == item.EntityId) is { } activity)
            ShowActivityEditor(activity, occurrenceDate: item.OriginalDate);
        else if (item.Kind == TimelineItemKind.PersonalEvent && _ctx.PersonalEvents.FirstOrDefault(e => e.Id == item.EntityId) is { } personal)
            ShowPersonalEventEditor(personal, occurrenceDate: item.OriginalDate);
        else _ctx.Notify(_ctx.I18n.Get("Common.NoItems"), true);
    }

    public void ShowDaySummary(EvaluatedDayDto day)
    {
        var lang = _ctx.I18n;
        _headerTitle.Text = $"{lang.FormatDate(day.Date)} ({lang.WeekdayLetter(RustWeekdayExtensions.FromDateOnly(day.Date))})";
        BeginSection();

        foreach (var adjustment in Adjustments().Where(a => a.AppliesTo(day.Date)))
        {
            var content = new StackPanel { Spacing = 2 };
            content.Children.Add(new TextBlock { Text = adjustment.Title, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(UiHelpers.CreateSecondaryText(adjustment.Subtitle, true, this));
            var button = new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            UiHelpers.SetAutomation(button, $"Adjustment_{adjustment.Id:N}", $"{adjustment.Title}, {adjustment.Subtitle}");
            button.Click += (_, _) => ShowAdjustment(adjustment.Kind, adjustment.Id);
            _body.Children.Add(button);
        }

        foreach (var ad in day.AllDayItems)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = $"{lang.Get("Common.AllDay")}   {ad.Title}", TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            CalendarDetails.SetAccessibilityLabel(button, _ctx, ad);
            button.Click += (_, _) => ShowAllDayItem(ad);
            _body.Children.Add(button);
        }

        foreach (var ddl in day.Deadlines)
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock { Text = $"{UiHelpers.DeadlineTime(ddl, _ctx)}   {ddl.Title}", TextWrapping = TextWrapping.Wrap };
            var check = new CheckBox { MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            UiHelpers.SetAutomation(check, $"SummaryToggle_{ddl.Id:N}", lang.Format("Canvas.ToggleDeadlineAria", ddl.Title));
            var textBtn = new Button
            {
                Style = UiHelpers.AppStyle("SubtleButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(4, 4, 4, 4),
                Content = label
            };
            void SyncCheck()
            {
                CalendarDetails.SetAccessibilityLabel(textBtn, _ctx, ddl);
                check.IsChecked = ddl.IsCompleted;
                label.Foreground = UiHelpers.Theme(ddl.IsCompleted ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush", this);
                label.TextDecorations = ddl.IsCompleted ? TextDecorations.Strikethrough : TextDecorations.None;
            }
            SyncCheck();
            check.Click += async (_, _) =>
            {
                check.IsEnabled = false;
                try
                {
                    if (_ctx.Api is null) return;
                    var done = check.IsChecked == true;
                    await _ctx.Api.SetCanvasCompletedAsync(ddl.Id, done);
                    ddl.IsCompleted = done;
                    await _ctx.RefreshCacheAsync();
                    if (_ctx.CanvasDeadlines.FirstOrDefault(d => d.Id == ddl.Id) is { } current)
                    {
                        ddl.IsCompleted = current.IsCompleted;
                        if (current.Rev == ddl.Rev + 1) ddl.Rev = current.Rev;
                    }
                }
                catch (Exception ex) { _ctx.Notify(ex.Message, true); }
                finally { SyncCheck(); check.IsEnabled = true; }
            };
            textBtn.Click += (_, _) => ShowDeadlineEditor(ddl);
            var editBtn = UiHelpers.IconButton("\uE70F", 12);
            UiHelpers.SetAutomation(editBtn, $"SummaryEdit_{ddl.Id:N}", lang.Get("Calendar.EditEvent"), alsoToolTip: true);
            editBtn.Click += (_, _) => ShowDeadlineEditor(ddl);
            Grid.SetColumn(textBtn, 1);
            Grid.SetColumn(editBtn, 2);
            row.Children.Add(check);
            row.Children.Add(textBtn);
            row.Children.Add(editBtn);
            _body.Children.Add(row);
        }

        if (day.TimelineItems.Count == 0 && _body.Children.Count == 0)
            _body.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Common.NoItems"), false, this));
        else
        {
            foreach (var it in day.TimelineItems)
            {
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Content = new TextBlock
                    {
                        Text = $"{it.TimeRange}  {it.Title}",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = UiHelpers.Theme(it.IsGhost ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush", this),
                        TextDecorations = it.IsGhost ? TextDecorations.Strikethrough : TextDecorations.None
                    }
                };
                CalendarDetails.SetAccessibilityLabel(btn, _ctx, it);
                btn.Click += (_, _) => ShowTimelineItem(it);
                _body.Children.Add(btn);
            }
        }

        var addBtn = new Button
        {
            Content = $"+ {lang.Get("Calendar.Add")}",
            Style = UiHelpers.AppStyle("AccentButtonStyle")
        };
        UiHelpers.SetAutomation(addBtn, "DaySummaryAddButton");
        addBtn.Click += (_, _) => ShowPersonalEventEditor(null, day.Date);
        _actions.ColumnDefinitions.Clear();
        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(addBtn, 1);
        _actions.Children.Add(addBtn);
    }

    public void ShowDeadlineEditor(CanvasDeadlineDto ddl)
    {
        var lang = _ctx.I18n;
        _headerTitle.Text = ddl.Title;
        BeginSection();

        if (!string.IsNullOrWhiteSpace(ddl.CourseTag))
            _body.Children.Add(UiHelpers.CreateSecondaryText(ddl.CourseTag, caption: true, this));

        var zone = UiHelpers.GetCanvasTimeZone(_ctx);
        var localDue = TimeZoneInfo.ConvertTime(ddl.DueAtUtc, zone);
        var localDate = CanvasDeadlineTime.DueDate(ddl, zone);
        var dueDatePicker = MakeDatePicker(lang.Get("Canvas.RealDueDate"), localDate);
        var allDayToggle = new ToggleSwitch
        {
            Header = lang.Get("Common.AllDay"),
            OnContent = lang.Get("Common.On"),
            OffContent = lang.Get("Common.Off"),
            IsOn = ddl.IsAllDay,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        var dueTimePicker = MakeQuickTime(lang.Get("Canvas.RealDueTime"), ddl.IsAllDay ? new TimeOnly(23, 59) : TimeOnly.FromDateTime(localDue.DateTime));
        dueTimePicker.Visibility = ddl.IsAllDay ? Visibility.Collapsed : Visibility.Visible;
        allDayToggle.Toggled += (_, _) => dueTimePicker.Visibility = allDayToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;

        var displayDatePicker = MakeDatePicker(lang.Get("Canvas.DisplayDate"), ddl.DisplayDate, lang.FormatDate(localDate));
        dueDatePicker.DateChanged += (_, _) =>
        {
            if (UiHelpers.PickerToDateOnly(dueDatePicker.Date) is { } d)
                displayDatePicker.PlaceholderText = lang.FormatDate(d);
        };
        var resetDisplayBtn = new Button
        {
            Content = lang.Get("Canvas.FollowDueDate"),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        resetDisplayBtn.Click += (_, _) => displayDatePicker.Date = null;

        UiHelpers.SetAutomation(dueDatePicker, "DeadlineDueDatePicker");
        UiHelpers.SetAutomation(allDayToggle, "DeadlineAllDayToggle");
        dueTimePicker.SetAutomation("DeadlineDueTimePicker", lang.Get("Canvas.RealDueTime"));
        UiHelpers.SetAutomation(displayDatePicker, "DeadlineDisplayDatePicker");
        UiHelpers.SetAutomation(resetDisplayBtn, "DeadlineResetDisplayBtn");

        var displayRow = new Grid { ColumnSpacing = 8 };
        displayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        displayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        displayRow.Children.Add(displayDatePicker);
        Grid.SetColumn(resetDisplayBtn, 1);
        displayRow.Children.Add(resetDisplayBtn);

        _body.Children.Add(UiHelpers.CreateSecondaryText(lang.Format("Canvas.TimezoneInfo", _ctx.CanvasTimeZoneId), caption: true, this));
        _body.Children.Add(Pair(dueDatePicker, allDayToggle, 1, 0.55));
        _body.Children.Add(dueTimePicker);
        _body.Children.Add(displayRow);
        _body.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Canvas.OverrideDueHint"), caption: true, this));
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        _body.Children.Add(error);

        var saveBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(saveBtn, "DeadlineSaveButton");
        var delBtn = new Button { Content = lang.Get("Common.Delete") };
        async void SaveDeadline()
        {
            if (_ctx.Api is null || !ValidateDate(dueDatePicker)) return;
            var dueDate = UiHelpers.PickerToDateOnly(dueDatePicker.Date)!.Value;
            var isAllDay = allDayToggle.IsOn;
            TimeOnly dueTime;
            if (isAllDay)
                dueTime = new TimeOnly(23, 59);
            else if (dueTimePicker.SelectedTime is { } parsedTime)
                dueTime = parsedTime;
            else
            {
                error.Message = lang.Get("Form.InvalidTime");
                error.IsOpen = true;
                dueTimePicker.FocusInput();
                return;
            }

            var displayDate = UiHelpers.PickerToDateOnly(displayDatePicker.Date);
            if (!CanvasDeadlineTime.TryBuildUpdate(ddl, zone, dueDate, dueTime, isAllDay, displayDate, out var req))
            {
                error.Message = lang.Get("Canvas.InvalidLocalTime");
                error.IsOpen = true;
                if (!isAllDay) dueTimePicker.FocusInput();
                return;
            }

            if (req.Due is null && req.DisplayDate == ddl.DisplayDate)
            {
                _dialog.Hide();
                return;
            }
            var section = _section;
            delBtn.IsEnabled = saveBtn.IsEnabled = false;
            error.IsOpen = false;
            try
            {
                await _ctx.Api.UpdateCanvasDeadlineAsync(ddl.Id, req);
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Canvas.SavedNotice"));
                if (_section == section) _dialog.Hide();
            }
            catch (DaemonApiException ex) when (ex.StatusCode is 409 or 404)
            {
                error.Message = lang.Get("Canvas.StaleEdit");
                error.IsOpen = true;
                await _ctx.RefreshCacheAsync();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally { if (_section == section) delBtn.IsEnabled = saveBtn.IsEnabled = !error.IsOpen; }
        }

        UiHelpers.SetAutomation(delBtn, "DeadlineDeleteButton");
        delBtn.Click += async (_, _) =>
        {
            if (_ctx.Api is null) return;
            await DeleteAsync(ddl.Title, () => _ctx.Api.DeleteCanvasDeadlineAsync(ddl.Id));
        };

        SetFooterActions(saveBtn, SaveDeadline, delBtn);
    }

    public void ShowTimelineItem(EvaluatedTimelineItemDto item)
    {
        switch (item.Kind)
        {
            case TimelineItemKind.Course:
                var course = _ctx.Courses.FirstOrDefault(c => c.Id == item.EntityId);
                if (course is not null) ShowCourseEditor(course, item.SlotId, item.OriginalDate);
                break;
            case TimelineItemKind.Exam:
                var exam = _ctx.Exams.FirstOrDefault(e => e.Id == item.EntityId);
                if (exam is not null) ShowExamEditor(exam, item.Date, item.StartTime, item.EndTime);
                break;
            case TimelineItemKind.Activity:
                var act = _ctx.Activities.FirstOrDefault(a => a.Id == item.EntityId);
                if (act is not null) ShowActivityEditor(act, item.Date, item.StartTime, item.EndTime, item.OriginalDate);
                break;
            case TimelineItemKind.PersonalEvent:
                var per = _ctx.PersonalEvents.FirstOrDefault(p => p.Id == item.EntityId);
                if (per is not null) ShowPersonalEventEditor(per, item.Date, item.StartTime, item.EndTime, item.OriginalDate);
                break;
        }
    }

    public void ShowCourseEditor(CourseDto? existing, Guid? focusedSlotId = null, DateOnly? instanceDate = null,
        Guid? termId = null, CourseInstanceOverrideDto? adjustment = null)
    {
        var lang = _ctx.I18n;
        var isNew = existing is null;
        var draftSeed = isNew ? _newDraft : null;
        var course = existing is null
            ? new CourseDto
            {
                SemesterId = termId ?? draftSeed?.TermId ?? _ctx.Semesters.FirstOrDefault()?.Id ?? Guid.Empty,
                Title = draftSeed?.Title ?? string.Empty,
                Notes = draftSeed?.Notes,
                ColorHex = "#3B82F6",
                RemindersMinutes = [15]
            }
            : CloneCourse(existing);

        _headerTitle.Text = isNew ? $"+ {lang.Get("Entity.Course")}" : $"{course.Code} — {course.Title}";
        BeginSection(preserveDraft: isNew);

        var codeBox = new TextBox
        {
            Header = lang.Get("Course.CodeLabel"),
            Text = course.Code,
            PlaceholderText = "UCUG1001"
        };
        var titleBox = new TextBox
        {
            Header = lang.Get("Form.Title"),
            Text = course.Title,
            PlaceholderText = lang.Get("Course.TitlePlaceholder")
        };
        var colorBox = new ColorField(lang, "Form.ColorHex", course.ColorHex, "Color.Default", compact: true)
        {
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var semCombo = _semesterBox = new ComboBox
        {
            Header = lang.Get("Form.SemesterRequired"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var s in _ctx.Semesters) semCombo.Items.Add(s);
        semCombo.SelectedItem = _ctx.Semesters.FirstOrDefault(s => s.Id == course.SemesterId) ?? _ctx.Semesters.FirstOrDefault();

        var addSemBtn = new Button
        {
            Content = "+",
            VerticalAlignment = VerticalAlignment.Bottom,
            MinWidth = 36
        };
        UiHelpers.Label(addSemBtn, lang.Get("Form.CreateSemesterFirst"));
        UiHelpers.SetAutomation(addSemBtn, "CourseCreateSemester");
        addSemBtn.Click += AddTerm;

        if (isNew)
        {
            _body.Children.Add(BuildNewTypeSwitcher(NewEventKind.Course, () => new QuickEventDraft
            {
                Title = titleBox.Text,
                Notes = course.Notes,
                TermId = (semCombo.SelectedItem as SemesterDto)?.Id,
                Date = draftSeed?.Date,
                StartTime = draftSeed?.StartTime,
                EndTime = draftSeed?.EndTime,
                Location = draftSeed?.Location
            }));
        }

        var hasOverrideTab = !isNew && focusedSlotId.HasValue && instanceDate.HasValue;
        var overrideHost = new StackPanel { Spacing = 10 };
        var courseHost = new StackPanel { Spacing = 10 };

        var saveBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(saveBtn, "CourseSaveButton");

        Button? delBtn = null;
        if (!isNew)
        {
            delBtn = new Button { Content = new TextBlock { Text = lang.Get("Adjustment.DeleteCourse"), TextWrapping = TextWrapping.Wrap } };
            UiHelpers.SetAutomation(delBtn, "CourseDeleteButton");
            delBtn.Click += async (_, _) =>
            {
                if (_ctx.Api is null) return;
                await DeleteAsync(course.Title, () => _ctx.Api.DeleteCourseAsync(course.Id), true);
            };
        }

        Action? courseSaveAction = null;
        if (hasOverrideTab)
        {
            adjustment ??= _ctx.InstanceOverrides.LastOrDefault(o => o.SlotId == focusedSlotId && o.OriginalDate == instanceDate);
            overrideHost.Children.Add(BuildL4OverrideSection(focusedSlotId!.Value, instanceDate!.Value, adjustment));
            var tabBar = new SelectorBar();
            UiHelpers.SetAutomation(tabBar, "CourseEditorModeSelectorBar");
            var thisClassTab = new SelectorBarItem
            {
                Text = lang.Format("Course.ThisClassTab", lang.FormatMonthDay(instanceDate.Value)),
                IsSelected = true
            };
            var editCourseTab = new SelectorBarItem { Text = lang.Get("Course.EditCourseTab") };
            UiHelpers.SetAutomation(thisClassTab, "CourseThisClassTab");
            UiHelpers.SetAutomation(editCourseTab, "CourseEditCourseTab");
            tabBar.Items.Add(thisClassTab);
            tabBar.Items.Add(editCourseTab);
            courseHost.Visibility = Visibility.Collapsed;

            void ShowCloseFooter()
            {
                if (delBtn?.Parent is Panel oldDelParent)
                    oldDelParent.Children.Remove(delBtn);
                if (saveBtn.Parent is Panel oldSaveParent)
                    oldSaveParent.Children.Remove(saveBtn);
                _actions.Children.Clear();
                var cancelOnly = new Button { Content = lang.Get("Calendar.Close") };
                UiHelpers.SetAutomation(cancelOnly, "EditorCloseButton");
                cancelOnly.Click += (_, _) => _dialog.Hide();
                _actions.ColumnDefinitions.Clear();
                _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(cancelOnly, 1);
                _actions.Children.Add(cancelOnly);
            }
            ShowCloseFooter();

            var footerWired = false;
            tabBar.SelectionChanged += (_, _) =>
            {
                var editMode = ReferenceEquals(tabBar.SelectedItem, editCourseTab);
                overrideHost.Visibility = editMode ? Visibility.Collapsed : Visibility.Visible;
                courseHost.Visibility = editMode ? Visibility.Visible : Visibility.Collapsed;
                if (editMode)
                {
                    if (!footerWired && courseSaveAction is not null)
                    {
                        SetFooterActions(saveBtn, courseSaveAction, delBtn);
                        footerWired = true;
                    }
                    else
                    {
                        if (delBtn?.Parent is Panel oldDelParent)
                            oldDelParent.Children.Remove(delBtn);
                        if (saveBtn.Parent is Panel oldSaveParent)
                            oldSaveParent.Children.Remove(saveBtn);
                        _actions.Children.Clear();
                        _actions.ColumnDefinitions.Clear();
                        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        _actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        if (delBtn is not null) _actions.Children.Add(delBtn);
                        var cancelBtn = new Button { Content = lang.Get("Common.Cancel") };
                        UiHelpers.SetAutomation(cancelBtn, "EditorCancelButton");
                        cancelBtn.Click += (_, _) => _dialog.Hide();
                        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancelBtn, saveBtn } };
                        Grid.SetColumn(right, 1);
                        _actions.Children.Add(right);
                    }
                }
                else ShowCloseFooter();
            };

            _body.Children.Add(tabBar);
            _body.Children.Add(overrideHost);
            _body.Children.Add(courseHost);
        }
        else
        {
            _body.Children.Add(courseHost);
        }

        var warnBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Message = lang.Get("Form.OutOfSemesterWarning")
        };

        var dupEditBtn = new Button { Content = lang.Get("Course.EditExistingCourse") };
        var dupBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Informational,
            Message = lang.Get("Course.DuplicateCodeNotice"),
            ActionButton = dupEditBtn
        };
        CourseDto? dupTarget = null;
        dupEditBtn.Click += (_, _) =>
        {
            if (dupTarget is not null) ShowCourseEditor(dupTarget);
        };

        void CheckDuplicateCode()
        {
            if (!isNew) return;
            var typed = codeBox.Text.Trim();
            var semId = (semCombo.SelectedItem as SemesterDto)?.Id;
            dupTarget = !string.IsNullOrWhiteSpace(typed) && semId.HasValue
                ? _ctx.Courses.FirstOrDefault(c => c.SemesterId == semId.Value &&
                    string.Equals(c.Code.Trim(), typed, StringComparison.OrdinalIgnoreCase))
                : null;
            dupBar.IsOpen = dupTarget is not null;
        }
        codeBox.TextChanged += (_, _) => CheckDuplicateCode();

        var headerRow1 = new Grid { ColumnSpacing = 8 };
        headerRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.38, GridUnitType.Star) });
        headerRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.62, GridUnitType.Star) });
        headerRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow1.Children.Add(codeBox);
        Grid.SetColumn(titleBox, 1);
        headerRow1.Children.Add(titleBox);
        Grid.SetColumn(colorBox, 2);
        headerRow1.Children.Add(colorBox);

        var semRow = new Grid { ColumnSpacing = 8 };
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        semRow.Children.Add(semCombo);
        Grid.SetColumn(addSemBtn, 1);
        semRow.Children.Add(addSemBtn);

        UiHelpers.SetAutomation(semCombo, "CourseSemCombo");
        UiHelpers.SetAutomation(codeBox, "CourseCodeBox");
        UiHelpers.SetAutomation(titleBox, "CourseTitleBox");

        var (remHost, remBox) = BuildReminderField("CourseRemBox", course.RemindersMinutes, [("0m", 0), ("15m", 15), ("30m", 30)]);
        var notesBox = new TextBox { Header = lang.Get("Form.Notes"), Text = course.Notes ?? string.Empty, AcceptsReturn = true, MinHeight = 52 };
        UiHelpers.SetAutomation(notesBox, "CourseNotesBox");

        var hasCustomCourseMeta = !string.IsNullOrWhiteSpace(course.Notes) || !course.RemindersMinutes.SequenceEqual([15]);
        var courseMoreExpander = new Expander
        {
            Header = lang.Get("Course.MoreOptions"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = hasCustomCourseMeta,
            Content = new StackPanel { Spacing = 8, Children = { remHost, notesBox } }
        };
        UiHelpers.SetAutomation(courseMoreExpander, "CourseMoreOptionsExpander");

        var sessionEditors = new List<SessionEditorRow>();
        var sessionsPanel = new StackPanel { Spacing = 8 };
        var sessionsTitle = new TextBlock { Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle"), VerticalAlignment = VerticalAlignment.Center };
        var addSessionBtn = new Button { Content = $"+ {lang.Get("Course.AddSession")}" };
        UiHelpers.SetAutomation(addSessionBtn, "CourseAddSlot");

        var sessionsHeader = new Grid();
        sessionsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sessionsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sessionsHeader.Children.Add(sessionsTitle);
        Grid.SetColumn(addSessionBtn, 1);
        sessionsHeader.Children.Add(addSessionBtn);

        void UpdateSessionsHeader()
            => sessionsTitle.Text = lang.Format("Course.SessionsHeader", sessionEditors.Count);

        void RefreshSessionPlaceholders()
        {
            var sem = semCombo.SelectedItem as SemesterDto;
            var hint = ScheduleFormValidator.FormatCourseDateFallbackPlaceholder(sem, lang);
            var anyOutOfBounds = false;
            foreach (var row in sessionEditors)
            {
                row.StartDatePicker.PlaceholderText = hint;
                row.EndDatePicker.PlaceholderText = hint;
                ToolTipService.SetToolTip(row.StartDatePicker, hint);
                ToolTipService.SetToolTip(row.EndDatePicker, hint);
                var sd = UiHelpers.PickerToDateOnly(row.StartDatePicker.Date);
                var ed = UiHelpers.PickerToDateOnly(row.EndDatePicker.Date);
                if (sem is not null && ((sd.HasValue && sd.Value < sem.StartDate) || (ed.HasValue && ed.Value > sem.EndDate)))
                    anyOutOfBounds = true;
            }
            warnBar.IsOpen = anyOutOfBounds;
        }

        var removedSlotIds = new List<Guid>();
        var sessionSeq = 0;
        void AddSessionCard(CourseSlotDto slot, bool isExistingSlot)
        {
            var idx = sessionSeq++;
            var card = new Border
            {
                Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", this),
                BorderThickness = new Thickness(1),
                CornerRadius = UiHelpers.OverlayRadius,
                Padding = new Thickness(10, 8, 10, 8)
            };
            var sp = new StackPanel { Spacing = 8 };

            var secBox = new TextBox
            {
                Header = lang.Get("Course.SectionLabel"),
                PlaceholderText = lang.Get("Course.SessionPlaceholder"),
                Text = slot.Section ?? string.Empty
            };
            var teacherBox = new TextBox
            {
                Header = lang.Get("Course.InstructorLabel"),
                PlaceholderText = lang.Get("Course.InstructorOptionalHint"),
                Text = slot.Instructor ?? course.Instructor ?? string.Empty
            };
            var locBox = new TextBox
            {
                Header = lang.Get("Form.Location"),
                Text = slot.Location ?? string.Empty
            };
            var dupBtn = UiHelpers.IconButton("\uE8C8", 13);
            dupBtn.VerticalAlignment = VerticalAlignment.Bottom;
            UiHelpers.SetAutomation(dupBtn, $"CourseSlotDupBtn_{idx}", lang.Get("Course.DuplicateSession"), alsoToolTip: true);
            var delBtnRow = UiHelpers.IconButton("\uE74D", 13);
            delBtnRow.VerticalAlignment = VerticalAlignment.Bottom;
            UiHelpers.SetAutomation(delBtnRow, $"CourseSlotDelSlotBtn_{idx}", lang.Get("Common.Delete"), alsoToolTip: true);

            var topRow = new Grid { ColumnSpacing = 6 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.Children.Add(secBox);
            Grid.SetColumn(teacherBox, 1);
            topRow.Children.Add(teacherBox);
            Grid.SetColumn(locBox, 2);
            topRow.Children.Add(locBox);
            Grid.SetColumn(dupBtn, 3);
            topRow.Children.Add(dupBtn);
            Grid.SetColumn(delBtnRow, 4);
            topRow.Children.Add(delBtnRow);

            var (wdBar, wdButtons) = BuildWeekdayChipBar($"CourseSessionWd_{idx}", slot.Weekdays.ToHashSet(), singleSelect: false, () => { });

            var stPicker = MakeQuickTime(lang.Get("Form.StartTime"), slot.StartTime);
            var etPicker = MakeQuickTime(lang.Get("Form.EndTime"), slot.EndTime);
            var durRow = BuildDurationChips(stPicker, etPicker, [("50m", 50), ("80m", 80), ("2h", 120)], $"CourseSession_{idx}");

            var inferredComp = CourseComponentValue.InferFromSection(slot.Section);
            var isCustomComp = slot.Component != inferredComp;
            var hasAdvanced = slot.StartDate.HasValue
                || slot.EndDate.HasValue
                || slot.WeekRange is not null
                || (slot.ExplicitWeeks is { Count: > 0 })
                || !string.IsNullOrWhiteSpace(slot.ColorHex)
                || slot.WeekParity != WeekParity.All
                || isCustomComp;

            var compBadge = new TextBlock
            {
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", this),
                VerticalAlignment = VerticalAlignment.Center
            };
            var advToggle = new ToggleButton
            {
                Content = lang.Get("Form.Advanced"),
                IsChecked = hasAdvanced,
                Padding = new Thickness(8, 3, 8, 3),
                MinHeight = 24,
                CornerRadius = UiHelpers.ControlRadius
            };
            UiHelpers.SetAutomation(advToggle, $"CourseSessionAdv_{idx}");
            var rightTools = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { compBadge, advToggle }
            };
            var durAndAdv = new Grid();
            durAndAdv.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            durAndAdv.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            durAndAdv.Children.Add(durRow);
            Grid.SetColumn(rightTools, 1);
            durAndAdv.Children.Add(rightTools);

            var compCombo = new ComboBox { Header = lang.Get("Course.ComponentLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
            compCombo.Items.Add(lang.Format("Course.ComponentAutoWithType", inferredComp.DisplayLabel));
            compCombo.Items.Add("Lecture");
            compCombo.Items.Add("Tutorial");
            compCombo.Items.Add("Lab");
            compCombo.Items.Add("Seminar");
            if (!isCustomComp) compCombo.SelectedIndex = 0;
            else if (slot.Component == CourseComponentValue.Lecture) compCombo.SelectedIndex = 1;
            else if (slot.Component == CourseComponentValue.Tutorial) compCombo.SelectedIndex = 2;
            else if (slot.Component == CourseComponentValue.Lab) compCombo.SelectedIndex = 3;
            else if (slot.Component == CourseComponentValue.Seminar) compCombo.SelectedIndex = 4;
            else
            {
                compCombo.Items.Add(slot.Component.DisplayLabel);
                compCombo.SelectedIndex = compCombo.Items.Count - 1;
            }

            void UpdateComponentDisplay()
            {
                var inferred = CourseComponentValue.InferFromSection(secBox.Text);
                var autoLabel = lang.Format("Course.ComponentAutoWithType", inferred.DisplayLabel);
                var wasAuto = compCombo.SelectedIndex <= 0;
                if (!Equals(compCombo.Items[0], autoLabel))
                {
                    compCombo.Items[0] = autoLabel;
                    if (wasAuto) compCombo.SelectedIndex = 0;
                }
                compBadge.Text = compCombo.SelectedIndex <= 0
                    ? autoLabel
                    : lang.Format("Course.ComponentTypeBadge", compCombo.SelectedItem?.ToString() ?? inferred.DisplayLabel);
            }
            secBox.TextChanged += (_, _) => UpdateComponentDisplay();
            compCombo.SelectionChanged += (_, _) => UpdateComponentDisplay();
            UpdateComponentDisplay();

            var parityCombo = new ComboBox { Header = lang.Get("Course.ParityLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
            parityCombo.Items.Add(lang.Get("Sis.AllWeeks"));
            parityCombo.Items.Add(lang.Get("Badge.OddWeek"));
            parityCombo.Items.Add(lang.Get("Badge.EvenWeek"));
            parityCombo.SelectedIndex = (int)slot.WeekParity;

            var rangeBox = new TextBox
            {
                Header = lang.Get("Course.WeekRangeLabel"),
                PlaceholderText = "1–8",
                Text = slot.WeekRange is { } r ? $"{r.StartWeek}–{r.EndWeek}" : string.Empty
            };
            var weeksBox = new TextBox
            {
                Header = lang.Get("Course.SpecificWeeksLabel"),
                PlaceholderText = "1, 3, 5",
                Text = string.Join(", ", slot.ExplicitWeeks ?? [])
            };
            var sdPicker = MakeDatePicker(lang.Get("Form.StartDate"), slot.StartDate);
            var edPicker = MakeDatePicker(lang.Get("Form.EndDate"), slot.EndDate);
            sdPicker.DateChanged += (_, _) => RefreshSessionPlaceholders();
            edPicker.DateChanged += (_, _) => RefreshSessionPlaceholders();
            var clearDatesBtn = UiHelpers.IconButton("\uE777", 13);
            clearDatesBtn.VerticalAlignment = VerticalAlignment.Bottom;
            UiHelpers.Label(clearDatesBtn, lang.Get("Course.ClearSlotDates"));
            clearDatesBtn.Click += (_, _) => { sdPicker.Date = null; edPicker.Date = null; };

            var dateRow = new Grid { ColumnSpacing = 6 };
            dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            dateRow.Children.Add(sdPicker);
            Grid.SetColumn(edPicker, 1);
            dateRow.Children.Add(edPicker);
            Grid.SetColumn(clearDatesBtn, 2);
            dateRow.Children.Add(clearDatesBtn);

            var slotColor = new ColorField(lang, "Form.ColorHex", slot.ColorHex, "Color.Inherit", $"SlotColor_{idx}", compact: true)
            {
                VerticalAlignment = VerticalAlignment.Bottom
            };
            slotColor.Changed += value => slot.ColorHex = value;

            var parityAndColor = new Grid { ColumnSpacing = 8 };
            parityAndColor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            parityAndColor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
            parityAndColor.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            parityAndColor.Children.Add(compCombo);
            Grid.SetColumn(parityCombo, 1);
            parityAndColor.Children.Add(parityCombo);
            Grid.SetColumn(slotColor, 2);
            parityAndColor.Children.Add(slotColor);

            var advPanel = new StackPanel
            {
                Spacing = 8,
                Visibility = advToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed,
                Children = { parityAndColor, Pair(rangeBox, weeksBox), dateRow }
            };
            advToggle.Click += (_, _) =>
                advPanel.Visibility = advToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            UiHelpers.SetAutomation(secBox, $"CourseSlotSecBox_{idx}");
            UiHelpers.SetAutomation(teacherBox, $"CourseSlotTeacher_{idx}");
            UiHelpers.SetAutomation(locBox, $"CourseSlotLocBox_{idx}");
            stPicker.SetAutomation($"CourseSlotStPicker_{idx}", lang.Get("Form.StartTime"));
            etPicker.SetAutomation($"CourseSlotEtPicker_{idx}", lang.Get("Form.EndTime"));
            UiHelpers.SetAutomation(compCombo, $"CourseSlotCompCombo_{idx}");
            UiHelpers.SetAutomation(parityCombo, $"CourseSlotParityCombo_{idx}");
            UiHelpers.SetAutomation(rangeBox, $"CourseSlotRange_{idx}");
            UiHelpers.SetAutomation(weeksBox, $"CourseSlotWeeks_{idx}");
            UiHelpers.SetAutomation(sdPicker, $"CourseSlotSdPicker_{idx}");
            UiHelpers.SetAutomation(edPicker, $"CourseSlotEdPicker_{idx}");
            UiHelpers.SetAutomation(clearDatesBtn, $"CourseSlotClearDatesBtn_{idx}");

            var rowObj = new SessionEditorRow(
                slot, isExistingSlot, card, secBox, teacherBox, locBox, wdButtons, stPicker, etPicker,
                compCombo, parityCombo, rangeBox, weeksBox, sdPicker, edPicker, advToggle, advPanel);

            dupBtn.Click += (_, _) =>
            {
                var secText = string.IsNullOrWhiteSpace(secBox.Text) ? null : secBox.Text.Trim();
                var copy = new CourseSlotDto
                {
                    CourseId = course.Id,
                    Section = secText,
                    Component = compCombo.SelectedIndex switch
                    {
                        <= 0 => CourseComponentValue.InferFromSection(secText),
                        1 => CourseComponentValue.Lecture,
                        2 => CourseComponentValue.Tutorial,
                        3 => CourseComponentValue.Lab,
                        4 => CourseComponentValue.Seminar,
                        _ => CourseComponentValue.FromDisplay(compCombo.SelectedItem?.ToString() ?? string.Empty)
                    },
                    Instructor = string.IsNullOrWhiteSpace(teacherBox.Text) ? null : teacherBox.Text.Trim(),
                    Location = string.IsNullOrWhiteSpace(locBox.Text) ? null : locBox.Text.Trim(),
                    StartTime = stPicker.SelectedTime ?? new TimeOnly(9, 0),
                    EndTime = etPicker.SelectedTime ?? new TimeOnly(10, 20),
                    StartDate = UiHelpers.PickerToDateOnly(sdPicker.Date),
                    EndDate = UiHelpers.PickerToDateOnly(edPicker.Date),
                    WeekParity = (WeekParity)Math.Max(0, parityCombo.SelectedIndex),
                    ColorHex = slot.ColorHex,
                    Weekdays = wdButtons.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).OrderBy(w => (int)w).ToList()
                };
                if (ScheduleFormValidator.TryParseTeachingWeeks(rangeBox.Text, weeksBox.Text, out var wr, out var ew))
                {
                    copy.WeekRange = wr;
                    copy.ExplicitWeeks = ew;
                }
                AddSessionCard(copy, isExistingSlot: false);
            };

            delBtnRow.Click += (_, _) =>
            {
                sessionEditors.Remove(rowObj);
                sessionsPanel.Children.Remove(card);
                if (rowObj.IsExistingSlot) removedSlotIds.Add(rowObj.Model.Id);
                UpdateSessionsHeader();
                RefreshSessionPlaceholders();
            };

            sp.Children.Add(topRow);
            sp.Children.Add(wdBar);
            sp.Children.Add(TimePair(stPicker, etPicker));
            sp.Children.Add(durAndAdv);
            sp.Children.Add(advPanel);
            card.Child = sp;

            sessionEditors.Add(rowObj);
            sessionsPanel.Children.Add(card);
            UpdateSessionsHeader();
            RefreshSessionPlaceholders();
        }

        foreach (var s in course.Slots) AddSessionCard(s, isExistingSlot: !isNew);
        if (isNew && course.Slots.Count == 0)
        {
            AddSessionCard(new CourseSlotDto
            {
                CourseId = course.Id,
                Section = "L01",
                Component = CourseComponentValue.Lecture,
                Weekdays = [RustWeekday.Mon],
                StartTime = draftSeed?.StartTime ?? new TimeOnly(9, 0),
                EndTime = draftSeed?.EndTime ?? new TimeOnly(10, 20),
                Location = draftSeed?.Location
            }, isExistingSlot: false);
        }

        semCombo.SelectionChanged += (_, _) =>
        {
            RefreshSessionPlaceholders();
            CheckDuplicateCode();
        };

        addSessionBtn.Click += (_, _) => AddSessionCard(new CourseSlotDto
        {
            CourseId = course.Id,
            Weekdays = [RustWeekday.Mon],
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 20)
        }, isExistingSlot: false);

        courseHost.Children.Add(warnBar);
        courseHost.Children.Add(dupBar);
        courseHost.Children.Add(headerRow1);
        courseHost.Children.Add(semRow);
        courseHost.Children.Add(sessionsHeader);
        courseHost.Children.Add(sessionsPanel);
        courseHost.Children.Add(courseMoreExpander);

        async void SaveCourse()
        {
            if (_ctx.Api is null) return;
            if (semCombo.SelectedItem is not SemesterDto sem)
            {
                _ctx.Notify(lang.Get("Form.SemesterRequired"), true);
                return;
            }
            if (!ValidateReminders(remBox, out var minutes))
            {
                courseMoreExpander.IsExpanded = true;
                return;
            }
            if (string.IsNullOrWhiteSpace(codeBox.Text) || string.IsNullOrWhiteSpace(titleBox.Text))
            {
                _ctx.Notify(lang.Get(string.IsNullOrWhiteSpace(codeBox.Text) ? "Form.CourseCodeRequired" : "Form.TitleRequired"), true);
                return;
            }

            var updatedSlots = new List<CourseSlotDto>(sessionEditors.Count);
            foreach (var row in sessionEditors)
            {
                var selectedWds = row.WeekdayButtons.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).OrderBy(w => (int)w).ToList();
                if (selectedWds.Count == 0)
                {
                    _ctx.Notify(lang.Get("Course.SelectWeekdayRequired"), true);
                    return;
                }
                if (!ValidateQuickTimes(row.StartTimePicker, row.EndTimePicker)) return;
                var st = row.StartTimePicker.SelectedTime!.Value;
                var et = row.EndTimePicker.SelectedTime!.Value;
                var sd = UiHelpers.PickerToDateOnly(row.StartDatePicker.Date);
                var ed = UiHelpers.PickerToDateOnly(row.EndDatePicker.Date);
                var result = ScheduleFormValidator.ValidateCourseSlot(sem, codeBox.Text, titleBox.Text, st, et, sd, ed, lang);
                if (!result.CanSave)
                {
                    _ctx.Notify(string.Join(" ", result.Errors), true);
                    return;
                }
                if (!ScheduleFormValidator.TryParseTeachingWeeks(row.RangeBox.Text, row.WeeksBox.Text, out var range, out var weeks))
                {
                    _ctx.Notify(lang.Get("Course.InvalidWeeks"), true);
                    row.AdvToggle.IsChecked = true;
                    row.AdvPanel.Visibility = Visibility.Visible;
                    row.RangeBox.Focus(FocusState.Programmatic);
                    return;
                }

                var secText = string.IsNullOrWhiteSpace(row.SecBox.Text) ? null : row.SecBox.Text.Trim();
                row.Model.CourseId = course.Id;
                row.Model.Section = secText;
                row.Model.Instructor = string.IsNullOrWhiteSpace(row.TeacherBox.Text) ? null : row.TeacherBox.Text.Trim();
                row.Model.Location = string.IsNullOrWhiteSpace(row.LocBox.Text) ? null : row.LocBox.Text.Trim();
                row.Model.Weekdays = selectedWds;
                row.Model.StartTime = st;
                row.Model.EndTime = et;
                row.Model.StartDate = sd;
                row.Model.EndDate = ed;
                row.Model.WeekRange = range;
                row.Model.ExplicitWeeks = weeks;
                row.Model.WeekParity = (WeekParity)Math.Max(0, row.ParityCombo.SelectedIndex);
                row.Model.Component = row.CompCombo.SelectedIndex switch
                {
                    <= 0 => CourseComponentValue.InferFromSection(secText),
                    1 => CourseComponentValue.Lecture,
                    2 => CourseComponentValue.Tutorial,
                    3 => CourseComponentValue.Lab,
                    4 => CourseComponentValue.Seminar,
                    _ => CourseComponentValue.FromDisplay(row.CompCombo.SelectedItem?.ToString() ?? string.Empty)
                };
                updatedSlots.Add(row.Model);
            }

            var distinctInstructors = updatedSlots
                .Select(s => s.Instructor)
                .Where(i => !string.IsNullOrWhiteSpace(i))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var courseInstructor = distinctInstructors.Count == 1 && updatedSlots.Count > 0 && updatedSlots.All(s => !string.IsNullOrWhiteSpace(s.Instructor))
                ? distinctInstructors[0]
                : null;

            course.SemesterId = sem.Id;
            course.Code = codeBox.Text.Trim();
            course.Title = titleBox.Text.Trim();
            course.Instructor = courseInstructor;
            course.ColorHex = colorBox.Value;
            course.Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim();
            course.RemindersMinutes = minutes;
            course.Slots = updatedSlots;

            var section = _section;
            saveBtn.IsEnabled = false;
            try
            {
                if (isNew) await _ctx.Api.CreateCourseAsync(course);
                else await _ctx.Api.UpdateCourseAsync(course);

                foreach (var sid in removedSlotIds.ToList())
                {
                    await _ctx.Api.DeleteCourseSlotAsync(sid);
                    removedSlotIds.Remove(sid);
                }

                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Course.SavedNotice"));
                if (_section == section) _dialog.Hide();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally { if (_section == section) saveBtn.IsEnabled = true; }
        }
        courseSaveAction = SaveCourse;
        if (!hasOverrideTab) SetFooterActions(saveBtn, SaveCourse, delBtn);

        if (!hasOverrideTab) FocusDeferred(codeBox);
    }

    private StackPanel BuildL4OverrideSection(Guid slotId, DateOnly originalDate, CourseInstanceOverrideDto? existing)
    {
        var lang = _ctx.I18n;
        var sp = new StackPanel { Spacing = 8 };
        sp.Children.Add(new TextBlock { Text = $"{lang.Get("Form.SingleClassOverride")} · {lang.FormatDate(originalDate)}", FontWeight = FontWeights.SemiBold });

        var modeCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        modeCombo.Items.Add(lang.Get("Form.CancelThisClass"));
        modeCombo.Items.Add(lang.Get("Form.RescheduleThisClass"));
        modeCombo.Items.Add(lang.Get("Form.ChangeRoomThisClass"));
        var moved = existing?.Kind as RescheduleInstanceOverride;
        var room = existing?.Kind as ModifyLocationInstanceOverride;
        modeCombo.SelectedIndex = moved != null ? 1 : room != null ? 2 : 0;
        var reasonBox = new TextBox
        {
            Header = lang.Get("Course.OverrideReason"),
            Text = moved?.Reason ?? room?.Notes ?? (existing?.Kind as CancelInstanceOverride)?.Reason ?? string.Empty
        };
        var newDatePicker = MakeDatePicker(lang.Get("Course.OverrideNewDate"), moved?.NewDate ?? originalDate.AddDays(1));
        var newStartPicker = MakeQuickTime(lang.Get("Course.OverrideNewStart"), moved?.NewStartTime ?? new TimeOnly(14, 0));
        var newEndPicker = MakeQuickTime(lang.Get("Course.OverrideNewEnd"), moved?.NewEndTime ?? new TimeOnly(15, 20));
        var timePair = TimePair(newStartPicker, newEndPicker);
        var newLocBox = new TextBox
        {
            Header = lang.Get("Course.OverrideNewRoom"),
            Text = moved?.NewLocation ?? room?.NewLocation ?? string.Empty
        };

        void UpdateMode()
        {
            var idx = modeCombo.SelectedIndex;
            newDatePicker.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
            timePair.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
            newLocBox.Visibility = idx is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        modeCombo.SelectionChanged += (_, _) => UpdateMode();
        UpdateMode();

        var applyBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(modeCombo, "InstanceModeCombo");
        UiHelpers.SetAutomation(reasonBox, "InstanceReasonBox");
        UiHelpers.SetAutomation(newDatePicker, "InstanceNewDatePicker");
        newStartPicker.SetAutomation("InstanceNewStartPicker", lang.Get("Course.OverrideNewStart"));
        newEndPicker.SetAutomation("InstanceNewEndPicker", lang.Get("Course.OverrideNewEnd"));
        UiHelpers.SetAutomation(newLocBox, "InstanceNewLocBox");
        UiHelpers.SetAutomation(applyBtn, "InstanceApplyBtn");
        applyBtn.Click += async (_, _) =>
        {
            if (_ctx.Api is null || !applyBtn.IsEnabled) return;
            applyBtn.IsEnabled = false;
            try
            {
                if (modeCombo.SelectedIndex == 1 && (!ValidateDate(newDatePicker) || !ValidateQuickTimes(newStartPicker, newEndPicker))) return;
                InstanceOverrideKind kind = modeCombo.SelectedIndex switch
                {
                    1 => new RescheduleInstanceOverride
                    {
                        NewDate = UiHelpers.PickerToDateOnly(newDatePicker.Date) ?? originalDate.AddDays(1),
                        NewStartTime = newStartPicker.SelectedTime ?? new TimeOnly(14, 0),
                        NewEndTime = newEndPicker.SelectedTime ?? new TimeOnly(15, 20),
                        NewLocation = string.IsNullOrWhiteSpace(newLocBox.Text) ? null : newLocBox.Text.Trim(),
                        Reason = string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim()
                    },
                    2 => new ModifyLocationInstanceOverride
                    {
                        NewLocation = newLocBox.Text.Trim(),
                        Notes = string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim()
                    },
                    _ => new CancelInstanceOverride
                    {
                        Reason = string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim()
                    }
                };
                if (modeCombo.SelectedIndex == 2 && string.IsNullOrWhiteSpace(newLocBox.Text))
                {
                    _ctx.Notify(lang.Get("Form.Location"), true);
                    newLocBox.Focus(FocusState.Programmatic);
                    return;
                }
                var section = _section;
                var item = new CourseInstanceOverrideDto
                {
                    SlotId = slotId,
                    OriginalDate = originalDate,
                    Kind = kind
                };
                if (existing is null) await _ctx.Api.CreateInstanceOverrideAsync(item);
                else
                {
                    item.Id = existing.Id;
                    item.Rev = existing.Rev;
                    await _ctx.Api.UpdateInstanceOverrideAsync(item);
                }
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Course.OverrideSaved"));
                if (_section == section) _dialog.Hide();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally { applyBtn.IsEnabled = true; }
        };

        sp.Children.Add(modeCombo);
        sp.Children.Add(newDatePicker);
        sp.Children.Add(timePair);
        sp.Children.Add(newLocBox);
        sp.Children.Add(reasonBox);
        if (existing is null) sp.Children.Add(applyBtn);
        else
        {
            var undo = UndoButton("UndoInstanceOverride", "Adjustment.UndoInstance",
                $"{_headerTitle.Text} · {lang.FormatDate(originalDate)}", api => api.DeleteInstanceOverrideAsync(existing.Id));
            sp.Children.Add(Pair(undo, applyBtn, 2, 1));
        }
        return sp;
    }

    public void ShowExamEditor(ExamDto? existing, DateOnly? defaultDate = null, TimeOnly? defaultStart = null, TimeOnly? defaultEnd = null)
    {
        var lang = _ctx.I18n;
        var isNew = existing is null;
        var draftSeed = isNew ? _newDraft : null;
        var exam = existing is not null
            ? JsonSerializer.Deserialize<ExamDto>(JsonSerializer.Serialize(existing))!
            : new ExamDto
            {
                Title = draftSeed?.Title ?? string.Empty,
                ExamDate = defaultDate ?? draftSeed?.Date ?? DateOnly.FromDateTime(DateTime.Today),
                StartTime = defaultStart ?? draftSeed?.StartTime ?? new TimeOnly(9, 0),
                EndTime = defaultEnd ?? draftSeed?.EndTime ?? new TimeOnly(11, 0),
                Location = draftSeed?.Location,
                Notes = draftSeed?.Notes,
                RemindersMinutes = [10080, 1440, 120]
            };
        _headerTitle.Text = isNew ? $"+ {lang.Get("Entity.Exam")}" : exam.Title;
        BeginSection(preserveDraft: isNew);

        var courseCombo = new ComboBox { Header = lang.Get("Entity.Course"), HorizontalAlignment = HorizontalAlignment.Stretch };
        courseCombo.Items.Add(lang.Get("Common.Standalone"));
        foreach (var c in _ctx.Courses) courseCombo.Items.Add(c);
        courseCombo.SelectedItem = exam.CourseId.HasValue
            ? _ctx.Courses.FirstOrDefault(c => c.Id == exam.CourseId.Value) ?? courseCombo.Items[0]
            : courseCombo.Items[0];

        var titleBox = new TextBox { Header = lang.Get("Form.Title"), Text = exam.Title };
        var kindCombo = new ComboBox
        {
            Header = lang.Get("Exam.KindLabel"),
            PlaceholderText = "Quiz / Midterm / Final",
            IsEditable = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Quiz", "Midterm", "Final", "Oral" },
            Text = exam.ExamKind ?? "Midterm"
        };
        var datePicker = MakeDatePicker(lang.Get("Form.StartDate"), exam.ExamDate);
        var stPicker = MakeQuickTime(lang.Get("Form.StartTime"), exam.StartTime);
        var etPicker = MakeQuickTime(lang.Get("Form.EndTime"), exam.EndTime);
        var durRow = BuildDurationChips(stPicker, etPicker, [("1h", 60), ("1.5h", 90), ("2h", 120), ("3h", 180)], "Exam");
        var locBox = new TextBox { Header = lang.Get("Form.Location"), Text = exam.Location ?? string.Empty };
        var seatBox = new TextBox { Header = lang.Get("Exam.SeatLabel"), Text = exam.Seat ?? string.Empty };
        var (remHost, remBox) = BuildReminderField("ExamRemBox", exam.RemindersMinutes, [("15m", 15), ("2h", 120), ("1d", 1440), ("7d", 10080)]);
        var notesBox = new TextBox { Header = lang.Get("Form.Notes"), Text = exam.Notes ?? string.Empty, AcceptsReturn = true, MinHeight = 52 };

        var moreExpander = new Expander
        {
            Header = lang.Get("Form.MoreOptions"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = !string.IsNullOrWhiteSpace(exam.Notes) || !exam.RemindersMinutes.SequenceEqual([10080, 1440, 120]),
            Content = new StackPanel { Spacing = 8, Children = { remHost, notesBox } }
        };

        UiHelpers.SetAutomation(courseCombo, "ExamCourseCombo");
        UiHelpers.SetAutomation(titleBox, "ExamTitleBox");
        UiHelpers.SetAutomation(kindCombo, "ExamKindBox");
        UiHelpers.SetAutomation(datePicker, "ExamDatePicker");
        stPicker.SetAutomation("ExamStPicker", lang.Get("Form.StartTime"));
        etPicker.SetAutomation("ExamEtPicker", lang.Get("Form.EndTime"));
        UiHelpers.SetAutomation(locBox, "ExamLocBox");
        UiHelpers.SetAutomation(seatBox, "ExamSeatBox");
        UiHelpers.SetAutomation(notesBox, "ExamNotesBox");

        if (isNew)
        {
            _body.Children.Add(BuildNewTypeSwitcher(NewEventKind.Exam, () => new QuickEventDraft
            {
                Title = titleBox.Text,
                Date = UiHelpers.PickerToDateOnly(datePicker.Date),
                StartTime = stPicker.SelectedTime,
                EndTime = etPicker.SelectedTime,
                Location = locBox.Text,
                Notes = notesBox.Text
            }));
        }

        _body.Children.Add(Pair(titleBox, kindCombo, 1.15, 0.85));
        _body.Children.Add(courseCombo);
        _body.Children.Add(datePicker);
        _body.Children.Add(TimePair(stPicker, etPicker));
        _body.Children.Add(durRow);
        _body.Children.Add(Pair(locBox, seatBox, 1, 0.52));
        _body.Children.Add(moreExpander);

        var saveBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(saveBtn, "ExamSaveButton");
        async void SaveExam()
        {
            if (_ctx.Api is null || !ValidateDate(datePicker) || !ValidateQuickTimes(stPicker, etPicker)) return;
            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                _ctx.Notify(lang.Get("Form.TitleRequired"), true);
                titleBox.Focus(FocusState.Programmatic);
                return;
            }
            if (!ValidateReminders(remBox, out var minutes))
            {
                moreExpander.IsExpanded = true;
                return;
            }
            exam.CourseId = courseCombo.SelectedItem is CourseDto c ? c.Id : null;
            exam.Title = titleBox.Text.Trim();
            exam.ExamKind = string.IsNullOrWhiteSpace(kindCombo.Text) ? null : kindCombo.Text.Trim();
            exam.ExamDate = UiHelpers.PickerToDateOnly(datePicker.Date) ?? exam.ExamDate;
            exam.StartTime = stPicker.SelectedTime ?? exam.StartTime;
            exam.EndTime = etPicker.SelectedTime ?? exam.EndTime;
            exam.Location = string.IsNullOrWhiteSpace(locBox.Text) ? null : locBox.Text.Trim();
            exam.Seat = string.IsNullOrWhiteSpace(seatBox.Text) ? null : seatBox.Text.Trim();
            exam.Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim();
            exam.RemindersMinutes = minutes;
            var section = _section;
            saveBtn.IsEnabled = false;
            try
            {
                if (isNew) await _ctx.Api.CreateExamAsync(exam);
                else await _ctx.Api.UpdateExamAsync(exam);
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Exam.SavedNotice"));
                if (_section == section) _dialog.Hide();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally { if (_section == section) saveBtn.IsEnabled = true; }
        }

        Button? delBtn = null;
        if (!isNew)
        {
            delBtn = new Button { Content = lang.Get("Common.Delete") };
            UiHelpers.SetAutomation(delBtn, "ExamDeleteButton");
            delBtn.Click += async (_, _) =>
            {
                if (_ctx.Api is null) return;
                await DeleteAsync(exam.Title, () => _ctx.Api.DeleteExamAsync(exam.Id));
            };
        }

        SetFooterActions(saveBtn, SaveExam, delBtn);
        FocusDeferred(titleBox);
    }

    public void ShowActivityEditor(ActivityDto? existing, DateOnly? defaultDate = null, TimeOnly? defaultStart = null, TimeOnly? defaultEnd = null, DateOnly? occurrenceDate = null)
    {
        var draft = existing is null ? _newDraft : null;
        var act = existing ?? new ActivityDto
        {
            Title = draft?.Title ?? string.Empty,
            StartDate = defaultDate ?? draft?.Date ?? DateOnly.FromDateTime(DateTime.Today),
            StartTime = defaultStart ?? draft?.StartTime ?? new TimeOnly(16, 0),
            EndTime = defaultEnd ?? draft?.EndTime ?? new TimeOnly(17, 30),
            Location = draft?.Location,
            Notes = draft?.Notes,
            IsAllDay = draft?.IsAllDay ?? false,
            SemesterId = draft?.TermId
        };
        ShowL2ItemEditor(true, existing is null, act.Id, act.Title, act.SemesterId, act.Location, act.Notes, act.ColorHex,
            act.StartDate, act.IsAllDay, act.StartTime, act.EndTime, act.Recurrence, act.SkipOnHoliday, act.AllowCrossSemester, act.RemindersMinutes, occurrenceDate);
    }

    public void ShowPersonalEventEditor(PersonalEventDto? existing, DateOnly? defaultDate = null, TimeOnly? defaultStart = null, TimeOnly? defaultEnd = null, DateOnly? occurrenceDate = null)
    {
        var draft = existing is null ? _newDraft : null;
        var ev = existing ?? new PersonalEventDto
        {
            Title = draft?.Title ?? string.Empty,
            StartDate = defaultDate ?? draft?.Date ?? DateOnly.FromDateTime(DateTime.Today),
            StartTime = defaultStart ?? draft?.StartTime ?? new TimeOnly(10, 0),
            EndTime = defaultEnd ?? draft?.EndTime ?? new TimeOnly(11, 0),
            Location = draft?.Location,
            Notes = draft?.Notes,
            IsAllDay = draft?.IsAllDay ?? false,
            SemesterId = draft?.TermId
        };
        ShowL2ItemEditor(false, existing is null, ev.Id, ev.Title, ev.SemesterId, ev.Location, ev.Notes, ev.ColorHex,
            ev.StartDate, ev.IsAllDay, ev.StartTime, ev.EndTime, ev.Recurrence, ev.SkipOnHoliday, ev.AllowCrossSemester, ev.RemindersMinutes, occurrenceDate);
    }

    private void ShowL2ItemEditor(
        bool isActivity, bool isNew, Guid id, string title, Guid? semesterId, string? location, string? notes, string? colorHex,
        DateOnly? startDate, bool isAllDay, TimeOnly? startTime, TimeOnly? endTime, RecurrenceRuleDto? recurrence,
        bool skipOnHoliday, bool allowCrossSemester, List<int> reminders, DateOnly? occurrenceDate)
    {
        var lang = _ctx.I18n;
        _headerTitle.Text = isNew ? $"+ {lang.Get(isActivity ? "Entity.Activity" : "Entity.PersonalEvent")}" : title;
        BeginSection(preserveDraft: isNew);

        if (occurrenceDate.HasValue && _ctx.FindSemester(semesterId) is { } bound)
        {
            var week = bound.WeekIndexForDate(occurrenceDate.Value);
            _body.Children.Add(new TextBlock
            {
                Text = week.HasValue ? $"{bound.Name}  ·  {lang.Format("Badge.TeachingWeek", week.Value)}" : bound.Name,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var parityWarning = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        parityWarning.Children.Add(new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Error,
            Message = lang.Get("Form.ParityRequiresSemester")
        });
        var createSemBtn = new Button { Content = lang.Get("Form.CreateSemesterFirst") };
        createSemBtn.Click += AddTerm;
        parityWarning.Children.Add(createSemBtn);

        var titleBox = new TextBox { Header = lang.Get("Form.Title"), Text = title };
        var colorBox = new ColorField(lang, "Form.ColorHex", colorHex, "Color.Default", compact: true)
        {
            VerticalAlignment = VerticalAlignment.Bottom
        };
        var locBox = new TextBox { Header = lang.Get("Form.Location"), Text = location ?? string.Empty };

        var semCombo = _semesterBox = new ComboBox { Header = lang.Get("Form.SemesterOptional"), HorizontalAlignment = HorizontalAlignment.Stretch };
        semCombo.Items.Add(lang.Get("Common.Unbound"));
        foreach (var s in _ctx.Semesters) semCombo.Items.Add(s);
        semCombo.SelectedItem = semesterId.HasValue
            ? _ctx.Semesters.FirstOrDefault(s => s.Id == semesterId.Value) ?? semCombo.Items[0]
            : semCombo.Items[0];

        var inlineAddSem = new Button { Content = "+", VerticalAlignment = VerticalAlignment.Bottom, MinWidth = 36 };
        UiHelpers.Label(inlineAddSem, lang.Get("Form.CreateSemesterFirst"));
        inlineAddSem.Click += AddTerm;
        var semRow = new Grid { ColumnSpacing = 8 };
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        semRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        semRow.Children.Add(semCombo);
        Grid.SetColumn(inlineAddSem, 1);
        semRow.Children.Add(inlineAddSem);

        var allDayToggle = new ToggleSwitch
        {
            Header = lang.Get("Common.AllDay"),
            OnContent = lang.Get("Common.On"),
            OffContent = lang.Get("Common.Off"),
            IsOn = isAllDay,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        var datePicker = MakeDatePicker(lang.Get("Form.StartDate"), startDate);
        var stPicker = MakeQuickTime(lang.Get("Form.StartTime"), startTime ?? new TimeOnly(10, 0));
        var etPicker = MakeQuickTime(lang.Get("Form.EndTime"), endTime ?? new TimeOnly(11, 0));
        var timePair = TimePair(stPicker, etPicker);
        var durRow = BuildDurationChips(stPicker, etPicker, [("30m", 30), ("1h", 60), ("1.5h", 90), ("2h", 120)], "Event");

        var recCombo = new ComboBox { Header = lang.Get("Form.Recurrence"), HorizontalAlignment = HorizontalAlignment.Stretch };
        recCombo.Items.Add(lang.Get("Form.Recurrence.None"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.Daily"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.Weekly"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.OddWeek"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.EvenWeek"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.MonthlyDay"));
        recCombo.Items.Add(lang.Get("Form.Recurrence.MonthlyWeekday"));

        DateOnly AnchorDate() => UiHelpers.PickerToDateOnly(datePicker.Date)
            ?? (semCombo.SelectedItem as SemesterDto)?.StartDate ?? DateOnly.FromDateTime(DateTime.Today);

        var weeklyDays = recurrence?.Frequency switch
        {
            WeeklyFrequency weekly => weekly.Weekdays.ToHashSet(),
            SemesterWeekParityFrequency parity => parity.Weekdays.ToHashSet(),
            _ => new HashSet<RustWeekday>()
        };
        var monthly = recurrence?.Frequency as MonthlyByWeekdayFrequency;

        var intervalBox = MakeIntBox(lang.Get("Recurrence.IntervalLabel"), 1, 1, 365);
        var monthDayBox = MakeIntBox(lang.Get("Recurrence.DayOfMonthLabel"), AnchorDate().Day, 1, 31);
        var shortMonth = new ComboBox { Header = lang.Get("Form.ShortMonth"), HorizontalAlignment = HorizontalAlignment.Stretch };
        shortMonth.Items.Add(lang.Get("Form.Clamp"));
        shortMonth.Items.Add(lang.Get("Form.Skip"));
        shortMonth.SelectedIndex = recurrence?.Frequency is MonthlyByMonthdayFrequency { ShortMonthStrategy: ShortMonthStrategy.Skip } ? 1 : 0;

        var ordinalBox = new ComboBox { Header = lang.Get("Recurrence.OrdinalLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var endCombo = new ComboBox { Header = lang.Get("Recurrence.EndConditionLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        endCombo.Items.Add(lang.Get("Recurrence.EndNever"));
        endCombo.Items.Add(lang.Get("Recurrence.EndUntil"));
        endCombo.Items.Add(lang.Get("Recurrence.EndCount"));
        endCombo.SelectedIndex = 0;

        var untilPicker = MakeDatePicker(lang.Get("Recurrence.UntilLabel"), DateOnly.FromDateTime(DateTime.Today.AddMonths(3)));
        var countBox = MakeIntBox(lang.Get("Recurrence.CountLabel"), 10, 1, 999);

        if (recurrence is null)
        {
            recCombo.SelectedIndex = 0;
        }
        else
        {
            switch (recurrence.Frequency)
            {
                case DailyFrequency d:
                    recCombo.SelectedIndex = 1;
                    intervalBox.Value = d.Interval;
                    break;
                case WeeklyFrequency w:
                    recCombo.SelectedIndex = 2;
                    intervalBox.Value = w.Interval;
                    break;
                case SemesterWeekParityFrequency p:
                    recCombo.SelectedIndex = p.Parity == WeekParity.Even ? 4 : 3;
                    break;
                case MonthlyByMonthdayFrequency md:
                    recCombo.SelectedIndex = 5;
                    intervalBox.Value = md.Interval;
                    monthDayBox.Value = md.DayOfMonth;
                    break;
                case MonthlyByWeekdayFrequency mw:
                    recCombo.SelectedIndex = 6;
                    intervalBox.Value = mw.Interval;
                    break;
            }
            switch (recurrence.End)
            {
                case UntilEnd u:
                    endCombo.SelectedIndex = 1;
                    untilPicker.Date = UiHelpers.DateOnlyToPicker(u.Date);
                    break;
                case CountEnd c:
                    endCombo.SelectedIndex = 2;
                    countBox.Value = c.Count;
                    break;
                default:
                    endCombo.SelectedIndex = 0;
                    break;
            }
        }

        var skipHolCheck = new CheckBox { Content = lang.Get("Form.SkipOnHoliday"), IsChecked = skipOnHoliday };
        var crossSemCheck = new CheckBox { Content = lang.Get("Form.AllowCrossSemester"), IsChecked = allowCrossSemester };
        var (remHost, remBox) = BuildReminderField("EventRemBox", reminders, [("0m", 0), ("15m", 15), ("1h", 60), ("1d", 1440)]);
        var notesBox = new TextBox { Header = lang.Get("Form.Notes"), Text = notes ?? string.Empty, AcceptsReturn = true, MinHeight = 52 };

        var saveBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };

        UiHelpers.SetAutomation(createSemBtn, "EventCreateSemBtn");
        UiHelpers.SetAutomation(titleBox, "EventTitleBox");
        UiHelpers.SetAutomation(locBox, "EventLocBox");
        UiHelpers.SetAutomation(semCombo, "EventSemCombo");
        UiHelpers.SetAutomation(allDayToggle, "EventAllDayToggle");
        UiHelpers.SetAutomation(datePicker, "EventDatePicker");
        stPicker.SetAutomation("EventStPicker", lang.Get("Form.StartTime"));
        etPicker.SetAutomation("EventEtPicker", lang.Get("Form.EndTime"));
        UiHelpers.SetAutomation(recCombo, "EventRecCombo");
        UiHelpers.SetAutomation(intervalBox, "EventIntervalBox");
        UiHelpers.SetAutomation(monthDayBox, "EventMonthDayBox");
        UiHelpers.SetAutomation(shortMonth, "EventShortMonth");
        UiHelpers.SetAutomation(ordinalBox, "EventOrdinalBox");
        UiHelpers.SetAutomation(endCombo, "EventEndCombo");
        UiHelpers.SetAutomation(untilPicker, "EventUntilPicker");
        UiHelpers.SetAutomation(countBox, "EventCountBox");
        UiHelpers.SetAutomation(skipHolCheck, "EventSkipHolCheck");
        UiHelpers.SetAutomation(crossSemCheck, "EventCrossSemCheck");
        UiHelpers.SetAutomation(notesBox, "EventNotesBox");

        // Weekly rules support multiple days. Selecting a monthly day must not discard those choices.
        var (weeklyBar, weekdayButtons) = BuildWeekdayChipBar("EventWeekday", weeklyDays, false, () => { });
        var monthlyDay = monthly?.Weekday ?? RustWeekdayExtensions.FromDateOnly(AnchorDate());
        var (monthlyBar, monthlyButtons) = BuildWeekdayChipBar("EventMonthlyWeekday", [monthlyDay], true, () => { });
        void UpdateOrdinalChoices(RustWeekday day, int ordinal)
        {
            monthlyDay = day;
            ordinalBox.Items.Clear();
            foreach (var text in MonthlyWeekdayOptions.Labels(lang, day)) ordinalBox.Items.Add(text);
            ordinalBox.SelectedIndex = MonthlyWeekdayOptions.IndexOf(ordinal);
        }
        foreach (var (day, button) in monthlyButtons)
            button.Click += (_, _) => UpdateOrdinalChoices(day, MonthlyWeekdayOptions.ValueAt(ordinalBox.SelectedIndex) ?? 1);
        if (monthly is not null) UpdateOrdinalChoices(monthlyDay, monthly.Ordinal);

        RecurrenceRuleDto? BuildRecurrence()
        {
            var idx = recCombo.SelectedIndex;
            if (idx <= 0) return null;
            var interval = double.IsFinite(intervalBox.Value) && intervalBox.Value >= 1 ? (int)Math.Round(intervalBox.Value) : 1;
            var selectedWds = weekdayButtons.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
            RecurrenceFrequency freq = idx switch
            {
                1 => new DailyFrequency { Interval = interval },
                2 => new WeeklyFrequency { Interval = interval, Weekdays = selectedWds },
                3 => new SemesterWeekParityFrequency { Parity = WeekParity.Odd, Weekdays = selectedWds },
                4 => new SemesterWeekParityFrequency { Parity = WeekParity.Even, Weekdays = selectedWds },
                5 => new MonthlyByMonthdayFrequency
                {
                    Interval = interval,
                    DayOfMonth = double.IsFinite(monthDayBox.Value) ? Math.Clamp((int)Math.Round(monthDayBox.Value), 1, 31) : 1,
                    ShortMonthStrategy = shortMonth.SelectedIndex == 1 ? ShortMonthStrategy.Skip : ShortMonthStrategy.ClampToMonthEnd
                },
                6 => new MonthlyByWeekdayFrequency
                {
                    Interval = interval,
                    Ordinal = MonthlyWeekdayOptions.ValueAt(ordinalBox.SelectedIndex) ?? 0,
                    Weekday = monthlyDay
                },
                _ => new DailyFrequency { Interval = 1 }
            };
            RecurrenceEnd end = endCombo.SelectedIndex switch
            {
                1 => new UntilEnd { Date = UiHelpers.PickerToDateOnly(untilPicker.Date) ?? DateOnly.FromDateTime(DateTime.Today.AddMonths(3)) },
                2 => new CountEnd { Count = double.IsFinite(countBox.Value) && countBox.Value >= 1 ? (int)Math.Round(countBox.Value) : 10 },
                _ => new NeverEnd()
            };
            return new RecurrenceRuleDto { Frequency = freq, End = end };
        }

        var paritySemHost = new StackPanel { Spacing = 8 };
        var moreSemHost = new StackPanel { Spacing = 8 };
        var moreExpander = new Expander
        {
            Header = lang.Get("Form.MoreOptions"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = semesterId.HasValue || skipOnHoliday || allowCrossSemester || !string.IsNullOrWhiteSpace(notes) || reminders.Count > 0,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    moreSemHost,
                    Pair(skipHolCheck, crossSemCheck),
                    remHost,
                    notesBox
                }
            }
        };

        void PlaceSemesterRow(bool promoteForParity)
        {
            if (promoteForParity)
            {
                if (ReferenceEquals(semRow.Parent, moreSemHost)) moreSemHost.Children.Remove(semRow);
                if (!paritySemHost.Children.Contains(semRow)) paritySemHost.Children.Add(semRow);
            }
            else
            {
                if (ReferenceEquals(semRow.Parent, paritySemHost)) paritySemHost.Children.Remove(semRow);
                if (!moreSemHost.Children.Contains(semRow)) moreSemHost.Children.Add(semRow);
            }
        }

        var recPanel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                weeklyBar,
                monthlyBar,
                intervalBox,
                ordinalBox,
                Pair(monthDayBox, shortMonth),
                Pair(endCombo, untilPicker),
                countBox
            }
        };

        bool saving = false;
        var hasWeeklyDraft = weeklyDays.Count != 0;
        var hasMonthDayDraft = recurrence?.Frequency is MonthlyByMonthdayFrequency;
        void UpdateConstraintState()
        {
            var idx = recCombo.SelectedIndex;
            if (idx is 2 or 3 or 4 && !hasWeeklyDraft)
            {
                weekdayButtons[RustWeekdayExtensions.FromDateOnly(AnchorDate())].IsChecked = true;
                hasWeeklyDraft = true;
            }
            if (idx == 5 && !hasMonthDayDraft)
            {
                monthDayBox.Value = AnchorDate().Day;
                hasMonthDayDraft = true;
            }
            if (idx == 6 && ordinalBox.Items.Count == 0)
            {
                var anchor = AnchorDate();
                UpdateOrdinalChoices(RustWeekdayExtensions.FromDateOnly(anchor), MonthlyWeekdayOptions.FromDate(anchor));
                foreach (var (day, button) in monthlyButtons) button.IsChecked = day == monthlyDay;
            }

            var isParity = idx is 3 or 4;
            var selectedSem = semCombo.SelectedItem as SemesterDto;

            timePair.Visibility = allDayToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
            durRow.Visibility = allDayToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
            recPanel.Visibility = idx > 0 ? Visibility.Visible : Visibility.Collapsed;
            intervalBox.Visibility = idx is 1 or 2 or 5 or 6 ? Visibility.Visible : Visibility.Collapsed;
            weeklyBar.Visibility = idx is 2 or 3 or 4 ? Visibility.Visible : Visibility.Collapsed;
            monthlyBar.Visibility = idx == 6 ? Visibility.Visible : Visibility.Collapsed;
            monthDayBox.Visibility = idx == 5 ? Visibility.Visible : Visibility.Collapsed;
            shortMonth.Visibility = monthDayBox.Visibility;
            ordinalBox.Visibility = idx == 6 ? Visibility.Visible : Visibility.Collapsed;
            endCombo.Visibility = idx > 0 ? Visibility.Visible : Visibility.Collapsed;
            untilPicker.Visibility = idx > 0 && endCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            countBox.Visibility = idx > 0 && endCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

            PlaceSemesterRow(isParity);
            semCombo.Header = lang.Get(isParity ? "Form.SemesterRequired" : "Form.SemesterOptional");
            if (isParity && selectedSem is null)
            {
                parityWarning.Visibility = Visibility.Visible;
                semCombo.BorderBrush = UiHelpers.Theme("DangerTextBrush", this);
            }
            else
            {
                parityWarning.Visibility = Visibility.Collapsed;
                semCombo.ClearValue(Control.BorderBrushProperty);
            }

            var validation = ScheduleFormValidator.ValidateL2Item(
                titleBox.Text,
                selectedSem?.Id,
                UiHelpers.PickerToDateOnly(datePicker.Date),
                allDayToggle.IsOn,
                stPicker.SelectedTime,
                etPicker.SelectedTime,
                BuildRecurrence(),
                lang);

            saveBtn.IsEnabled = !saving && !(isParity && selectedSem is null) && !validation.ParityRequiresSemesterError;
        }

        recCombo.SelectionChanged += (_, _) => UpdateConstraintState();
        semCombo.SelectionChanged += (_, _) => UpdateConstraintState();
        allDayToggle.Toggled += (_, _) => UpdateConstraintState();
        endCombo.SelectionChanged += (_, _) => UpdateConstraintState();

        UiHelpers.SetAutomation(saveBtn, "EventSaveButton");
        async void SaveL2Item()
        {
            if (saving || _ctx.Api is null) return;
            if (!ValidateReminders(remBox, out var minutes))
            {
                moreExpander.IsExpanded = true;
                return;
            }
            var selSem = semCombo.SelectedItem as SemesterDto;
            var idx = recCombo.SelectedIndex;
            if (idx > 0 && (
                (idx is 1 or 2 or 5 or 6 && (!double.IsFinite(intervalBox.Value) || intervalBox.Value < 1)) ||
                (idx == 5 && (!double.IsFinite(monthDayBox.Value) || monthDayBox.Value is < 1 or > 31)) ||
                (idx == 6 && MonthlyWeekdayOptions.ValueAt(ordinalBox.SelectedIndex) is null) ||
                (endCombo.SelectedIndex == 1 && !UiHelpers.PickerToDateOnly(untilPicker.Date).HasValue) ||
                (endCombo.SelectedIndex == 2 && (!double.IsFinite(countBox.Value) || countBox.Value < 1))))
            {
                _ctx.Notify(lang.Get("Form.InvalidRepeat"), true);
                return;
            }
            var rec = BuildRecurrence();
            var sd = UiHelpers.PickerToDateOnly(datePicker.Date);
            var st = allDayToggle.IsOn ? null : stPicker.SelectedTime;
            var et = allDayToggle.IsOn ? null : etPicker.SelectedTime;
            var validation = ScheduleFormValidator.ValidateL2Item(titleBox.Text, selSem?.Id, sd, allDayToggle.IsOn, st, et, rec, lang, selSem?.StartDate);
            if (!validation.CanSave)
            {
                _ctx.Notify(string.Join(" ", validation.Errors), true);
                return;
            }
            var section = _section;
            saving = true;
            saveBtn.IsEnabled = false;
            try
            {
                if (isActivity)
                {
                    var dto = new ActivityDto
                    {
                        Id = id,
                        SemesterId = selSem?.Id,
                        Title = titleBox.Text.Trim(),
                        Location = string.IsNullOrWhiteSpace(locBox.Text) ? null : locBox.Text.Trim(),
                        Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim(),
                        ColorHex = colorBox.Value,
                        StartDate = sd,
                        IsAllDay = allDayToggle.IsOn,
                        StartTime = st,
                        EndTime = et,
                        Recurrence = rec,
                        SkipOnHoliday = skipHolCheck.IsChecked == true,
                        AllowCrossSemester = crossSemCheck.IsChecked == true,
                        RemindersMinutes = minutes
                    };
                    if (isNew) await _ctx.Api.CreateActivityAsync(dto);
                    else await _ctx.Api.UpdateActivityAsync(dto);
                }
                else
                {
                    var dto = new PersonalEventDto
                    {
                        Id = id,
                        SemesterId = selSem?.Id,
                        Title = titleBox.Text.Trim(),
                        Location = string.IsNullOrWhiteSpace(locBox.Text) ? null : locBox.Text.Trim(),
                        Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim(),
                        ColorHex = colorBox.Value,
                        StartDate = sd,
                        IsAllDay = allDayToggle.IsOn,
                        StartTime = st,
                        EndTime = et,
                        Recurrence = rec,
                        SkipOnHoliday = skipHolCheck.IsChecked == true,
                        AllowCrossSemester = crossSemCheck.IsChecked == true,
                        RemindersMinutes = minutes
                    };
                    if (isNew) await _ctx.Api.CreatePersonalEventAsync(dto);
                    else await _ctx.Api.UpdatePersonalEventAsync(dto);
                }
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Common.SavedNotice"));
                if (_section == section) _dialog.Hide();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally
            {
                saving = false;
                if (_section == section) UpdateConstraintState();
            }
        }

        Button? delBtn = null;
        if (!isNew)
        {
            delBtn = new Button { Content = lang.Get("Common.Delete") };
            UiHelpers.SetAutomation(delBtn, "EventDeleteButton");
            delBtn.Click += async (_, _) =>
            {
                if (_ctx.Api is null) return;
                await DeleteAsync(title, () => isActivity ? _ctx.Api.DeleteActivityAsync(id) : _ctx.Api.DeletePersonalEventAsync(id), recurrence is not null);
            };
        }

        if (isNew)
        {
            _body.Children.Add(BuildNewTypeSwitcher(isActivity ? NewEventKind.Activity : NewEventKind.Personal, () => new QuickEventDraft
            {
                Title = titleBox.Text,
                Date = UiHelpers.PickerToDateOnly(datePicker.Date),
                StartTime = stPicker.SelectedTime,
                EndTime = etPicker.SelectedTime,
                Location = locBox.Text,
                Notes = notesBox.Text,
                IsAllDay = allDayToggle.IsOn,
                TermId = (semCombo.SelectedItem as SemesterDto)?.Id
            }));
        }

        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(titleBox);
        Grid.SetColumn(colorBox, 1);
        titleRow.Children.Add(colorBox);

        _body.Children.Add(titleRow);
        _body.Children.Add(Pair(datePicker, allDayToggle, 1, 0.52));
        _body.Children.Add(timePair);
        _body.Children.Add(durRow);
        _body.Children.Add(Pair(locBox, recCombo));
        _body.Children.Add(parityWarning);
        _body.Children.Add(paritySemHost);
        _body.Children.Add(recPanel);
        _body.Children.Add(moreExpander);
        SetFooterActions(saveBtn, SaveL2Item, delBtn);

        if (!isNew && recurrence is not null && occurrenceDate.HasValue)
        {
            saveBtn.Content = lang.Get("Recurrence.SaveSeries");
            var date = occurrenceDate.Value;
            var kind = isActivity ? RecurrenceOwnerKind.Activity : RecurrenceOwnerKind.PersonalEvent;
            var change = new Button { Content = lang.Get("Recurrence.EditThisOccurrence") };
            var skip = new Button { Content = lang.Get("Form.SkipOccurrence") };
            var detail = new StackPanel
            {
                Spacing = 8,
                Padding = new Thickness(12),
                Background = UiHelpers.Theme("CardBackgroundFillColorDefaultBrush", this),
                CornerRadius = UiHelpers.OverlayRadius
            };
            detail.Children.Add(new TextBlock { Text = $"{lang.Get("Form.RecurrenceException")} · {lang.FormatDate(date)}", FontWeight = FontWeights.SemiBold });
            detail.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, skip } });
            var current = _ctx.RecurrenceExceptions.Find(e => e.OwnerKind == kind && e.OwnerId == id && e.OccurrenceDate == date);
            if (current is not null)
            {
                if (current.Action is SkipExceptionAction) skip.Visibility = Visibility.Collapsed;
                detail.Children.Add(UndoButton("RestoreOccurrence", "Adjustment.RestoreOccurrence",
                    $"{title} · {lang.FormatDate(date)}", api => api.DeleteRecurrenceExceptionAsync(current.Id)));
            }
            _body.Children.Insert(0, detail);

            async Task EditOccurrence(bool cancel)
            {
                if (_ctx.Api is null) return;
                var section = _section;
                change.IsEnabled = skip.IsEnabled = false;
                try
                {
                    var exceptions = await _ctx.Api.ListRecurrenceExceptionsAsync();
                    if (section != _section || _showing is null) return;
                    if (!detail.IsLoaded) return;
                    var one = exceptions.FirstOrDefault(e => e.OwnerKind == kind && e.OwnerId == id && e.OccurrenceDate == date)
                        ?? new RecurrenceExceptionDto { OwnerKind = kind, OwnerId = id, OccurrenceDate = date };
                    if (cancel)
                    {
                        if (!await ChildAsync(() => UiHelpers.ConfirmAsync(_host, lang.Get("Form.SkipOccurrence"),
                            $"{title} · {lang.FormatDate(date)}", lang.Get("Form.SkipOccurrence"), lang))) return;
                        one.Action = new SkipExceptionAction();
                    }
                    else
                    {
                        var previous = one.Action as ModifyExceptionAction;
                        var newTitle = new TextBox { Header = lang.Get("Form.Title"), Text = previous?.OverrideTitle ?? title };
                        var newDatePicker = MakeDatePicker(lang.Get("Form.StartDate"), previous?.OverrideDate ?? date);
                        var newRoom = new TextBox { Header = lang.Get("Form.Location"), Text = previous?.OverrideLocation ?? location ?? string.Empty };
                        var start = MakeQuickTime(lang.Get("Form.StartTime"), previous?.OverrideStartTime ?? startTime);
                        var end = MakeQuickTime(lang.Get("Form.EndTime"), previous?.OverrideEndTime ?? endTime);
                        UiHelpers.SetAutomation(newTitle, "OccurrenceTitle");
                        UiHelpers.SetAutomation(newDatePicker, "OccurrenceDate");
                        UiHelpers.SetAutomation(newRoom, "OccurrenceRoom");
                        start.SetAutomation("OccurrenceStart", lang.Get("Form.StartTime"));
                        end.SetAutomation("OccurrenceEnd", lang.Get("Form.EndTime"));
                        var form = new StackPanel { Spacing = 8, Children = { newTitle, newDatePicker, newRoom } };
                        if (!isAllDay) form.Children.Add(TimePair(start, end));
                        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = UiHelpers.Theme("SystemFillColorCriticalBrush", this) };
                        form.Children.Add(error);
                        var dialog = new ContentDialog
                        {
                            XamlRoot = _host.XamlRoot,
                            Title = change.Content,
                            Content = form,
                            PrimaryButtonText = lang.Get("Common.Save"),
                            CloseButtonText = lang.Get("Common.Cancel"),
                            DefaultButton = ContentDialogButton.Primary
                        };
                        dialog.PrimaryButtonClick += (_, args) =>
                        {
                            var target = UiHelpers.PickerToDateOnly(newDatePicker.Date);
                            var st = start.SelectedTime;
                            var et = end.SelectedTime;
                            var result = ScheduleFormValidator.ValidateL2Item(newTitle.Text, null, target, isAllDay, st, et, null, lang);
                            if (!result.CanSave)
                            {
                                error.Text = string.Join(" ", result.Errors);
                                args.Cancel = true;
                                return;
                            }
                            one.Action = new ModifyExceptionAction
                            {
                                OverrideTitle = newTitle.Text.Trim() == title ? null : newTitle.Text.Trim(),
                                OverrideDate = target == date ? null : target,
                                OverrideLocation = newRoom.Text.Trim() == (location ?? string.Empty) ? null : newRoom.Text.Trim(),
                                OverrideStartTime = isAllDay || st == startTime ? null : st,
                                OverrideEndTime = isAllDay || et == endTime ? null : et,
                                OverrideNotes = previous?.OverrideNotes
                            };
                        };
                        if (await ChildAsync(() => dialog.ShowAsync().AsTask()) != ContentDialogResult.Primary) return;
                    }
                    await _ctx.Api.UpsertRecurrenceExceptionAsync(one);
                    await _ctx.RefreshCacheAsync();
                    if (_section == section) _dialog.Hide();
                }
                catch (Exception ex) { _ctx.Notify(ex.Message, true); }
                finally { change.IsEnabled = skip.IsEnabled = true; }
            }
            UiHelpers.SetAutomation(change, "EventChangeOccurrence");
            UiHelpers.SetAutomation(skip, "EventSkipOccurrence");
            change.Click += async (_, _) => await EditOccurrence(false);
            skip.Click += async (_, _) => await EditOccurrence(true);
        }

        UpdateConstraintState();
        FocusDeferred(titleBox);
    }

    public void ShowHolidayAndDayOverrideEditor(DateOnly? defaultDate = null,
        HolidayDto? holiday = null, CalendarDayOverrideDto? rule = null)
    {
        var lang = _ctx.I18n;
        var isNew = holiday is null && rule is null;
        var draft = isNew ? _newDraft : null;
        var makeup = rule?.Kind as DaySubstitutionDayOverride;
        var date = holiday?.StartDate ?? rule?.TargetDate ?? defaultDate ?? draft?.Date ?? DateOnly.FromDateTime(DateTime.Today);
        _headerTitle.Text = isNew ? $"+ {lang.Get("Entity.DayOverride")}"
            : lang.Get(holiday != null ? "Holiday.ModeMarker" : makeup != null ? "Holiday.ModeSubstitution" : "Adjustment.CancelDay");
        BeginSection(preserveDraft: isNew);

        var modeCombo = new ComboBox { Header = lang.Get("Holiday.RuleTypeLabel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        modeCombo.Items.Add(lang.Get("Holiday.ModeMarker"));
        modeCombo.Items.Add(lang.Get("Holiday.ModeCancel"));
        modeCombo.Items.Add(lang.Get("Holiday.ModeSubstitution"));
        modeCombo.SelectedIndex = holiday != null ? 0 : makeup != null ? 2 : 1;

        var labelBox = new TextBox
        {
            Header = lang.Get("Holiday.LabelField"),
            Text = holiday?.Name ?? rule?.Label ?? draft?.Title ?? string.Empty,
            PlaceholderText = lang.Get("Holiday.Example")
        };
        var startPicker = MakeDatePicker(lang.Get("Form.StartDate"), date);
        var endPicker = MakeDatePicker(lang.Get("Form.EndDate"), holiday?.EndDate ?? date);
        var wdCombo = new ComboBox { Header = lang.Get("Holiday.FollowsWeekday"), HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        foreach (var w in Enum.GetValues<RustWeekday>()) wdCombo.Items.Add(lang.WeekdayShort(w));
        wdCombo.SelectedIndex = (int)(makeup?.TargetWeekday ?? RustWeekday.Wed);
        var replaceCheck = new CheckBox { Content = lang.Get("Holiday.ReplaceOriginal"), IsChecked = makeup?.ReplaceOriginal ?? true };

        UiHelpers.SetAutomation(modeCombo, "HolidayModeCombo");
        UiHelpers.SetAutomation(labelBox, "HolidayLabelBox");
        UiHelpers.SetAutomation(startPicker, "HolidayStartPicker");
        UiHelpers.SetAutomation(endPicker, "HolidayEndPicker");
        UiHelpers.SetAutomation(wdCombo, "HolidayWdCombo");
        UiHelpers.SetAutomation(replaceCheck, "HolidayReplaceCheck");

        var dates = Pair(startPicker, endPicker);
        void UpdateMode()
        {
            var isSub = modeCombo.SelectedIndex == 2;
            var single = rule != null || isSub;
            endPicker.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumnSpan(startPicker, single ? 2 : 1);
            wdCombo.Visibility = isSub ? Visibility.Visible : Visibility.Collapsed;
            replaceCheck.Visibility = isSub ? Visibility.Visible : Visibility.Collapsed;
        }
        modeCombo.SelectionChanged += (_, _) => UpdateMode();
        UpdateMode();

        var saveBtn = new Button { Content = lang.Get("Common.Save"), Style = UiHelpers.AppStyle("AccentButtonStyle") };
        UiHelpers.SetAutomation(saveBtn, "HolidaySaveButton");
        async void SaveHoliday()
        {
            if (!saveBtn.IsEnabled || _ctx.Api is not { } api || !ValidateDate(startPicker)) return;
            if (endPicker.Visibility == Visibility.Visible && !ValidateDate(endPicker)) return;
            var sd = UiHelpers.PickerToDateOnly(startPicker.Date) ?? date;
            var ed = endPicker.Visibility == Visibility.Visible ? UiHelpers.PickerToDateOnly(endPicker.Date) ?? sd : sd;
            if (ed < sd) { _ctx.Notify(lang.Get("Form.InvalidDate"), true); return; }
            var lbl = !string.IsNullOrWhiteSpace(labelBox.Text) ? labelBox.Text.Trim()
                : isNew ? modeCombo.SelectedItem.ToString()! : _headerTitle.Text;
            var section = _section;
            saveBtn.IsEnabled = false;
            try
            {
                if (holiday is not null)
                {
                    await api.UpdateHolidayAsync(new HolidayDto
                    {
                        Id = holiday.Id, Rev = holiday.Rev, Notes = holiday.Notes,
                        Name = lbl, StartDate = sd, EndDate = ed
                    });
                }
                else if (rule is not null || modeCombo.SelectedIndex == 2)
                {
                    var item = new CalendarDayOverrideDto
                    {
                        TargetDate = sd, Label = lbl, SemesterId = rule?.SemesterId,
                        Kind = modeCombo.SelectedIndex == 2 ? new DaySubstitutionDayOverride
                        {
                            TargetWeekday = (RustWeekday)Math.Max(0, wdCombo.SelectedIndex),
                            SourceSemesterWeekOverride = makeup?.SourceSemesterWeekOverride,
                            ReplaceOriginal = replaceCheck.IsChecked == true
                        } : new HolidayCancelDayOverride()
                    };
                    if (rule is null) await api.CreateDayOverrideAsync(item);
                    else
                    {
                        item.Id = rule.Id;
                        item.Rev = rule.Rev;
                        await api.UpdateDayOverrideAsync(item);
                    }
                }
                else
                {
                    await api.CreateHolidayAsync(new HolidayDto { Name = lbl, StartDate = sd, EndDate = ed });
                    if (modeCombo.SelectedIndex == 1)
                    {
                        for (var d = sd; ; d = d.AddDays(1))
                        {
                            await api.CreateDayOverrideAsync(new CalendarDayOverrideDto
                            {
                                TargetDate = d, Label = lbl, Kind = new HolidayCancelDayOverride()
                            });
                            if (d == ed) break;
                        }
                    }
                }
                await _ctx.RefreshCacheAsync();
                _ctx.Notify(lang.Get("Holiday.SavedNotice"));
                if (_section == section) _dialog.Hide();
            }
            catch (Exception ex) { _ctx.Notify(ex.Message, true); }
            finally { if (_section == section) saveBtn.IsEnabled = true; }
        }

        Button? undo = null;
        if (isNew)
        {
            _body.Children.Add(BuildNewTypeSwitcher(NewEventKind.Holiday, () => new QuickEventDraft
            {
                Title = labelBox.Text,
                Date = UiHelpers.PickerToDateOnly(startPicker.Date),
                StartTime = draft?.StartTime,
                EndTime = draft?.EndTime,
                Location = draft?.Location,
                Notes = draft?.Notes,
                TermId = draft?.TermId
            }));
            _body.Children.Add(modeCombo);
        }
        else if (holiday != null)
        {
            var range = $"{lang.FormatDate(date)} – {lang.FormatDate(holiday.EndDate)}";
            undo = UndoButton("DeleteHoliday", "Adjustment.RemoveMarker",
                $"{holiday.Name} · {range}\n{lang.Get("Adjustment.MarkerHint")}", api => api.DeleteHolidayAsync(holiday.Id));
            _body.Children.Add(UiHelpers.CreateSecondaryText(lang.Get("Adjustment.MarkerHint"), true, this));
        }
        else if (rule != null)
        {
            var hint = lang.Get(makeup != null ? "Adjustment.MakeupHint" : "Adjustment.CancelHint");
            undo = UndoButton("UndoDayOverride", makeup != null ? "Adjustment.UndoMakeup" : "Adjustment.UndoDay",
                $"{rule.Label ?? _headerTitle.Text} · {lang.FormatDate(date)}\n{hint}", api => api.DeleteDayOverrideAsync(rule.Id));
            _body.Children.Add(UiHelpers.CreateSecondaryText(hint, true, this));
        }
        _body.Children.Add(labelBox);
        _body.Children.Add(dates);
        _body.Children.Add(wdCombo);
        _body.Children.Add(replaceCheck);
        SetFooterActions(saveBtn, SaveHoliday, undo);
        FocusDeferred(labelBox);
    }

    private static CourseDto CloneCourse(CourseDto src) => new()
    {
        Id = src.Id,
        SemesterId = src.SemesterId,
        Code = src.Code,
        Title = src.Title,
        Instructor = src.Instructor,
        ColorHex = src.ColorHex,
        Notes = src.Notes,
        RemindersMinutes = [.. src.RemindersMinutes],
        Rev = src.Rev,
        Slots = src.Slots.Select(s => new CourseSlotDto
        {
            Id = s.Id,
            CourseId = s.CourseId,
            ClassNbr = s.ClassNbr,
            Instructor = s.Instructor,
            Section = s.Section,
            Component = s.Component,
            Weekdays = [.. s.Weekdays],
            StartTime = s.StartTime,
            EndTime = s.EndTime,
            StartDate = s.StartDate,
            EndDate = s.EndDate,
            WeekRange = s.WeekRange,
            ExplicitWeeks = s.ExplicitWeeks is null ? null : [.. s.ExplicitWeeks],
            WeekParity = s.WeekParity,
            Location = s.Location,
            ColorHex = s.ColorHex,
            Rev = s.Rev
        }).ToList()
    };

    private sealed record SessionEditorRow(
        CourseSlotDto Model,
        bool IsExistingSlot,
        Border Card,
        TextBox SecBox,
        TextBox TeacherBox,
        TextBox LocBox,
        Dictionary<RustWeekday, ToggleButton> WeekdayButtons,
        QuickTimeInput StartTimePicker,
        QuickTimeInput EndTimePicker,
        ComboBox CompCombo,
        ComboBox ParityCombo,
        TextBox RangeBox,
        TextBox WeeksBox,
        CalendarDatePicker StartDatePicker,
        CalendarDatePicker EndDatePicker,
        ToggleButton AdvToggle,
        StackPanel AdvPanel);
}
