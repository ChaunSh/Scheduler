using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Scheduler.Client.Services;

namespace Scheduler.Client.Modules;

public sealed record PluginRow(string Label, string Value);
public sealed record PluginResult
{
    public string Text { get; init; } = "";
    public PluginRow[] Rows { get; init; } = [];
}

/// <summary>Only an explicit page action or a user-initiated import can launch a script.</summary>
public sealed class PluginRuntime(ModuleCatalog catalog)
{
    private static readonly SemaphoreSlim Capacity = new(2, 2);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public async Task<PluginResult> RunPageAsync(
        PluginRoute route, IReadOnlyDictionary<string, string> fields, bool chinese,
        CancellationToken ct = default)
    {
        var pkg = route.Module.Package;
        if (route.Page.Action == null || !pkg.Manifest.Pages.Contains(route.Page)) throw new PluginException("Missing");
        ModuleCatalog.CheckFields(route.Page.Fields, fields);
        var output = await InvokeAsync<PluginResult>(pkg, new
        {
            kind = "page", page = route.Page.Key, fields, settings = catalog.GetSettings(pkg),
            locale = chinese ? "zh-CN" : "en-US",
        }, ct);
        if (output.Rows.Length > 60 || (output.Rows.Length == 0 && output.Text.Length == 0) ||
            (output.Text.Length > 0 && !PluginSchema.Text(output.Text, 8000, true)) ||
            output.Rows.Any(row => row is null || !PluginSchema.Text(row.Label, 90) || !PluginSchema.Text(row.Value, 1024, true)))
            throw new PluginException("Output");
        return output;
    }

    internal async Task<T> InvokeAsync<T>(PluginPackage pkg, object input, CancellationToken ct) where T : class
    {
        if (pkg.Script == null || !catalog.IsCurrent(pkg)) throw new PluginException("Missing");
        await Capacity.WaitAsync(ct);
        try
        {
            catalog.RequireCurrent(pkg);
            var data = JsonSerializer.Serialize(input, PluginSchema.Json);
            if (data.Length > 8 * 1024 * 1024) throw new PluginException("Size");
            var host = Path.Combine(AppContext.BaseDirectory, "Scheduler.PluginHost.exe");
            if (!File.Exists(host)) throw new PluginException("Host");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeout.Token;
            var info = new ProcessStartInfo
            {
                FileName = host, WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8,
            };
            // Never inherit application credentials or diagnostics/profiling settings.
            info.Environment.Clear();
            foreach (string name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_ROOT_X64" })
                if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
            info.Environment["DOTNET_EnableDiagnostics"] = "0";
            using var process = Process.Start(info) ?? throw new PluginException("Host");
            try
            {
                using var job = ProcessJob.Attach(process, limitWorker: true) ?? throw new PluginException("Host");
                using var cancel = token.Register(static state =>
                {
                    try { ((Process)state!).Kill(); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }, process);
                var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream,
                    new { Script = pkg.Script, Input = data }, cancellationToken: token);
                process.StandardInput.Close();
                // The worker also checks its own UTF-8 output size before writing anything.
                var bytes = new byte[1024 * 1024 + 1];
                int count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                if (count == bytes.Length) throw new PluginException("Output");
                await process.WaitForExitAsync(token);
                await discard;
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0) throw new PluginException("Script");
                catalog.RequireCurrent(pkg);
                return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, count), PluginSchema.Json)
                    ?? throw new PluginException("Output");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new PluginException("Timeout"); }
        catch (JsonException e) { throw new PluginException("Output", e); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new PluginException("Host", e);
        }
        finally { Capacity.Release(); }
    }
}
