using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Siua.Services;

/// <summary>基于 Windows 11 原生 LiveCaptions.exe 与 UI Automation 实现实时字幕拦截。</summary>
public sealed class LiveCaptionsService : ILiveCaptionsService
{
    private const string LogSource = "LiveCaptions";
    private const string WindowClassName = "LiveCaptionsDesktopWindow";
    private const string CaptionsTextBlockId = "CaptionsTextBlock";
    private const string CaptionsScrollViewerId = "CaptionsScrollViewer";
    private const int MinimumWin11Build = 22621;
    private const int PollIntervalMs = 150;
    private const int HiddenWindowX = -32000;
    private const int HiddenWindowY = -32000;

    private readonly ILogService _logService;
    private readonly LiveCaptionsTranscriptAccumulator _accumulator = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private IntPtr _windowHandle;
    private bool _hasSavedWindowState;
    private RECT _savedRect;
    private int _savedExStyle;
    private bool _startedByUs;
    private bool _desiredHideWindow;
    private volatile bool _isRunning;
    private volatile bool _isCapturing;
    private volatile bool _isWindowHidden;
    private volatile bool _captionElementReady;
    private string _latestCaptionText = string.Empty;
    private int _disposed;

    public LiveCaptionsService(ILogService logService)
    {
        _logService = logService;
    }

    public bool IsRunning => _isRunning;
    public bool IsCapturing => _isCapturing;
    public bool IsWindowHidden => _isWindowHidden;

    public string LatestCaptionText
    {
        get
        {
            lock (_lifecycleLock)
                return _latestCaptionText;
        }
    }

    public string AccumulatedText => _accumulator.GetFullTranscript();

    public event Action<string>? CaptionTextUpdated;
    public event Action? StateChanged;

    public LiveCaptionsEnvironmentSnapshot CheckEnvironment()
    {
        var isWindows = OperatingSystem.IsWindows();
        var version = Environment.OSVersion.Version;
        var build = isWindows ? version.Build : 0;
        var isWin11 = isWindows && (version.Major > 10 || (version.Major == 10 && build >= MinimumWin11Build));

        var osText = !isWindows
            ? $"{Environment.OSVersion.Platform}（非 Windows）"
            : isWin11
                ? $"Windows 11 (Build {build})"
                : build >= 10240
                    ? $"Windows 10 (Build {build})"
                    : $"Windows {version.Major}.{version.Minor} (Build {build})";

        var exePath = isWindows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe")
            : string.Empty;
        var hasExe = isWindows && !string.IsNullOrEmpty(exePath) && File.Exists(exePath);
        var isUiaAvailable = isWin11 && hasExe;
        var isSupported = isWin11 && hasExe && isUiaAvailable;
        var processRunning = OperatingSystem.IsWindowsVersionAtLeast(5, 0) && FindLiveCaptionsWindowHandle() != IntPtr.Zero;

        var reason = string.Empty;
        if (!isWindows)
            reason = "当前系统不是 Windows，无法使用系统实时字幕。";
        else if (!isWin11)
            reason = $"仅支持 Windows 11（22H2 / Build {MinimumWin11Build} 及以上），当前系统为 {osText}。";
        else if (!hasExe)
            reason = $"未在系统目录找到 LiveCaptions.exe（{exePath}）。";

        return new LiveCaptionsEnvironmentSnapshot(
            isWindows,
            build,
            osText,
            isWin11,
            hasExe,
            exePath,
            isUiaAvailable,
            isSupported,
            processRunning,
            _captionElementReady,
            reason);
    }

    public async Task<bool> EnsureRunningAsync(bool hideWindow, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var env = CheckEnvironment();
        if (!env.IsSupported)
        {
            _logService.AddLog(LogLevel.Error, LogSource, env.UnsupportedReason);
            return false;
        }

        _desiredHideWindow = hideWindow;
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return false;

        var hwnd = FindLiveCaptionsWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = env.ExecutablePath,
                    UseShellExecute = true
                });
                _startedByUs = true;
            }
            catch (Exception ex)
            {
                _logService.AddLog(LogLevel.Error, LogSource, $"启动系统实时字幕失败：{ex.Message}");
                return false;
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10_000)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hwnd = FindLiveCaptionsWindowHandle();
                if (hwnd != IntPtr.Zero)
                    break;
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }

        if (hwnd == IntPtr.Zero)
        {
            _logService.AddLog(LogLevel.Error, LogSource, "已尝试启动系统实时字幕，但未检测到字幕窗口，请确认系统字幕功能可用");
            return false;
        }

        lock (_lifecycleLock)
        {
            _windowHandle = hwnd;
        }

        if (hideWindow)
            ApplyWindowHiddenState(hwnd, hide: true);
        else
            ApplyWindowHiddenState(hwnd, hide: false);

        StartMonitorLoop();
        return true;
    }

    public async Task StopAsync(bool closeProcess = false)
    {
        Task? monitorTask;
        CancellationTokenSource? cts;
        IntPtr hwnd;
        lock (_lifecycleLock)
        {
            cts = _monitorCts;
            _monitorCts = null;
            monitorTask = _monitorTask;
            _monitorTask = null;
            hwnd = _windowHandle;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (monitorTask is not null)
        {
            try { await monitorTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        cts?.Dispose();

        if (OperatingSystem.IsWindowsVersionAtLeast(5, 0))
        {
            if (hwnd == IntPtr.Zero)
                hwnd = FindLiveCaptionsWindowHandle();

            if (hwnd != IntPtr.Zero)
            {
                ApplyWindowHiddenState(hwnd, hide: false);
                if (closeProcess)
                    CloseLiveCaptionsProcess(hwnd);
            }
        }

        _isRunning = false;
        _captionElementReady = false;
        _isWindowHidden = false;
        lock (_lifecycleLock)
            _windowHandle = IntPtr.Zero;
        StateChanged?.Invoke();
    }

    public bool SetWindowHidden(bool hidden)
    {
        _desiredHideWindow = hidden;
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return false;

        var hwnd = _windowHandle != IntPtr.Zero ? _windowHandle : FindLiveCaptionsWindowHandle();
        if (hwnd == IntPtr.Zero)
            return false;

        return ApplyWindowHiddenState(hwnd, hidden);
    }

    public bool ShowLiveCaptionsWindow() => SetWindowHidden(false);

    public void ResetTranscript()
    {
        _accumulator.Reset();
        lock (_lifecycleLock)
            _latestCaptionText = string.Empty;
        CaptionTextUpdated?.Invoke(string.Empty);
    }

    public async Task<LiveCaptionsCaptureResult> CaptureDuringAsync(
        Func<CancellationToken, Task> playbackAction,
        int tailDelayMs,
        bool hideWindow,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(playbackAction);

        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await EnsureRunningAsync(hideWindow, cancellationToken).ConfigureAwait(false))
            {
                var env = CheckEnvironment();
                return new LiveCaptionsCaptureResult(false, string.Empty,
                    string.IsNullOrWhiteSpace(env.UnsupportedReason) ? "系统实时字幕启动失败。" : env.UnsupportedReason);
            }

            // 等待短暂周期获取一次当前窗口基线文本，剔除上一题末尾残留。
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            string baseline;
            lock (_lifecycleLock)
                baseline = _latestCaptionText;
            _accumulator.SetBaseline(baseline);

            _isCapturing = true;
            StateChanged?.Invoke();
            try
            {
                await playbackAction(cancellationToken).ConfigureAwait(false);
                var delay = Math.Clamp(tailDelayMs, 500, 15_000);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _isCapturing = false;
                StateChanged?.Invoke();
            }

            var transcript = _accumulator.GetFullTranscript();
            return string.IsNullOrWhiteSpace(transcript)
                ? new LiveCaptionsCaptureResult(false, string.Empty,
                    "音频已播放结束，但未从 Windows 实时字幕捕获到英文文本；请检查扬声器未静音，并已在「Windows 设置 → 辅助功能 → 字幕」中启用英语语音识别。")
                : new LiveCaptionsCaptureResult(true, transcript);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            StopAsync(closeProcess: _startedByUs).GetAwaiter().GetResult();
        }
        catch
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            {
                var hwnd = _windowHandle != IntPtr.Zero ? _windowHandle : FindLiveCaptionsWindowHandle();
                if (hwnd != IntPtr.Zero)
                    ApplyWindowHiddenState(hwnd, hide: false);
            }
        }

        _captureGate.Dispose();
    }

    private void StartMonitorLoop()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return;

        lock (_lifecycleLock)
        {
            if (_monitorTask is { IsCompleted: false })
                return;

            _monitorCts?.Dispose();
            _monitorCts = new CancellationTokenSource();
            var token = _monitorCts.Token;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
                        RunUiaMonitorLoop(token);
                }
                finally
                {
                    tcs.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = "Siua.LiveCaptions.UIA"
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _monitorTask = tcs.Task;
            thread.Start();
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private void RunUiaMonitorLoop(CancellationToken cancellationToken)
    {
        _isRunning = true;
        StateChanged?.Invoke();

        IUIAutomation? automation = null;
        IUIAutomationCondition? textBlockCondition = null;
        IUIAutomationCondition? scrollViewerCondition = null;
        IUIAutomationElement? windowElement = null;
        IUIAutomationElement? captionElement = null;
        IntPtr boundHwnd = IntPtr.Zero;

        try
        {
            automation = (IUIAutomation)new CUIAutomation();
            textBlockCondition = automation.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_AutomationIdPropertyId,
                CaptionsTextBlockId);
            scrollViewerCondition = automation.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_AutomationIdPropertyId,
                CaptionsScrollViewerId);

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var hwnd = FindLiveCaptionsWindowHandle();
                    if (hwnd == IntPtr.Zero)
                    {
                        boundHwnd = IntPtr.Zero;
                        windowElement = null;
                        captionElement = null;
                        if (_captionElementReady)
                        {
                            _captionElementReady = false;
                            StateChanged?.Invoke();
                        }
                        Thread.Sleep(PollIntervalMs);
                        continue;
                    }

                    if (hwnd != boundHwnd || windowElement is null)
                    {
                        boundHwnd = hwnd;
                        lock (_lifecycleLock)
                            _windowHandle = hwnd;
                        windowElement = automation.ElementFromHandle(new HWND(hwnd));
                        captionElement = null;
                        if (_desiredHideWindow && !_isWindowHidden)
                            ApplyWindowHiddenState(hwnd, hide: true);
                    }

                    if (captionElement is null && windowElement is not null)
                    {
                        captionElement = ResolveCaptionElement(windowElement, textBlockCondition, scrollViewerCondition);
                        var ready = captionElement is not null;
                        if (_captionElementReady != ready)
                        {
                            _captionElementReady = ready;
                            StateChanged?.Invoke();
                        }
                    }

                    if (captionElement is not null)
                    {
                        var text = ReadBstr(captionElement.CurrentName);
                        if (!string.Equals(text, LatestCaptionText, StringComparison.Ordinal))
                        {
                            lock (_lifecycleLock)
                                _latestCaptionText = text;
                            var changed = _accumulator.Feed(text);
                            if (changed || _isCapturing)
                                CaptionTextUpdated?.Invoke(AccumulatedText);
                        }
                    }
                }
                catch (COMException)
                {
                    captionElement = null;
                    windowElement = null;
                    boundHwnd = IntPtr.Zero;
                    if (_captionElementReady)
                    {
                        _captionElementReady = false;
                        StateChanged?.Invoke();
                    }
                }
                catch
                {
                    captionElement = null;
                }

                Thread.Sleep(PollIntervalMs);
            }
        }
        finally
        {
            _isRunning = false;
            _captionElementReady = false;
            StateChanged?.Invoke();
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private static IUIAutomationElement? ResolveCaptionElement(
        IUIAutomationElement windowElement,
        IUIAutomationCondition textBlockCondition,
        IUIAutomationCondition scrollViewerCondition)
    {
        var element = windowElement.FindFirst(TreeScope.TreeScope_Subtree, textBlockCondition);
        if (element is not null)
            return element;

        var scroller = windowElement.FindFirst(TreeScope.TreeScope_Subtree, scrollViewerCondition);
        if (scroller is null)
            return null;

        // 回退：在 ScrollViewer 子树下查找首个可见文本项。
        var children = scroller.FindAll(TreeScope.TreeScope_Subtree, textBlockCondition);
        if (children is not null && children.Length > 0)
            return children.GetElement(0);

        return scroller;
    }

    [SupportedOSPlatform("windows6.1")]
    private static unsafe string ReadBstr(BSTR bstr)
    {
        if (bstr.Value is null)
            return string.Empty;
        try
        {
            return bstr.ToString() ?? string.Empty;
        }
        finally
        {
            PInvoke.SysFreeString(bstr);
        }
    }

    [SupportedOSPlatform("windows5.0")]
    private static IntPtr FindLiveCaptionsWindowHandle()
    {
        var hwnd = PInvoke.FindWindow(WindowClassName, null);
        return !hwnd.IsNull && PInvoke.IsWindow(hwnd) ? hwnd : IntPtr.Zero;
    }

    [SupportedOSPlatform("windows5.0")]
    private bool ApplyWindowHiddenState(IntPtr hwndValue, bool hide)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return false;

        if (hwndValue == IntPtr.Zero)
            hwndValue = FindLiveCaptionsWindowHandle();

        if (hwndValue == IntPtr.Zero)
            return false;

        var hwnd = new HWND(hwndValue);
        if (!PInvoke.IsWindow(hwnd))
            return false;

        lock (_lifecycleLock)
        {
            if (hide)
            {
                if (!_hasSavedWindowState)
                {
                    if (PInvoke.GetWindowRect(hwnd, out var rect))
                    {
                        _savedRect = rect;
                    }
                    else
                    {
                        _savedRect = new RECT { left = 160, top = 80, right = 880, bottom = 260 };
                    }
                    _savedExStyle = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
                    _hasSavedWindowState = true;
                }

                // 仅移出屏幕并加 TOOLWINDOW，切勿调用 SW_HIDE，否则 Win11 会暂停更新实时字幕文本。
                var toolExStyle = (_savedExStyle | (int)WINDOW_EX_STYLE.WS_EX_TOOLWINDOW) & ~(int)WINDOW_EX_STYLE.WS_EX_APPWINDOW;
                PInvoke.SetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, toolExStyle);
                PInvoke.SetWindowPos(
                    hwnd,
                    HWND.Null,
                    HiddenWindowX,
                    HiddenWindowY,
                    0,
                    0,
                    SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                    SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
                    SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                    SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);

                _isWindowHidden = true;
            }
            else
            {
                if (_hasSavedWindowState)
                {
                    PInvoke.SetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, _savedExStyle);
                    var restoreX = _savedRect.left < -10000 ? 160 : _savedRect.left;
                    var restoreY = _savedRect.top < -10000 ? 80 : _savedRect.top;
                    PInvoke.SetWindowPos(
                        hwnd,
                        HWND.Null,
                        restoreX,
                        restoreY,
                        0,
                        0,
                        SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                        SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
                        SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                        SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
                    _hasSavedWindowState = false;
                }
                else
                {
                    PInvoke.GetWindowRect(hwnd, out var currentRect);
                    if (currentRect.left < -10000 || currentRect.top < -10000)
                    {
                        PInvoke.SetWindowPos(
                            hwnd,
                            HWND.Null,
                            160,
                            80,
                            0,
                            0,
                            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                            SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
                            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
                    }
                }

                _isWindowHidden = false;
            }
        }

        StateChanged?.Invoke();
        return true;
    }

    [SupportedOSPlatform("windows5.0")]
    private static void CloseLiveCaptionsProcess(IntPtr hwndValue)
    {
        var hwnd = new HWND(hwndValue);
        if (!PInvoke.IsWindow(hwnd))
            return;

        uint pid = 0;
        unsafe
        {
            PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        }

        PInvoke.PostMessage(hwnd, PInvoke.WM_CLOSE, default, default);
        if (pid == 0)
            return;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (!process.WaitForExit(1500))
                process.Kill();
        }
        catch
        {
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
