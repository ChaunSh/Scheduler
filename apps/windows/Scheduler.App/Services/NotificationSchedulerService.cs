using Scheduler.Client.Models;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Scheduler.Client.Notifications;

namespace Scheduler.App.Services;

/// <summary>
/// Periodically evaluates due entity reminders and dispatches Windows App SDK AppNotifications,
/// gracefully falling back to in-window teaching tips when running unpackaged without COM registration.
/// </summary>
public sealed class NotificationSchedulerService : IDisposable
{
    private readonly AppWindowContext _ctx;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly HashSet<string> _firedKeys = [];
    private readonly Queue<(string Key, DateTimeOffset Fired)> _recent = [];
    private long _planVersion = -1;
    private Dictionary<Guid, List<int>> _courses = [], _exams = [], _activities = [], _personal = [];
    private int[] _offsets = [];
    private bool _appNotificationsRegistered;
    private bool _checking, _disposed;

    public event Action<string, string>? FallbackToastRaised;

    public NotificationSchedulerService(AppWindowContext ctx, DispatcherQueue dispatcher)
    {
        _ctx = ctx;
        _dispatcher = dispatcher;

        try
        {
            AppNotificationManager.Default.Register();
            _appNotificationsRegistered = true;
        }
        catch
        {
            // Unpackaged launches without toast identity degrade cleanly to in-app teaching tips.
            _appNotificationsRegistered = false;
        }

        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(30);
        _timer.Tick += async (_, _) => await CheckAndDispatchAsync();
    }

    public void Start() { _timer.Start(); _ = CheckAndDispatchAsync(); }

    public async Task CheckAndDispatchAsync()
    {
        if (_checking || _disposed || _ctx.Api is not { } api) return;
        _checking = true;
        try
        {
            var now = DateTimeOffset.Now;
            while (_recent.TryPeek(out var entry) && now - entry.Fired > TimeSpan.FromDays(1))
                _firedKeys.Remove(_recent.Dequeue().Key);
            if (_planVersion != _ctx.SnapshotVersion)
            {
                _courses = _ctx.Courses.ToDictionary(c => c.Id, c => c.RemindersMinutes);
                _exams = _ctx.Exams.ToDictionary(e => e.Id, e => e.RemindersMinutes);
                _activities = _ctx.Activities.ToDictionary(a => a.Id, a => a.RemindersMinutes);
                _personal = _ctx.PersonalEvents.ToDictionary(p => p.Id, p => p.RemindersMinutes);
                _offsets = _courses.Values.Concat(_exams.Values).Concat(_activities.Values).Concat(_personal.Values)
                    .SelectMany(v => v).Distinct().ToArray();
                _planVersion = _ctx.SnapshotVersion;
            }
            var days = new List<EvaluatedDayDto>();
            foreach (var (start, end) in ReminderSchedulePlanner.QueryRanges(now, _offsets))
            {
                var range = await _ctx.ReadBackgroundRangeAsync(start, end);
                if (_disposed || api != _ctx.Api || _planVersion != _ctx.SnapshotVersion) return;
                days.AddRange(range);
            }
            // Canvas uses absolute timestamps and may be in another time zone.
            var due = ReminderSchedulePlanner.ComputeDueReminders(
                now,
                TimeSpan.FromMinutes(2),
                days,
                _courses, _exams, _activities, _personal,
                _firedKeys, _ctx.Preferences.CanvasReminderOverrides, TimeZoneInfo.Local, _ctx.I18n,
                _ctx.CanvasDeadlines);

            foreach (var r in due)
            {
                _firedKeys.Add(r.Key);
                _recent.Enqueue((r.Key, now));
                ShowNotification(r.Title, r.Body);
            }
        }
        catch
        {
            // Keep scheduler resilient to transient daemon restarts.
        }
        finally { _checking = false; }
    }

    private void ShowNotification(string title, string body)
    {
        if (_appNotificationsRegistered)
        {
            try
            {
                var notif = new AppNotificationBuilder()
                    .AddText(title)
                    .AddText(body)
                    .BuildNotification();
                AppNotificationManager.Default.Show(notif);
                return;
            }
            catch
            {
                // Fall back to in-window teaching tip.
            }
        }
        FallbackToastRaised?.Invoke(title, body);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        if (_appNotificationsRegistered)
        {
            try { AppNotificationManager.Default.Unregister(); } catch { }
        }
    }
}
