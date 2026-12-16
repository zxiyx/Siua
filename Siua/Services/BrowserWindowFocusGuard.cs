using System;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Siua.Services;

/// <summary>让自动化浏览器窗口保持可见但永不抢占前台焦点，避免打断用户正在使用的窗口。</summary>
[SupportedOSPlatform("windows10.0.19041")]
internal static class BrowserWindowFocusGuard
{
    private const int ExtendedStyleNoActivate = 0x08000000;

    /// <summary>按进程号找到其主窗口并加上 WS_EX_NOACTIVATE；非 Windows 或找不到窗口时静默跳过。</summary>
    [SupportedOSPlatform("windows10.0.19041")]
    public static void Apply(int processId)
    {
        if (processId <= 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return;

        var target = IntPtr.Zero;
        PInvoke.EnumWindows((window, _) =>
        {
            PInvoke.GetWindowThreadProcessId(window, out var owner);
            if (owner != processId || !PInvoke.IsWindowVisible(window))
                return true;
            target = window;
            return false;
        }, IntPtr.Zero);

        if (target == IntPtr.Zero)
            return;

        var handle = new HWND(target);
        var style = PInvoke.GetWindowLong(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if ((style & ExtendedStyleNoActivate) != 0)
            return;

        PInvoke.SetWindowLong(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, style | ExtendedStyleNoActivate);
        PInvoke.SetWindowPos(
            handle,
            HWND.Null,
            0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
    }
}
