namespace Scheduler.Client.Services;

/// <summary>Coordinates tray and main window close requests on the UI thread.</summary>
public sealed class DesktopLifetime
{
    private bool _closed;
    public bool IsExiting { get; private set; }

    public bool ShouldHideToTray(bool closeToTray, Func<bool> ensureTray) =>
        !IsExiting && closeToTray && ensureTray();

    public bool TryRequestExit()
    {
        if (IsExiting) return false;
        IsExiting = true;
        return true;
    }

    public void CompleteExit(Action cleanup, Action exitApplication)
    {
        if (_closed) return;
        _closed = true;
        IsExiting = true;
        try { cleanup(); }
        finally { exitApplication(); }
    }
}
