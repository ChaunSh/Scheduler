using System.Globalization;
using System.Text.Json;
using Scheduler.Client.Models;

namespace Scheduler.Client.Localization;

public enum LanguageMode
{
    FollowSystem,
    ZhCn,
    EnUs
}

public sealed class AppPreferences
{
    public LanguageMode LanguageMode { get; set; } = LanguageMode.FollowSystem;
    public int ActiveStartHour { get; set; } = 8;
    public int ActiveEndHour { get; set; } = 22;
    public string? AccentHex { get; set; }
    private int _notificationSeconds = 5;
    public int NotificationSeconds
    {
        get => _notificationSeconds;
        set => _notificationSeconds = Math.Clamp(value, 1, 60);
    }
    public bool ShowGhostItems { get; set; } = true;
    public double TimelinePixelsPerHour { get; set; } = 64.0;
    public string CanvasFeedUrl { get; set; } = string.Empty;
    public string CanvasTimezone { get; set; } = string.Empty;
    public Dictionary<Guid, List<int>> CanvasReminderOverrides { get; set; } = [];
    public int AutoCanvasMinutes { get; set; }
    public int AutoMailMinutes { get; set; }
    private int _mailRetentionDays = 30;
    public int MailRetentionDays
    {
        get => _mailRetentionDays;
        set => _mailRetentionDays = Math.Clamp(value, 1, 3650);
    }
    public bool AutoCleanup { get; set; }
    public DateTimeOffset? LastCleanup { get; set; }
    public int RetentionDays { get; set; } = 14;
    public string OAuthRedirectUri { get; set; } = "http://localhost:0";
    public string ThunderbirdClientId { get; set; } = "9e5f94bc-e8a4-4e73-b8be-63364c29d753";
    // M5 Desktop Companion Floating Widget & System Tray preferences
    public bool WidgetVisible { get; set; }
    public bool WidgetAlwaysOnTop { get; set; } = true;
    public bool WidgetLockedClickThrough { get; set; }
    public bool WidgetCompactMode { get; set; }
    public double WidgetOpacity { get; set; } = 0.88;
    public int? WidgetX { get; set; }
    public int? WidgetY { get; set; }
    public bool CloseToTray { get; set; } = true;
    public string? CourseImporterId { get; set; }
    public string SisPortalUrl { get; set; } = "https://sisp.hkust-gz.edu.cn/gzsisp/signon.html";
}

public sealed class AppPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _commitLock = new();
    private long _nextRevision;
    private long _committedRevision;

    public AppPreferencesStore(string? filePath = null)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _filePath = filePath;
        }
        else
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Scheduler");
            Directory.CreateDirectory(dir);
            _filePath = Path.Combine(dir, "preferences.json");
        }
    }

    public AppPreferences Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var raw = File.ReadAllText(_filePath);
                var prefs = JsonSerializer.Deserialize<AppPreferences>(raw, JsonOpts) ?? new AppPreferences();
                // Older or hand-edited files can contain nulls and invalid control indices.
                if (!Enum.IsDefined(prefs.LanguageMode)) prefs.LanguageMode = LanguageMode.FollowSystem;
                prefs.ActiveStartHour = Math.Clamp(prefs.ActiveStartHour, 0, 22);
                prefs.ActiveEndHour = Math.Clamp(prefs.ActiveEndHour, prefs.ActiveStartHour + 2, 24);
                prefs.TimelinePixelsPerHour = Layout.TimelineLayoutCalculator.ClampZoom(prefs.TimelinePixelsPerHour);
                prefs.WidgetOpacity = Widget.Win32WidgetStyleHelper.ClampOpacity(prefs.WidgetOpacity);
                prefs.CanvasFeedUrl ??= string.Empty;
                prefs.CanvasTimezone = prefs.CanvasTimezone?.Trim() ?? string.Empty;
                prefs.CanvasReminderOverrides ??= [];
                foreach (var (id, minutes) in prefs.CanvasReminderOverrides)
                    prefs.CanvasReminderOverrides[id] = minutes?.Where(m => m >= 0).Distinct().ToList() ?? [];
                if (prefs.RetentionDays <= 0)
                {
                    prefs.AutoCleanup = false;
                    prefs.RetentionDays = 14;
                }
                if (string.IsNullOrWhiteSpace(prefs.SisPortalUrl) ||
                    !Uri.TryCreate(prefs.SisPortalUrl, UriKind.Absolute, out var sisUri) ||
                    (sisUri.Scheme != Uri.UriSchemeHttp && sisUri.Scheme != Uri.UriSchemeHttps))
                {
                    prefs.SisPortalUrl = "https://sisp.hkust-gz.edu.cn/gzsisp/signon.html";
                }
                return prefs;
            }
        }
        catch
        {
            // Fall back safely to defaults when preferences file is corrupt.
        }
        return new AppPreferences();
    }

    // Snapshot on the caller's thread. UI changes may mutate nested dictionaries
    // immediately after this method yields. Only the short atomic rename is serialized.
    public async Task SaveAsync(AppPreferences prefs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var revision = Interlocked.Increment(ref _nextRevision);
        var json = JsonSerializer.Serialize(prefs, JsonOpts);
        var tmp = NewTemporaryPath();
        try
        {
            await File.WriteAllTextAsync(tmp, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Commit(tmp, revision);
        }
        finally { File.Delete(tmp); }
    }

    public void Save(AppPreferences prefs)
    {
        var revision = Interlocked.Increment(ref _nextRevision);
        var tmp = NewTemporaryPath();
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(prefs, JsonOpts));
            Commit(tmp, revision);
        }
        finally { File.Delete(tmp); }
    }

    private string NewTemporaryPath()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        return $"{_filePath}.{Guid.NewGuid():N}.tmp";
    }

    private void Commit(string tmp, long revision)
    {
        lock (_commitLock)
        {
            // A shutdown flush must win over any earlier in-flight save.
            if (revision <= _committedRevision) return;
            File.Move(tmp, _filePath, overwrite: true);
            _committedRevision = revision;
        }
    }
}

public sealed class LocalizationService
{
    private LanguageMode _mode = LanguageMode.FollowSystem;
    public event Action? LanguageChanged;

    public LanguageMode Mode => _mode;

    public string EffectiveCulture => _mode switch
    {
        LanguageMode.ZhCn => "zh-CN",
        LanguageMode.EnUs => "en-US",
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh-CN"
            : "en-US"
    };

    public bool IsChinese => EffectiveCulture == "zh-CN";

    public CultureInfo CurrentCultureInfo => CultureInfo.GetCultureInfo(EffectiveCulture);

    public string FormatDate(DateOnly date)
        => date.ToString("d", CurrentCultureInfo);

    public string FormatMonthDay(DateOnly date)
        => date.ToString("m", CurrentCultureInfo);

    public string FormatDateTime(DateTimeOffset dateTime)
        => dateTime.ToLocalTime().ToString("g", CurrentCultureInfo);

    public string FormatTime(TimeOnly time)
        => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    public void SetLanguage(LanguageMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        LanguageChanged?.Invoke();
    }

    public string Get(string key)
    {
        var dict = IsChinese ? ZhCn : EnUs;
        if (dict.TryGetValue(key, out var val)) return val;
        if (EnUs.TryGetValue(key, out var fallback)) return fallback;
        return key;
    }

    public string Format(string key, params object[] args)
        => string.Format(CurrentCultureInfo, Get(key), args);

    public string WeekdayLetter(RustWeekday wd) => WeekdayShort(wd);
    public string WeekdayShort(RustWeekday wd) => Get($"Weekday.{wd}");

    // Read the same RESW payload in WinUI, the tray and the headless client tests.
    private static readonly Dictionary<string, string> EnUs = Load("en-US");
    private static readonly Dictionary<string, string> ZhCn = Load("zh-CN");

    private static Dictionary<string, string> Load(string culture)
    {
        using var stream = typeof(LocalizationService).Assembly.GetManifestResourceStream($"Strings.{culture}.resw")
            ?? throw new InvalidOperationException($"Missing resources for {culture}");
        return System.Xml.Linq.XDocument.Load(stream).Root!.Elements("data").ToDictionary(
            e => e.Attribute("name")!.Value.Replace('_', '.'),
            e => e.Element("value")!.Value,
            StringComparer.Ordinal);
    }
}
