using System.Text.Json;
using Scheduler.App.ViewModels;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Scheduler.Client.Notifications;
using Scheduler.Client.Services;
using Scheduler.Client.Sync;
using Scheduler.Client.Utilities;
using Scheduler.Client.Validation;
using Scheduler.Client.Widget;

int passed = 0;
var tests = new (string Name, Func<Task> Run)[]
{
    ("Module activation, uninstall, restart, offline restore and stale writers", ModuleTests.Lifecycle),
    ("Corrupted or missing packages cannot run or reset the rest of the catalog", ModuleTests.Corruption),
    ("Manifest and archive bounds, permissions, duplicate paths and reserved IDs", ModuleTests.Packages),
    ("External plugin installation, updates, routes and isolated preferences", ModuleTests.Preferences),
    ("JavaScript pages run in a bounded child process with plain JSON values", ModuleTests.Script),
    ("Network grants, isolated script requests and online-only import drafts", ModuleTests.Online),
    ("HTTPS destination policy, POST, redirects and transfer limits", ModuleTests.HttpPolicy),
    ("Private school login grants, session isolation, expiry and logout", ModuleTests.WebLogin),
    ("Stale or damaged packages and corrupt settings are stopped before execution", ModuleTests.StalePlugin),
    ("Failed, cancelled and non-terminating scripts do not block other modules", ModuleTests.Failures),
    ("Spreadsheet mapping, weekday groups, term boundaries and malformed rows", ModuleTests.Tables),
    ("XLSX first sheet, shared strings, inline text and numeric Excel times", ModuleTests.Workbook),
    ("Excel 1904 dates, delimiter detection and original HKUST input size", ModuleTests.WorkbookDates),
    ("Scripted school import and verified local-only course commit", ModuleTests.Import),
    ("Optional Windows services stay gated without hiding existing user data", ModuleTests.Services),
    ("Tablink disable and restore preserve paired devices and phone sync", ModuleTests.Tablink),
    ("Background calendar reuses reads, expires ranges and retries transient failures", TestBackgroundRanges),
    ("Empty reminders, midnight lookback and Canvas overrides use the right data", TestBackgroundReminders),
    ("Widget respects secondary monitors, midnight and unchanged snapshots", TestWidgetEdges),
    ("Timeline zoom preserves the cursor and changes card density only at thresholds", TestZoom),
    ("Large lists publish a single reset and preserve deferred projections", TestBulkRefresh),
    ("Legacy preferences preserve valid data and normalize unsafe control values", TestLegacyPreferences),
    ("Settings language changes and empty Canvas results notify compiled bindings", TestViewModels),
    ("Canvas edits preserve precise instants, explicit placement and all-day dates across time zones", TestCanvasTime),
    ("Canvas search, counts and overdue transitions match the active filter", TestCanvasSearch),
    ("Canvas rows keep due times visible, localized and independent from description expansion", TestCanvasList),
    ("Calendar changes hide stale cards, preserve same-period content and support retry", TestCalendarLoading),
    ("Agenda summary uses the visible period and excludes finished exams", TestAgendaSummary),
    ("Agenda interleaves local deadlines and events without moving the display day", TestAgendaOrder),
    ("Agenda search matches across fields without modifying the loaded period", TestAgendaFilter),
    ("Timeline keeps short events, ghosts and deadlines accessible through zoom", TestVisualLanes),
    ("Month chooses important entries first, displays them chronologically and leaves source intact", TestMonthOrder),
    ("Month layout covers whole weeks and monthly weekday choices round-trip", TestMonthPresentation),
    ("Windows form validation rejects invalid bounds, repeats and reminder lists", TestFormBoundaries),
    ("Concurrent preference writes, shutdown flush and cancellation", TestConcurrentPreferences),
    ("Tray close, explicit exit and main window teardown leave no active callbacks", TestDesktopLifetime),
    ("Daemon cancellation, startup failure, retry and in-memory session token", TestDaemonLifecycle),
    ("TimelineLayoutCalculator handles active window, overflow, zoom, lanes & drag snap", TestTimelineLayout),
    ("Last quarter hour, reverse drag, short events and crowded lanes", TestTimelineEdges),
    ("Teaching weeks respect a non-Monday semester start", TestTeachingWeekStart),
    ("ScheduleFormValidator enforces odd/even week semester requirement & term placeholder", TestFormValidator),
    ("ScheduleFormValidator builds PDF preview green/amber calendar cells", TestPdfPreviewCalendar),
    ("ConflictJsonMerger produces canonical field-level merged JSON", TestConflictMerger),
    ("QrMatrixGenerator emits valid versioned matrices with finder patterns", TestQrGenerator),
    ("Calendar initials, notice limits, local preferences, overnight and custom reminders", TestWindowsPreferences),
    ("Localized reminders survive invalid offsets and use the event time zone", TestLocalizedReminders),
    ("ReminderSchedulePlanner fires multi-level exam/course/DDL reminders accurately", TestReminderPlanner),
    ("WidgetSnapshotBuilder projects remaining classes, L3 banners, exams/DDLs & compact summary", TestWidgetSnapshotBuilder),
    ("Win32WidgetStyleHelper & AppPreferencesStore handle borderless, click-through, opacity & persistence", TestWin32WidgetStylesAndPrefs),
    ("Bilingual en-US / zh-CN localization parity, non-empty strings & matching format placeholders", TestBilingualLocalizationCompletenessAndPlaceholders),
    ("Async preferences save, culture-aware formatting & stale daemon token cleanup", TestAsyncPrefsFormattingAndTokenCleanup),
    ("Mail progress survives a page reload and overlapping jobs", TestInboxProgress),
    ("Mail badges count active suggestions by email and navigate without reordering", TestMailBadges),
    ("Hidden and moved changes are reachable from the correct days and series", TestScheduleAdjustments),
    ("Send all skips prior attempts, handles stale IDs and stops between messages", TestMailBatch),
    ("Mailbox isolation, duplicate address across protocols, blocked mail never reaches AI", TestMailRules),
    ("Flexible time parsing, course session grouping/expansion & distinct instructors", TestFlexibleTimeAndCourseSessions),
    ("Live win-daemon integration: CRUD, WS push, null bounds, parity guard, SIS HTML preview, instructor, override, Canvas protection", TestLiveDaemonIntegration)
};

foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FAIL] {name}\n{ex}");
        return 1;
    }
}

Console.WriteLine($"\nAll {passed}/{tests.Length} Scheduler.Tests checks passed.");
return 0;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
}

static Task TestDesktopLifetime()
{
    var lifetime = new DesktopLifetime();
    Assert(lifetime.ShouldHideToTray(true, () => true) && !lifetime.IsExiting,
        "Closing to an available tray must keep the app running");
    Assert(!lifetime.ShouldHideToTray(true, () => false), "A missing tray must allow a real close");
    Assert(!lifetime.ShouldHideToTray(false, () => throw new Exception("Tray queried while disabled")),
        "Closing with close-to-tray disabled must allow a real close");

    Assert(lifetime.TryRequestExit() && !lifetime.TryRequestExit(), "Repeated Exit should request Close once");
    Assert(!lifetime.ShouldHideToTray(true, () => throw new Exception("Tray recreated during exit")),
        "Explicit Exit must bypass close-to-tray");
    var calls = new List<string>();
    void Finish() => lifetime.CompleteExit(() =>
    {
        Assert(lifetime.IsExiting, "Queued window actions must be blocked before closing the widget");
        calls.Add("cleanup");
        Finish();
    }, () => calls.Add("exit"));
    Finish();
    Finish();
    Assert(calls.SequenceEqual(["cleanup", "exit"]), "Finish cleanup before requesting application exit exactly once");

    var directClose = new DesktopLifetime();
    var exited = false;
    try
    {
        directClose.CompleteExit(() => throw new IOException("Simulated cleanup failure"), () => exited = true);
    }
    catch (IOException) { }
    Assert(exited && directClose.IsExiting, "A real main window close must end the app even if cleanup throws");
    return Task.CompletedTask;
}

static async Task TestBackgroundRanges()
{
    var day = new DateOnly(2026, 7, 6);
    var time = new TestClock();
    var pending = new TaskCompletionSource<List<EvaluatedDayDto>>();
    var calls = 0;
    var cache = new BackgroundCalendarCache((start, end) =>
    {
        calls++;
        if (calls == 1) return pending.Task;
        if (calls == 3) return Task.FromException<List<EvaluatedDayDto>>(new IOException());
        return Task.FromResult<List<EvaluatedDayDto>>([new() { Date = end }]);
    }, time);
    var first = cache.ReadAsync(day, day);
    var second = cache.ReadAsync(day, day);
    Assert(calls == 1, "Concurrent reads should share the request");
    pending.SetResult([new() { Date = day }]);
    Assert(ReferenceEquals(await first, await second), "Read-only ranges should be shared");
    for (var i = 0; i < 9; ++i)
    {
        time.Advance(TimeSpan.FromSeconds(30));
        await cache.ReadAsync(day, day);
    }
    Assert(calls == 1, "Polling should not refetch an unchanged range");
    time.Advance(TimeSpan.FromSeconds(30));
    await cache.ReadAsync(day, day);
    Assert(calls == 2, "Refresh stale ranges after five minutes");
    try { await cache.ReadAsync(day, day.AddDays(1)); }
    catch (IOException) { }
    var recovered = await cache.ReadAsync(day, day.AddDays(1));
    Assert(calls == 4 && recovered.Single().Date == day.AddDays(1), "Failed reads cannot poison the cache");
}

static Task TestBackgroundReminders()
{
    var now = new DateTimeOffset(2026, 10, 1, 0, 1, 0, TimeSpan.Zero);
    Assert(ReminderSchedulePlanner.QueryRanges(now, []).Count == 0, "Disabled reminders must not query the calendar");
    Assert(ReminderSchedulePlanner.QueryRanges(now, [-1]).Count == 0, "Invalid offsets should be skipped");
    var midnight = ReminderSchedulePlanner.QueryRanges(now, [0, 0], TimeZoneInfo.Utc);
    Assert(midnight.Single() == (new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 1)), "Lookback across midnight");
    var fresh = new CanvasDeadlineDto { Id = Guid.NewGuid(), DueAtUtc = now, RemindersMinutes = [0] };
    var old = new EvaluatedDayDto { Deadlines = [new() { Id = Guid.NewGuid(), DueAtUtc = now, RemindersMinutes = [0] }] };
    var empty = new Dictionary<Guid, List<int>>();
    var due = ReminderSchedulePlanner.ComputeDueReminders(now, TimeSpan.FromMinutes(2), [old],
        empty, empty, empty, empty, new HashSet<string>(), canvasDeadlines: [fresh]);
    Assert(due.Single().EntityId == fresh.Id && old.Deadlines.Count == 1, "Use current Canvas tasks without mutating cached days");
    return Task.CompletedTask;
}

static Task TestWidgetEdges()
{
    Assert(Win32WidgetStyleHelper.FitToWorkArea(-1320, 150, 348, 450, -1920, 40, 1920, 1040) == (-1320, 150),
        "A window on the left monitor must not jump to the primary display");
    Assert(Win32WidgetStyleHelper.FitToWorkArea(4100, 980, 348, 450, 0, 0, 1920, 1040) == (1572, 590),
        "A disconnected monitor must not strand the widget");
    var now = new DateTimeOffset(2026, 9, 9, 23, 59, 59, TimeSpan.Zero);
    var day = new EvaluatedDayDto
    {
        Date = DateOnly.FromDateTime(now.DateTime),
        TimelineItems = [
            new() { Kind = TimelineItemKind.Course, StartTime = new(23, 0), EndsAtMidnight = true },
            new() { Kind = TimelineItemKind.Exam, StartTime = new(23, 0), EndsAtMidnight = true }
        ]
    };
    var snap = WidgetSnapshotBuilder.Build(now, [day]);
    Assert(snap.PrimaryCompactClass is { IsOngoing: true, MinutesRemainingOrUntilStart: 1 } &&
        snap.PrimaryCompactUrgent is { IsExam: true }, "Midnight slices remain visible to the last second");
    Assert(snap.HasSameContent(WidgetSnapshotBuilder.Build(now, [day])), "Equivalent snapshots must not rebuild the UI");
    Assert(!snap.HasSameContent(WidgetSnapshotBuilder.Build(now.AddSeconds(1), [day])), "Date rollover invalidates a snapshot");
    return Task.CompletedTask;
}

static Task TestZoom()
{
    var scroll = TimelineLayoutCalculator.ZoomOffset(400, 80, 60, 90);
    Assert(scroll == 640 && TimelineLayoutCalculator.ZoomOffset(scroll, 80, 90, 60) == 400, "Zoom anchor drift");
    Assert(TimelineLayoutCalculator.ZoomOffset(0, 100, 120, 60) == 0, "Negative scroll target");
    Assert(TimelineLayoutCalculator.ClampZoom(double.NaN) == TimelineLayoutCalculator.DefaultPixelsPerHour, "Nonfinite zoom");
    Assert(TimelineLayoutCalculator.CardLayout(43, false).Compact && !TimelineLayoutCalculator.CardLayout(44, false).Compact,
        "Compact threshold");
    Assert(TimelineLayoutCalculator.CardLayout(60, true).DetailLines == 1 &&
        TimelineLayoutCalculator.CardLayout(60, false).DetailLines == 2, "Badge must reserve space");
    return Task.CompletedTask;
}

static Task TestBulkRefresh()
{
    var rows = new RefreshableCollection<int>();
    var updates = 0;
    rows.CollectionChanged += (_, e) =>
    {
        Assert(e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset, "Unexpected intermediate change");
        updates++;
    };
    rows.ReplaceAll(Enumerable.Range(0, 10000));
    Assert(updates == 1 && rows.Count == 10000, "Large dataset must publish once");
    rows.ReplaceAll(rows.Where(i => i < 10));
    Assert(updates == 2 && rows.Count == 10 && rows[9] == 9, "Deferred input must survive a reset");
    return Task.CompletedTask;
}

static Task TestViewModels()
{
    var category = new SettingsCategoryVm { Index = 0, Glyph = "", LabelKey = "Settings.General", Label = "General" };
    var labels = new List<string>();
    category.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(category.Label)) labels.Add(category.Label); };
    category.Label = "常规";
    Assert(labels.SequenceEqual(["常规"]), "Settings label did not change in place");

    var canvas = new CanvasDdlViewModel();
    var states = new List<bool>();
    canvas.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(canvas.IsEmpty)) states.Add(canvas.IsEmpty); };
    canvas.IsLoading = true;
    canvas.IsLoading = false;
    Assert(states.SequenceEqual([false, true]), "An empty initial load should show the import button");
    var nowUtc = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);
    var sampleDeadlines = new List<CanvasDeadlineDto>
    {
        new() { Title = "Due Later", DueAtUtc = nowUtc.AddDays(2), IsCompleted = false },
        new() { Title = "Due Soon", DueAtUtc = nowUtc.AddHours(3), IsCompleted = false },
        new() { Title = "Missed Old", DueAtUtc = nowUtc.AddDays(-1), IsCompleted = false },
        new() { Title = "Done One", DueAtUtc = nowUtc.AddDays(-2), IsCompleted = true, CompletedAt = nowUtc.AddHours(-1) }
    };
    var (dueC, missedC, doneC, dueList) = CanvasDeadlineFilter.FilterAndSort(sampleDeadlines, CanvasDeadlineBucket.Due, nowUtc);
    Assert(dueC == 2 && missedC == 1 && doneC == 1, "Canvas buckets must partition all deadlines");
    Assert(dueList.Select(d => d.Title).SequenceEqual(["Due Soon", "Due Later"]), "Due bucket must sort ascending by due date");
    var (_, _, _, missedList) = CanvasDeadlineFilter.FilterAndSort(sampleDeadlines, CanvasDeadlineBucket.Missed, nowUtc);
    Assert(missedList.Single().Title == "Missed Old", "Missed bucket must include overdue incomplete items");
    var (_, _, _, doneList) = CanvasDeadlineFilter.FilterAndSort(sampleDeadlines, CanvasDeadlineBucket.Done, nowUtc);
    Assert(doneList.Single().Title == "Done One", "Done bucket must include completed items");
    var itemVm = new CanvasDeadlineItemVm
    {
        Model = new(), Title = "Long Task", Subtitle = "Long description", IsCompleted = false,
        ExpandLabel = "Expand", CollapseLabel = "Collapse",
        ToggleAutomationName = "done", EditAutomationName = "edit",
        ReminderAutomationName = "remind", DeleteAutomationName = "delete"
    };
    Assert(itemVm.MaxSubtitleLines == 2 && !itemVm.ShowExpandButton, "Collapsed non-overflowing item must hide expand button");
    itemVm.HasOverflow = true;
    Assert(itemVm.ShowExpandButton && itemVm.ExpandButtonText == "Expand", "Overflowing item must show Expand");
    itemVm.IsExpanded = true;
    Assert(itemVm.MaxSubtitleLines == 0 && itemVm.ExpandButtonText == "Collapse", "Expanded item must remove line limit and show Collapse");
    canvas.Items.Add(new CanvasDeadlineItemVm
    {
        Model = new(), Title = "Task", Subtitle = "", IsCompleted = false,
        ToggleAutomationName = "done", EditAutomationName = "edit",
        ReminderAutomationName = "remind", DeleteAutomationName = "delete"
    });
    Assert(!canvas.IsEmpty, "A populated list should hide the empty state");
    canvas.Items.Clear();
    Assert(canvas.IsEmpty && states[^1], "Filtering out the last deadline should restore the empty state");
    return Task.CompletedTask;
}

static Task TestCalendarLoading()
{
    var vm = new CalendarViewModel();
    var today = new DateOnly(2026, 12, 31);
    var day = (CalendarViewMode.Day, today, today);
    var next = (CalendarViewMode.Day, today.AddDays(1), today.AddDays(1));
    vm.BeginLoad(day);
    Assert(vm.ShowLoadingMessage && !vm.HasContent && vm.IsTimeline && !vm.CanZoom,
        "Reserve zoom space on the timeline, but keep it disabled until the initial result");
    vm.ShowPeriod(day);
    vm.BeginLoad(day);
    Assert(vm.IsLoading && vm.HasContent && vm.CanZoom && !vm.ShowLoadingMessage,
        "Background refresh should not collapse the loaded view");
    vm.BeginLoad(next);
    Assert(!vm.HasContent && vm.IsTimeline && !vm.CanZoom, "Changing days hides old cards without collapsing zoom");
    vm.FailLoad();
    Assert(vm.HasError && !vm.IsLoading && !vm.HasContent, "A failed load should leave retry available");
    vm.BeginLoad(next);
    Assert(vm.ShowLoadingMessage && !vm.HasError, "Retry should clear the error");
    vm.ShowPeriod(next);
    var month = (CalendarViewMode.Month, today, today.AddDays(41));
    vm.BeginLoad(month);
    vm.ShowPeriod(month);
    Assert(vm.HasContent && !vm.IsTimeline && !vm.CanZoom && !vm.IsLoading, "Zoom is only available on a loaded timeline");
    return Task.CompletedTask;
}

static Task TestAgendaFilter()
{
    var date = new DateOnly(2026, 12, 31);
    var day = new EvaluatedDayDto
    {
        Date = date,
        Banners = [new() { Label = "学院开放日" }],
        AllDayItems = [new() { Kind = TimelineItemKind.Activity, Title = "迎新", Location = "Hall" }],
        TimelineItems =
        [
            new() { Kind = TimelineItemKind.Course, Title = "Algorithms", CourseCode = "COMP 201", Location = "LT 3", Subtitle = "Tutorial" },
            new() { Kind = TimelineItemKind.Exam, Title = "期末考", Location = "Hall" }
        ],
        Deadlines = [new() { Title = "Lab 1", CourseTag = "COMP 201", IsCompleted = true }]
    };
    var days = new[] { new EvaluatedDayDto { Date = date.AddDays(-1) }, day };
    var query = new AgendaFilter("  comp  201\tlt   tutorial ");
    Assert(query.Apply(days).Single().TimelineItems.Single() == day.TimelineItems[0], "Cross-field query lost the edit target");
    Assert((query with { Courses = false }).Apply(days).Count == 0, "Disabled courses should not leak into results");
    Assert(new AgendaFilter("hall").Apply(days).Sum(AgendaFilter.Count) == 2, "Location matches all-day and timed events");
    Assert(new AgendaFilter("开放").Apply(days).Single().Banners.Single() == day.Banners.Single(), "Calendar banner missing");
    Assert(new AgendaFilter("开放", Banners: false).Apply(days).Count == 0, "Hidden banner reappeared");
    Assert(new AgendaFilter("2026-12-31 lab comp").Apply(days).Single().Deadlines.Single() == day.Deadlines[0],
        "Date and course tag should match a completed task");
    Assert(new AgendaFilter("lab", Deadlines: false).Apply(days).Count == 0, "Disabled task reappeared");
    Assert(!new AgendaFilter("  ").IsFiltered && new AgendaFilter().Apply(days).Sum(AgendaFilter.Count) == 5 &&
        days[0].TimelineItems.Count == 0 && day.TimelineItems.Count == 2, "Filtering mutated the source or included empty days");
    return Task.CompletedTask;
}

static Task TestAgendaOrder()
{
    var date = new DateOnly(2026, 12, 31);
    var zone = TimeZoneInfo.CreateCustomTimeZone("Campus", TimeSpan.FromHours(8), "Campus", "Campus");
    var day = new EvaluatedDayDto
    {
        Date = date,
        TimelineItems = [new() { Title = "Late", StartTime = new(16, 35) }, new() { Title = "Early", StartTime = new(9, 0) }],
        Deadlines =
        [
            new() { Title = "Tomorrow", DisplayDate = date, DueAtUtc = new(2026, 12, 31, 16, 45, 0, TimeSpan.Zero) },
            new() { Title = "Lab", DueAtUtc = new(2026, 12, 31, 5, 0, 0, TimeSpan.Zero) },
            new() { Title = "All day", IsAllDay = true, DueLocalDate = date }
        ]
    };
    var rows = AgendaFilter.InTimeOrder(day, zone).ToList();
    Assert(rows.Select(row => row.Item?.Title ?? row.Deadline?.Title)
        .SequenceEqual(["All day", "Early", "Lab", "Late", "Tomorrow"]), "Times must use the selected Canvas zone");
    Assert(rows[^1].Deadline == day.Deadlines[0] && day.TimelineItems[0].Title == "Late",
        "UI sorting must preserve original order and target objects");
    return Task.CompletedTask;
}

static Task TestAgendaSummary()
{
    var date = new DateOnly(2026, 12, 31);
    var now = date.ToDateTime(new(11, 0));
    ExamDto[] exams =
    [
        new() { ExamDate = date, Title = "Ended", EndTime = new(11, 0) },
        new() { ExamDate = date, Title = "Ongoing", EndTime = new(11, 30) },
        new() { ExamDate = date, Title = "Overnight", StartTime = new(23, 30), EndTime = new(0, 30) },
        new() { ExamDate = date.AddDays(1), Title = "Tomorrow" },
        new() { ExamDate = date.AddDays(2), Title = "Beyond range" }
    ];
    EvaluatedDayDto[] days = [new() { Date = date }, new() { Date = date.AddDays(1) }];
    Assert(AgendaSummary.UpcomingExams(exams, days, now).Select(e => e.Title).SequenceEqual(["Ongoing", "Overnight", "Tomorrow"]),
        "Include ongoing and overnight exams through the end of this period");
    Assert(AgendaSummary.UpcomingExams(exams, [days[1]], now).Single().Title == "Tomorrow" &&
        !AgendaSummary.UpcomingExams(exams, [], now).Any(), "Do not show exams before the page or during an empty range");
    return Task.CompletedTask;
}

static Task TestCanvasTime()
{
    Assert(CanvasTimezoneOptions.ResolveIanaId("Invalid/Zone") == CanvasTimezoneOptions.ResolveIanaId(null),
        "A bad saved time zone must not break calendar queries");
    var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
    var date = new DateOnly(2026, 12, 31);
    var item = new CanvasDeadlineDto
    {
        DueLocalDate = date, DueAtUtc = new(2026, 12, 31, 15, 45, 37, TimeSpan.Zero), Rev = 12
    };
    Assert(CanvasDeadlineTime.DueDate(item, tokyo) == date.AddDays(1), "Timed due date must move into January");
    Assert(CanvasDeadlineTime.TryBuildUpdate(item, tokyo, date.AddDays(1), new(0, 45), false, date, out var displayOnly)
        && displayOnly.Due is null && displayOnly.ExpectedRev == 12 && displayOnly.DisplayDate == date,
        "Changing display date alone must not round off seconds or set an override");
    Assert(CanvasDeadlineTime.TryBuildUpdate(item, tokyo, date.AddDays(1), new(0, 50), false, null, out var edit)
        && edit.Due?.DueAtUtc == new DateTimeOffset(2026, 12, 31, 15, 50, 0, TimeSpan.Zero) && edit.DisplayDate is null,
        "A deliberate edit must convert local time to UTC");
    item.IsAllDay = true;
    Assert(CanvasDeadlineTime.DueDate(item, tokyo) == date &&
        CanvasDeadlineTime.TryBuildUpdate(item, tokyo, date, default, true, null, out var allDay) && allDay.Due is null,
        "A date-only entry must retain its calendar date and original instant");
    var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    Assert(!CanvasDeadlineTime.TryBuildUpdate(item, ny, new(2026, 3, 8), new(2, 30), false, null, out _),
        "Spring-forward gap must be rejected instead of silently shifting the deadline");
    item.IsAllDay = false;
    item.DueAtUtc = new(2026, 11, 1, 6, 30, 0, TimeSpan.Zero);
    Assert(CanvasDeadlineTime.TryBuildUpdate(item, ny, new(2026, 11, 1), new(1, 30), false, null, out var fall)
        && fall.Due is null, "Opening the second occurrence of a repeated hour must not change it");
    return Task.CompletedTask;
}

static Task TestCanvasList()
{
    var lang = new LocalizationService();
    var canvas = new CanvasDdlViewModel();
    var item = new CanvasDeadlineDto
    {
        Title = "Final", Description = "Part 1", CourseTag = "Math",
        DueAtUtc = new(2026, 12, 31, 15, 42, 0, TimeSpan.Zero),
        DueLocalDate = new(2026, 12, 31), DisplayDate = new(2026, 12, 30)
    };
    var now = item.DueAtUtc.AddDays(-1);
    foreach (var language in new[] { LanguageMode.ZhCn, LanguageMode.EnUs })
    {
        lang.SetLanguage(language);
        canvas.Refresh([item], CanvasDeadlineBucket.Due, null, now, "Asia/Tokyo", lang);
        var row = canvas.Items.Single();
        Assert(row.DueText.Contains(lang.FormatDate(new(2027, 1, 1))) && row.DueText.Contains("00:42")
            && row.DueText.Contains(lang.FormatDate(item.DisplayDate.Value)) && row.DueText.Contains("Math")
            && row.Subtitle == item.Description && canvas.TimeZoneLabel.Contains("Asia/Tokyo"),
            "Local date, time, pinned date and course should remain visible when the description is collapsed");
        canvas.ToggleDescription(row);
        canvas.Refresh([item], CanvasDeadlineBucket.Due, "unknown", now, "Asia/Tokyo", lang);
        Assert(canvas.IsEmpty && canvas.CanClearSearch && !canvas.ShowImportAction &&
               canvas.EmptyMessage == lang.Format("Canvas.NoMatch", canvas.DueLabel), "Empty search should offer to clear the query");
        canvas.Refresh([item], CanvasDeadlineBucket.Due, "math", now, "Asia/Tokyo", lang);
        Assert(canvas.Items.Single().IsExpanded && canvas.Items.Single().ExpandButtonText == lang.Get("Canvas.Collapse"),
            "Filtering must retain expanded rows and translated labels");
        canvas.Refresh([], CanvasDeadlineBucket.Due, null, now, "Asia/Tokyo", lang);
        Assert(canvas.IsEmpty && canvas.ShowImportAction && !canvas.CanClearSearch, "An empty inbox should offer import");
    }
    return Task.CompletedTask;
}

static Task TestCanvasSearch()
{
    var now = new DateTimeOffset(2026, 12, 31, 15, 45, 0, TimeSpan.Zero);
    CanvasDeadlineDto[] items =
    [
        new() { Title = "Report", CourseTag = "COMP 101", DueAtUtc = now },
        new() { Title = "Quiz", Description = "Comp 101 中文", DueAtUtc = now.AddDays(-1) },
        new() { Title = "COMP 101", IsCompleted = true, DueAtUtc = now.AddDays(1) },
        new() { Title = "Unrelated", DueAtUtc = now.AddDays(2) }
    ];
    var result = CanvasDeadlineFilter.FilterAndSort(items, CanvasDeadlineBucket.Due, now, "  comp 101  ");
    Assert(result is { DueCount: 1, MissedCount: 1, DoneCount: 1 } && result.Filtered.Single() == items[0],
        "Search must filter the counts and match title, tag or description");
    Assert(CanvasDeadlineFilter.FilterAndSort(items, CanvasDeadlineBucket.Missed, now, "中文").Filtered.Single() == items[1],
        "Search must match non-Latin descriptions");
    var zone = TimeZoneInfo.CreateCustomTimeZone("East9", TimeSpan.FromHours(9), "East9", "East9");
    items[0].DisplayDate = new DateOnly(2026, 12, 24);
    foreach (var query in new[] { "report 101 2027-01-01", "2026-12-24　COMP report" })
        Assert(CanvasDeadlineFilter.FilterAndSort(items, CanvasDeadlineBucket.Due, now, query, zone).Filtered.Single() == items[0],
            "Cross-field search must recognize both the visible date and the due date in the selected zone");
    Assert(CanvasDeadlineFilter.FilterAndSort(items, CanvasDeadlineBucket.Due, now, "Report 2026-12-31", zone).Filtered.Count == 0,
        "A UTC date should not leak into display-zone search results");
    var sameTime = new CanvasDeadlineDto { Title = "A task", DueAtUtc = now };
    Assert(CanvasDeadlineFilter.FilterAndSort([items[0], sameTime], CanvasDeadlineBucket.Due, now).Filtered[0] == sameTime,
        "Ties sort by title so rows do not jump during refresh");
    Assert(!CanvasDeadlineFilter.HasStatusChange(items, now.AddSeconds(-1), now) &&
        CanvasDeadlineFilter.HasStatusChange(items, now, now.AddSeconds(1)) &&
        CanvasDeadlineFilter.HasStatusChange(items, now.AddSeconds(1), now) &&
        !CanvasDeadlineFilter.HasStatusChange([items[2]], now, now.AddDays(2)),
        "Only changes in overdue state should rebuild a visible list, including after clock corrections");
    return Task.CompletedTask;
}

static Task TestFormBoundaries()
{
    Assert(ScheduleFormValidator.TryParseReminders("30，0；30, 15", out var mins) && mins.SequenceEqual([30, 0, 15]), "Reminder parsing");
    Assert(ScheduleFormValidator.TryParseReminders(" ", out mins) && mins.Count == 0, "Clearing reminders must not restore defaults");
    foreach (var invalid in new[] { "60, bad", "10,-1", "；,", "2147483648" })
        Assert(!ScheduleFormValidator.TryParseReminders(invalid, out mins) && mins.Count == 0, "Invalid reminders must not be silently dropped");

    var lang = new LocalizationService();
    lang.SetLanguage(LanguageMode.ZhCn);
    var sem = new SemesterDto { StartDate = new(2026, 9, 1), EndDate = new(2026, 12, 5) };
    FormValidationResult Slot(DateOnly? start, DateOnly? end) =>
        ScheduleFormValidator.ValidateCourseSlot(sem, "COMP", "Test", new(23, 0), new(1, 0), start, end, lang);
    Assert(Slot(null, null).CanSave && Slot(sem.EndDate, null).CanSave, "Valid overnight slot or inclusive bounds rejected");
    Assert(!Slot(sem.EndDate.AddDays(1), null).CanSave && !Slot(null, sem.StartDate.AddDays(-1)).CanSave, "Inverted effective dates accepted");
    var rule = new RecurrenceRuleDto { Frequency = new MonthlyByWeekdayFrequency { Ordinal = -4 }, End = new UntilEnd { Date = sem.StartDate } };
    bool Accept(DateOnly? start) => ScheduleFormValidator.ValidateL2Item("Task", sem.Id, start, true, null, null, rule, lang, sem.StartDate).CanSave;
    Assert(Accept(null) && !Accept(sem.StartDate.AddDays(1)), "Repeat end must be inclusive and respect the explicit start");
    rule.End = new UntilEnd { Date = sem.StartDate.AddDays(-1) };
    Assert(!Accept(null), "Repeat end before inherited start should be rejected");
    rule.End = new CountEnd { Count = 0 };
    Assert(!Accept(null), "Zero repeat count accepted");
    rule.End = new NeverEnd();
    rule.Frequency = new DailyFrequency { Interval = 0 };
    Assert(!Accept(null), "Zero repeat interval accepted");
    return Task.CompletedTask;
}

static Task TestLegacyPreferences()
{
    var path = Path.GetTempFileName();
    try
    {
        File.WriteAllText(path, """
            {
              "LanguageMode": 42, "ActiveStartHour": 70, "ActiveEndHour": 1,
              "TimelinePixelsPerHour": -1, "WidgetOpacity": 9, "WidgetX": -980,
              "CanvasFeedUrl": null, "CanvasTimezone": "", "AutoCleanup": true, "RetentionDays": -5,
              "CanvasReminderOverrides": {
                "00000000-0000-0000-0000-000000000001": null,
                "00000000-0000-0000-0000-000000000002": [0,0,-8,30]
              }
            }
            """);
        var prefs = new AppPreferencesStore(path).Load();
        Assert(prefs.WidgetX == -980 && prefs.WidgetOpacity == 1 && prefs.LanguageMode == LanguageMode.FollowSystem,
            "Bad settings should not reset unrelated preferences");
        Assert(prefs.ActiveStartHour == 22 && prefs.ActiveEndHour == 24 && prefs.TimelinePixelsPerHour == 36, "Invalid timeline window");
        Assert(prefs.CanvasFeedUrl == "" && prefs.CanvasTimezone == "" &&
            !prefs.AutoCleanup && prefs.RetentionDays > 0, "Invalid cleanup and Canvas preferences");
        var lang = new LocalizationService();
        var choices = CanvasTimezoneOptions.BuildChoices(lang);
        Assert(choices.Count > 1 && choices[0].Id == "", "System default timezone must be the first choice");
        Assert(!string.IsNullOrWhiteSpace(CanvasTimezoneOptions.ResolveIanaId("")), "System default must resolve to a valid IANA ID");
        Assert(CanvasTimezoneOptions.ResolveIanaId("Asia/Tokyo") == "Asia/Tokyo", "Explicit IANA timezone must pass through");
        Assert(CanvasTimezoneOptions.ResolveTimeZoneInfo("").Id == TimeZoneInfo.Local.Id, "Empty timezone must resolve to local TimeZoneInfo");
        Assert(prefs.CanvasReminderOverrides.Values.Any(m => m.Count == 0) &&
            prefs.CanvasReminderOverrides.Values.Any(m => m.SequenceEqual([0, 30])), "Unsafe reminder override");
        return Task.CompletedTask;
    }
    finally { File.Delete(path); }
}

static async Task TestConcurrentPreferences()
{
    var temp = Directory.CreateTempSubdirectory("scheduler-save-");
    try
    {
        var store = new AppPreferencesStore(Path.Combine(temp.FullName, "settings.json"));
        var prefs = new AppPreferences();
        var saves = new List<Task>();
        for (int n = 1; n <= 25; n++)
        {
            prefs.NotificationSeconds = n;
            prefs.CanvasReminderOverrides[Guid.NewGuid()] = [n];
            saves.Add(store.SaveAsync(prefs));
        }
        prefs.NotificationSeconds = 43;
        store.Save(prefs);
        await Task.WhenAll(saves);
        var loaded = store.Load();
        Assert(loaded.NotificationSeconds == 43 && loaded.CanvasReminderOverrides.Count == 25, "An earlier write overwrote the final flush");
        try
        {
            await store.SaveAsync(new(), new CancellationToken(true));
            throw new InvalidOperationException("Cancelled preference save unexpectedly succeeded");
        }
        catch (OperationCanceledException) { }
        Assert(store.Load().NotificationSeconds == 43 && !temp.EnumerateFiles("*.tmp").Any(), "Cancelled save changed preferences or left temp files");
    }
    finally { temp.Delete(recursive: true); }
}

static async Task TestDaemonLifecycle()
{
    var temp = Directory.CreateTempSubdirectory("scheduler-lifecycle-");
    try
    {
        await using var manager = new DaemonProcessManager();
        var db = Path.Combine(temp.FullName, "test.db");
        try
        {
            await manager.StartAsync(db, enableMdns: false, cancellationToken: new CancellationToken(true));
            throw new InvalidOperationException("A cancelled startup succeeded");
        }
        catch (OperationCanceledException) { }
        Assert(!File.Exists(db) && !manager.IsRunning, "Cancelled startup should not create a database or launch a process");
        // An existing directory cannot be opened as a SQLite database.
        var directory = Directory.CreateDirectory(Path.Combine(temp.FullName, "invalid.db"));
        var rejected = false;
        try { await manager.StartAsync(directory.FullName, enableMdns: false); }
        catch (InvalidOperationException) { rejected = true; }
        Assert(rejected && !manager.IsRunning && manager.ReadyInfo is null, "Failed startup left a ready session");
        var ready = await manager.StartAsync(db, enableMdns: false);
        Assert(manager.IsRunning && !string.IsNullOrEmpty(ready.BearerToken), "Retry did not return an authenticated session");
        Assert(!temp.EnumerateFiles("daemon-ready-*.json").Any(), "Session token was written to disk");
        await manager.DisposeAsync();
        Assert(!manager.IsRunning && manager.ReadyInfo is null, "Shutdown left a stale session");
    }
    finally { temp.Delete(recursive: true); }
}

static Task TestTeachingWeekStart()
{
    Assert(ScheduleFormValidator.TryParseTeachingWeeks("1–8", "5，1, 1, 3", out var range, out var weeks)
        && range == new WeekRangeTuple(1, 8) && weeks!.SequenceEqual([1, 3, 5]), "Week filter parsing");
    Assert(ScheduleFormValidator.TryParseTeachingWeeks("", "", out range, out weeks) && range == null && weeks == null, "Blank week filters must remain null");
    Assert(!ScheduleFormValidator.TryParseTeachingWeeks("4-2", "", out _, out _), "Reject descending range");
    Assert(!ScheduleFormValidator.TryParseTeachingWeeks("", "1,0", out _, out _), "Reject week zero");
    var semester = new SemesterDto
    {
        StartDate = new(2026, 9, 1), EndDate = new(2026, 9, 6), WeekStartDay = RustWeekday.Sun
    };
    Assert(semester.WeekIndexForDate(new(2026, 9, 5)) == 1, "Saturday should end teaching week 1");
    Assert(semester.WeekIndexForDate(new(2026, 9, 6)) == 2, "Sunday should start teaching week 2");
    Assert(semester.TotalTeachingWeeks == 2, "Wrong teaching week count");
    Assert(semester.WeekIndexForDate(new(2026, 9, 7)) == null, "Outside semester should not have a week");
    return Task.CompletedTask;
}

static Task TestMonthOrder()
{
    var date = new DateOnly(2026, 12, 31);
    var day = new EvaluatedDayDto
    {
        Date = date,
        TimelineItems = [
            new() { Title = "Ghost", Kind = TimelineItemKind.Exam, IsGhost = true },
            new() { Title = "Last", StartTime = new(18, 0) },
            new() { Title = "Exam", Kind = TimelineItemKind.Exam, StartTime = new(14, 0) },
            new() { Title = "First", StartTime = new(9, 0) }
        ],
        Deadlines = [
            new() { Title = "Finished", IsCompleted = true },
            new() { Title = "Lab", DueAtUtc = new(2026, 12, 31, 13, 0, 0, TimeSpan.Zero) }
        ]
    };
    string?[] Titles(int capacity) => AgendaFilter.InTimeOrder(MonthLayout.VisibleItems(day, capacity), TimeZoneInfo.Utc)
        .Select(row => row.Item?.Title ?? row.Deadline?.Title).ToArray();
    Assert(Titles(0).Length == 0 && Titles(1).SequenceEqual(["Exam"]), "Live exam should win the first slot");
    Assert(Titles(2).SequenceEqual(["Lab", "Exam"]), "Visible pending tasks must be in time order");
    Assert(Titles(3).SequenceEqual(["First", "Lab", "Exam"]), "Priority must not disturb chronology");
    Assert(Titles(4).SequenceEqual(["First", "Lab", "Exam", "Last"]), "Ghost displaced a live item");
    day.AllDayItems.Add(new() { Title = "Open day" });
    var month = MonthLayout.VisibleItems(day, 3);
    Assert(month.AllDayItems.Single() == day.AllDayItems[0] && AgendaFilter.Count(month) == 3, "All day item missing");
    Assert(day.TimelineItems[0].IsGhost && day.Deadlines[0].IsCompleted && AgendaFilter.Count(day) == 7, "Cache mutated");
    return Task.CompletedTask;
}

static Task TestMonthPresentation()
{
    Assert(MonthLayout.WeekCount(new(2021, 2, 18)) == 4, "February with four full weeks");
    Assert(MonthLayout.WeekCount(new(2026, 12, 31)) == 5, "December needs just five rows");
    Assert(MonthLayout.WeekCount(new(2026, 8, 1)) == 6, "August must include its sixth week");
    Assert(MonthLayout.ChipCount(500, 5) == 2 && MonthLayout.ChipCount(500, 6) == 1, "Reclaim space from unused weeks");
    for (var year = 2000; year < 2400; year++)
    for (var month = 1; month <= 12; month++)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var start = RustWeekdayExtensions.StartOfWeekMonday(new(year, month, 1));
        var end = start.AddDays(7 * MonthLayout.WeekCount(last) - 1);
        Assert(end.DayOfWeek == DayOfWeek.Sunday && end >= last && end.AddDays(-7) < last, "Incorrect last week");
        var ordinal = MonthlyWeekdayOptions.FromDate(last);
        Assert(last.AddDays(-7 * (ordinal - 1)).Day <= 7 && ordinal is >= 4 and <= 5, "Invalid weekday occurrence");
    }
    var lang = new LocalizationService();
    foreach (var mode in new[] { LanguageMode.ZhCn, LanguageMode.EnUs })
    {
        lang.SetLanguage(mode);
        var labels = MonthlyWeekdayOptions.Labels(lang, RustWeekday.Fri).ToArray();
        Assert(labels.Length == 10 && labels.Distinct().Count() == 10, "Duplicate monthly choice");
        Assert(labels[MonthlyWeekdayOptions.IndexOf(-1)] == (mode == LanguageMode.ZhCn ? "最后一个星期五" : "Last Friday"),
            "Last Friday must be human readable");
        foreach (var value in Enumerable.Range(-5, 11).Where(i => i != 0))
            Assert(MonthlyWeekdayOptions.ValueAt(MonthlyWeekdayOptions.IndexOf(value)) == value, "Lost recurrence ordinal");
        Assert(MonthlyWeekdayOptions.IndexOf(0) == -1 && MonthlyWeekdayOptions.ValueAt(-1) is null, "Invalid ordinal");
    }
    return Task.CompletedTask;
}

static Task TestVisualLanes()
{
    var items = new List<EvaluatedTimelineItemDto>
    {
        new() { StartTime = new(9, 0), EndTime = new(9, 5) },
        new() { StartTime = new(9, 5), EndTime = new(9, 50) },
        new() { StartTime = new(12, 0), EndTime = new(13, 0), IsGhost = true },
        new() { StartTime = new(12, 30), EndTime = new(13, 20) },
        new() { StartTime = new(23, 12), EndTime = new(23, 29) },
        new() { StartTime = new(23, 59), EndTime = new(0, 0), EndsAtMidnight = true }
    };
    var groups = TimelineLayoutCalculator.GroupTimedDeadlines(
        [new() { DueAtUtc = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero) },
         new() { DueAtUtc = new(2026, 12, 31, 23, 59, 0, TimeSpan.Zero) }], TimeZoneInfo.Utc);
    foreach (var zoom in new[] { 36d, 43.5, 52, 64, 110, 180 })
    {
        var window = TimelineLayoutCalculator.ComputeVisibleWindow([], 0, 24, zoom);
        var (events, tasks) = TimelineLayoutCalculator.AssignDayLanes(items, groups, window);
        var rects = new List<TimelineCardRect>();
        for (int i = 0; i < items.Count; i++)
            rects.Add(TimelineLayoutCalculator.ComputeCardRect(items[i].StartTime, items[i].EndTime,
                events[i].LaneIndex, events[i].TotalLanes, 0, 114, window, minimumHeight: TimelineLayoutCalculator.MinimumEventHeight));
        for (int i = 0; i < groups.Count; i++)
            rects.Add(TimelineLayoutCalculator.ComputeCardRect(groups[i].SlotStartTime, groups[i].SlotEndTime,
                tasks[i].LaneIndex, tasks[i].TotalLanes, 0, 114, window, minimumHeight: TimelineLayoutCalculator.MinimumDeadlineHeight));
        for (int i = 0; i < rects.Count; i++)
        {
            var a = rects[i];
            Assert(a.Height >= 24 && a.Y + a.Height <= window.TotalHeight + .001, $"Card {i} at {zoom} outside timeline");
            foreach (var b in rects.Take(i))
                Assert(a.X + a.Width <= b.X || b.X + b.Width <= a.X ||
                       a.Y + a.Height <= b.Y + .001 || b.Y + b.Height <= a.Y + .001, $"Card {i} obscured at {zoom}");
        }
        Assert(tasks[0].TotalLanes == (zoom < 52 ? 3 : 2), "Zoom did not release the extra lane");
        var (onlyEvents, _) = TimelineLayoutCalculator.AssignDayLanes(items.Take(2).ToArray(), [], window);
        Assert(onlyEvents.All(i => i.TotalLanes == 2), "Short items also need visual lanes without deadlines");
        var (withGhost, _) = TimelineLayoutCalculator.AssignDayLanes(items.Skip(2).Take(2).ToArray(), [], window);
        Assert(withGhost.All(i => i.TotalLanes == 2) && withGhost[0].LaneIndex != withGhost[1].LaneIndex,
            "A cancelled instance with no assigned lane must remain accessible");
    }
    return Task.CompletedTask;
}

static Task TestTimelineEdges()
{
    var w = TimelineLayoutCalculator.ComputeVisibleWindow([], 0, 24, 60);
    var end = TimelineLayoutCalculator.SnapDragRangeTo15Minutes(1439, 1460, w);
    Assert(end == (new TimeOnly(23, 45), new TimeOnly(23, 59)), "Last quarter must stay on the same date");
    Assert(TimelineLayoutCalculator.SnapDragRangeTo15Minutes(1460, 1439, w) == end, "Drag direction changed selection");
    var click = TimelineLayoutCalculator.SnapDragRangeTo15Minutes(543, 543, w);
    Assert(click == (new TimeOnly(9, 0), new TimeOnly(10, 0)), "Single click must select one hour");
    var shortCard = TimelineLayoutCalculator.ComputeCardRect(new(8, 0), new(8, 10), 0, 1, 0, 100, w);
    var next = TimelineLayoutCalculator.ComputeCardRect(new(8, 10), new(9, 0), 0, 1, 0, 100, w);
    Assert(shortCard.Y + shortCard.Height <= next.Y, "Short card overlaps its successor");
    var crowded = TimelineLayoutCalculator.ComputeCardRect(new(8, 0), new(9, 0), 11, 12, 0, 64, w);
    Assert(crowded.X + crowded.Width <= 64, "Event crosses into the next day");
    var late = TimelineLayoutCalculator.ComputeVisibleWindow([new() { TimelineItems = [new() { StartTime = new(21, 30), EndTime = new(0, 30) }] }]);
    Assert(late.VisibleEndHour == 24, "Overnight event should reach midnight");
    return Task.CompletedTask;
}

static Task TestTimelineLayout()
{
    var days = new List<EvaluatedDayDto>
    {
        new()
        {
            Date = new DateOnly(2026, 9, 7),
            TimelineItems =
            [
                new EvaluatedTimelineItemDto { StartTime = new TimeOnly(6, 30), EndTime = new TimeOnly(7, 30), LaneIndex = 0, TotalLanes = 2 },
                new EvaluatedTimelineItemDto { StartTime = new TimeOnly(22, 15), EndTime = new TimeOnly(23, 30), LaneIndex = 1, TotalLanes = 2 }
            ]
        }
    };
    var w = TimelineLayoutCalculator.ComputeVisibleWindow(days, activeStartHour: 8, activeEndHour: 22, pixelsPerHour: 200);
    Assert(w.HasEarlyOverflow && w.VisibleStartHour == 6, "Expected early overflow to expand to 06:00");
    Assert(w.HasLateOverflow && w.VisibleEndHour == 24, "Expected late overflow to expand to 24:00");
    Assert(Math.Abs(w.PixelsPerHour - TimelineLayoutCalculator.MaxPixelsPerHour) < 0.01, "Zoom should clamp to max");

    var r0 = TimelineLayoutCalculator.ComputeCardRect(new TimeOnly(9, 0), new TimeOnly(10, 0), 0, 2, 100, 200, w);
    var r1 = TimelineLayoutCalculator.ComputeCardRect(new TimeOnly(9, 0), new TimeOnly(10, 0), 1, 2, 100, 200, w);
    Assert(r1.X > r0.X + r0.Width, "Overlap lanes must not overlap horizontally");

    var (st, et) = TimelineLayoutCalculator.SnapDragRangeTo15Minutes(w.PixelsPerHour * 2.1, w.PixelsPerHour * 3.4, w);
    Assert(st == new TimeOnly(8, 0) && et == new TimeOnly(9, 30), $"Unexpected snap range {st}–{et}");

    var weekCol = TimelineLayoutCalculator.ComputeDayColumnWidth(1000, 7, 58);
    Assert(Math.Abs(weekCol - (1000.0 - 58.0) / 7.0) < 1e-6, "Week columns should split remaining width equally");
    Assert(Math.Abs(58.0 + 7 * weekCol - 1000.0) < 1e-6, "7 equal day columns + gutter should match total width");
    Assert(Math.Abs(TimelineLayoutCalculator.ComputeDayColumnWidth(1000, 1, 58) - (1000.0 - 58.0)) < 1e-6, "Day view should occupy full usable width");

    var wide = TimelineLayoutCalculator.ComputeHorizontalScrollLayout(1100, 700);
    Assert(!wide.EnableHorizontalScroll && double.IsNaN(wide.HostWidth), "Wide viewport should stretch without horizontal scroll");
    var narrow = TimelineLayoutCalculator.ComputeHorizontalScrollLayout(520, 700);
    Assert(narrow.EnableHorizontalScroll && Math.Abs(narrow.HostWidth - 700) < 1e-6, "Narrow viewport should scroll with finite minWidth");
    var dayMode = TimelineLayoutCalculator.ComputeHorizontalScrollLayout(520, 0);
    Assert(!dayMode.EnableHorizontalScroll && double.IsNaN(dayMode.HostWidth), "Day/Agenda should not enable horizontal scroll");
    var preLayout = TimelineLayoutCalculator.ComputeHorizontalScrollLayout(0, 700);
    Assert(!preLayout.EnableHorizontalScroll && double.IsNaN(preLayout.HostWidth), "Zero viewport before layout must not enable horizontal scroll");

    foreach (var (min, gutter) in new[] { (700d, 58d), (680d, 0d) })
    {
        for (var viewport = 220; viewport < min; viewport++)
        for (var selected = 0; selected < 7; selected++)
        {
            var (host, offset) = TimelineLayoutCalculator.FitSevenDays(viewport, min, gutter, selected);
            var col = (host - gutter) / 7;
            var offsetInDays = offset / col;
            var visible = (viewport - gutter) / col;
            Assert(Math.Abs(offsetInDays - Math.Round(offsetInDays)) < 0.001 &&
                Math.Abs(visible - Math.Round(visible)) < 0.001, "Viewport splits a day");
            Assert(host >= min - .01 && offset >= 0 && offset + viewport <= host + .01,
                "Invalid scroll extent");
            Assert(offset <= selected * col + .01 && offset + viewport >= gutter + (selected + 1) * col - .01,
                "Selected day must be fully visible");
        }
    }
    Assert(TimelineLayoutCalculator.ComputeDeadlineSlot(new(16, 0)) == (new TimeOnly(16, 0), new TimeOnly(16, 30), false), "16:00 deadline slot");
    Assert(TimelineLayoutCalculator.ComputeDeadlineSlot(new(23, 30)) == (new TimeOnly(23, 30), new TimeOnly(23, 59, 59), true), "23:30 deadline slot");
    Assert(TimelineLayoutCalculator.ComputeDeadlineSlot(new(23, 59)) == (new TimeOnly(23, 30), new TimeOnly(23, 59, 59), true), "23:59 deadline slot");
    Assert(TimelineLayoutCalculator.ComputeDeadlineSlot(new(0, 0)) == (new TimeOnly(0, 0), new TimeOnly(0, 30), false), "00:00 deadline slot");

    var utcDay = new DateOnly(2026, 12, 7);
    var ddls = new List<CanvasDeadlineDto>
    {
        new() { Title = "All day", IsAllDay = true, DueAtUtc = new DateTimeOffset(2026, 12, 7, 23, 59, 0, TimeSpan.Zero) },
        new() { Title = "Z-done", IsAllDay = false, IsCompleted = true, DueAtUtc = new DateTimeOffset(2026, 12, 7, 22, 0, 0, TimeSpan.Zero) },
        new() { Title = "A-pending", IsAllDay = false, IsCompleted = false, DueAtUtc = new DateTimeOffset(2026, 12, 7, 22, 0, 0, TimeSpan.Zero) },
        new() { Title = "Earlier", IsAllDay = false, IsCompleted = false, DueAtUtc = new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero) }
    };
    var groups = TimelineLayoutCalculator.GroupTimedDeadlines(ddls, TimeZoneInfo.Utc);
    Assert(groups.Count == 2, $"Expected 2 timed deadline groups, got {groups.Count}");
    Assert(groups[0].DueTime == new TimeOnly(16, 0) && groups[0].Deadlines.Count == 1, "First group should be 16:00");
    Assert(groups[1].DueTime == new TimeOnly(22, 0) && groups[1].Deadlines.Count == 2, "Second group should be 22:00");
    Assert(groups[1].Deadlines[0].Title == "A-pending" && groups[1].Deadlines[1].Title == "Z-done", "Pending deadlines should precede completed");

    var tzPlus8 = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
    var tzGroups = TimelineLayoutCalculator.GroupTimedDeadlines(
        [new CanvasDeadlineDto { Title = "TzTask", IsAllDay = false, DueAtUtc = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero) }],
        tzPlus8);
    Assert(tzGroups.Single().DueTime == new TimeOnly(22, 0), "GroupTimedDeadlines must respect supplied TimeZoneInfo");

    var win22 = TimelineLayoutCalculator.ComputeVisibleWindow([new EvaluatedDayDto { Date = utcDay, Deadlines = ddls }], 8, 22, 64, TimeZoneInfo.Utc);
    Assert(win22.HasLateOverflow && win22.VisibleEndHour == 23, $"22:00 deadline should expand VisibleEndHour to 23, got {win22.VisibleEndHour}");

    var win2359 = TimelineLayoutCalculator.ComputeVisibleWindow(
        [new EvaluatedDayDto { Date = utcDay, Deadlines = [new CanvasDeadlineDto { Title = "Midnight", IsAllDay = false, DueAtUtc = new DateTimeOffset(2026, 12, 7, 23, 59, 0, TimeSpan.Zero) }] }],
        8, 22, 64, TimeZoneInfo.Utc);
    Assert(win2359.VisibleEndHour == 24, $"23:59 deadline should expand VisibleEndHour to 24, got {win2359.VisibleEndHour}");

    var winAllDayOnly = TimelineLayoutCalculator.ComputeVisibleWindow(
        [new EvaluatedDayDto { Date = utcDay, Deadlines = [ddls[0]] }],
        8, 22, 64, TimeZoneInfo.Utc);
    Assert(!winAllDayOnly.HasLateOverflow && winAllDayOnly.VisibleEndHour == 22, "All-day deadline should not expand hourly window");

    var dayItems = new List<EvaluatedTimelineItemDto>
    {
        new() { EntityId = Guid.NewGuid(), Kind = TimelineItemKind.Course, StartTime = new(12, 0), EndTime = new(13, 20), LaneIndex = 0, TotalLanes = 1 },
        new() { EntityId = Guid.NewGuid(), Kind = TimelineItemKind.Course, StartTime = new(15, 30), EndTime = new(16, 20), LaneIndex = 0, TotalLanes = 1 }
    };
    var (itemLanes, ddlLanes) = TimelineLayoutCalculator.AssignDayLanes(dayItems, groups, win22);
    Assert(itemLanes[0] == (0, 1), "12:00–13:20 class should stay full width");
    Assert(itemLanes[1].TotalLanes == 2 && ddlLanes[0].TotalLanes == 2 && itemLanes[1].LaneIndex != ddlLanes[0].LaneIndex, "15:30–16:20 class and 16:00 deadline should share 2 lanes");
    Assert(ddlLanes[1] == (0, 1), "22:00 deadline group should stay full width");
    return Task.CompletedTask;
}

static Task TestFormValidator()
{
    var i18n = new LocalizationService();
    i18n.SetLanguage(LanguageMode.EnUs);
    var sem = new SemesterDto { Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 5) };
    var hint = ScheduleFormValidator.FormatCourseDateFallbackPlaceholder(sem, i18n);
    Assert(hint.Contains("2026-09-01") && hint.Contains("2026-12-05"), $"Placeholder missing bounds: {hint}");

    var parityBad = ScheduleFormValidator.ValidateL2Item(
        "Lab Meeting",
        semesterId: null,
        startDate: new DateOnly(2026, 9, 1),
        isAllDay: false,
        startTime: new TimeOnly(14, 0),
        endTime: new TimeOnly(15, 0),
        recurrence: new RecurrenceRuleDto
        {
            Frequency = new SemesterWeekParityFrequency { Parity = WeekParity.Odd, Weekdays = [RustWeekday.Tue] },
            End = new NeverEnd()
        },
        i18n);
    Assert(!parityBad.CanSave && parityBad.ParityRequiresSemesterError, "SEMESTER_WEEK_PARITY without semester must block Save");

    var parityGood = ScheduleFormValidator.ValidateL2Item(
        "Lab Meeting",
        semesterId: sem.Id,
        startDate: null,
        isAllDay: false,
        startTime: new TimeOnly(14, 0),
        endTime: new TimeOnly(15, 0),
        recurrence: new RecurrenceRuleDto
        {
            Frequency = new SemesterWeekParityFrequency { Parity = WeekParity.Even, Weekdays = [RustWeekday.Thu] },
            End = new NeverEnd()
        },
        i18n);
    Assert(parityGood.CanSave && !parityGood.ParityRequiresSemesterError, "SEMESTER_WEEK_PARITY with semester should allow Save");

    var courseWarn = ScheduleFormValidator.ValidateCourseSlot(
        sem, "COMP 2011", "C++", new TimeOnly(10, 0), new TimeOnly(11, 20),
        new DateOnly(2026, 8, 20), new DateOnly(2026, 12, 5), i18n);
    Assert(courseWarn.CanSave && courseWarn.Warnings.Count == 1, "Out-of-semester date should emit non-blocking warning");
    return Task.CompletedTask;
}

static Task TestPdfPreviewCalendar()
{
    var i18n = new LocalizationService();
    i18n.SetLanguage(LanguageMode.EnUs);
    var proposals = new List<AiProposalDto>
    {
        new()
        {
            Status = ProposalStatus.Pending,
            Action = new AcademicCalendarRuleProposalAction
            {
                Holiday = new HolidayDto { Name = "National Day", StartDate = new DateOnly(2026, 10, 1), EndDate = new DateOnly(2026, 10, 2) },
                DayOverride = new CalendarDayOverrideDto { TargetDate = new DateOnly(2026, 10, 1), Label = "National Day", Kind = new HolidayCancelDayOverride() }
            }
        },
        new()
        {
            Status = ProposalStatus.Pending,
            Action = new AcademicCalendarRuleProposalAction
            {
                DayOverride = new CalendarDayOverrideDto
                {
                    TargetDate = new DateOnly(2026, 10, 10),
                    Label = "Makeup Wed",
                    Kind = new DaySubstitutionDayOverride { TargetWeekday = RustWeekday.Wed }
                }
            }
        }
    };
    var map = ScheduleFormValidator.BuildCalendarPdfPreview(2026, 10, [], proposals, i18n);
    Assert(map[new DateOnly(2026, 10, 1)].Status == PreviewDayStatus.ProposedHolidayGreen, "Oct 1 should be green");
    Assert(map[new DateOnly(2026, 10, 10)].Status == PreviewDayStatus.ProposedSubstitutionAmber, "Oct 10 should be amber");
    return Task.CompletedTask;
}

static Task TestConflictMerger()
{
    var conflict = new SyncConflictRecordDto
    {
        ConflictId = Guid.CreateVersion7(),
        EntityType = EntityKind.PersonalEvent,
        WindowsSnapshotJson = "{\"title\":\"Win Title\",\"location\":\"Rm 101\",\"notes\":\"w\"}",
        AndroidPayloadJson = "{\"title\":\"Android Title\",\"location\":\"Rm 202\",\"notes\":\"a\"}",
        DifferingFields = ["location", "notes", "title"]
    };
    var cmps = ConflictJsonMerger.GetFieldComparisons(conflict);
    Assert(cmps.Count == 3, "Expected 3 differing fields");
    var merged = ConflictJsonMerger.BuildMergedPayload(conflict, new Dictionary<string, bool>
    {
        ["title"] = false,
        ["location"] = true,
        ["notes"] = false
    });
    using var doc = JsonDocument.Parse(merged);
    Assert(doc.RootElement.GetProperty("title").GetString() == "Win Title", "Expected Windows title");
    Assert(doc.RootElement.GetProperty("location").GetString() == "Rm 202", "Expected Android location");
    return Task.CompletedTask;
}

static Task TestQrGenerator()
{
    var m = QrMatrixGenerator.Encode("{\"code\":\"123456\",\"endpoints\":[\"192.168.1.5:8443\"],\"fp\":\"abcdef\"}");
    var size = m.GetLength(0);
    Assert(size >= 21 && (size - 17) % 4 == 0, $"Invalid QR size {size}");
    foreach (var length in new[] { 12, 29, 45, 61, 90, 129, 142, 180, 211, 248 })
    {
        var matrix = QrMatrixGenerator.Encode(new string('q', length));
        var n = matrix.GetLength(0);
        const int format = 0x77c4; // Level L, mask 0.
        for (var bit = 0; bit < 15; bit++)
        {
            var value = bit < 8 ? matrix[8, n - 1 - bit] : matrix[n - 15 + bit, 8];
            Assert(value == ((format & (1 << bit)) != 0), $"Incorrect QR format at bit {bit}");
        }
        Assert(matrix[n - 8, 8], "Permanent dark module missing");
        if (n >= 45)
        {
            int middle = (n - 1) / 2;
            for (int y = -2; y <= 2; y++)
                for (int x = -2; x <= 2; x++)
                {
                    var dark = Math.Max(Math.Abs(x), Math.Abs(y)) != 1;
                    Assert(matrix[6 + y, middle + x] == dark && matrix[middle + y, 6 + x] == dark,
                        "Alignment pattern was skipped on a timing line");
                }
        }
    }
    // Top-left finder corners must be dark.
    Assert(m[0, 0] && m[0, 6] && m[6, 0] && m[6, 6] && m[3, 3], "Top-left finder pattern invalid");
    return Task.CompletedTask;
}

static Task TestWindowsPreferences()
{
    var lang = new LocalizationService();
    lang.SetLanguage(LanguageMode.EnUs);
    Assert(string.Concat(Enum.GetValues<RustWeekday>().Select(lang.WeekdayLetter)) == "MoTuWeThFrSaSu", "English weekday letters");
    Assert(string.Concat(Enum.GetValues<RustWeekday>().Select(lang.WeekdayShort)) == "MoTuWeThFrSaSu", "English weekday shorts");
    lang.SetLanguage(LanguageMode.ZhCn);
    Assert(string.Concat(Enum.GetValues<RustWeekday>().Select(lang.WeekdayLetter)) == "一二三四五六日", "Chinese weekday letters");
    Assert(string.Concat(Enum.GetValues<RustWeekday>().Select(lang.WeekdayShort)) == "一二三四五六日", "Chinese weekday shorts");
    var settings = new AppPreferences();
    Assert(settings.SisPortalUrl == "https://sisp.hkust-gz.edu.cn/gzsisp/signon.html", "Unexpected default SIS portal URL");
    Assert(settings.NotificationSeconds == 5 && !settings.AutoCleanup && settings.AutoMailMinutes == 0 && settings.AutoCanvasMinutes == 0, "Unexpected defaults");
    Assert(settings.MailRetentionDays == 30, "Unexpected mail retention default");
    settings.MailRetentionDays = -1;
    Assert(settings.MailRetentionDays == 1, "Mail day minimum");
    settings.MailRetentionDays = 40000;
    Assert(settings.MailRetentionDays == 3650, "Mail day maximum");
    settings.MailRetentionDays = 83;
    settings.NotificationSeconds = -5;
    Assert(settings.NotificationSeconds == 1, "Notification lower bound");
    settings.NotificationSeconds = 80;
    settings.AccentHex = "#00AB70";
    var id = Guid.CreateVersion7();
    settings.CanvasReminderOverrides[id] = [30];
    var saved = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(settings))!;
    Assert(saved.MailRetentionDays == 83 && saved.NotificationSeconds == 60 && saved.AccentHex == settings.AccentHex && saved.CanvasReminderOverrides[id].Single() == 30, "Preference round trip");
    var now = new DateTimeOffset(2026, 9, 7, 8, 30, 0, TimeSpan.Zero);
    var day = new EvaluatedDayDto { Date = new DateOnly(2026, 9, 7),
        AllDayItems = [new() { Kind = TimelineItemKind.Activity, EntityId = id, Title = "Trip" }],
        TimelineItems = [new() { Kind = TimelineItemKind.Course, EntityId = id, IsContinuation = true, StartTime = new(9, 0) }],
        Deadlines = [new() { Id = id, DueAtUtc = now.AddMinutes(30) }] };
    var offsets = new Dictionary<Guid, List<int>> { [id] = [30] };
    var due = ReminderSchedulePlanner.ComputeDueReminders(now, TimeSpan.FromMinutes(2), [day], offsets, offsets, offsets, offsets,
        new HashSet<string>(), saved.CanvasReminderOverrides);
    Assert(due.Count == 2 && due.All(x => x.Kind != TimelineItemKind.Course), "All-day, continuation and DDL reminder");
    saved.CanvasReminderOverrides[id] = [];
    Assert(ReminderSchedulePlanner.ComputeDueReminders(now, TimeSpan.FromMinutes(2), [day], offsets, offsets, offsets, offsets,
        new HashSet<string>(), saved.CanvasReminderOverrides).Count == 1, "Disabled task reminder");
    var far = DateOnly.FromDateTime(now.AddDays(30).LocalDateTime);
    var ranges = ReminderSchedulePlanner.QueryRanges(now, [30 * 1440]);
    Assert(ranges.Count == 2 && ranges.Any(x => x.Start <= far && x.End >= far), "Long reminders must include future dates");
    Assert(ScheduleFormValidator.ValidateL2Item("Night", null, day.Date, false, new(23, 0), new(1, 0), null, lang).CanSave, "Cross-midnight validation");
    Assert(!ScheduleFormValidator.ValidateL2Item("Empty", null, day.Date, false, new(1, 0), new(1, 0), null, lang).CanSave, "Equal times");
    return Task.CompletedTask;
}

static Task TestLocalizedReminders()
{
    var language = new LocalizationService();
    language.SetLanguage(LanguageMode.ZhCn);
    var now = new DateTimeOffset(2026, 9, 7, 16, 0, 0, TimeSpan.Zero);
    var zone = TimeZoneInfo.CreateCustomTimeZone("Test UTC+8", TimeSpan.FromHours(8), "Local", "Local");
    var day = new EvaluatedDayDto
    {
        Date = new(2026, 9, 8),
        Deadlines = [new() { Title = "Lab", DueAtUtc = now, RemindersMinutes = [int.MaxValue, -1, 0, 0] }]
    };
    var empty = new Dictionary<Guid, List<int>>();
    var reminder = ReminderSchedulePlanner.ComputeDueReminders(now, TimeSpan.FromMinutes(2), [day],
        empty, empty, empty, empty, new HashSet<string>(), timeZone: zone, localization: language).Single();
    Assert(reminder.Title.Contains("截止") && reminder.Body.Contains("现在") && reminder.Body.Contains("00:00"),
        "A valid zero-offset reminder should still fire in the selected language and time zone");
    Assert(reminder.TriggerAtLocal.Offset == zone.BaseUtcOffset && reminder.TriggerAtLocal == now, "Wrong trigger instant");
    return Task.CompletedTask;
}

static Task TestReminderPlanner()
{
    var now = new DateTimeOffset(2026, 9, 7, 9, 45, 0, TimeSpan.FromHours(8));
    var courseId = Guid.CreateVersion7();
    var examId = Guid.CreateVersion7();
    var ddlId = Guid.CreateVersion7();

    var days = new List<EvaluatedDayDto>
    {
        new()
        {
            Date = new DateOnly(2026, 9, 7),
            TimelineItems =
            [
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Course, EntityId = courseId, Title = "COMP 2011", StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 20), Location = "Rm 2464" }
            ],
            Deadlines =
            [
                new CanvasDeadlineDto { Id = ddlId, Title = "Lab 1", DueAtUtc = new DateTimeOffset(2026, 9, 7, 11, 45, 0, TimeSpan.FromHours(8)).ToUniversalTime(), IsCompleted = false, RemindersMinutes = [120] }
            ]
        },
        new()
        {
            Date = new DateOnly(2026, 9, 14),
            TimelineItems =
            [
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Exam, EntityId = examId, Title = "Midterm", StartTime = new TimeOnly(9, 45), EndTime = new TimeOnly(11, 45) }
            ]
        }
    };

    var fired = new HashSet<string>();
    var due = ReminderSchedulePlanner.ComputeDueReminders(
        now, TimeSpan.FromMinutes(2), days,
        new Dictionary<Guid, List<int>> { [courseId] = [15] },
        new Dictionary<Guid, List<int>> { [examId] = [10080, 1440, 120] },
        new Dictionary<Guid, List<int>>(),
        new Dictionary<Guid, List<int>>(),
        fired);
    Assert(due.Count == 3, $"Expected 3 due reminders (course 15m, exam 7d, ddl 2h), got {due.Count}");
    foreach (var d in due) fired.Add(d.Key);

    var due2 = ReminderSchedulePlanner.ComputeDueReminders(
        now, TimeSpan.FromMinutes(2), days,
        new Dictionary<Guid, List<int>> { [courseId] = [15] },
        new Dictionary<Guid, List<int>> { [examId] = [10080, 1440, 120] },
        new Dictionary<Guid, List<int>>(),
        new Dictionary<Guid, List<int>>(),
        fired);
    Assert(due2.Count == 0, "Duplicate reminder suppression failed");

    var later = now.AddHours(2);
    var newSlot = new EvaluatedTimelineItemDto
    {
        Kind = TimelineItemKind.Course, EntityId = courseId, SlotId = Guid.CreateVersion7(),
        StartTime = TimeOnly.FromDateTime(later.AddMinutes(15).DateTime)
    };
    var sameDay = new EvaluatedDayDto { Date = DateOnly.FromDateTime(later.DateTime), TimelineItems = [newSlot] };
    var laterDue = ReminderSchedulePlanner.ComputeDueReminders(later, TimeSpan.FromMinutes(2), [sameDay],
        new Dictionary<Guid, List<int>> { [courseId] = [15] }, new Dictionary<Guid, List<int>>(),
        new Dictionary<Guid, List<int>>(), new Dictionary<Guid, List<int>>(), fired);
    Assert(laterDue.Count == 1, "Second slot for the same course should still notify");
    return Task.CompletedTask;
}

static async Task TestMailBatch()
{
    static InboxMessageDto Mail() => new() { MessageId = Guid.NewGuid(), HasSource = true };
    var sent = Mail();
    sent.TraceId = Guid.NewGuid();
    var failed = Mail();
    failed.Attempted = true;
    var active = Mail();
    active.Sending = true;
    var missing = Mail();
    missing.HasSource = false;
    var eligible = new[] { Mail(), Mail(), Mail(), Mail() };
    List<InboxMessageDto> inbox = [sent, failed, active, missing, .. eligible, eligible[1]];
    var batch = new MailBatch(inbox);
    inbox.Add(Mail());
    Assert(batch.Count == 4, "Previously attempted, busy, unavailable or duplicate mail selected");
    var calls = new List<Guid>();
    var outcomes = new List<bool>();
    await batch.RunAsync(id =>
    {
        calls.Add(id);
        if (id == eligible[0].MessageId) throw new DaemonApiException(409, "Stale");
        if (id == eligible[1].MessageId) throw new DaemonApiException(400, "Bad document");
        batch.Stop();
        return Task.CompletedTask;
    }, (_, _) => { }, (_, success) => outcomes.Add(success));
    Assert(calls.SequenceEqual(eligible.Take(3).Select(row => row.MessageId)), "Wrong batch order or repeated mail");
    Assert(outcomes.SequenceEqual([false, true]) && batch.Succeeded == 1 && batch.Failed == 1 &&
        batch.Skipped == 1 && batch.Remaining == 1, "Wrong stop boundary or batch counts");
    var blocked = new MailBatch(eligible);
    await blocked.RunAsync(_ => throw new DaemonApiException(429, "Rate limited"), (_, _) => { }, (_, _) => { });
    Assert(blocked.StopRequested && blocked.Failed == 1 && blocked.Remaining == 3, "Rate limit did not pause batch");
    var vm = new AiInboxViewModel { HasUnsent = true };
    Assert(vm.CanSendAll, "Empty action state");
    vm.IsBatchRunning = true;
    Assert(!vm.CanSendAll && vm.IsLoading, "Concurrent batch enabled");
    var row = new EmailGroupRowVm
    {
        GroupKey = Guid.NewGuid(), Subject = "", Sender = "", Summary = "", CreatedAt = default, TraceId = null,
        Proposals = [], HasSource = true, HasAudit = false, Busy = false, BatchLocked = false,
        FirstSendText = "Send", RetryText = "Retry", ExcludeText = "Exclude"
    };
    Assert(row.SendGlyph == "\uE724" && row.SendText == "Send", "Missing initial send action");
    row.Attempted = true;
    Assert(row.SendGlyph == "\uE72C" && row.SendText == "Retry", "Failed message lacks explicit retry");
}

static Task TestMailBadges()
{
    var trace = Guid.NewGuid();
    var other = Guid.NewGuid();
    var groups = AiInboxViewModel.PendingByTrace([
        new() { TraceId = trace, SourceType = AiSourceKind.Email },
        new() { TraceId = trace, SourceType = AiSourceKind.Email },
        new() { TraceId = trace, SourceType = AiSourceKind.AcademicCalendarPdf },
        new() { TraceId = trace, Status = ProposalStatus.Approved },
        new() { TraceId = other, Status = ProposalStatus.Rejected },
        new() { TraceId = other, Status = ProposalStatus.EditedAndApproved },
        new() { TraceId = other, SourceType = AiSourceKind.Email },
        new() { TraceId = null }
    ]);
    EmailGroupRowVm Row(Guid? key, string subject = "Duplicate") => new()
    {
        GroupKey = Guid.NewGuid(), Subject = subject, Sender = "Sender", Summary = "Not part of headers", CreatedAt = default,
        TraceId = key, Proposals = groups[key].ToList(), HasSource = true, HasAudit = false, Busy = false,
        BatchLocked = false, FirstSendText = "Send", RetryText = "Retry", ExcludeText = "Exclude"
    };
    var vm = new AiInboxViewModel();
    vm.EmailGroups.ReplaceAll([Row(null), Row(trace, "Exam"), Row(Guid.NewGuid()), Row(other, "exam 改期")]);
    var order = vm.EmailGroups.Select(x => x.GroupKey).ToList();
    Assert(vm.FindHeaders("sender  EXAM", 1) == (2, 3, 3) && vm.FindHeaders("exam", 3) == (2, 1, 1),
        "Inbox find must wrap in both directions for subject and sender terms");
    Assert(vm.FindHeaders("改期", -1) == (1, 3, 3) && vm.FindHeaders("headers", 0) == (0, -1, -1)
        && vm.FindHeaders(" ", 0) == (0, -1, -1), "Inbox search is limited to non-empty header matches");
    Assert(order.SequenceEqual(vm.EmailGroups.Select(x => x.GroupKey)), "Finding must not narrow or reorder the queue");
    Assert(vm.EmailGroups.Select(r => r.PendingCount).SequenceEqual([0, 2, 0, 1]), "Wrong email badge counts");
    Assert(vm.NextPendingIndex(-1) == 1 && vm.NextPendingIndex(1) == 3 && vm.NextPendingIndex(3) == 1,
        "Jump must skip non-pending rows and wrap");
    vm.EmailGroups.ReplaceAll([Row(other)]);
    Assert(vm.NextPendingIndex(0) == 0, "Single pending email must remain reachable");
    vm.EmailGroups.ReplaceAll([Row(null)]);
    Assert(vm.NextPendingIndex(0) == -1, "Jump must disappear after the last review");
    return Task.CompletedTask;
}

static Task TestScheduleAdjustments()
{
    var date = new DateOnly(2026, 9, 21);
    var course = new CourseDto { Code = "CS", Title = "Systems", Slots = [new()] };
    var owner = new ActivityDto { Title = "Training", Recurrence = new() };
    var rows = ScheduleAdjustment.Build(new LocalizationService(),
        [new() { Name = "Break", StartDate = date, EndDate = date.AddDays(2) }],
        [new() { TargetDate = date, Kind = new DaySubstitutionDayOverride() }],
        [new() { SlotId = course.Slots[0].Id, OriginalDate = date, Kind = new RescheduleInstanceOverride { NewDate = date.AddDays(3) } }],
        [
            new() { OwnerKind = RecurrenceOwnerKind.Activity, OwnerId = owner.Id, OccurrenceDate = date },
            new() { OwnerKind = RecurrenceOwnerKind.PersonalEvent, OwnerId = owner.Id, OccurrenceDate = date },
            new() { OwnerKind = RecurrenceOwnerKind.Activity, OwnerId = owner.Id, OccurrenceDate = date.AddDays(1),
                Action = new ModifyExceptionAction { OverrideDate = date.AddDays(4) } }
        ], [course], [owner], []).ToList();
    Assert(rows.Count == 5 && rows.Count(r => r.AppliesTo(date)) == 4,
        "Missing hidden changes or incorrect owner match");
    Assert(rows.Single(r => r.AppliesTo(date.AddDays(2))).Kind == EntityKind.Holiday, "Range vs move endpoints");
    Assert(rows.Single(r => r.AppliesTo(date.AddDays(3))).Title.Contains("Systems"), "Moved class lost");
    Assert(rows.Single(r => r.AppliesTo(date.AddDays(4))).Title == owner.Title, "Moved occurrence lost");
    return Task.CompletedTask;
}

static Task TestInboxProgress()
{
    var vm = new AiInboxViewModel();
    var changes = new List<string?>();
    vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
    vm.IsSyncing = true;
    vm.IsRefreshing = true;
    vm.IsRefreshing = false;
    Assert(vm.IsLoading && !vm.CanSync, "Page reload hid the ongoing IMAP sync");
    vm.IsRefreshing = true;
    vm.IsSyncing = false;
    Assert(vm.IsLoading && vm.CanSync, "Sync completion hid the pending refresh");
    vm.IsRefreshing = false;
    Assert(!vm.IsLoading && changes.Contains(nameof(vm.IsLoading)) && changes.Contains(nameof(vm.CanSync)),
        "Missing progress or button binding notifications");
    return Task.CompletedTask;
}

static async Task TestMailRules()
{
    var temp = Directory.CreateTempSubdirectory("scheduler-mail-");
    try
    {
        await using var daemon = new DaemonProcessManager();
        var ready = await daemon.StartAsync(Path.Combine(temp.FullName, "mail.db"), loopbackPort: 0, lanPort: 0, enableMdns: false);
        using var api = new DaemonApiClient(daemon.BaseUrl, ready.BearerToken);
        // Metadata-only accounts. No credentials, OAuth login, external mail or model calls.
        var one = await api.CreateMailAccountAsync(new()
        {
            Email = "  First@example.invalid ", Host = "imap.example.invalid",
            Filter = new() { SenderBlacklist = ["promo@"], SubjectWhitelist = ["考试"] }
        });
        try
        {
            await api.CreateMailAccountAsync(new()
            {
                ProviderKind = MailProviderKind.M365OAuth2, Email = "first@EXAMPLE.invalid", Host = "example.invalid"
            });
            throw new InvalidOperationException("Duplicate mailbox accepted");
        }
        catch (DaemonApiException e) when (e.StatusCode == 400 && e.Message.Contains("duplicate email")) { }
        var two = await api.CreateMailAccountAsync(new()
        {
            ProviderKind = MailProviderKind.M365OAuth2, Email = "second@example.invalid", Host = "example.invalid"
        });
        await api.SetAccountFilterAsync(two.Id, new() { SubjectBlacklist = ["Discount"], SenderWhitelist = ["team@"] });
        var before = await api.GetAccountFilterAsync(one.Id);
        var after = await api.GetAccountFilterAsync(two.Id);
        Assert((await api.ListMailAccountsAsync()).Count == 2 && before.SubjectWhitelist.Single() == "考试" &&
            after.SenderBlacklist.Count == 0 && after.SubjectBlacklist.Single() == "Discount", "Wrong per-account rules");
        const string raw = "From: Test <promo@example.invalid>\r\nSubject: DISCOUNT today\r\nContent-Type: text/plain\r\n\r\nTest only";
        foreach (var account in new[] { one, two })
        {
            var blocked = await api.IngestRawEmailAsync(raw, account.Id.ToString(), "uid:100");
            Assert(blocked.TraceId == null && blocked.Proposals.Count == 0 && blocked.AttachedFileCount == 0, "Filtered message reached AI");
        }
        await api.SetAccountFilterAsync(one.Id, new());
        Assert((await api.GetAccountFilterAsync(one.Id)).SenderBlacklist.Count == 0, "Explicitly cleared rules came back");
        var replay = await api.IngestRawEmailAsync(raw, one.Id.ToString(), "uid:100");
        Assert(replay.TraceId == null && replay.Proposals.Count == 0, "Already filtered UID was resubmitted on retry");
        var rows = await api.ListFilteredMailAsync();
        Assert(rows.Count == 2 && (await api.ListFilteredMailAsync(1, 1)).Count == 1, "Pagination or deduplication");
        Assert(rows.Any(r => r.Email == "First@example.invalid" && r.Field == "sender" && r.MatchedRule == "promo@") &&
            rows.Any(r => r.Email == two.Email && r.Field == "subject" && r.MatchedRule == "Discount"), "Missing filter evidence");
        const string eligible = "From: Lab <lab@example.invalid>\r\nSubject: 课程更新\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nTest";
        var imported = await api.ImportEmlAsync(System.Text.Encoding.UTF8.GetBytes(eligible), one.Id.ToString());
        var inbox = await api.ListInboxMessagesAsync();
        Assert(inbox.Count == 1 && imported.MessageId == inbox[0].MessageId && inbox[0].HasSource &&
            !imported.IsFiltered && !inbox[0].Sending && inbox[0].TraceId is null &&
            inbox[0].Sender == "Lab <lab@example.invalid>" && inbox[0].Subject == "课程更新", "Missing unparsed mail or invalid Unicode");
        await api.ExcludeMailAsync(imported.MessageId);
        Assert((await api.ListInboxMessagesAsync()).Count == 0 && (await api.ListFilteredMailAsync()).Any(r => r.Field == "manual"),
            "Manually excluded item did not move");
        await api.RestoreMailAsync(imported.MessageId);
        Assert((await api.ListInboxMessagesAsync()).Single().HasSource && (await api.ListFilteredMailAsync()).Count == 2, "Restore lost source");
        try
        {
            await api.RestoreMailAsync(rows[0].MessageId);
            throw new InvalidOperationException("Rule-filtered mail was restored without a source");
        }
        catch (DaemonApiException e) when (e.StatusCode == 400) { }
        Assert((await api.GetAiLogsAsync()).Count == 0 && (await api.ListAiProposalsAsync("PENDING")).Count == 0, "AI audit or proposal created");
        await api.DeleteMailAccountAsync(one.Id);
        Assert((await api.GetAccountFilterAsync(two.Id)).SenderWhitelist.Single() == "team@", "Deleting account affected another");
    }
    finally { try { temp.Delete(true); } catch (IOException) { } }
}

static async Task CheckAdjustmentLifecycle(DaemonApiClient api, Guid termId, Guid slotId)
{
    var monday = new DateOnly(2026, 9, 21);
    var tuesday = monday.AddDays(1);
    async Task<EvaluatedDayDto> Day(DateOnly day) => (await api.EvaluateRangeAsync(day, day, includeGhosts: false)).Single();

    var makeup = await api.CreateDayOverrideAsync(new CalendarDayOverrideDto
    {
        SemesterId = termId, TargetDate = tuesday, Label = "Makeup",
        Kind = new DaySubstitutionDayOverride { TargetWeekday = RustWeekday.Mon, SourceSemesterWeekOverride = 2 }
    });
    var added = await Day(tuesday);
    Assert(added.Banners.Single().SourceId == makeup.Id && added.TimelineItems.Single().SlotId == slotId,
        "Makeup banner must point to the rule that added the class");
    Assert(ScheduleAdjustment.RulesForClass(added.TimelineItems.Single(), [makeup]).Single().Id == makeup.Id &&
           !ScheduleAdjustment.RulesForClass((await Day(monday)).TimelineItems.Single(), [makeup]).Any(),
        "Class flyout linked the wrong makeup day");
    makeup.TargetDate = monday;
    ((DaySubstitutionDayOverride)makeup.Kind).TargetWeekday = RustWeekday.Tue;
    await api.UpdateDayOverrideAsync(makeup);
    var edited = (await api.GetDesktopSnapshotAsync()).DayOverrides.Single();
    Assert(edited.Id == makeup.Id && edited.SemesterId == termId && edited.Kind is DaySubstitutionDayOverride
        { TargetWeekday: RustWeekday.Tue, SourceSemesterWeekOverride: 2 } &&
        (await Day(tuesday)).Banners.Count == 0 && (await Day(monday)).TimelineItems.Count == 0,
        "Editing a makeup must move the same rule and replace the original schedule");
    var displaced = (await api.EvaluateRangeAsync(monday, monday)).Single().TimelineItems.Single();
    Assert(displaced.IsGhost && ScheduleAdjustment.RulesForClass(displaced, [edited]).Single().Id == edited.Id,
        "Displaced class should expose its makeup rule too");
    await api.DeleteDayOverrideAsync(makeup.Id);
    Assert((await Day(monday)).TimelineItems.Single().SlotId == slotId && (await Day(tuesday)).TimelineItems.Count == 0,
        "Undo makeup must restore the normal schedule");

    var holiday = await api.CreateHolidayAsync(new HolidayDto { Name = "Break", StartDate = monday, EndDate = tuesday, Notes = "Keep" });
    var cancel = await api.CreateDayOverrideAsync(new CalendarDayOverrideDto { TargetDate = monday, Label = holiday.Name });
    Assert((await Day(monday)).TimelineItems.Count == 0, "Cancelled day still has active classes");
    holiday.Name = "Reading week";
    await api.UpdateHolidayAsync(holiday);
    await api.DeleteDayOverrideAsync(cancel.Id);
    var remaining = (await api.GetDesktopSnapshotAsync()).Holidays.Single();
    Assert(remaining.Name == holiday.Name && remaining.Notes == "Keep" && (await Day(monday)).TimelineItems.Count == 1,
        "Undoing class cancellation must leave holiday metadata intact");
    await api.DeleteHolidayAsync(holiday.Id);
    Assert((await Day(monday)).Banners.Count == 0, "Deleted holiday still appears");

    var instance = await api.CreateInstanceOverrideAsync(new CourseInstanceOverrideDto
    {
        SlotId = slotId, OriginalDate = monday, Kind = new CancelInstanceOverride { Reason = "Absent" }
    });
    Assert((await Day(monday)).TimelineItems.Count == 0, "Cancelled class still visible");
    instance.Kind = new RescheduleInstanceOverride
    {
        NewDate = tuesday, NewStartTime = new(13, 0), NewEndTime = new(14, 0), NewLocation = "B"
    };
    instance = await api.UpdateInstanceOverrideAsync(instance);
    var moved = (await Day(tuesday)).TimelineItems.Single();
    Assert(moved.OriginalDate == monday && moved.Location == "B" && moved.StartTime.Hour == 13 &&
        (await api.GetDesktopSnapshotAsync()).InstanceOverrides.Single().Id == instance.Id, "Move appended a second rule");
    instance.Kind = new ModifyLocationInstanceOverride { NewLocation = "C", Notes = "Room change" };
    await api.UpdateInstanceOverrideAsync(instance);
    Assert((await Day(monday)).TimelineItems.Single().Location == "C" && (await Day(tuesday)).TimelineItems.Count == 0,
        "Editing a moved class left a duplicate");
    await api.DeleteInstanceOverrideAsync(instance.Id);
    var clean = await api.GetDesktopSnapshotAsync();
    Assert(clean.DayOverrides.Count + clean.Holidays.Count + clean.InstanceOverrides.Count == 0 &&
        (await Day(monday)).TimelineItems.Single().Location == "Rm 2464", "Undo class adjustment lost original room");
}

static async Task TestLiveDaemonIntegration()
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"scheduler-m4-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    var dbPath = Path.Combine(tempDir, "test.db");

    await using var daemon = new DaemonProcessManager();
    var ready = await daemon.StartAsync(dbPath, loopbackPort: 0, lanPort: 0, enableMdns: false);
    using var api = new DaemonApiClient(daemon.BaseUrl, ready.BearerToken);

    var wsReceived = new TaskCompletionSource<DaemonWsEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
    api.WsEventReceived += evt => wsReceived.TrySetResult(evt);
    var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    api.WsConnectionStateChanged += ready => { if (ready) connected.TrySetResult(); };
    api.StartWebSocketListener();
    await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var health = await api.GetHealthAsync();
    Assert(health.Status == "ok", "Daemon health check failed");
    using (var wrongToken = new DaemonApiClient(daemon.BaseUrl, "wrong-token"))
    {
        try
        {
            await wrongToken.GetDesktopSnapshotAsync();
            throw new InvalidOperationException("Unauthenticated desktop snapshot");
        }
        catch (DaemonApiException ex) when (ex.StatusCode == 401) { }
    }

    // 1. Create semester and verify WS push
    var sem = await api.CreateSemesterAsync(new SemesterDto
    {
        Name = "Fall 2026",
        StartDate = new DateOnly(2026, 9, 1),
        EndDate = new DateOnly(2026, 9, 14)
    });
    var firstWs = await wsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(firstWs is DataChangedWsEvent { EntityType: "SEMESTER" }, "Expected WebSocket DATA_CHANGED for SEMESTER");

    // 2. Create course with NULL slot dates and multi-weekday session, verify dynamic semester inheritance
    var slot = new CourseSlotDto
    {
        Id = Guid.CreateVersion7(),
        Component = CourseComponentValue.Lecture,
        Weekdays = [RustWeekday.Mon, RustWeekday.Wed],
        StartTime = new TimeOnly(10, 30),
        EndTime = new TimeOnly(11, 50),
        StartDate = null,
        EndDate = null,
        Location = "Rm 2464"
    };
    var course = await api.CreateCourseAsync(new CourseDto
    {
        SemesterId = sem.Id,
        Code = "COMP 2011",
        Title = "Programming",
        Slots = [slot]
    });
    Assert(course.Slots[0].StartDate is null && course.Slots[0].EndDate is null, "Slot omitted dates must remain NULL");

    var beforeExtend = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 21), new DateOnly(2026, 9, 21));
    Assert(beforeExtend[0].TimelineItems.Count == 0, "Should have no class outside initial term bounds");

    sem.EndDate = new DateOnly(2026, 9, 30);
    await api.UpdateSemesterAsync(sem);
    var afterExtend = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 21), new DateOnly(2026, 9, 23));
    Assert(afterExtend[0].TimelineItems.Count == 1 && afterExtend[2].TimelineItems.Count == 1,
        "Multi-weekday unbounded slot must dynamically evaluate on both Mon and Wed");

    await CheckAdjustmentLifecycle(api, sem.Id, slot.Id);

    // 3. Delete single course slot via new DELETE /api/v1/course-slots/{id}
    await api.DeleteCourseSlotAsync(slot.Id);
    var afterSlotDel = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 21), new DateOnly(2026, 9, 21));
    Assert(afterSlotDel[0].TimelineItems.Count == 0, "Deleted slot should disappear from evaluation");

    // 4. Backend strictly rejects SEMESTER_WEEK_PARITY without semester_id
    bool rejected = false;
    try
    {
        await api.CreateActivityAsync(new ActivityDto
        {
            Title = "Bad Parity",
            SemesterId = null,
            StartDate = new DateOnly(2026, 9, 7),
            StartTime = new TimeOnly(14, 0),
            EndTime = new TimeOnly(15, 0),
            Recurrence = new RecurrenceRuleDto
            {
                Frequency = new SemesterWeekParityFrequency { Parity = WeekParity.Odd, Weekdays = [RustWeekday.Mon] },
                End = new NeverEnd()
            }
        });
    }
    catch (DaemonApiException ex) when (ex.StatusCode == 400)
    {
        rejected = true;
    }
    Assert(rejected, "Daemon must reject SEMESTER_WEEK_PARITY without semester_id with HTTP 400");

    // 5. Only the HTML clipboard representation is accepted, never flattened text.
    string Fixture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sis", file));
    var refused = false;
    try { await api.PreviewSisAsync(sem.Id, "LANG 1403 - Academic English\n1880 T01 Tutorial Tu 01:30PM - 02:50PM"); }
    catch (DaemonApiException ex) when (ex.StatusCode == 400) { refused = true; }
    Assert(refused, "Legacy text format was accepted");
    var page = await api.PreviewSisAsync(sem.Id, "Version:1.0\r\nStartHTML:00000000\r\n" + Fixture("hkust_schedule.html"));
    Assert(page.ParserId == "hkust-peoplesoft-html" && page.Courses.Count == 2 &&
        page.Courses.Sum(c => c.Slots.Count) == 4 && page.Courses[0].MeetingCount == 2 &&
        page.Courses[0].Slots[0].Weekdays.SequenceEqual([RustWeekday.Mon, RustWeekday.Wed]) &&
        page.Courses[0].Status == "Enrolled" && page.Courses[0].Units == "3.00" &&
        page.Courses[0].Slots[0].Instructor == "Prof. Chan; Dr. Lee", "SIS HTML fields were lost");
    var segments = await api.PreviewSisAsync(sem.Id, Fixture("hkust_segments.html"));
    var segmentSlots = segments.Courses[0].Slots;
    Assert(segmentSlots.Count == 3 && segmentSlots[0].HasOverlap && segmentSlots[1].HasOverlap && !segments.Courses[1].Slots[0].HasOverlap &&
        segmentSlots[2].HasOverlap && segmentSlots[2].ClassNbr == "3104" &&
        segmentSlots[2].Location == "Rm 2132B", "Wrong meeting inheritance or overlap indicators");
    var incomplete = await api.PreviewSisAsync(sem.Id, Fixture("hkust_single.html").Replace("01/09/2026 - 05/12/2026", ""));
    Assert(incomplete.Courses.Count == 0 && incomplete.Diagnostics.Single().Kind == SisDiagnosticKind.InvalidDates,
        "Missing dates unexpectedly created a full-term class");
    var preview = await api.PreviewSisAsync(sem.Id, Fixture("hkust_single.html"));
    Assert(preview.Courses.Count == 1 && preview.Courses[0].Slots[0].IsLocationTbd, "Expected TBD room warning");
    preview.Courses[0].Slots[0].Location = "Rm 4501";
    preview.Courses[0].Slots[0].IsLocationTbd = false;
    preview.Courses[0].Slots[0].WeekParity = WeekParity.Odd;
    preview.Courses[0].Slots[0].WeekRange = new(1, 5);
    preview.Courses[0].Slots[0].ExplicitWeeks = [1, 3, 5];
    var imported = await api.ImportSisAsync(new SisImportRequestDto
    {
        SemesterId = sem.Id,
        PreviewOverride = preview,
        ReplaceExisting = false
    });
    Assert(imported[0].Slots[0].Location == "Rm 4501", "Inline-edited SIS room should persist verbatim");

    var stored = (await api.ListCoursesAsync()).Single(c => c.Id == imported[0].Id).Slots.Single();
    Assert(stored.Instructor == "Prof. Smith" && stored.ClassNbr == "1880" && stored.Section == "T01", "SIS meeting metadata lost");
    Assert(stored.WeekParity == WeekParity.Odd && stored.WeekRange?.EndWeek == 5 &&
        stored.ExplicitWeeks!.SequenceEqual([1, 3, 5]), "Edited SIS week filters survive import and reload");
    // Check the exact tagged JSON returned by Rust for both write and read paths.
    var date = new DateOnly(2026, 9, 2);
    var series = await api.CreatePersonalEventAsync(new PersonalEventDto
    {
        Title = "Study", StartDate = date, StartTime = new(9, 0), EndTime = new(10, 0),
        Recurrence = new() { Frequency = new DailyFrequency { Interval = 1 }, End = new CountEnd { Count = 3 } }
    });
    var single = await api.UpsertRecurrenceExceptionAsync(new RecurrenceExceptionDto
    {
        OwnerId = series.Id, OwnerKind = RecurrenceOwnerKind.PersonalEvent,
        OccurrenceDate = date.AddDays(1), Action = new ModifyExceptionAction
        {
            OverrideTitle = "Group study", OverrideLocation = "Library",
            OverrideStartTime = new(12, 0), OverrideEndTime = new(13, 0)
        }
    });
    var occurrences = (await api.EvaluateRangeAsync(date, date.AddDays(2)))
        .SelectMany(d => d.TimelineItems).Where(it => it.EntityId == series.Id).ToList();
    Assert(occurrences.Count == 3 && occurrences[1].Title == "Group study" &&
        occurrences[1].StartTime.Hour == 12 && occurrences[0].Title == "Study" &&
        occurrences[2].Title == "Study", "Modifying an occurrence changed the series");
    single.Action = new SkipExceptionAction();
    await api.UpsertRecurrenceExceptionAsync(single);
    Assert((await api.EvaluateRangeAsync(date.AddDays(1), date.AddDays(1)))[0]
        .TimelineItems.All(it => it.EntityId != series.Id), "Skipping an edited occurrence failed");
    Assert((await api.GetDesktopSnapshotAsync()).RecurrenceExceptions.Single().Action is SkipExceptionAction,
        "Hidden skip missing from desktop adjustments");
    await api.DeleteRecurrenceExceptionAsync(single.Id);
    var restored = (await api.EvaluateRangeAsync(date, date.AddDays(2))).SelectMany(d => d.TimelineItems)
        .Where(it => it.EntityId == series.Id).ToList();
    Assert(restored.Count == 3 && restored.All(i => i.Title == series.Title && i.StartTime.Hour == 9),
        "Restoring a skipped occurrence must recover the series defaults");
    var again = await api.UpsertRecurrenceExceptionAsync(new RecurrenceExceptionDto
    {
        OwnerId = series.Id, OwnerKind = RecurrenceOwnerKind.PersonalEvent, OccurrenceDate = single.OccurrenceDate
    });
    Assert(again.Id == single.Id && again.Rev > single.Rev &&
        (await api.GetDesktopSnapshotAsync()).RecurrenceExceptions.Single().Id == single.Id,
        "Re-skipping after restore must reuse the soft-deleted occurrence ID");
    await api.DeleteRecurrenceExceptionAsync(again.Id);
    Assert((await api.GetDesktopSnapshotAsync()).RecurrenceExceptions.Count == 0, "Restored skip still listed");

    var fullDay = await api.CreateActivityAsync(new ActivityDto
    {
        Title = "Full day", IsAllDay = true, StartDate = date, StartTime = null, EndTime = null, ColorHex = "#059669"
    });
    var personalDay = await api.CreatePersonalEventAsync(new PersonalEventDto
    {
        Title = "Travel", IsAllDay = true, StartDate = date, StartTime = null, EndTime = null, ColorHex = "#7C3AED"
    });
    var fullDayResult = (await api.EvaluateRangeAsync(date, date))[0];
    var activity = fullDayResult.AllDayItems.Single(a => a.EntityId == fullDay.Id);
    Assert(activity.OriginalDate == date && activity.ColorHex == "#059669" &&
        fullDayResult.AllDayItems.Single(a => a.EntityId == personalDay.Id).ColorHex == "#7C3AED",
        "All-day activities and personal events must retain distinct colours and original dates");
    fullDay.ColorHex = "#DC2626";
    await api.UpdateActivityAsync(fullDay);
    var updatedDay = (await api.EvaluateRangeAsync(date, date))[0];
    Assert(updatedDay.AllDayItems.Single(a => a.EntityId == fullDay.Id).ColorHex == "#DC2626" &&
        updatedDay.AllDayItems.Single(a => a.EntityId == personalDay.Id).ColorHex == "#7C3AED",
        "Recolouring an all-day activity must only affect that activity");

    // 6. Canvas .ics completion protection
    const string ics = """
        BEGIN:VCALENDAR
        VERSION:2.0
        BEGIN:VEVENT
        UID:canvas-m4-test-1
        SUMMARY:Lab 1 [COMP2011]
        DTSTART:20260910T155900Z
        END:VEVENT
        END:VCALENDAR
        """;
    await api.SyncCanvasIcsAsync(ics);
    var ddls = await api.ListCanvasDeadlinesAsync();
    Assert(ddls.Count == 1, "Expected 1 Canvas deadline");
    var tokyoDay = new DateOnly(2026, 9, 11);
    var tokyoRange = await api.EvaluateRangeAsync(tokyoDay, tokyoDay, canvasTzid: "Asia/Tokyo");
    var projected = tokyoRange.Single().Deadlines.Single();
    Assert(projected.DueLocalDate == tokyoDay &&
           (await api.EvaluateRangeAsync(tokyoDay.AddDays(-1), tokyoDay.AddDays(-1), canvasTzid: "Asia/Tokyo")).Single().Deadlines.Count == 0,
        "A time-zone boundary must place the task exactly once even in single-day ranges");
    var placement = new UpdateCanvasDeadlineRequestDto { ExpectedRev = projected.Rev, DisplayDate = tokyoDay.AddDays(-1) };
    var placed = await api.UpdateCanvasDeadlineAsync(projected.Id, placement);
    Assert(placed.DueLocalDate == ddls[0].DueLocalDate && placed.DueAtUtc == ddls[0].DueAtUtc && !placed.DueOverridden &&
        (await api.EvaluateRangeAsync(tokyoDay, tokyoDay, canvasTzid: "Asia/Tokyo")).Single().Deadlines.Count == 0,
        "Display-only edits must preserve the original due date and respect manual placement");
    await api.UpdateCanvasDeadlineAsync(projected.Id, new() { ExpectedRev = placed.Rev, DisplayDate = null });
    await api.SetCanvasCompletedAsync(ddls[0].Id, true);
    try
    {
        await api.UpdateCanvasDeadlineAsync(projected.Id, placement);
        Assert(false, "A stale editor must not overwrite a newer revision");
    }
    catch (DaemonApiException ex) when (ex.StatusCode == 409) { }
    var report2 = await api.SyncCanvasIcsAsync(ics.Replace("Lab 1", "Lab 1 Updated"));
    Assert(report2.PreservedCompletedCount == 1, "Expected preserved completed count = 1");
    var ddlsAfter = await api.ListCanvasDeadlinesAsync();
    Assert(ddlsAfter[0].IsCompleted && ddlsAfter[0].Title.Contains("Updated"), "Completed state must survive ICS refresh");
    var desktop = await api.GetDesktopSnapshotAsync();
    Assert(desktop.CanvasDeadlines.Single().IsCompleted && desktop.CanvasDeadlines[0].Id == ddlsAfter[0].Id,
        "Desktop snapshot missed Canvas completion");
    Assert(desktop.PendingPdfCount == 0 && desktop.PendingProposalCount == 0 && desktop.PendingConflictCount == 0,
        "An isolated calendar should have no pending reviews");
    Assert(desktop.Courses.Any(c => c.Id == course.Id) && desktop.Semesters.Any(s => s.Id == sem.Id),
        "Desktop snapshot missing course or semester");

    var night = await api.CreateActivityAsync(new ActivityDto
    {
        Title = "Night shift", StartDate = new(2026, 12, 31), StartTime = new(23, 45), EndTime = new(1, 0)
    });
    var midnight = await api.EvaluateRangeAsync(new(2026, 12, 31), new(2027, 1, 1));
    var first = midnight[0].TimelineItems.Single(x => x.EntityId == night.Id);
    var second = midnight[1].TimelineItems.Single(x => x.EntityId == night.Id);
    Assert(first.EndsAtMidnight && first.TimeRange == "23:45–24:00" && second.IsContinuation && second.TimeRange == "00:00–01:00", "Overnight segments");
    Assert(first.OriginalDate == second.OriginalDate, "Overnight editor must resolve to the original occurrence");
    await api.DeleteActivityAsync(night.Id);

    // 7. Multimodal-only LLM config rejects supports_vision = false
    bool visionRejected = false;
    try
    {
        var badCfg = LlmProviderConfigDto.FromPreset(LlmPresetKind.Custom, RegionEndpointValue.International);
        badCfg.SupportsVision = false;
        await api.SetProviderConfigAsync(badCfg);
    }
    catch (DaemonApiException ex) when (ex.StatusCode == 400)
    {
        visionRejected = true;
    }
    Assert(visionRejected, "Daemon must reject non-vision LLM config with HTTP 400");

    // 7b. The test database is temporary but the credential presence flag is
    // per Windows account. A config-only update must preserve that flag and
    // ignore an opposite value supplied by the client.
    var existingKeyFlag = (await api.GetProviderConfigAsync()).HasApiKey;
    var customCfg = LlmProviderConfigDto.FromPreset(LlmPresetKind.Custom, RegionEndpointValue.International);
    customCfg.BaseUrl = "http://127.0.0.1:11434/v1";
    customCfg.ModelId = "qwen2.5-vl:7b";
    customCfg.SupportsVision = true;
    customCfg.HasApiKey = !existingKeyFlag;
    await api.SetProviderConfigAsync(customCfg);
    var loadedCfg = await api.GetProviderConfigAsync();
    Assert(loadedCfg.Preset == LlmPresetKind.Custom
        && loadedCfg.BaseUrl == "http://127.0.0.1:11434/v1"
        && loadedCfg.ModelId == "qwen2.5-vl:7b"
        && loadedCfg.HasApiKey == existingKeyFlag,
        "Saved custom LLM config must round-trip without exposing or faking an API key");

    // 8. M5 Widget horizon projection & direct Canvas DDL toggle round-trip
    var horizonDays = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 15), includeGhosts: false);
    var widgetSnap = WidgetSnapshotBuilder.Build(
        new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.FromHours(8)),
        horizonDays);
    Assert(widgetSnap.UpcomingExamsAndDdls.Count == 1 && widgetSnap.UpcomingExamsAndDdls[0].IsCompleted,
        "Widget snapshot should reflect already-completed DDL due today for strikethrough feedback");
    await api.SetCanvasCompletedAsync(ddlsAfter[0].Id, false);
    var horizonDays2 = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 15), includeGhosts: false);
    var widgetSnap2 = WidgetSnapshotBuilder.Build(
        new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.FromHours(8)),
        horizonDays2);
    Assert(widgetSnap2.PrimaryCompactUrgent is { IsCompleted: false },
        "Widget compact urgent item should reflect unchecked Canvas DDL immediately");

    // 8b. Update Canvas DDL real due date + distinct calendar DisplayDate, verify survives ICS re-sync
    var overriddenDueUtc = new DateTimeOffset(2026, 9, 14, 15, 30, 0, TimeSpan.Zero);
    var overriddenDueDate = new DateOnly(2026, 9, 14);
    var customDisplayDate = new DateOnly(2026, 9, 12);
    var updatedDdl = await api.UpdateCanvasDeadlineAsync(ddlsAfter[0].Id, new UpdateCanvasDeadlineRequestDto
    {
        ExpectedRev = (await api.ListCanvasDeadlinesAsync()).Single().Rev,
        Due = new(overriddenDueUtc, overriddenDueDate, false),
        DisplayDate = customDisplayDate
    });
    Assert(updatedDdl.DueLocalDate == overriddenDueDate && updatedDdl.DisplayDate == customDisplayDate && updatedDdl.DueOverridden,
        "Updated Canvas DDL should persist real due date, display date, and due_overridden flag");
    var evalRange = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 15), includeGhosts: false);
    Assert(evalRange.Single(d => d.Date == customDisplayDate).Deadlines.Count == 1,
        "Canvas DDL must appear on DisplayDate in calendar evaluation");
    Assert(evalRange.Single(d => d.Date == overriddenDueDate).Deadlines.Count == 0,
        "Canvas DDL must not appear on DueLocalDate when DisplayDate is set");
    await api.SyncCanvasIcsAsync(ics.Replace("Lab 1", "Lab 1 Resynced"));
    var ddlsResync = await api.ListCanvasDeadlinesAsync();
    Assert(ddlsResync.Count == 1 && ddlsResync[0].DueLocalDate == overriddenDueDate && ddlsResync[0].DisplayDate == customDisplayDate && ddlsResync[0].DueOverridden,
        "Manually overridden real due date and display date must survive ICS re-sync");
    Assert(ddlsResync[0].Title.Contains("Resynced"), "Non-due metadata should still update on re-sync");

    // 8c. Delete synced Canvas DDL and verify ICS re-sync does not resurrect it
    await api.DeleteCanvasDeadlineAsync(ddlsResync[0].Id);
    try
    {
        await api.UpdateCanvasDeadlineAsync(ddlsResync[0].Id, new() { ExpectedRev = ddlsResync[0].Rev, DisplayDate = null });
        Assert(false, "Saving an open editor must not resurrect a deleted deadline");
    }
    catch (DaemonApiException ex) when (ex.StatusCode == 404) { }
    Assert((await api.ListCanvasDeadlinesAsync()).Count == 0, "Deleted Canvas DDL must disappear from list");
    await api.SyncCanvasIcsAsync(ics);
    Assert((await api.ListCanvasDeadlinesAsync()).Count == 0, "Deleted Canvas DDL must not be resurrected by ICS re-sync");
    var afterDelRange = await api.EvaluateRangeAsync(new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 15), includeGhosts: false);
    Assert(afterDelRange.All(d => d.Deadlines.Count == 0), "Deleted Canvas DDL must not appear in calendar evaluation");
    var afterDelete = await api.GetDesktopSnapshotAsync();
    Assert(afterDelete.CanvasDeadlines.Count == 0 && afterDelete.Activities.All(a => a.Id != night.Id),
        "Deleted records must not reappear in desktop snapshots");
    Assert(afterDelete.PersonalEvents.Count == (await api.ListPersonalEventsAsync()).Count &&
        afterDelete.Exams.Count == (await api.ListExamsAsync()).Count &&
        afterDelete.Activities.Count == (await api.ListActivitiesAsync()).Count, "Inconsistent desktop snapshot");

    var datedIcs = ics.Replace("canvas-m4-test-1", "canvas-all-day")
        .Replace("DTSTART:20260910T155900Z", "DTSTART;VALUE=DATE:20260910");
    await api.SyncCanvasIcsAsync(datedIcs, "America/New_York");
    var allDayRange = await api.EvaluateRangeAsync(new(2026, 9, 10), new(2026, 9, 11), canvasTzid: "Asia/Tokyo");
    Assert(allDayRange[0].Deadlines.Single().IsAllDay && allDayRange[1].Deadlines.Count == 0,
        "A date-only task must not move to the following day with a zone change");

    await Task.WhenAll(api.ListSemestersAsync(), api.ListCoursesAsync(), api.ListExamsAsync(),
        api.ListActivitiesAsync(), api.ListPersonalEventsAsync(), api.ListAiProposalsAsync("PENDING"),
        api.ListConflictsAsync(), api.ListCanvasDeadlinesAsync(), api.GetSyncStatusAsync(),
        api.ListMailAccountsAsync(), api.GetMailFilterAsync(), api.GetProviderConfigAsync());
    var ticket = await api.CreatePairingTicketAsync(displayOnly: false, ttlSecs: 60);
    var display = await api.CreatePairingTicketAsync(displayOnly: true, ttlSecs: 60);
    Assert(ticket.Role == "sync" && display.Role == "display" && display.PairingCode6Digit != ticket.PairingCode6Digit,
        "The new display ticket must carry a distinct, server-assigned grant");
    Assert(ticket.PairingCode6Digit.Length == 6 && ticket.PairingCode6Digit.All(char.IsAsciiDigit),
        "Pairing code must use the daemon's pairing_code_6digit field");
    Assert(ticket.CertFingerprintSha256.Length == 64 && ticket.ExpiresAt > DateTimeOffset.UtcNow,
        "Incomplete pairing ticket");
    // A 404 for a nonexistent record demonstrates that the server decoded the strategy
    // and ran the handler. An untagged payload is rejected before this point.
    ConflictResolutionRequestDto[] strategies = [new KeepWindowsResolution(), new KeepAndroidResolution(),
        new MergedFieldsResolution { MergedPayloadJson = "{}" }];
    foreach (var strategy in strategies)
    {
        try
        {
            await api.ResolveConflictAsync(Guid.NewGuid(), strategy);
            throw new InvalidOperationException("Unexpected resolution of missing conflict");
        }
        catch (DaemonApiException ex) when (ex.StatusCode == 404) { }
    }

    // 9. Original inbox email content & attachment preview endpoint
    var rawEml = "From: prof@ust.hk\r\nTo: student@ust.hk\r\nSubject: Lab Room Update\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nPlease note the lab moved to Room 4210.";
    var ingested = await api.IngestRawEmailAsync(rawEml, "manual-ingest", "live-content-test");
    Assert(!ingested.IsFiltered, "Test email should not be filtered");
    var mailContent = await api.GetInboxMessageContentAsync(ingested.MessageId);
    Assert(mailContent.Subject == "Lab Room Update" && mailContent.BodyText.Contains("Room 4210"),
        "GetInboxMessageContentAsync must return parsed email subject and body");
    Assert(mailContent.To.Contains("student@ust.hk"), "GetInboxMessageContentAsync must include To header");

    // Cleanup temp directory best-effort
    await daemon.DisposeAsync();
    try { Directory.Delete(tempDir, recursive: true); } catch { }
}

static Task TestFlexibleTimeAndCourseSessions()
{
    Assert(ScheduleFormValidator.TryParseFlexibleTime("9", out var t1) && t1 == new TimeOnly(9, 0), "Single hour");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("14", out var t2) && t2 == new TimeOnly(14, 0), "Two-digit hour");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("930", out var t3) && t3 == new TimeOnly(9, 30), "3-digit compact");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("1030", out var t4) && t4 == new TimeOnly(10, 30), "4-digit compact");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("14：20", out var t5) && t5 == new TimeOnly(14, 20), "Full-width colon");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("8.05", out var t6) && t6 == new TimeOnly(8, 5), "Dot separator");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("９30", out var t7) && t7 == t3, "Mixed IME digits");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("１８．４５", out var t8) && t8 == new TimeOnly(18, 45), "Full-width time");
    Assert(ScheduleFormValidator.TryParseFlexibleTime("23:59:06", out var t9)
        && ScheduleFormValidator.FormatTimeInput(t9) == "23:59:06", "Editing preserves nonzero seconds");
    Assert(ScheduleFormValidator.FormatTimeInput(t6) == "08:05" && ScheduleFormValidator.FormatTimeInput(null) == "", "Time input format");
    foreach (var bad in new[] { "", "24:00", "25", "12:60", "abc", "12345", "٣30", "12:00:60", "1:+0", "01:-0", "+1:30", "001:2", "3:", "９６０" })
        Assert(!ScheduleFormValidator.TryParseFlexibleTime(bad, out _), $"Invalid time '{bad}' must fail");

    Assert(CourseComponentValue.InferFromSection("L01") == CourseComponentValue.Lecture, "L01 -> Lecture");
    Assert(CourseComponentValue.InferFromSection("T01") == CourseComponentValue.Tutorial, "T01 -> Tutorial");
    Assert(CourseComponentValue.InferFromSection("LA1") == CourseComponentValue.Lab, "LA1 -> Lab");
    Assert(CourseComponentValue.InferFromSection("S02") == CourseComponentValue.Seminar, "S02 -> Seminar");

    var zh = new LocalizationService();
    zh.SetLanguage(LanguageMode.ZhCn);
    var en = new LocalizationService();
    en.SetLanguage(LanguageMode.EnUs);

    var multiSessionCourse = new CourseDto
    {
        Code = "UFUG 1401",
        Title = "General Biology I",
        Slots =
        [
            new CourseSlotDto
            {
                Section = "L02",
                Component = CourseComponentValue.Lecture,
                Instructor = "LIANG, Zhuoyi",
                Weekdays = [RustWeekday.Tue],
                StartTime = new TimeOnly(16, 30),
                EndTime = new TimeOnly(17, 50),
                Location = "Rm 223. W1"
            },
            new CourseSlotDto
            {
                Section = "L02",
                Component = CourseComponentValue.Lecture,
                Instructor = "LIANG, Zhuoyi",
                Weekdays = [RustWeekday.Tue, RustWeekday.Thu],
                StartTime = new TimeOnly(16, 30),
                EndTime = new TimeOnly(17, 50),
                Location = "Rm 223. W1"
            },
            new CourseSlotDto
            {
                Section = "L02",
                Component = CourseComponentValue.Lecture,
                Instructor = "LIANG, Zhuoyi",
                Weekdays = [RustWeekday.Thu],
                StartTime = new TimeOnly(15, 0),
                EndTime = new TimeOnly(17, 50),
                Location = "Li Shizhen Lab"
            },
            new CourseSlotDto
            {
                Section = "LA02",
                Component = CourseComponentValue.Lab,
                Instructor = "ZHANG, Cheng",
                Weekdays = [RustWeekday.Thu],
                StartTime = new TimeOnly(15, 0),
                EndTime = new TimeOnly(17, 50),
                Location = "Darwin Lab"
            }
        ]
    };

    var (sharedZh, summaryZh) = CourseDisplayFormatter.FormatCourseSummary(multiSessionCourse, zh);
    var linesZh = summaryZh.Split(Environment.NewLine);
    Assert(string.IsNullOrEmpty(sharedZh), "Distinct instructors must not collapse to shared header");
    Assert(linesZh.Length == 2, $"Expected 2 merged session lines, got {linesZh.Length}");
    Assert(linesZh[0].StartsWith("L02 (Lecture)  ·  ", StringComparison.Ordinal) &&
        linesZh[0].Contains("二、四 16:30–17:50 Rm 223. W1", StringComparison.Ordinal) &&
        linesZh[0].Contains("四 15:00–17:50 Li Shizhen Lab", StringComparison.Ordinal) &&
        linesZh[0].Contains("LIANG, Zhuoyi", StringComparison.Ordinal),
        $"Unexpected merged L02 summary: {linesZh[0]}");
    Assert(linesZh[1] == "LA02 (Lab)  ·  四 15:00–17:50  ·  Darwin Lab  ·  ZHANG, Cheng",
        $"Unexpected LA02 summary: {linesZh[1]}");

    var singleInstCourse = new CourseDto
    {
        Code = "UFUG 1102",
        Title = "Calculus I",
        Slots =
        [
            new CourseSlotDto
            {
                Section = "L01",
                Component = CourseComponentValue.Lecture,
                Instructor = "RAO, Guang",
                Weekdays = [RustWeekday.Mon],
                StartTime = new TimeOnly(12, 0),
                EndTime = new TimeOnly(13, 20),
                Location = "Rm 201. W2"
            },
            new CourseSlotDto
            {
                Section = "L01",
                Component = CourseComponentValue.Lecture,
                Instructor = "RAO, Guang",
                Weekdays = [RustWeekday.Wed],
                StartTime = new TimeOnly(12, 0),
                EndTime = new TimeOnly(13, 20),
                Location = "Rm 201. W2"
            }
        ]
    };
    var (sharedEn, summaryEn) = CourseDisplayFormatter.FormatCourseSummary(singleInstCourse, en);
    Assert(sharedEn == "RAO, Guang", "Single instructor across slots should lift to header");
    Assert(summaryEn == "L01 (Lecture)  ·  Mo, We 12:00–13:20  ·  Rm 201. W2", $"Unexpected en-US summary: {summaryEn}");
    return Task.CompletedTask;
}

static Task TestWidgetSnapshotBuilder()
{
    var now = new DateTimeOffset(2026, 9, 10, 10, 45, 0, TimeSpan.FromHours(8));
    var today = new DateOnly(2026, 9, 10);
    var days = new List<EvaluatedDayDto>
    {
        new()
        {
            Date = today,
            Banners = [new DayBannerDto { Kind = BannerKind.DaySubstitution, Label = "Makeup Wed", TargetWeekday = RustWeekday.Wed }],
            TimelineItems =
            [
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Course, EntityId = Guid.CreateVersion7(), Title = "Past Class", StartTime = new TimeOnly(8, 30), EndTime = new TimeOnly(9, 50) },
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Course, EntityId = Guid.CreateVersion7(), Title = "Ghost Cancelled", StartTime = new TimeOnly(14, 0), EndTime = new TimeOnly(15, 20), IsGhost = true },
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Course, EntityId = Guid.CreateVersion7(), Title = "COMP 2011", StartTime = new TimeOnly(10, 30), EndTime = new TimeOnly(11, 50), Location = "Rm 2464", IsMovedIn = true },
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Course, EntityId = Guid.CreateVersion7(), Title = "MATH 1013", StartTime = new TimeOnly(13, 30), EndTime = new TimeOnly(14, 50), Location = "LTC" },
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Exam, EntityId = Guid.CreateVersion7(), Title = "Past Quiz", StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(9, 0) }
            ],
            Deadlines =
            [
                new CanvasDeadlineDto { Id = Guid.CreateVersion7(), Title = "HW 1", DueAtUtc = new DateTimeOffset(2026, 9, 10, 23, 59, 0, TimeSpan.FromHours(8)).ToUniversalTime(), DueLocalDate = today, IsCompleted = false }
            ]
        },
        new()
        {
            Date = today.AddDays(3),
            TimelineItems =
            [
                new EvaluatedTimelineItemDto { Kind = TimelineItemKind.Exam, EntityId = Guid.CreateVersion7(), Title = "Midterm Exam", CourseCode = "COMP 2011", StartTime = new TimeOnly(18, 0), EndTime = new TimeOnly(20, 0), Location = "S.H. Ho" }
            ]
        }
    };

    var snap = WidgetSnapshotBuilder.Build(now, days);
    Assert(snap.TodayBanners.Count == 1 && snap.TodayBanners[0].Kind == BannerKind.DaySubstitution, "Expected today's L3 substitution banner");
    Assert(snap.RemainingClasses.Count == 2, $"Expected 2 remaining classes (excluding past & ghost), got {snap.RemainingClasses.Count}");
    Assert(snap.RemainingClasses[0].Title == "COMP 2011" && snap.RemainingClasses[0].IsOngoing && snap.RemainingClasses[0].MinutesRemainingOrUntilStart == 65, "Ongoing class math wrong");
    Assert(snap.RemainingClasses[1].Title == "MATH 1013" && !snap.RemainingClasses[1].IsOngoing && snap.RemainingClasses[1].MinutesRemainingOrUntilStart == 165, "Upcoming class countdown wrong");
    Assert(snap.UpcomingExamsAndDdls.Count == 2, $"Expected 2 urgent items (HW1 + Midterm), got {snap.UpcomingExamsAndDdls.Count}");
    Assert(!snap.UpcomingExamsAndDdls[0].IsExam && snap.UpcomingExamsAndDdls[0].Title == "HW 1", "HW 1 due today must come first");
    Assert(snap.UpcomingExamsAndDdls[1].IsExam && snap.UpcomingExamsAndDdls[1].DaysUntil == 3, "Midterm should show D-3");
    Assert(snap.PrimaryCompactClass?.Title == "COMP 2011", "Compact primary class mismatch");
    Assert(snap.PrimaryCompactUrgent?.Title == "HW 1", "Compact primary urgent mismatch");

    var snapOneMinuteLater = snap with
    {
        RemainingClasses =
        [
            snap.RemainingClasses[0] with { MinutesRemainingOrUntilStart = snap.RemainingClasses[0].MinutesRemainingOrUntilStart - 1 },
            snap.RemainingClasses[1]
        ]
    };
    Assert(snap.HasSameContent(snapOneMinuteLater), "Ongoing class countdown tick should not trigger widget rebuild");
    var snapUpcomingChanged = snap with
    {
        RemainingClasses =
        [
            snap.RemainingClasses[0],
            snap.RemainingClasses[1] with { MinutesRemainingOrUntilStart = snap.RemainingClasses[1].MinutesRemainingOrUntilStart - 1 }
        ]
    };
    Assert(!snap.HasSameContent(snapUpcomingChanged), "Upcoming class countdown change must update widget");
    return Task.CompletedTask;
}

static Task TestWin32WidgetStylesAndPrefs()
{
    var initialStyle = (nint)(Win32WidgetStyleHelper.WS_CAPTION | Win32WidgetStyleHelper.WS_THICKFRAME | Win32WidgetStyleHelper.WS_MINIMIZEBOX | Win32WidgetStyleHelper.WS_MAXIMIZEBOX | Win32WidgetStyleHelper.WS_SYSMENU | 0x10000000L);
    var stripped = (long)Win32WidgetStyleHelper.ComputeBorderlessWindowStyle(initialStyle);
    Assert((stripped & Win32WidgetStyleHelper.WS_CAPTION) == 0, "WS_CAPTION must be stripped");
    Assert((stripped & Win32WidgetStyleHelper.WS_THICKFRAME) == 0, "WS_THICKFRAME must be stripped");
    Assert((stripped & 0x10000000L) != 0, "Non-chrome WS_VISIBLE bit must remain intact");

    var exBase = (nint)Win32WidgetStyleHelper.WS_EX_APPWINDOW;
    var exLocked = (long)Win32WidgetStyleHelper.ComputeExtendedWindowStyle(exBase, isLockedClickThrough: true);
    Assert((exLocked & Win32WidgetStyleHelper.WS_EX_LAYERED) != 0, "WS_EX_LAYERED must be set");
    Assert((exLocked & Win32WidgetStyleHelper.WS_EX_TOOLWINDOW) != 0, "WS_EX_TOOLWINDOW must be set");
    Assert((exLocked & Win32WidgetStyleHelper.WS_EX_APPWINDOW) == 0, "WS_EX_APPWINDOW must be cleared");
    Assert((exLocked & Win32WidgetStyleHelper.WS_EX_TRANSPARENT) != 0, "WS_EX_TRANSPARENT must be set when locked");

    var exUnlocked = (long)Win32WidgetStyleHelper.ComputeExtendedWindowStyle((nint)exLocked, isLockedClickThrough: false);
    Assert((exUnlocked & Win32WidgetStyleHelper.WS_EX_TRANSPARENT) == 0, "WS_EX_TRANSPARENT must be cleared on unlock");

    Assert(Win32WidgetStyleHelper.ComputeLayeredAlphaByte(0.05) == 51, "Opacity below 0.20 must clamp to 51");
    Assert(Win32WidgetStyleHelper.ComputeLayeredAlphaByte(1.50) == 255, "Opacity above 1.00 must clamp to 255");
    Assert(Win32WidgetStyleHelper.ComputeLayeredAlphaByte(0.50) == 128, "Opacity 0.50 should map to 128");

    var tmpFile = Path.Combine(Path.GetTempPath(), $"scheduler-prefs-{Guid.NewGuid():N}.json");
    try
    {
        var store = new AppPreferencesStore(tmpFile);
        store.Save(new AppPreferences
        {
            WidgetVisible = true,
            WidgetAlwaysOnTop = false,
            WidgetLockedClickThrough = true,
            WidgetCompactMode = true,
            WidgetOpacity = 0.72,
            WidgetX = 1200,
            WidgetY = 64,
            CloseToTray = true
        });
        var loaded = store.Load();
        Assert(loaded.WidgetVisible && !loaded.WidgetAlwaysOnTop && loaded.WidgetLockedClickThrough && loaded.WidgetCompactMode, "Widget bool prefs round-trip failed");
        Assert(Math.Abs(loaded.WidgetOpacity - 0.72) < 0.001 && loaded.WidgetX == 1200 && loaded.WidgetY == 64 && loaded.CloseToTray, "Widget numeric prefs round-trip failed");
    }
    finally
    {
        if (File.Exists(tmpFile)) File.Delete(tmpFile);
    }
    return Task.CompletedTask;
}

static Task TestBilingualLocalizationCompletenessAndPlaceholders()
{
    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var enField = typeof(LocalizationService).GetField("EnUs", flags)
        ?? throw new InvalidOperationException("EnUs dictionary not found");
    var zhField = typeof(LocalizationService).GetField("ZhCn", flags)
        ?? throw new InvalidOperationException("ZhCn dictionary not found");
    var en = (Dictionary<string, string>)enField.GetValue(null)!;
    var zh = (Dictionary<string, string>)zhField.GetValue(null)!;

    var missingInZh = en.Keys.Except(zh.Keys).ToList();
    var missingInEn = zh.Keys.Except(en.Keys).ToList();
    Assert(missingInZh.Count == 0, $"Keys missing in zh-CN: {string.Join(", ", missingInZh)}");
    Assert(missingInEn.Count == 0, $"Keys missing in en-US: {string.Join(", ", missingInEn)}");

    var placeholderRegex = new System.Text.RegularExpressions.Regex(@"\{(\d+)\}");
    foreach (var key in en.Keys)
    {
        var ev = en[key];
        var zv = zh[key];
        Assert(!string.IsNullOrWhiteSpace(ev), $"Empty en-US value for {key}");
        Assert(!string.IsNullOrWhiteSpace(zv), $"Empty zh-CN value for {key}");
        var ep = string.Join(",", placeholderRegex.Matches(ev).Select(m => m.Value).Distinct().Order());
        var zp = string.Join(",", placeholderRegex.Matches(zv).Select(m => m.Value).Distinct().Order());
        Assert(ep == zp, $"Placeholder mismatch for {key}: en-US=[{ep}] vs zh-CN=[{zp}]");
    }
    return Task.CompletedTask;
}

static async Task TestAsyncPrefsFormattingAndTokenCleanup()
{
    var tempDir = Directory.CreateTempSubdirectory("scheduler-infra-");
    try
    {
        // 1. Atomic async preferences save round-trip
        var prefsPath = Path.Combine(tempDir.FullName, "prefs.json");
        var store = new AppPreferencesStore(prefsPath);
        await store.SaveAsync(new AppPreferences { NotificationSeconds = 12, TimelinePixelsPerHour = 88.5 });
        var loaded = store.Load();
        Assert(loaded.NotificationSeconds == 12 && Math.Abs(loaded.TimelinePixelsPerHour - 88.5) < 0.01, "Async prefs round-trip failed");
        Assert(!File.Exists(prefsPath + ".tmp"), "Atomic temp file should be moved away");

        // 2. Culture-aware formatting
        var i18n = new LocalizationService();
        i18n.SetLanguage(LanguageMode.ZhCn);
        var zhDate = i18n.FormatDate(new DateOnly(2026, 12, 24));
        var zhDt = i18n.FormatDateTime(new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.FromHours(8)));
        Assert(zhDate.Contains("2026") && zhDate.Contains("12") && zhDate.Contains("24"), $"Unexpected zh date: {zhDate}");
        Assert(!string.IsNullOrWhiteSpace(zhDt), "Empty formatted datetime");
        i18n.SetLanguage(LanguageMode.EnUs);
        var enDate = i18n.FormatDate(new DateOnly(2026, 12, 24));
        Assert(enDate.Contains("2026") && enDate.Contains("12") && enDate.Contains("24"), $"Unexpected en date: {enDate}");

        // 3. Stale token cleanup deletes old files while keeping fresh ones
        var stale = Path.Combine(tempDir.FullName, "daemon-ready-stale.json");
        var fresh = Path.Combine(tempDir.FullName, "daemon-ready-fresh.json");
        await File.WriteAllTextAsync(stale, "{}");
        await File.WriteAllTextAsync(fresh, "{}");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-10));
        DaemonProcessManager.CleanupStaleTokenFiles(tempDir.FullName, TimeSpan.FromMinutes(5));
        Assert(!File.Exists(stale), "Stale daemon token file must be deleted");
        Assert(File.Exists(fresh), "Fresh daemon token file must be preserved");
    }
    finally
    {
        try { tempDir.Delete(true); } catch (IOException) { }
    }
}

sealed class TestClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
}
