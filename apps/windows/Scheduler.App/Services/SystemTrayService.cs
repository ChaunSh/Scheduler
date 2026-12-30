using System.Runtime.InteropServices;
using Scheduler.App.Interop;
using Scheduler.Client.Localization;

namespace Scheduler.App.Services;

public sealed record TrayStateSnapshot(
    bool WidgetVisible,
    bool WidgetLockedClickThrough,
    bool WidgetAlwaysOnTop,
    bool WidgetCompactMode,
    bool CloseToTray,
    bool WidgetAvailable);

/// <summary>
/// Pure Win32 Shell_NotifyIconW system tray manager (no Windows Forms dependency).
/// Hosts a hidden native message window with a pinned WndProc delegate and auto-recovers
/// on explorer.exe restarts via TaskbarCreated. Supports instant click-through widget unlock
/// from both the right-click context menu and middle-click on the tray icon.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint WmAppTrayCallback = 0x8000 + 0x42;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMButtonUp = 0x0208;
    private const uint WmContextMenu = 0x007B;
    private const uint WmNull = 0x0000;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;

    private const uint IdiApplication = 32512;

    private const uint CmdOpenMain = 1001;
    private const uint CmdToggleWidget = 1002;
    private const uint CmdToggleLock = 1003;
    private const uint CmdToggleTopMost = 1004;
    private const uint CmdToggleCompact = 1005;
    private const uint CmdToggleCloseToTray = 1006;
    private const uint CmdRefresh = 1007;
    private const uint CmdExit = 1008;

    private readonly LocalizationService _i18n;
    private readonly Func<TrayStateSnapshot> _stateProvider;
    private readonly WndProcDelegate _wndProc;
    private readonly string _className;
    private readonly uint _taskbarCreatedMsg;

    private nint _hWnd;
    private nint _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? OpenMainWindowRequested;
    public event Action? ToggleWidgetRequested;
    public event Action? ToggleLockRequested;
    public event Action? QuickUnlockWidgetRequested;
    public event Action? ToggleTopMostRequested;
    public event Action? ToggleCompactRequested;
    public event Action? ToggleCloseToTrayRequested;
    public event Action? RefreshRequested;
    public event Action? ExitApplicationRequested;

    public SystemTrayService(LocalizationService i18n, Func<TrayStateSnapshot> stateProvider)
    {
        _i18n = i18n;
        _stateProvider = stateProvider;
        _wndProc = WindowProc;
        _className = $"SchedulerTrayHost_{Environment.ProcessId}_{Guid.NewGuid():N}";
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        CreateMessageWindow();
        LoadTrayIcon();
        if (_hWnd != 0) AddOrUpdateNotifyIcon(NimAdd);
    }

    public bool EnsureAvailable()
    {
        UpdateTooltip();
        return _iconAdded;
    }

    public void UpdateTooltip()
    {
        if (_disposed || _hWnd == 0) return;
        if (_iconAdded) AddOrUpdateNotifyIcon(NimModify);
        if (!_iconAdded) AddOrUpdateNotifyIcon(NimAdd);
    }

    private void CreateMessageWindow()
    {
        var hInstance = GetModuleHandleW(null);
        var wc = new WndClassExW
        {
            cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className
        };
        RegisterClassExW(ref wc);

        _hWnd = CreateWindowExW(
            0,
            _className,
            "Scheduler Tray Host",
            0,
            0, 0, 0, 0,
            0,
            0,
            hInstance,
            0);
    }

    private void LoadTrayIcon()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var small = new nint[1];
            var count = ExtractIconExW(exePath, 0, null, small, 1);
            if (count > 0 && small[0] != 0)
            {
                _hIcon = small[0];
                _ownsIcon = true;
                return;
            }
        }
        _hIcon = LoadIconW(0, new nint(IdiApplication));
    }

    private void AddOrUpdateNotifyIcon(uint message)
    {
        var st = _stateProvider();
        var tip = st.WidgetAvailable && st.WidgetLockedClickThrough
            ? _i18n.Get("Tray.LockedTooltip")
            : "Scheduler";

        var data = new NotifyIconDataW
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _hWnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmAppTrayCallback,
            hIcon = _hIcon,
            szTip = tip.Length > 127 ? tip[..127] : tip
        };

        _iconAdded = Shell_NotifyIconW(message, ref data);
    }

    private nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            AddOrUpdateNotifyIcon(NimAdd);
            return 0;
        }

        if (msg == WmAppTrayCallback)
        {
            var mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
            switch (mouseEvent)
            {
                case WmLButtonDblClk:
                    OpenMainWindowRequested?.Invoke();
                    return 0;
                case WmMButtonUp:
                    if (_stateProvider().WidgetAvailable) QuickUnlockWidgetRequested?.Invoke();
                    return 0;
                case WmRButtonUp:
                case WmContextMenu:
                    ShowContextMenu();
                    return 0;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;

        try
        {
            var st = _stateProvider();
            AppendMenuW(menu, MfString, CmdOpenMain, _i18n.Get("Tray.OpenMain"));
            if (st.WidgetAvailable)
            {
                AppendMenuW(menu, MfString | (st.WidgetVisible ? MfChecked : 0), CmdToggleWidget, _i18n.Get("Tray.ShowWidget"));

                var lockLabel = st.WidgetLockedClickThrough
                    ? _i18n.Get("Tray.UnlockWidget")
                    : _i18n.Get("Tray.LockWidget");
                AppendMenuW(menu, MfString | (st.WidgetLockedClickThrough ? MfChecked : 0), CmdToggleLock, lockLabel);

                AppendMenuW(menu, MfString | (st.WidgetAlwaysOnTop ? MfChecked : 0), CmdToggleTopMost, _i18n.Get("Tray.AlwaysOnTop"));
                AppendMenuW(menu, MfString | (st.WidgetCompactMode ? MfChecked : 0), CmdToggleCompact, _i18n.Get("Tray.CompactMode"));
            }
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString | (st.CloseToTray ? MfChecked : 0), CmdToggleCloseToTray, _i18n.Get("Tray.CloseToTray"));
            AppendMenuW(menu, MfString, CmdRefresh, _i18n.Get("Tray.RefreshNow"));
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdExit, _i18n.Get("Tray.Exit"));

            Win32WidgetInterop.GetCursorPos(out var pt);
            Win32WidgetInterop.SetForegroundWindow(_hWnd);
            var cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNoNotify, pt.X, pt.Y, _hWnd, 0);
            PostMessageW(_hWnd, WmNull, 0, 0);

            switch (cmd)
            {
                case CmdOpenMain: OpenMainWindowRequested?.Invoke(); break;
                case CmdToggleWidget: ToggleWidgetRequested?.Invoke(); break;
                case CmdToggleLock:
                    if (st.WidgetLockedClickThrough) QuickUnlockWidgetRequested?.Invoke();
                    else ToggleLockRequested?.Invoke();
                    break;
                case CmdToggleTopMost: ToggleTopMostRequested?.Invoke(); break;
                case CmdToggleCompact: ToggleCompactRequested?.Invoke(); break;
                case CmdToggleCloseToTray: ToggleCloseToTrayRequested?.Invoke(); break;
                case CmdRefresh: RefreshRequested?.Invoke(); break;
                case CmdExit: ExitApplicationRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_iconAdded && _hWnd != 0)
        {
            var data = new NotifyIconDataW
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                hWnd = _hWnd,
                uID = 1
            };
            Shell_NotifyIconW(NimDelete, ref data);
            _iconAdded = false;
        }

        if (_hWnd != 0)
        {
            DestroyWindow(_hWnd);
            _hWnd = 0;
            UnregisterClassW(_className, GetModuleHandleW(null));
        }

        if (_ownsIcon && _hIcon != 0)
        {
            DestroyIcon(_hIcon);
            _hIcon = 0;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hWnd, nint lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, nint[]? phiconLarge, nint[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);
}
