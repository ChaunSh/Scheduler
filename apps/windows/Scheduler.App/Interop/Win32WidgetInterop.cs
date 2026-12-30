using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Scheduler.Client.Widget;
using Windows.Graphics;

namespace Scheduler.App.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct Win32Point
{
    public int X;
    public int Y;
}

[StructLayout(LayoutKind.Sequential)]
public struct Win32Rect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
}

/// <summary>
/// Clean 64-bit Win32 interop helpers for the borderless floating companion widget:
/// chrome stripping, tool-window style, always-on-top z-order, click-through transparency,
/// layered alpha opacity, DWM rounded corners, and DPI-aware positioning.
/// </summary>
public static partial class Win32WidgetInterop
{
    private static readonly nint HwndTopMost = new(-1);
    private static readonly nint HwndNoTopMost = new(-2);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const uint SpiGetWorkArea = 0x0030;
    private const uint DwmwaWindowCornerPreference = 33;
    private const uint DwmwcpRound = 2;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetLayeredWindowAttributes(nint hWnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(nint hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out Win32Rect pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint hWnd,
        uint dwAttribute,
        ref uint pvAttribute,
        uint cbAttribute);

    public static nint GetWindowLongPtr(nint hWnd, int nIndex)
        => nint.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new nint(GetWindowLong32(hWnd, nIndex));

    public static nint SetWindowLongPtr(nint hWnd, int nIndex, nint value)
        => nint.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : new nint(SetWindowLong32(hWnd, nIndex, value.ToInt32()));

    public static double GetDpiScale(nint hWnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hWnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    public static void ApplyBorderlessToolWindowStyle(nint hWnd)
    {
        var currentStyle = GetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_STYLE);
        var borderlessStyle = Win32WidgetStyleHelper.ComputeBorderlessWindowStyle(currentStyle);
        SetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_STYLE, borderlessStyle);

        var currentEx = GetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_EXSTYLE);
        var ex = Win32WidgetStyleHelper.ComputeExtendedWindowStyle(currentEx, isLockedClickThrough: false);
        SetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_EXSTYLE, ex);

        try
        {
            uint roundPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(hWnd, DwmwaWindowCornerPreference, ref roundPref, sizeof(uint));
        }
        catch
        {
            // Windows 10 ignores Windows 11 corner rounding attribute gracefully.
        }

        SetWindowPos(hWnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    public static void ApplyTopMost(nint hWnd, bool alwaysOnTop)
    {
        var insertAfter = alwaysOnTop ? HwndTopMost : HwndNoTopMost;
        SetWindowPos(hWnd, insertAfter, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    public static void ApplyClickThroughAndOpacity(nint hWnd, bool lockedClickThrough, double opacity)
    {
        var currentEx = GetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_EXSTYLE);
        var newEx = Win32WidgetStyleHelper.ComputeExtendedWindowStyle(currentEx, lockedClickThrough);
        if (currentEx != newEx)
        {
            SetWindowLongPtr(hWnd, Win32WidgetStyleHelper.GWL_EXSTYLE, newEx);
            SetWindowPos(hWnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        SetLayeredWindowAttributes(hWnd, 0, Win32WidgetStyleHelper.ComputeLayeredAlphaByte(opacity), Win32WidgetStyleHelper.LWA_ALPHA);
    }

    public static (int X, int Y) ComputeDefaultTopRightPosition(nint hWnd, int physicalWidth, int physicalHeight)
    {
        var scale = GetDpiScale(hWnd);
        var margin = (int)Math.Round(24 * scale);
        if (SystemParametersInfoW(SpiGetWorkArea, 0, out var workArea, 0))
        {
            var x = Math.Max(workArea.Left + margin, workArea.Right - physicalWidth - margin);
            var y = workArea.Top + margin;
            return (x, y);
        }
        return (100, 100);
    }

    public static void MoveAndResizeLogical(nint hWnd, int? x, int? y, int logicalWidth, int logicalHeight)
    {
        var scale = GetDpiScale(hWnd);
        var physW = (int)Math.Round(logicalWidth * scale);
        var physH = (int)Math.Round(logicalHeight * scale);

        int targetX;
        int targetY;
        if (x.HasValue && y.HasValue)
        {
            targetX = x.Value;
            targetY = y.Value;
            var display = DisplayArea.GetFromRect(new RectInt32(targetX, targetY, physW, physH), DisplayAreaFallback.Primary);
            if (display is not null)
            {
                var area = display.WorkArea;
                (targetX, targetY) = Win32WidgetStyleHelper.FitToWorkArea(
                    targetX, targetY, physW, physH,
                    area.X, area.Y, area.Width, area.Height);
            }
        }
        else
        {
            (targetX, targetY) = ComputeDefaultTopRightPosition(hWnd, physW, physH);
        }

        SetWindowPos(hWnd, 0, targetX, targetY, physW, physH, SwpNoZOrder | SwpNoActivate);
    }

    public static void MoveWindowPosition(nint hWnd, int x, int y)
        => SetWindowPos(hWnd, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
}
