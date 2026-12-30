using Microsoft.UI.Xaml;

namespace Scheduler.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        UnhandledException += (_, e) => LogCrash("WinUI.UnhandledException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception, e.ExceptionObject?.ToString());
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            LogCrash("App.OnLaunched", ex);
            throw;
        }
    }

    private static void LogCrash(string source, Exception? ex, string? fallback = null)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Scheduler");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            var body = ex?.ToString() ?? fallback ?? "Unknown exception";
            File.AppendAllText(
                logPath,
                $"[{DateTimeOffset.Now:O}] {source}{Environment.NewLine}{body}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Never mask the original exception while writing crash diagnostics.
        }
    }
}
