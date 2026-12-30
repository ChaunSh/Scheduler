using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using Scheduler.Client.Models;

namespace Scheduler.Client.Services;

public sealed class DaemonProcessManager : IAsyncDisposable
{
    private Process? _process;
    private SafeFileHandle? _jobHandle;

    public DaemonReadyPayloadDto? ReadyInfo { get; private set; }
    public string BaseUrl => ReadyInfo is null ? string.Empty : $"http://{ReadyInfo.LoopbackAddr}";
    public string WsUrl => ReadyInfo is null ? string.Empty : $"ws://{ReadyInfo.LoopbackAddr}/ws/events";
    public string BearerToken => ReadyInfo?.BearerToken ?? string.Empty;
    public bool IsRunning => _process is { HasExited: false } && ReadyInfo is not null;

    public static string? LocateDaemonExecutable()
    {
        var envPath = Environment.GetEnvironmentVariable("SCHEDULER_DAEMON_EXE");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "win-daemon.exe"),
            Path.Combine(baseDir, "daemon", "win-daemon.exe")
        };

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "target", "debug", "win-daemon.exe"));
            candidates.Add(Path.Combine(dir.FullName, "target", "release", "win-daemon.exe"));
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<DaemonReadyPayloadDto> StartAsync(
        string? dbPath = null,
        int loopbackPort = 0,
        int lanPort = 0,
        bool enableMdns = true,
        CancellationToken cancellationToken = default,
        bool managedModules = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsRunning && ReadyInfo is not null)
            return ReadyInfo;
        if (_process is { HasExited: false })
            throw new InvalidOperationException("Daemon startup is already in progress.");
        _process?.Dispose();
        _process = null;
        ReadyInfo = null;

        var exe = LocateDaemonExecutable()
            ?? throw new FileNotFoundException(
                "Could not locate win-daemon.exe. Build it with `cargo build -p win-daemon` or set SCHEDULER_DAEMON_EXE.");

        var effectiveDb = dbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Scheduler",
            "scheduler.db");
        var dbDir = Path.GetDirectoryName(effectiveDb);
        if (!string.IsNullOrWhiteSpace(dbDir))
        {
            Directory.CreateDirectory(dbDir);
            CleanupStaleTokenFiles(dbDir);
        }

        var args = new List<string>
        {
            "--db", effectiveDb,
            "--port", loopbackPort.ToString(),
            "--lan-port", lanPort.ToString()
        };
        if (!enableMdns) args.Add("--no-mdns");
        if (managedModules) args.Add("--managed-modules");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start daemon process: {exe}");
        _process = process;
        try
        {
            // The daemon emits its ready payload on stdout. Keep the session token
            // in the redirected pipe rather than duplicating it in a JSON file.
            var stderr = new Queue<string>();
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is not { } line) return;
                lock (stderr)
                {
                    if (stderr.Count >= 10) stderr.Dequeue();
                    stderr.Enqueue(line);
                }
            };
            process.BeginErrorReadLine();
            while (await process.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token) is { } line)
            {
                if (!line.TrimStart().StartsWith('{')) continue;
                DaemonReadyPayloadDto? ready;
                try { ready = JsonSerializer.Deserialize<DaemonReadyPayloadDto>(line, DaemonJson.Options); }
                catch (JsonException) { continue; }
                if (ready?.Event != "daemon_ready" || string.IsNullOrWhiteSpace(ready.BearerToken)) continue;
                timeout.Token.ThrowIfCancellationRequested();
                if (managedModules && ready.ModuleApi != 1)
                    throw new InvalidOperationException("This version of Scheduler requires the matching win-daemon.exe (module API v1).");
                if (_process != process || process.HasExited) break;
                ReadyInfo = ready;
                AttachKillOnJobClose(process);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is not null) { }
                    }
                    catch
                    {
                        // Ignore stream close on daemon exit.
                    }
                });
                return ready;
            }
            await process.WaitForExitAsync(timeout.Token);
            string detail;
            lock (stderr) detail = string.Join(Environment.NewLine, stderr);
            throw new InvalidOperationException($"win-daemon exited prematurely ({process.ExitCode}). {detail}");
        }
        catch
        {
            if (_process == process) await DisposeAsync();
            throw;
        }
    }

    public static void CleanupStaleTokenFiles(string directory, TimeSpan? maxAge = null)
    {
        try
        {
            var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromMinutes(5));
            foreach (var file in Directory.EnumerateFiles(directory, "daemon-ready-*.json"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // File may belong to another live process or be locked.
                }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    public void KillSync()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            _process?.Dispose();
            _process = null;
            CloseJobHandle();
            ReadyInfo = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(cts.Token);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            _process?.Dispose();
            _process = null;
            CloseJobHandle();
            ReadyInfo = null;
        }
    }

    private void AttachKillOnJobClose(Process process)
    {
        CloseJobHandle();
        try { _jobHandle = ProcessJob.Attach(process); }
        catch { /* Some parent jobs disallow nesting. The daemon still has explicit teardown. */ }
    }

    private void CloseJobHandle()
    {
        _jobHandle?.Dispose();
        _jobHandle = null;
    }
}
