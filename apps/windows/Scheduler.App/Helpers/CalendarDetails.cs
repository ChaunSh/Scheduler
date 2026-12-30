using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Models;
using Windows.UI;
using Windows.UI.Text;

namespace Scheduler.App.Helpers;

internal static class CalendarDetails
{
    public static Button AllDayChip(FrameworkElement scope, AppWindowContext ctx, EvaluatedAllDayItemDto item,
        Action<EvaluatedAllDayItemDto>? edit, Func<EvaluatedAllDayItemDto, Task>? delete)
    {
        var chip = AllDayButton(scope, ctx, item);
        chip.Click += (_, _) => ShowFlyout(chip, ctx, item);
        AttachContextMenu(chip, ctx, () => edit?.Invoke(item), () => delete?.Invoke(item) ?? Task.CompletedTask);
        return chip;
    }

    public static Button AllDayButton(FrameworkElement scope, AppWindowContext ctx, EvaluatedAllDayItemDto item,
        bool summary = false)
    {
        var marker = UiHelpers.CalendarMarker(item, scope);
        var fill = !UiHelpers.IsHighContrast && !string.IsNullOrWhiteSpace(item.ColorHex) && marker is SolidColorBrush accent
            ? new SolidColorBrush(Color.FromArgb(scope.ActualTheme == ElementTheme.Dark ? (byte)54 : (byte)34,
                accent.Color.R, accent.Color.G, accent.Color.B))
            : UiHelpers.Theme("ScheduleEventBrush", scope);
        // Keep the colour on the content so button hover/pressed states don't replace the marker.
        var button = new Button
        {
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            MinWidth = 0, MinHeight = summary ? 36 : 22,
            Padding = new Thickness(0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = new Border
            {
                Background = fill,
                BorderBrush = marker,
                BorderThickness = UiHelpers.IsHighContrast ? new Thickness(3, 1, 1, 1) : new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(4),
                Padding = summary ? new Thickness(10, 6, 10, 6) : new Thickness(5, 2, 4, 2),
                Child = new TextBlock
                {
                    Text = summary ? $"{ctx.I18n.Get("Common.AllDay")}   {item.Title}" : item.Title,
                    Style = UiHelpers.AppStyle(summary ? "BodyTextBlockStyle" : "CaptionTextBlockStyle"),
                    Foreground = UiHelpers.Theme("ScheduleInkBrush", scope),
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = summary ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };
        SetAccessibilityLabel(button, ctx, item);
        ToolTipService.SetToolTip(button, Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button));
        return button;
    }

    public static Button BannerButton(FrameworkElement scope, AppWindowContext ctx, DayBannerDto banner,
        Action<EntityKind, Guid>? edit, bool compact = false, Action? openDay = null)
    {
        var lang = ctx.I18n;
        var makeup = banner.Kind == BannerKind.DaySubstitution;
        var weekday = banner.TargetWeekday is { } wd ? lang.WeekdayShort(wd) : banner.Label;
        var label = banner.Kind switch
        {
            BannerKind.DaySubstitution => lang.Format("Adjustment.Makeup", weekday),
            BannerKind.HolidayCancel => $"{lang.Get("Adjustment.CancelDay")} · {banner.Label}",
            _ => lang.Format("Badge.HolidayBanner", banner.Label)
        };
        var button = new Button
        {
            Style = UiHelpers.AppStyle("SubtleButtonStyle"),
            Background = UiHelpers.Theme(makeup ? "SubstitutionBackgroundBrush" : "HolidayBackgroundBrush", scope),
            BorderBrush = UiHelpers.Theme("CardStrokeColorDefaultBrush", scope),
            BorderThickness = new Thickness(UiHelpers.IsHighContrast ? 1 : 0),
            MinWidth = 0, MinHeight = compact ? 20 : 24,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = compact ? new Thickness(4, 0, 4, 0) : new Thickness(8, 2, 8, 2),
            Content = new TextBlock
            {
                Text = !compact ? label : makeup ? lang.Format("Badge.SubShort", weekday) : lang.Get("Badge.HolidayShort"),
                Foreground = UiHelpers.Theme(makeup ? "SubstitutionForegroundBrush" : "HolidayForegroundBrush", scope),
                Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
                FontWeight = FontWeights.SemiBold,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        UiHelpers.SetAutomation(button, $"EditRule_{banner.SourceId:N}",
            $"{lang.Get("Calendar.EditEvent")} · {label}", alsoToolTip: true);
        button.Click += (_, _) =>
        {
            if (openDay != null) openDay();
            else edit?.Invoke(banner.Kind == BannerKind.Holiday ? EntityKind.Holiday : EntityKind.CalendarDayOverride,
                banner.SourceId);
        };
        return button;
    }

    private sealed record DetailRow(string Glyph, string Text);

    private sealed record DetailModel(
        string Title,
        string TypeLabel,
        Brush BadgeBrush,
        string? Subtitle,
        List<string> StatusBadges,
        List<DetailRow> Rows,
        string? Notes);

    public static void SetAccessibilityLabel(FrameworkElement target, AppWindowContext ctx, object entry, string? idPrefix = null)
    {
        var lang = ctx.I18n;
        static string Detail(string? value) => string.IsNullOrWhiteSpace(value) ? "" : $", {value}";
        string Status(EvaluatedTimelineItemDto item) => item.GhostReason switch
        {
            MovedOutGhost moved => lang.Format("Badge.MovedTo", lang.FormatMonthDay(moved.NewDate)),
            HolidayCancelledGhost => lang.Get("Details.HolidayCancellation"),
            SubstitutedOutGhost substitute => lang.Format("Badge.SubBanner", lang.WeekdayShort(substitute.TargetWeekday)),
            _ when item.IsGhost => lang.Get("Badge.Cancelled"),
            _ when item.IsMovedIn => lang.Get("Badge.Moved"),
            _ when item.IsModified => lang.Get("Details.Modified"),
            _ => ""
        };
        var (id, summary) = entry switch
        {
            EvaluatedTimelineItemDto it => (
                $"Timeline_{it.EntityId:N}_{it.SlotId:N}_{it.Date.DayNumber}_{it.StartTime.Ticks}_{it.IsGhost}",
                $"{it.Title}, {lang.Get($"Entity.{it.Kind}")}, {lang.FormatDate(it.Date)} {it.TimeRange}"
                    + Detail(it.Location) + Detail(it.CourseCode) + Detail(it.Subtitle) + Detail(Status(it))),
            EvaluatedAllDayItemDto ad => (
                $"AllDay_{ad.EntityId:N}_{ad.Date.DayNumber}",
                $"{ad.Title}, {lang.Get($"Entity.{ad.Kind}")}, {lang.FormatDate(ad.Date)} {lang.Get("Common.AllDay")}"
                    + Detail(ad.Location) + Detail(ad.IsModified ? lang.Get("Details.Modified") : null)),
            CanvasDeadlineDto ddl => (
                $"{idPrefix ?? string.Empty}Deadline_{ddl.Id:N}",
                $"{ddl.Title}, {lang.Get("Entity.CanvasDeadline")}, {lang.FormatDate(CanvasDeadlineTime.DueDate(ddl, UiHelpers.GetCanvasTimeZone(ctx)))} {UiHelpers.DeadlineTime(ddl, ctx)}"
                    + Detail(ddl.CourseTag) + Detail(lang.Get(ddl.IsCompleted ? "Details.Completed" : "Details.Pending"))),
            ExamDto exam => (
                $"Exam_{exam.Id:N}",
                $"{exam.Title}, {lang.Get("Entity.Exam")}, {lang.FormatDate(exam.ExamDate)} {lang.FormatTime(exam.StartTime)}"),
            _ => (null, string.Empty)
        };
        if (!string.IsNullOrEmpty(summary))
            UiHelpers.SetAutomation(target, id, summary);
    }

    public static void ShowFlyout(FrameworkElement target, AppWindowContext ctx, object entry,
        Action<EntityKind, Guid>? editRule = null)
    {
        var model = BuildModel(ctx, entry, target);
        if (model is null || target.XamlRoot is null) return;

        var root = new StackPanel
        {
            MinWidth = 260,
            MaxWidth = 340,
            Spacing = 12
        };

        var badgeFg = UiHelpers.IsHighContrast
            ? UiHelpers.Theme("BadgeForegroundBrush", target)
            : model.BadgeBrush is SolidColorBrush sb
                ? new SolidColorBrush(UiHelpers.ContrastInk(sb.Color))
                : UiHelpers.Theme("BadgeForegroundBrush", target);
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        badgeRow.Children.Add(MakePill(model.TypeLabel, model.BadgeBrush, badgeFg));
        foreach (var status in model.StatusBadges)
        {
            badgeRow.Children.Add(MakePill(
                status,
                UiHelpers.Theme("NeutralLogBackgroundBrush", target),
                UiHelpers.Theme("TextFillColorPrimaryBrush", target)));
        }
        root.Children.Add(badgeRow);

        var titleBlock = new StackPanel { Spacing = 4 };
        titleBlock.Children.Add(new TextBlock
        {
            Text = model.Title,
            Style = UiHelpers.AppStyle("BodyStrongTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        if (!string.IsNullOrWhiteSpace(model.Subtitle))
        {
            var sub = UiHelpers.CreateSecondaryText(model.Subtitle, caption: true, target);
            sub.IsTextSelectionEnabled = true;
            titleBlock.Children.Add(sub);
        }
        root.Children.Add(titleBlock);

        root.Children.Add(new Border
        {
            Height = 1,
            Background = UiHelpers.Theme("DividerStrokeColorDefaultBrush", target)
        });

        if (model.Rows.Count > 0)
        {
            var rowsPanel = new StackPanel { Spacing = 8 };
            foreach (var row in model.Rows)
            {
                var grid = new Grid { ColumnSpacing = 8 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new FontIcon
                {
                    Glyph = row.Glyph,
                    FontSize = 14,
                    Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", target),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                var text = new TextBlock
                {
                    Text = row.Text,
                    Style = UiHelpers.AppStyle("BodyTextBlockStyle"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                Grid.SetColumn(text, 1);
                grid.Children.Add(icon);
                grid.Children.Add(text);
                rowsPanel.Children.Add(grid);
            }
            root.Children.Add(rowsPanel);
        }

        if (!string.IsNullOrWhiteSpace(model.Notes))
        {
            root.Children.Add(new Border
            {
                Height = 1,
                Background = UiHelpers.Theme("DividerStrokeColorDefaultBrush", target)
            });
            var notesGrid = new Grid { ColumnSpacing = 8 };
            notesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            notesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var notesIcon = new FontIcon
            {
                Glyph = "\uE70B",
                FontSize = 14,
                Foreground = UiHelpers.Theme("TextFillColorSecondaryBrush", target),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0)
            };
            var notesBlock = UiHelpers.CreateSecondaryText(model.Notes, caption: true, target);
            notesBlock.IsTextSelectionEnabled = true;
            var notesText = new ScrollViewer
            {
                MaxHeight = 140,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = notesBlock
            };
            Grid.SetColumn(notesText, 1);
            notesGrid.Children.Add(notesIcon);
            notesGrid.Children.Add(notesText);
            root.Children.Add(notesGrid);
        }

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop,
            ShouldConstrainToRootBounds = true,
            Content = root
        };
        if (editRule != null && entry is EvaluatedTimelineItemDto item)
        {
            var rules = ScheduleAdjustment.RulesForClass(item, ctx.DayOverrides).ToArray();
            foreach (var rule in rules)
            {
                var action = ctx.I18n.Get(rule.Kind is DaySubstitutionDayOverride
                    ? "Adjustment.EditMakeup" : "Adjustment.EditDay");
                if (rules.Length > 1) action += $" · {rule.Label}";
                var button = new Button
                {
                    Content = new TextBlock { Text = action, TextWrapping = TextWrapping.Wrap },
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                UiHelpers.SetAutomation(button, $"ClassDayRule_{rule.Id:N}", action);
                button.Click += (_, _) =>
                {
                    flyout.Hide();
                    editRule(EntityKind.CalendarDayOverride, rule.Id);
                };
                root.Children.Add(button);
            }
        }
        flyout.ShowAt(target);
    }

    public static void AttachContextMenu(
        FrameworkElement target,
        AppWindowContext ctx,
        Action onEdit,
        Func<Task> onDelete, bool entireCourse = false)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            if (menu.Items.Count > 0) return;
            var editItem = new MenuFlyoutItem
            {
                Text = ctx.I18n.Get("Calendar.EditEvent"),
                Icon = new FontIcon { Glyph = "\uE70F" }
            };
            UiHelpers.SetAutomation(editItem, "CalendarEditMenuItem");
            editItem.Click += (_, _) => onEdit();

            var deleteItem = new MenuFlyoutItem
            {
                Text = ctx.I18n.Get(entireCourse ? "Adjustment.DeleteCourse" : "Calendar.DeleteEvent"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            UiHelpers.SetAutomation(deleteItem, "CalendarDeleteMenuItem");
            deleteItem.Click += async (_, _) => await onDelete();

            menu.Items.Add(editItem);
            menu.Items.Add(deleteItem);
        };
        target.ContextFlyout = menu;
    }

    private static Border MakePill(string text, Brush background, Brush foreground) => new()
    {
        Background = background,
        CornerRadius = UiHelpers.ControlRadius,
        Padding = new Thickness(8, 2, 8, 2),
        Child = new TextBlock
        {
            Text = text,
            Style = UiHelpers.AppStyle("CaptionTextBlockStyle"),
            FontWeight = FontWeights.SemiBold,
            Foreground = foreground
        }
    };

    private static DetailModel? BuildModel(AppWindowContext ctx, object entry, FrameworkElement scope)
    {
        var lang = ctx.I18n;
        var rows = new List<DetailRow>();
        var statusBadges = new List<string>();
        Brush ResolveAccentOrHc(string? hex)
            => UiHelpers.IsHighContrast
                ? UiHelpers.Theme("ExamBadgeBackgroundBrush", scope)
                : UiHelpers.AccentBrush(hex);

        void AddRow(string glyph, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                rows.Add(new DetailRow(glyph, value.Trim()));
        }

        void AddTerm(Guid? id, int? week)
        {
            var term = ctx.FindSemester(id)?.Name;
            if (week.HasValue && !string.IsNullOrWhiteSpace(term))
                AddRow("\uE82D", $"{term} · {lang.Format("Badge.TeachingWeek", week.Value)}");
            else if (week.HasValue)
                AddRow("\uE82D", lang.Format("Badge.TeachingWeek", week.Value));
            else
                AddRow("\uE82D", term);
        }

        string FormatDate(DateOnly date)
            => $"{lang.FormatDate(date)} ({lang.WeekdayShort(RustWeekdayExtensions.FromDateOnly(date))})";

        switch (entry)
        {
            case EvaluatedTimelineItemDto it:
            {
                var badgeBrush = it.Kind switch
                {
                    TimelineItemKind.Exam => UiHelpers.Theme("ExamBadgeBackgroundBrush", scope),
                    TimelineItemKind.Course => ResolveAccentOrHc(it.ColorHex),
                    _ => it.ColorHex is { } hex ? ResolveAccentOrHc(hex) : UiHelpers.Theme("CancelledBadgeBackgroundBrush", scope)
                };

                var subtitleParts = new[] { it.CourseCode, it.Subtitle }
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct();
                var subtitle = string.Join(" · ", subtitleParts);

                AddRow("\uE787", $"{FormatDate(it.Date)}  {it.TimeRange}");
                AddRow("\uE707", it.Location);

                if (it.Kind == TimelineItemKind.Course)
                {
                    var course = ctx.Courses.FirstOrDefault(c => c.Id == it.EntityId);
                    var slot = course?.Slots.FirstOrDefault(s => s.Id == it.SlotId);
                    var teacher = slot?.Instructor ?? course?.Instructor;
                    var sec = slot?.Section;
                    AddRow("\uE77B", string.Join(" · ", new[] { teacher, sec }.Where(s => !string.IsNullOrWhiteSpace(s))));
                }

                if (it.Kind == TimelineItemKind.Exam)
                {
                    var exam = ctx.Exams.FirstOrDefault(e => e.Id == it.EntityId);
                    if (exam is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(exam.ExamKind) && exam.ExamKind != it.Subtitle)
                            AddRow("\uE7BE", exam.ExamKind);
                        if (!string.IsNullOrWhiteSpace(exam.Seat))
                            AddRow("\uE707", lang.Format("Details.Seat", exam.Seat));
                    }
                }

                AddTerm(it.SemesterId, it.TeachingWeek);

                if (it.IsContinuation)
                    AddRow("\uE946", lang.Get("Details.ContinuesFromPreviousDay"));
                if (it.IsMovedIn && it.MovedFromDate.HasValue)
                {
                    statusBadges.Add(lang.Get("Badge.Moved"));
                    AddRow("\uE946", lang.Format("Details.MovedFrom", lang.FormatDate(it.MovedFromDate.Value)));
                }
                if (it.IsModified)
                    statusBadges.Add(lang.Get("Details.Modified"));

                switch (it.GhostReason)
                {
                    case CancelledGhost c:
                        statusBadges.Add(lang.Get("Badge.Cancelled"));
                        AddRow("\uE946", string.IsNullOrWhiteSpace(c.Reason)
                            ? lang.Get("Details.CancelledClass")
                            : lang.Format("Details.CancelledWithReason", c.Reason));
                        break;
                    case MovedOutGhost m:
                        statusBadges.Add(lang.Format("Badge.MovedTo", lang.FormatMonthDay(m.NewDate)));
                        AddRow("\uE946", lang.Format("Details.MovedTo", lang.FormatDate(m.NewDate))
                            + (string.IsNullOrWhiteSpace(m.Reason) ? string.Empty : $" · {m.Reason}"));
                        break;
                    case HolidayCancelledGhost h:
                        statusBadges.Add(lang.Get("Badge.HolidayShort"));
                        AddRow("\uE946", lang.Get("Details.HolidayCancellation")
                            + (string.IsNullOrWhiteSpace(h.Label) ? string.Empty : $": {h.Label}"));
                        break;
                    case SubstitutedOutGhost s:
                        statusBadges.Add(lang.Get("Badge.Moved"));
                        AddRow("\uE946", lang.Format("Badge.SubBanner", lang.WeekdayShort(s.TargetWeekday)));
                        break;
                }

                return new DetailModel(
                    it.Title,
                    lang.Get($"Entity.{it.Kind}"),
                    badgeBrush,
                    string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
                    statusBadges,
                    rows,
                    it.Notes);
            }

            case EvaluatedAllDayItemDto ad:
            {
                var badgeBrush = ad.ColorHex is { } hex ? ResolveAccentOrHc(hex) : UiHelpers.Theme("CancelledBadgeBackgroundBrush", scope);
                AddRow("\uE787", $"{FormatDate(ad.Date)} · {lang.Get("Common.AllDay")}");
                AddRow("\uE707", ad.Location);
                AddTerm(ad.SemesterId, ad.TeachingWeek);
                if (ad.IsModified)
                    statusBadges.Add(lang.Get("Details.Modified"));

                return new DetailModel(ad.Title, lang.Get($"Entity.{ad.Kind}"), badgeBrush, null, statusBadges, rows, ad.Notes);
            }

            case CanvasDeadlineDto ddl:
            {
                var badgeBrush = UiHelpers.Theme("DeadlineBadgeBrush", scope);
                statusBadges.Add(lang.Get(ddl.IsCompleted ? "Details.Completed" : "Details.Pending"));
                var dueDate = CanvasDeadlineTime.DueDate(ddl, UiHelpers.GetCanvasTimeZone(ctx));
                AddRow("\uE787", lang.Format("Details.Due", $"{FormatDate(dueDate)}  {UiHelpers.DeadlineTime(ddl, ctx)}"));
                if (ddl.DisplayDate.HasValue && ddl.DisplayDate.Value != dueDate)
                    AddRow("\uE8BF", lang.Format("Details.ShownOn", FormatDate(ddl.DisplayDate.Value)));
                if (ddl.DueOverridden)
                    statusBadges.Add(lang.Get("Details.Rescheduled"));
                AddRow("\uE7BE", ddl.CourseTag);

                return new DetailModel(ddl.Title, lang.Get("Entity.CanvasDeadline"), badgeBrush, ddl.CourseTag, statusBadges, rows, ddl.Description);
            }

            case ExamDto exam:
            {
                var course = exam.CourseId.HasValue ? ctx.Courses.FirstOrDefault(c => c.Id == exam.CourseId.Value) : null;
                AddRow("\uE787", $"{FormatDate(exam.ExamDate)}  {lang.FormatTime(exam.StartTime)}–{lang.FormatTime(exam.EndTime)}");
                AddRow("\uE707", exam.Location);
                if (!string.IsNullOrWhiteSpace(exam.Seat))
                    AddRow("\uE707", lang.Format("Details.Seat", exam.Seat));
                if (!string.IsNullOrWhiteSpace(exam.ExamKind))
                    AddRow("\uE7BE", exam.ExamKind);
                if (course is not null)
                    AddTerm(course.SemesterId, ctx.FindSemester(course.SemesterId)?.WeekIndexForDate(exam.ExamDate));

                return new DetailModel(exam.Title, lang.Get("Entity.Exam"), UiHelpers.ExamBadgeBg, course?.Code, statusBadges, rows, exam.Notes);
            }

            default:
                return null;
        }
    }
}
