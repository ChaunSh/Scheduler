using Scheduler.Client.Modules;
using Microsoft.UI.Dispatching;
using Scheduler.Client.Models;

namespace Scheduler.App.Services;

public readonly record struct MailSyncSummary(int AccountCount, int SyncedCount, int ExcludedCount, int ScannedCount);

// Runs only while this Windows client (including its tray icon) is alive.
// Manual actions share the same gates as timer ticks.
public sealed class MaintenanceService : IDisposable
{
    private readonly AppWindowContext _ctx;
    private readonly DispatcherQueueTimer _timer;
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _disposed;
    private DateTimeOffset _canvas, _mail, _cleanup;
    private bool _busyCanvas, _busyMail, _busyCleanup;
    private CancellationTokenSource? _mailTask, _canvasTask;

    public void ApplyModules()
    {
        if (!_ctx.Modules.Enabled(ModuleIds.Mail)) _mailTask?.Cancel();
        if (!_ctx.Modules.Enabled(ModuleIds.Canvas)) _canvasTask?.Cancel();
    }
    private DateOnly _today = DateOnly.FromDateTime(DateTime.Today);
    public bool IsMailSyncing => _busyMail;
    public event Action? MailSyncStateChanged;

    public MaintenanceService(AppWindowContext ctx)
    {
        _ctx = ctx;
        _timer = ctx.Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMinutes(1);
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        _canvas = _mail = DateTimeOffset.UtcNow;
        _timer.Start();
    }

    private void Tick()
    {
        if (_ctx.Api == null || _stop.IsCancellationRequested) return;
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (today != _today)
        {
            _today = today;
            _ = _ctx.RefreshCacheAsync();
        }
        var now = DateTimeOffset.UtcNow;
        var p = _ctx.Preferences;
        if (_ctx.Modules.Enabled(ModuleIds.Canvas) && !_busyCanvas && p.AutoCanvasMinutes > 0 && (now - _canvas).TotalMinutes >= p.AutoCanvasMinutes &&
            !string.IsNullOrWhiteSpace(p.CanvasFeedUrl))
            _ = AutomaticAsync(() => CanvasAsync(p.CanvasFeedUrl, _ctx.CanvasTimeZoneId), "Canvas");
        if (_ctx.Modules.Enabled(ModuleIds.Mail) && !_busyMail && p.AutoMailMinutes > 0 && (now - _mail).TotalMinutes >= p.AutoMailMinutes)
            _ = AutomaticAsync(async () =>
            {
                var summary = await MailAsync();
                if (summary.SyncedCount > 0 || summary.ExcludedCount > 0)
                    _ctx.Notify(_ctx.I18n.Format("Ai.SyncedMailCount", summary.AccountCount, summary.SyncedCount, summary.ExcludedCount));
            }, _ctx.I18n.Get("Settings.MailTab"));
        if (_ctx.Modules.Enabled(ModuleIds.Mail) && !_busyCleanup && p.AutoCleanup && (now - _cleanup).TotalHours >= 1 &&
            (p.LastCleanup == null || (now - p.LastCleanup.Value).TotalDays >= 1))
            _ = AutomaticAsync(() => CleanupAsync(p.RetentionDays), _ctx.I18n.Get("Settings.CacheTab"));
    }

    private async Task AutomaticAsync(Func<Task> action, string label)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_stop.IsCancellationRequested)
                _ctx.Notify(_ctx.I18n.Format("Notice.AutoTaskFailed", label), true);
        }
    }

    private void RequireAvailable(bool busy)
    {
        if (busy || _ctx.Api == null)
            throw new InvalidOperationException(_ctx.I18n.Get("Notice.TaskBusyOrUnavailable"));
    }

    public async Task<CanvasSyncReportDto> CanvasAsync(string url, string zone)
    {
        RequireAvailable(_busyCanvas || !_ctx.Modules.Enabled(ModuleIds.Canvas));
        if (_disposed) throw new OperationCanceledException();
        using var task = _canvasTask = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var ct = task.Token;
        _busyCanvas = true;
        try
        {
            var report = await _ctx.Api!.SyncCanvasUrlAsync(url, zone, ct);
            if (!ct.IsCancellationRequested && !_disposed)
                await _ctx.RefreshCacheAsync();
            return report;
        }
        finally { _canvasTask = null; _canvas = DateTimeOffset.UtcNow; _busyCanvas = false; }
    }

    public async Task<MailSyncSummary> MailAsync()
    {
        RequireAvailable(_busyMail || !_ctx.Modules.Enabled(ModuleIds.Mail));
        if (_disposed) throw new OperationCanceledException();
        using var task = _mailTask = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var ct = task.Token;
        _busyMail = true;
        var syncedAny = false;
        var synced = 0;
        var excluded = 0;
        var scanned = 0;
        try
        {
            MailSyncStateChanged?.Invoke();
            var days = _ctx.Preferences.MailRetentionDays;
            var accounts = await _ctx.Api!.ListMailAccountsAsync(ct);
            var failures = new List<Exception>();
            foreach (var account in accounts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await _ctx.Api.SyncMailAccountAsync(account.Id, days, ct);
                    syncedAny = true;
                    synced += outcome.PassedFilter;
                    excluded += outcome.SkippedFilter;
                    scanned += outcome.ScannedMessages;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failures.Add(new InvalidOperationException($"{account.Email} — {ex.Message}", ex));
                }
            }
            if (syncedAny && !ct.IsCancellationRequested && !_disposed)
                await _ctx.RefreshCacheAsync();
            if (failures.Count == 1) throw failures[0];
            if (failures.Count > 1) throw new AggregateException(failures);
            return new MailSyncSummary(accounts.Count, synced, excluded, scanned);
        }
        finally
        {
            _mailTask = null;
            _mail = DateTimeOffset.UtcNow;
            _busyMail = false;
            if (!_disposed) MailSyncStateChanged?.Invoke();
        }
    }

    public async Task<CleanupReportDto> CleanupAsync(int days)
    {
        RequireAvailable(_busyCleanup || !_ctx.Modules.Enabled(ModuleIds.Mail));
        if (_disposed) throw new OperationCanceledException();
        var ct = _stop.Token;
        _busyCleanup = true;
        try
        {
            var result = await _ctx.Api!.RunCleanupAsync(days, ct);
            _ctx.Preferences.LastCleanup = DateTimeOffset.UtcNow;
            _ctx.SavePreferences();
            return result;
        }
        finally { _cleanup = DateTimeOffset.UtcNow; _busyCleanup = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }
}
