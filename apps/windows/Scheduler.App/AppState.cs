using Scheduler.Client.Modules;
using Microsoft.UI.Dispatching;
using Scheduler.App.Services;
using Scheduler.Client.Layout;
using Scheduler.Client.Localization;
using Scheduler.Client.Models;
using Scheduler.Client.Services;

namespace Scheduler.App;

public sealed class AppWindowContext : IAsyncDisposable
{
    public DaemonProcessManager Daemon { get; } = new();
    public MaintenanceService Maintenance { get; private set; }
    public AppPreferencesStore PreferencesStore { get; }
    public ModuleCatalog Modules { get; }
    private readonly string? _databasePath;
    public AppPreferences Preferences { get; private set; }
    public LocalizationService I18n { get; } = new();
    public DaemonApiClient? Api { get; private set; }
    public DispatcherQueue Dispatcher { get; }

    public bool IsReady => Api is not null;
    public bool IsWsConnected { get; private set; }
    public bool IsConnecting { get; private set; }
    public string? LastConnectionError { get; private set; }

    public List<SemesterDto> Semesters { get; private set; } = [];
    public List<CourseDto> Courses { get; private set; } = [];
    public List<ExamDto> Exams { get; private set; } = [];
    public List<ActivityDto> Activities { get; private set; } = [];
    public List<HolidayDto> Holidays { get; private set; } = [];
    public List<CalendarDayOverrideDto> DayOverrides { get; private set; } = [];
    public List<CourseInstanceOverrideDto> InstanceOverrides { get; private set; } = [];
    public List<RecurrenceExceptionDto> RecurrenceExceptions { get; private set; } = [];
    public List<PersonalEventDto> PersonalEvents { get; private set; } = [];
    public int PendingPdfCount { get; private set; }
    public int PendingProposalCount { get; private set; }
    public int PendingConflictCount { get; private set; }
    public List<CanvasDeadlineDto> CanvasDeadlines { get; private set; } = [];
    public int UpcomingDdlCount { get; private set; }
    public string CanvasTimeZoneId => CanvasTimezoneOptions.ResolveIanaId(Preferences.CanvasTimezone);

    public event Action? DevicePaired;
    public event Action? MailSyncStateChanged;
    public event Action? StateRefreshed;
    public event Action<string, bool>? StatusMessage;
    public event Action<Guid>? RequestOpenAiTrace;
    public event Action<bool>? WsConnectionChanged;
    public event Action? ConnectionStateChanged;

    private readonly DispatcherQueueTimer _savePrefsTimer;
    private bool _prefsDirty;
    private long _prefsVersion;
    private bool _disposed;
    private long _cacheVersion;
    private readonly DispatcherQueueTimer _pushTimer;
    private CancellationTokenSource? _refreshRequest;
    public long SnapshotVersion { get; private set; }
    private BackgroundCalendarCache? _backgroundRanges;

    public Task<IReadOnlyList<EvaluatedDayDto>> ReadBackgroundRangeAsync(DateOnly start, DateOnly end)
    {
        var api = Api ?? throw new InvalidOperationException(I18n.Get("Notice.DaemonStopped"));
        if (!IsWsConnected) _backgroundRanges = null;
        _backgroundRanges ??= new((from, to) => api.EvaluateRangeAsync(from, to, includeGhosts: false, canvasTzid: CanvasTimeZoneId));
        return _backgroundRanges.ReadAsync(start, end);
    }

    public void SetCanvasTimeZone(string id)
    {
        if (Preferences.CanvasTimezone == id) return;
        Preferences.CanvasTimezone = id;
        SavePreferences();
        PublishCalendarChange();
    }

    private void PublishCalendarChange()
    {
        _backgroundRanges = null;
        SnapshotVersion++;
        var horizon = DateOnly.FromDateTime(DateTime.Today.AddDays(7));
        var zone = CanvasTimezoneOptions.ResolveTimeZoneInfo(Preferences.CanvasTimezone);
        UpcomingDdlCount = CanvasDeadlines.Count(d => !d.IsCompleted &&
            (d.DisplayDate <= horizon || CanvasDeadlineTime.DueDate(d, zone) <= horizon));
        StateRefreshed?.Invoke();
    }

    public AppWindowContext(DispatcherQueue dispatcher, string? dataDirectory = null)
    {
        Dispatcher = dispatcher;
        _databasePath = dataDirectory == null ? null : Path.Combine(dataDirectory, "scheduler.db");
        PreferencesStore = new AppPreferencesStore(dataDirectory == null ? null : Path.Combine(dataDirectory, "preferences.json"));
        Modules = new ModuleCatalog(dataDirectory == null ? null : Path.Combine(dataDirectory, "modules"));
        Maintenance = new(this);
        Preferences = PreferencesStore.Load();
        I18n.SetLanguage(Preferences.LanguageMode);
        I18n.LanguageChanged += () =>
        {
            Preferences.LanguageMode = I18n.Mode;
            ScheduleSavePreferences();
        };

        _pushTimer = Dispatcher.CreateTimer();
        _pushTimer.IsRepeating = false;
        _pushTimer.Interval = TimeSpan.FromMilliseconds(120);
        _pushTimer.Tick += (_, _) =>
        {
            if (_refreshRequest is not null)
            {
                _pushTimer.Start();
                return;
            }
            _ = RefreshCacheAsync();
        };

        _savePrefsTimer = Dispatcher.CreateTimer();
        _savePrefsTimer.Interval = TimeSpan.FromMilliseconds(300);
        _savePrefsTimer.IsRepeating = false;
        _savePrefsTimer.Tick += (_, _) => _ = PersistPreferencesAsync();
    }

    public void SavePreferences()
    {
        _prefsVersion++;
        _prefsDirty = true;
        _savePrefsTimer.Stop();
        _ = PersistPreferencesAsync();
    }

    public void ScheduleSavePreferences()
    {
        _prefsVersion++;
        _prefsDirty = true;
        _savePrefsTimer.Stop();
        _savePrefsTimer.Start();
    }

    public void FlushPreferences()
    {
        _savePrefsTimer.Stop();
        if (!_prefsDirty) return;
        try
        {
            PreferencesStore.Save(Preferences);
            _prefsDirty = false;
        }
        catch (Exception ex) { Notify(ex.Message, true); }
    }

    private async Task PersistPreferencesAsync()
    {
        if (!_prefsDirty) return;
        var version = _prefsVersion;
        try
        {
            await PreferencesStore.SaveAsync(Preferences);
            if (version == _prefsVersion) _prefsDirty = false;
        }
        catch (Exception ex) { if (version == _prefsVersion) Notify(ex.Message, true); }
    }

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        IsConnecting = true;
        LastConnectionError = null;
        ConnectionStateChanged?.Invoke();
        try
        {
            var ready = await Daemon.StartAsync(_databasePath, managedModules: true);
            if (_disposed) return;
            var api = new DaemonApiClient(Daemon.BaseUrl, ready.BearerToken);
            Api = api;
            var wasConnected = false;
            api.WsEventReceived += evt => OnWsEvent(api, evt);
            api.WsConnectionStateChanged += connected => Dispatcher.TryEnqueue(() =>
            {
                if (Api != api) return;
                IsWsConnected = connected;
                if (connected)
                {
                    LastConnectionError = null;
                    if (wasConnected) _pushTimer.Start(); // Catch up on pushes missed while disconnected.
                    wasConnected = true;
                }
                if (!connected && !Daemon.IsRunning)
                {
                    LastConnectionError = I18n.Get("Notice.DaemonStopped");
                    api.Dispose();
                    if (Api == api) Api = null;
                }
                WsConnectionChanged?.Invoke(connected);
                ConnectionStateChanged?.Invoke();
            });
            await RefreshCacheAsync(throwOnFailure: true);
            if (Api != api) return;
            api.StartWebSocketListener();
            Maintenance.MailSyncStateChanged += () =>
            {
                if (!_disposed && Api == api) MailSyncStateChanged?.Invoke();
            };
            MailSyncStateChanged?.Invoke();
            Maintenance.Start();
            IsConnecting = false;
            LastConnectionError = null;
            ConnectionStateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            Api?.Dispose();
            Api = null;
            await Daemon.DisposeAsync();
            IsConnecting = false;
            LastConnectionError = ex.Message;
            ConnectionStateChanged?.Invoke();
            throw;
        }
    }

    public async Task ReconnectAsync()
    {
        ++_cacheVersion;
        CancelRefresh();
        Maintenance.Dispose();
        Maintenance = new(this);
        Api?.Dispose();
        Api = null;
        IsWsConnected = false;
        await Daemon.DisposeAsync();
        await InitializeAsync();
    }

    private void OnWsEvent(DaemonApiClient source, DaemonWsEvent evt)
    {
        Dispatcher.TryEnqueue(() =>
        {
            if (Api != source) return;
            if (evt is ProposalCreatedWsEvent pc && Modules.Enabled(ModuleIds.Mail))
                Notify(I18n.Format("Notice.NewAiProposal", pc.SourceType), false);
            else if (evt is ConflictDetectedWsEvent cd)
                Notify(I18n.Format("Notice.SyncConflict", cd.EntityType), true);
            else if (evt is CanvasFeedSyncedWsEvent cf && Modules.Enabled(ModuleIds.Canvas))
                Notify(I18n.Format("Notice.CanvasFeedSynced", cf.InsertedCount, cf.UpdatedCount, cf.PreservedCompletedCount), false);

            if (evt is DevicePairedWsEvent)
            {
                DevicePaired?.Invoke();
                return;
            }
            if (evt is SyncCompletedWsEvent { AppliedOps: 0, AutoMergedOps: 0, QueuedConflicts: 0 })
                return;

            // Batch a burst of changes without postponing a busy feed indefinitely.
            if (!_pushTimer.IsRunning) _pushTimer.Start();
        });
    }

    private void CancelRefresh()
    {
        _pushTimer.Stop();
        _refreshRequest?.Cancel();
        _refreshRequest = null;
    }

    public async Task RefreshCacheAsync(bool throwOnFailure = false)
    {
        if (_disposed || Api is not { } api) return;
        // An explicit refresh after a write already covers queued notifications.
        var version = ++_cacheVersion;
        CancelRefresh();
        using var request = new CancellationTokenSource();
        _refreshRequest = request;
        try
        {
            var data = await api.GetDesktopSnapshotAsync(request.Token);
            if (version != _cacheVersion) return;
            // Keep pushes received after the request started. They may describe
            // writes made after the daemon took its snapshot.
            Semesters = data.Semesters;
            Courses = data.Courses;
            Exams = data.Exams;
            Activities = data.Activities;
            Holidays = data.Holidays;
            DayOverrides = data.DayOverrides;
            InstanceOverrides = data.InstanceOverrides;
            RecurrenceExceptions = data.RecurrenceExceptions;
            PersonalEvents = data.PersonalEvents;
            PendingProposalCount = data.PendingProposalCount;
            PendingPdfCount = data.PendingPdfCount;
            PendingConflictCount = data.PendingConflictCount;
            CanvasDeadlines = data.CanvasDeadlines;
            PublishCalendarChange();
        }
        catch (Exception ex)
        {
            if (version != _cacheVersion) return;
            if (throwOnFailure) throw;
            Notify(ex.Message, true);
        }
        finally
        {
            if (_refreshRequest == request) _refreshRequest = null;
        }
    }

    public void Notify(string message, bool isError = false)
        => StatusMessage?.Invoke(message, isError);

    public void JumpToAiTrace(Guid traceId)
        => RequestOpenAiTrace?.Invoke(traceId);

    public SemesterDto? FindSemester(Guid? id)
        => id.HasValue ? Semesters.FirstOrDefault(s => s.Id == id.Value) : null;

    public void DisposeSync()
    {
        if (_disposed) return;
        _disposed = true;
        ++_cacheVersion;
        FlushPreferences();
        Maintenance.Dispose();
        CancelRefresh();
        Api?.Dispose();
        Api = null;
        Daemon.KillSync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        ++_cacheVersion;
        FlushPreferences();
        Maintenance.Dispose();
        CancelRefresh();
        Api?.Dispose();
        Api = null;
        await Daemon.DisposeAsync();
    }
}
