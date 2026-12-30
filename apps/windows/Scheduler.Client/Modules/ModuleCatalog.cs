using System.Text.Json;

namespace Scheduler.Client.Modules;

public sealed record ModuleEntry(PluginPackage Package, bool Installed, bool Enabled)
{
    public string Id => Package.Id;
    public PluginManifest Manifest => Package.Manifest;
}

public sealed record PluginRoute(ModuleEntry Module, PluginPage Page)
{
    public string Tag => "plugin/" + Module.Id + "/" + Page.Key;
    public string Label(bool zh) => zh && Page.TitleZh != null ? Page.TitleZh : Page.Title;
}

/// <summary>
/// Installed packages are immutable, content-addressed blobs. The atomic registry, also read by
/// the Windows daemon, is the commit point. Removing a package never removes preferences or user data.
/// </summary>
public sealed class ModuleCatalog
{
    private sealed record Registration(bool Enabled, string Digest, bool Importer);
    private sealed record CatalogFile(int Schema, Guid Revision, Dictionary<string, Registration> Installed);
    private const int MaxInstalled = 48;
    private readonly string _directory;
    private readonly string _catalogPath;
    private readonly string _packages;
    private readonly string _settings;
    private CatalogFile _state = new(1, Guid.Empty, new());
    private readonly Dictionary<string, PluginPackage> _packagesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginSession> _sessions = new(StringComparer.Ordinal);
    private static readonly IReadOnlyList<PluginPackage> Bundles = PluginPackage.Bundled;

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Scheduler", "modules");
    public bool IsReadOnly { get; private set; }
    public Guid Revision => _state.Revision;
    public event Action? Changed;
    public IEnumerable<string> Damaged => _state.Installed.Keys.Where(id => !_packagesById.ContainsKey(id));
    public IEnumerable<ModuleEntry> Entries => Bundles
        .Concat(_packagesById.Values.Where(p => !p.IsBundled).OrderBy(p => p.Manifest.Name, StringComparer.OrdinalIgnoreCase))
        .Select(p => new ModuleEntry(p, _state.Installed.ContainsKey(p.Id), Enabled(p.Id)));
    public IEnumerable<ModuleEntry> Importers => Entries.Where(m => m.Enabled && m.Manifest.Importer != null);
    public IEnumerable<PluginRoute> Routes => Entries.Where(m => m.Enabled)
        .SelectMany(m => m.Manifest.Pages.Select(page => new PluginRoute(m, page)));

    public ModuleCatalog(string? directory = null)
    {
        _directory = Path.GetFullPath(directory ?? DefaultDirectory);
        _catalogPath = Path.Combine(_directory, "catalog.json");
        _packages = Path.Combine(_directory, "packages");
        _settings = Path.Combine(_directory, "settings");
        Reload();
    }

    public bool Enabled(string id) => _state.Installed.TryGetValue(id, out var r) &&
        r.Enabled && _packagesById.ContainsKey(id);

    public bool IsCurrent(PluginPackage package) => Enabled(package.Id)
        && _packagesById[package.Id].Digest == package.Digest;

    public void StartSession(PluginPackage package, IEnumerable<System.Net.Cookie> cookies)
    {
        RequireCurrent(package);
        if (package.Manifest.LoginUrl == null) throw new PluginException("Permissions");
        var session = new PluginSession(package, cookies);
        Logout(package);
        _sessions.Add(package.Digest, session);
    }

    public void Logout(PluginPackage package)
    {
        if (_sessions.Remove(package.Digest, out var session)) session.Revoke();
    }

    public bool HasSession(PluginPackage package) => CurrentSession(package) != null;
    internal PluginSession? CurrentSession(PluginPackage package) => _sessions.GetValueOrDefault(package.Digest);

    private void DropInactiveSessions()
    {
        var enabled = Entries.Where(e => e.Enabled).Select(e => e.Package.Digest).ToHashSet();
        foreach (var key in _sessions.Keys.Where(k => !enabled.Contains(k)).ToList())
            if (_sessions.Remove(key, out var old)) old.Revoke();
    }

    // Long-lived pages must recheck the on-disk registration before using a package.
    // Another Scheduler instance may have disabled, uninstalled or updated it.
    internal void RequireCurrent(PluginPackage package)
    {
        if (!IsCurrent(package)) throw new PluginException("Missing");
        try
        {
            CheckRevision();
            if (!HasBlob(package)) throw new PluginException("Missing");
        }
        catch (Exception ex) when (ex is not PluginException && IsStorageError(ex))
        { throw new PluginException("Storage", ex); }
    }

    public void Refresh()
    {
        Reload();
        DropInactiveSessions();
        Changed?.Invoke();
    }

    private void Reload()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_packages);
            using var guard = Lock();
            var initial = !File.Exists(_catalogPath);
            // A lost catalog must never silently restore sharing. Mark the lock file only
            // after the first successful commit so a failed first launch can still retry.
            if (initial && (guard.Length != 0 || Revision != Guid.Empty)) throw new PluginException("Storage");
            var state = initial ? new CatalogFile(1, Guid.NewGuid(), new()) : ReadCatalog();
            var repair = false;
            var packages = new Dictionary<string, PluginPackage>(StringComparer.Ordinal);
            foreach (var bundle in Bundles)
            {
                // A missing registration is an intentional uninstall, including after upgrades.
                if (!initial && !state.Installed.ContainsKey(bundle.Id)) continue;
                var active = initial || state.Installed[bundle.Id].Enabled;
                var registration = Register(bundle, active);
                if (initial || registration != state.Installed[bundle.Id])
                {
                    Stage(bundle);
                    state.Installed[bundle.Id] = registration;
                    repair = true;
                }
                else if (!HasBlob(bundle)) continue;
                packages.Add(bundle.Id, bundle);
            }
            foreach (var (id, reg) in state.Installed)
            {
                if (id.StartsWith("scheduler.", StringComparison.Ordinal)) continue;
                try
                {
                    var pkg = PluginPackage.Read(ReadSmallFile(BlobPath(reg.Digest), PluginPackage.MaxBytes));
                    if (pkg.Digest == reg.Digest && pkg.Id == id && (pkg.Manifest.Importer != null) == reg.Importer)
                        packages.Add(pkg.Id, pkg);
                }
                catch (Exception e) when (IsStorageError(e)) { /* quarantine just this entry */ }
            }
            if (initial || repair)
            {
                state = state with { Revision = Guid.NewGuid() };
                Commit(state);
            }
            if (guard.Length == 0)
            {
                guard.WriteByte(1);
                guard.Flush(true);
            }
            _state = state;
            _packagesById.Clear();
            foreach (var item in packages) _packagesById.Add(item.Key, item.Value);
            IsReadOnly = false;
        }
        catch (Exception e) when (IsStorageError(e))
        {
            // Never recreate a malformed catalog from defaults. In particular, do not re-enable sharing.
            IsReadOnly = true;
            _state = new CatalogFile(1, Guid.Empty, new());
            _packagesById.Clear();
        }
    }

    public void SetEnabled(string id, bool enabled)
    {
        if (!_packagesById.TryGetValue(id, out var pkg)) throw new PluginException("Missing");
        if (Enabled(id) == enabled) return;
        if (enabled && !HasBlob(pkg)) throw new PluginException("Missing");
        Change(id, pkg, enabled);
    }

    public void Restore(string id)
    {
        var pkg = Bundles.FirstOrDefault(p => p.Id == id) ?? throw new PluginException("Missing");
        Change(id, pkg, true);
    }

    public void Install(PluginPackage reviewed)
    {
        // Re-use the bytes whose digest was displayed, not a path that may have changed during review.
        var pkg = PluginPackage.Read(reviewed.Bytes);
        if (_packagesById.TryGetValue(pkg.Id, out var old) &&
            Version.Parse(pkg.Manifest.Version) <= Version.Parse(old.Manifest.Version))
            throw new PluginException("Older");
        // Updates of disabled plugins must not turn them back on.
        Change(pkg.Id, pkg, !_state.Installed.TryGetValue(pkg.Id, out var r) || r.Enabled);
    }

    public void Remove(string id)
    {
        if (!_state.Installed.ContainsKey(id)) throw new PluginException("Missing");
        Change(id, null, false);
    }

    private void Change(string id, PluginPackage? pkg, bool enabled)
    {
        if (IsReadOnly) throw new PluginException("Storage");
        using (var guard = Lock())
        {
            CheckRevision();
            var installed = new Dictionary<string, Registration>(_state.Installed);
            var previous = installed.GetValueOrDefault(id);
            if (pkg is null) installed.Remove(id);
            else
            {
                installed[id] = Register(pkg, enabled);
                if (installed.Count > MaxInstalled) throw new PluginException("Limit");
                if (previous?.Digest != pkg.Digest || !_packagesById.ContainsKey(id))
                    Stage(pkg);
            }
            var next = new CatalogFile(1, Guid.NewGuid(), installed);
            Commit(next);
            _state = next;
            if (pkg != null) _packagesById[id] = pkg;
            else _packagesById.Remove(id);
            if (previous != null && !installed.Values.Any(r => r.Digest == previous.Digest))
                TryDelete(BlobPath(previous.Digest));
        }
        DropInactiveSessions();
        Changed?.Invoke();
    }

    public Dictionary<string, string> GetSettings(PluginPackage package)
    {
        if (!IsCurrent(package)) throw new PluginException("Missing");
        var path = SettingsPath(package.Id);
        var result = package.Manifest.Settings.ToDictionary(f => f.Key, f => f.Default, StringComparer.Ordinal);
        if (!File.Exists(path)) return result;
        Dictionary<string, string> values;
        try
        {
            values = JsonSerializer.Deserialize<Dictionary<string, string>>(ReadSmallFile(path, 512 * 1024), PluginSchema.Json)
                ?? throw new PluginException("Storage");
        }
        catch (Exception e) when (IsStorageError(e))
        {
            throw new PluginException("Settings", e);
        }
        foreach (var field in package.Manifest.Settings)
            if (values.TryGetValue(field.Key, out var value) && field.Accepts(value)) result[field.Key] = value;
        return result;
    }

    public void SaveSettings(PluginPackage package, IReadOnlyDictionary<string, string> values)
    {
        if (IsReadOnly || !IsCurrent(package)) throw new PluginException("Changed");
        CheckFields(package.Manifest.Settings, values);
        using var guard = Lock();
        CheckRevision();
        Directory.CreateDirectory(_settings);
        AtomicWrite(SettingsPath(package.Id), JsonSerializer.SerializeToUtf8Bytes(values, PluginSchema.Json));
    }

    internal static void CheckFields(PluginField[] fields, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count != fields.Length || fields.Any(f => !values.TryGetValue(f.Key, out var v) || !f.Accepts(v)))
            throw new PluginException("Input");
    }

    private static bool IsStorageError(Exception e) =>
        e is IOException or UnauthorizedAccessException or JsonException or PluginException or InvalidDataException;

    private void CheckRevision()
    {
        if (ReadCatalog().Revision != _state.Revision) throw new PluginException("Changed");
    }

    private CatalogFile ReadCatalog()
    {
        var state = JsonSerializer.Deserialize<CatalogFile>(ReadSmallFile(_catalogPath, 32 * 1024), PluginSchema.Json);
        if (state is not { Schema: 1, Installed: not null } || state.Revision == Guid.Empty ||
            state.Installed.Count > MaxInstalled ||
            state.Installed.Any(kv => !PluginSchema.ValidId(kv.Key) || kv.Value?.Digest is not { Length: 64 } digest ||
                !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new PluginException("Storage");
        return state;
    }

    private FileStream Lock() => new(Path.Combine(_directory, "write.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    private string BlobPath(string digest) => Path.Combine(_packages, digest + ".schedplugin");
    private string SettingsPath(string id) => Path.Combine(_settings, "plugin-" + id + ".json");
    private static Registration Register(PluginPackage p, bool enabled) =>
        new(enabled, p.Digest, p.Manifest.Importer != null);
    private void Commit(CatalogFile next) => AtomicWrite(_catalogPath, JsonSerializer.SerializeToUtf8Bytes(next, PluginSchema.Json));
    private void Stage(PluginPackage p)
    {
        if (!HasBlob(p)) AtomicWrite(BlobPath(p.Digest), p.Bytes);
    }

    private bool HasBlob(PluginPackage p)
    {
        try { return ReadSmallFile(BlobPath(p.Digest), PluginPackage.MaxBytes).AsSpan().SequenceEqual(p.Bytes); }
        catch (Exception e) when (IsStorageError(e)) { return false; }
    }

    private static byte[] ReadSmallFile(string path, int limit)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (f.Length <= 0 || f.Length > limit) throw new PluginException("Storage");
        var bytes = new byte[(int)f.Length];
        f.ReadExactly(bytes);
        return bytes;
    }

    private static void AtomicWrite(string path, ReadOnlySpan<byte> bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { TryDelete(temp); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* unreferenced, never activated */ }
    }
}
