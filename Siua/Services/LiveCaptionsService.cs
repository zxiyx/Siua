using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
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

/// <summary>支持 Windows 11 系统实时字幕与 Chromium（Edge / Chrome 等，Win10/Win11）浏览器实时字幕拦截。</summary>
public sealed class LiveCaptionsService : ILiveCaptionsService
{
    private const string LogSource = "LiveCaptions";
    private const string WindowClassName = "LiveCaptionsDesktopWindow";
    private const string CaptionsTextBlockId = "CaptionsTextBlock";
    private const string CaptionsScrollViewerId = "CaptionsScrollViewer";
    private const int MinimumWin10Build = 10240;
    private const int MinimumWin11Build = 22621;
    private const int PollIntervalMs = 150;
    private const int HiddenWindowX = -32000;
    private const int HiddenWindowY = -32000;

    private static readonly string[] BrowserWindowClasses = ["Chrome_WidgetWin_1", "Chrome_WidgetWin_0"];

    private static readonly HashSet<string> ChromiumProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome",
        "msedge",
        "chromium",
        "brave",
        "vivaldi",
        "opera",
        "360chrome",
        "360se",
        "qqbrowser",
        "centbrowser",
        "arc",
        "thorium",
        "supermium",
        "browser"
    };

    private static readonly string[] BrowserMainWindowMarkers =
    [
        " - Google Chrome",
        " - Microsoft Edge",
        " - Edge",
        " - Brave",
        " - Vivaldi",
        " - Opera",
        " - Chromium",
        " - 360极速浏览器",
        " - 360安全浏览器",
        " - QQ浏览器",
        " - Playwright"
    ];

    private static readonly string[] BrowserCaptionTitles =
    [
        "Live Caption",
        "Live Captions",
        "实时字幕",
        "即時字幕",
        "ライブキャプション"
    ];

    private static readonly HashSet<string> BrowserCaptionChromeNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "Live Caption",
        "Live Captions",
        "实时字幕",
        "即時字幕",
        "ライブキャプション",
        "Close",
        "关闭",
        "關閉",
        "Expand",
        "展开",
        "展開",
        "Collapse",
        "收起",
        "摺疊",
        "Pin",
        "固定",
        "Unpin",
        "取消固定",
        "Back to tab",
        "返回标签页",
        "返回分頁",
        "Live Translate",
        "实时翻译",
        "即時翻譯",
        "Settings",
        "设置",
        "設定",
        "Caption settings",
        "字幕设置",
        "English",
        "英语",
        "英文",
        "English (United States)",
        "英语（美国）",
        "英语(美国)",
        "Ready to caption",
        "准备就绪"
    };

    private readonly ILogService _logService;
    private readonly GlobalSettings? _settings;
    private readonly LiveCaptionsTranscriptAccumulator _accumulator = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private IntPtr _windowHandle;
    private string _runningProvider = string.Empty;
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

    public LiveCaptionsService(ILogService logService, GlobalSettings? settings = null)
    {
        _logService = logService;
        _settings = settings;
    }

    public string ActiveProvider => ResolveProvider(null);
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

    private string ResolveProvider(string? providerOverride)
    {
        if (!string.IsNullOrWhiteSpace(providerOverride))
            return AudioRecognitionProviders.Normalize(providerOverride);
        if (_settings is not null)
            return AudioRecognitionProviders.Normalize(_settings.AudioRecognitionProvider);
        return AudioRecognitionProviders.WindowsLiveCaptions;
    }

    private string ResolveBrowserTarget() =>
        BrowserCaptionTargets.Normalize(_settings?.BrowserCaptionTarget);

    public LiveCaptionsEnvironmentSnapshot CheckEnvironment() => CheckEnvironment(null);

    public LiveCaptionsEnvironmentSnapshot CheckEnvironment(string? providerOverride)
    {
        var provider = ResolveProvider(providerOverride);
        var isWindows = OperatingSystem.IsWindows();
        var version = Environment.OSVersion.Version;
        var build = isWindows ? version.Build : 0;
        var isWin11 = isWindows && (version.Major > 10 || (version.Major == 10 && build >= MinimumWin11Build));
        var isWin10OrLater = isWindows && (version.Major > 10 || (version.Major == 10 && build >= MinimumWin10Build));

        var osText = !isWindows
            ? $"{Environment.OSVersion.Platform}（非 Windows）"
            : isWin11
                ? $"Windows 11 (Build {build})"
                : build >= MinimumWin10Build
                    ? $"Windows 10 (Build {build})"
                    : $"Windows {version.Major}.{version.Minor} (Build {build})";

        if (provider == AudioRecognitionProviders.BrowserLiveCaption)
            return CheckBrowserEnvironment(isWindows, build, osText, isWin11, isWin10OrLater);

        var exePath = isWindows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe")
            : string.Empty;
        var hasExe = isWindows && !string.IsNullOrEmpty(exePath) && File.Exists(exePath);
        var isUiaAvailable = isWin11 && hasExe;
        var isSupported = isWin11 && hasExe && isUiaAvailable;
        var processRunning = OperatingSystem.IsWindowsVersionAtLeast(5, 0) && FindLiveCaptionsWindowHandle() != IntPtr.Zero;

        var reason = string.Empty;
        if (!isWindows)
            reason = "当前系统不是 Windows，无法使用 Windows 系统实时字幕。";
        else if (!isWin11)
            reason = $"「Win11 系统实时字幕」仅支持 Windows 11（22H2 / Build {MinimumWin11Build} 及以上），当前系统为 {osText}；可切换为「浏览器实时字幕」在 Windows 10 上使用。";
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
            reason,
            ActiveProvider: AudioRecognitionProviders.WindowsLiveCaptions,
            ProviderDisplayName: "Windows 11 系统实时字幕");
    }

    private LiveCaptionsEnvironmentSnapshot CheckBrowserEnvironment(
        bool isWindows,
        int build,
        string osText,
        bool isWin11,
        bool isWin10OrLater)
    {
        var target = ResolveBrowserTarget();
        var browsers = isWindows ? DetectChromiumBrowsers(target) : [];
        var hasBrowser = browsers.Count > 0;
        var firstPath = hasBrowser ? browsers[0].ExecutablePath : string.Empty;
        var summary = hasBrowser
            ? string.Join("、", browsers.Select(b => b.DisplayName).Distinct(StringComparer.Ordinal))
            : "未在常见路径检测到已安装的 Edge / Chrome，也可直接使用其它 Chromium 内核浏览器";
        var hasSoda = isWindows && DetectAnySodaModelDirectory(target);
        var isUiaAvailable = isWindows && isWin10OrLater;
        var isSupported = isWin10OrLater;

        var reason = string.Empty;
        if (!isWindows)
            reason = "当前系统不是 Windows，无法通过 UI Automation 拦截浏览器实时字幕。";
        else if (!isWin10OrLater)
            reason = $"当前 Windows 版本过低（{osText}），需要 Windows 10 及以上系统。";

        var bubbleDetected = OperatingSystem.IsWindowsVersionAtLeast(5, 0) && FindBrowserCaptionBubbleHandle(target) != IntPtr.Zero;
        return new LiveCaptionsEnvironmentSnapshot(
            isWindows,
            build,
            osText,
            isWin11,
            HasExecutable: hasBrowser || isSupported,
            ExecutablePath: firstPath,
            isUiaAvailable,
            isSupported,
            IsProcessRunning: _isRunning || bubbleDetected,
            IsCaptionElementReady: _captionElementReady || bubbleDetected,
            reason,
            ActiveProvider: AudioRecognitionProviders.BrowserLiveCaption,
            ProviderDisplayName: "Chromium 浏览器实时字幕",
            DetectedBrowsersSummary: summary,
            HasBrowserSodaModel: hasSoda);
    }

    public async Task<bool> EnsureRunningAsync(bool hideWindow, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var provider = ActiveProvider;
        var env = CheckEnvironment(provider);
        if (!env.IsSupported)
        {
            _logService.AddLog(LogLevel.Error, LogSource, env.UnsupportedReason);
            return false;
        }

        if (_isRunning && !string.Equals(_runningProvider, provider, StringComparison.Ordinal))
            await StopAsync(closeProcess: false).ConfigureAwait(false);

        _desiredHideWindow = hideWindow;
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return false;

        if (provider == AudioRecognitionProviders.BrowserLiveCaption)
        {
            StartMonitorLoop(provider);
            return true;
        }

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
            _windowHandle = hwnd;

        ApplyWindowHiddenState(hwnd, hide: hideWindow);
        StartMonitorLoop(provider);
        return true;
    }

    public async Task StopAsync(bool closeProcess = false)
    {
        Task? monitorTask;
        CancellationTokenSource? cts;
        IntPtr hwnd;
        string runningProvider;
        lock (_lifecycleLock)
        {
            cts = _monitorCts;
            _monitorCts = null;
            monitorTask = _monitorTask;
            _monitorTask = null;
            hwnd = _windowHandle;
            runningProvider = _runningProvider;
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
            if (runningProvider == AudioRecognitionProviders.WindowsLiveCaptions)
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
            else if (hwnd != IntPtr.Zero && PInvoke.IsWindow(new HWND(hwnd)))
            {
                // 浏览器实时字幕方案绝不关闭用户的浏览器进程，仅恢复字幕浮窗位置。
                ApplyWindowHiddenState(hwnd, hide: false);
            }
        }

        _isRunning = false;
        _captionElementReady = false;
        _isWindowHidden = false;
        lock (_lifecycleLock)
        {
            _windowHandle = IntPtr.Zero;
            _runningProvider = string.Empty;
        }
        StateChanged?.Invoke();
    }

    public bool SetWindowHidden(bool hidden)
    {
        _desiredHideWindow = hidden;
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return false;

        var provider = string.IsNullOrEmpty(_runningProvider) ? ActiveProvider : _runningProvider;
        var hwnd = _windowHandle != IntPtr.Zero
            ? _windowHandle
            : provider == AudioRecognitionProviders.BrowserLiveCaption
                ? FindBrowserCaptionBubbleHandle(ResolveBrowserTarget())
                : FindLiveCaptionsWindowHandle();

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
            var provider = ActiveProvider;
            if (!await EnsureRunningAsync(hideWindow, cancellationToken).ConfigureAwait(false))
            {
                var env = CheckEnvironment(provider);
                return new LiveCaptionsCaptureResult(false, string.Empty,
                    string.IsNullOrWhiteSpace(env.UnsupportedReason) ? "音频识别服务启动失败。" : env.UnsupportedReason);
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
            if (!string.IsNullOrWhiteSpace(transcript))
                return new LiveCaptionsCaptureResult(true, transcript);

            var hint = provider == AudioRecognitionProviders.BrowserLiveCaption
                ? "音频已播放结束，但未捕获到浏览器实时字幕；请确认浏览器已开启「实时字幕」并下载英语语音包（edge://settings/accessibility 或 chrome://settings/captions），且系统音频未静音。"
                : "音频已播放结束，但未从 Windows 实时字幕捕获到英文文本；请检查扬声器未静音，并已在「Windows 设置 → 辅助功能 → 字幕」中启用英语语音识别。";
            return new LiveCaptionsCaptureResult(false, string.Empty, hint);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    public bool OpenBrowserCaptionSettingsPage(string? target = null)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var normalized = string.IsNullOrWhiteSpace(target) ? ResolveBrowserTarget() : BrowserCaptionTargets.Normalize(target);
        var browsers = DetectChromiumBrowsers(normalized);
        if (browsers.Count == 0 && normalized != BrowserCaptionTargets.Auto)
            browsers = DetectChromiumBrowsers(BrowserCaptionTargets.Auto);

        var chosen = browsers.FirstOrDefault();
        if (chosen is null || string.IsNullOrWhiteSpace(chosen.ExecutablePath))
            return false;

        var settingsUrl = chosen.IsEdge
            ? "edge://settings/accessibility"
            : "chrome://settings/captions";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = chosen.ExecutablePath,
                Arguments = $"\"{settingsUrl}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            _logService.AddLog(LogLevel.Error, LogSource, $"打开浏览器字幕设置页失败：{ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            var closeWin11 = _runningProvider == AudioRecognitionProviders.WindowsLiveCaptions && _startedByUs;
            StopAsync(closeProcess: closeWin11).GetAwaiter().GetResult();
        }
        catch
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            {
                var hwnd = _windowHandle != IntPtr.Zero ? _windowHandle : IntPtr.Zero;
                if (hwnd != IntPtr.Zero)
                    ApplyWindowHiddenState(hwnd, hide: false);
            }
        }

        _captureGate.Dispose();
    }

    private void StartMonitorLoop(string provider)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 0))
            return;

        lock (_lifecycleLock)
        {
            if (_monitorTask is { IsCompleted: false } &&
                string.Equals(_runningProvider, provider, StringComparison.Ordinal))
                return;

            _runningProvider = provider;
            _monitorCts?.Dispose();
            _monitorCts = new CancellationTokenSource();
            var token = _monitorCts.Token;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
                    {
                        if (provider == AudioRecognitionProviders.BrowserLiveCaption)
                            RunBrowserCaptionMonitorLoop(token);
                        else
                            RunWindows11MonitorLoop(token);
                    }
                }
                finally
                {
                    tcs.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = provider == AudioRecognitionProviders.BrowserLiveCaption
                    ? "Siua.BrowserCaptions.UIA"
                    : "Siua.LiveCaptions.UIA"
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _monitorTask = tcs.Task;
            thread.Start();
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private void RunWindows11MonitorLoop(CancellationToken cancellationToken)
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
                        captionElement = ResolveWin11CaptionElement(windowElement, textBlockCondition, scrollViewerCondition);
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
                        PublishObservedText(text);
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
    private void RunBrowserCaptionMonitorLoop(CancellationToken cancellationToken)
    {
        _isRunning = true;
        StateChanged?.Invoke();

        IUIAutomation? automation = null;
        IUIAutomationCondition? textControlCondition = null;
        IUIAutomationElement? bubbleElement = null;
        IntPtr boundHwnd = IntPtr.Zero;

        try
        {
            automation = (IUIAutomation)new CUIAutomation();
            textControlCondition = automation.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_ControlTypePropertyId,
                (int)UIA_CONTROLTYPE_ID.UIA_TextControlTypeId);

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var target = ResolveBrowserTarget();
                    var hwnd = boundHwnd != IntPtr.Zero && IsLikelyBrowserCaptionWindow(boundHwnd, target, out _)
                        ? boundHwnd
                        : FindBrowserCaptionBubbleHandle(target, automation);

                    if (hwnd == IntPtr.Zero)
                    {
                        if (boundHwnd != IntPtr.Zero)
                        {
                            boundHwnd = IntPtr.Zero;
                            bubbleElement = null;
                            lock (_lifecycleLock)
                            {
                                _windowHandle = IntPtr.Zero;
                                _hasSavedWindowState = false;
                            }
                            _isWindowHidden = false;
                            if (_captionElementReady)
                            {
                                _captionElementReady = false;
                                StateChanged?.Invoke();
                            }
                        }
                        Thread.Sleep(PollIntervalMs);
                        continue;
                    }

                    if (hwnd != boundHwnd || bubbleElement is null)
                    {
                        boundHwnd = hwnd;
                        lock (_lifecycleLock)
                        {
                            _windowHandle = hwnd;
                            _hasSavedWindowState = false;
                        }
                        bubbleElement = automation.ElementFromHandle(new HWND(hwnd));
                        if (!_captionElementReady)
                        {
                            _captionElementReady = bubbleElement is not null;
                            StateChanged?.Invoke();
                        }
                        if (_desiredHideWindow && !_isWindowHidden)
                            ApplyWindowHiddenState(hwnd, hide: true);
                    }

                    if (bubbleElement is not null)
                    {
                        var text = ExtractBrowserCaptionText(bubbleElement, textControlCondition);
                        if (!string.IsNullOrEmpty(text))
                            PublishObservedText(text);
                    }
                }
                catch (COMException)
                {
                    bubbleElement = null;
                    boundHwnd = IntPtr.Zero;
                    if (_captionElementReady)
                    {
                        _captionElementReady = false;
                        StateChanged?.Invoke();
                    }
                }
                catch
                {
                    bubbleElement = null;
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

    private void PublishObservedText(string text)
    {
        if (string.Equals(text, LatestCaptionText, StringComparison.Ordinal))
            return;

        lock (_lifecycleLock)
            _latestCaptionText = text;
        var changed = _accumulator.Feed(text);
        if (changed || _isCapturing)
            CaptionTextUpdated?.Invoke(AccumulatedText);
    }

    [SupportedOSPlatform("windows6.1")]
    private static IUIAutomationElement? ResolveWin11CaptionElement(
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

        var children = scroller.FindAll(TreeScope.TreeScope_Subtree, textBlockCondition);
        if (children is not null && children.Length > 0)
            return children.GetElement(0);

        return scroller;
    }

    [SupportedOSPlatform("windows6.1")]
    private static string ExtractBrowserCaptionText(
        IUIAutomationElement bubbleElement,
        IUIAutomationCondition textControlCondition)
    {
        var parts = new List<string>();
        var nodes = bubbleElement.FindAll(TreeScope.TreeScope_Descendants, textControlCondition);
        if (nodes is not null)
        {
            var count = Math.Min(nodes.Length, 48);
            for (var i = 0; i < count; i++)
            {
                var item = nodes.GetElement(i);
                if (item is null)
                    continue;

                var text = ReadBstr(item.CurrentName).Trim();
                if (IsValidBrowserCaptionSegment(text) && (parts.Count == 0 || !string.Equals(parts[^1], text, StringComparison.Ordinal)))
                    parts.Add(text);
            }
        }

        if (parts.Count > 0)
            return string.Join("\n", parts);

        var rootName = ReadBstr(bubbleElement.CurrentName).Trim();
        return IsValidBrowserCaptionSegment(rootName) ? rootName : string.Empty;
    }

    private static bool IsValidBrowserCaptionSegment(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (BrowserCaptionChromeNoise.Contains(text))
            return false;
        return !LiveCaptionsTranscriptAccumulator.IsPlaceholderText(text);
    }

    [SupportedOSPlatform("windows5.0")]
    private static IntPtr FindBrowserCaptionBubbleHandle(string browserTarget, object? automationObj = null)
    {
        IntPtr matchedByTitle = IntPtr.Zero;
        var candidates = new List<IntPtr>();

        unsafe
        {
            PInvoke.EnumWindows((hwnd, _) =>
            {
                IntPtr ptr = hwnd;
                if (!IsLikelyBrowserCaptionWindow(ptr, browserTarget, out var hasExactCaptionTitle))
                    return true;

                if (hasExactCaptionTitle)
                {
                    matchedByTitle = ptr;
                    return false;
                }

                candidates.Add(ptr);
                return true;
            }, default);
        }

        if (matchedByTitle != IntPtr.Zero)
            return matchedByTitle;

        if (candidates.Count == 0 || !OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            return IntPtr.Zero;

        var automation = automationObj as IUIAutomation ?? (IUIAutomation)new CUIAutomation();
        foreach (var candidate in candidates)
        {
            try
            {
                var el = automation.ElementFromHandle(new HWND(candidate));
                if (el is null)
                    continue;

                var uiaName = ReadBstr(el.CurrentName);
                var uiaClass = ReadBstr(el.CurrentClassName);
                if (BrowserCaptionTitles.Any(t => uiaName.Contains(t, StringComparison.OrdinalIgnoreCase)) ||
                    uiaClass.Contains("CaptionBubble", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return IntPtr.Zero;
    }

    [SupportedOSPlatform("windows5.0")]
    private static bool IsLikelyBrowserCaptionWindow(IntPtr hwndValue, string browserTarget, out bool hasExactCaptionTitle)
    {
        hasExactCaptionTitle = false;
        if (hwndValue == IntPtr.Zero)
            return false;

        var hwnd = new HWND(hwndValue);
        if (!PInvoke.IsWindow(hwnd))
            return false;

        var className = ReadWindowClassName(hwnd);
        if (!BrowserWindowClasses.Contains(className, StringComparer.OrdinalIgnoreCase))
            return false;

        if (!PInvoke.GetWindowRect(hwnd, out var rect))
            return false;

        var width = rect.right - rect.left;
        var height = rect.bottom - rect.top;
        // 主浏览器窗口或最小化窗口直接排除，绝不允许误匹配主标签页窗口。
        if (width < 160 || height < 36 || width > 1050 || height > 600)
            return false;

        var title = ReadWindowTitle(hwnd);
        if (BrowserMainWindowMarkers.Any(marker => title.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!IsProcessMatchingBrowserTarget(hwnd, browserTarget))
            return false;

        hasExactCaptionTitle = BrowserCaptionTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (hasExactCaptionTitle)
            return true;

        // 某些语言环境下标题可能为空，只允许极小面积浮动浮窗进入下一步 UIA 验证。
        return string.IsNullOrWhiteSpace(title) && width <= 900 && height <= 460;
    }

    [SupportedOSPlatform("windows5.0")]
    private static bool IsProcessMatchingBrowserTarget(HWND hwnd, string browserTarget)
    {
        uint pid = 0;
        unsafe
        {
            PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        }

        if (pid == 0)
            return false;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            var name = proc.ProcessName;
            return browserTarget switch
            {
                BrowserCaptionTargets.Edge => string.Equals(name, "msedge", StringComparison.OrdinalIgnoreCase),
                BrowserCaptionTargets.Chrome => string.Equals(name, "chrome", StringComparison.OrdinalIgnoreCase),
                BrowserCaptionTargets.Chromium => ChromiumProcessNames.Contains(name),
                _ => ChromiumProcessNames.Contains(name)
            };
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows5.0")]
    private static unsafe string ReadWindowClassName(HWND hwnd)
    {
        var buffer = stackalloc char[256];
        var len = PInvoke.GetClassName(hwnd, new PWSTR(buffer), 256);
        return len > 0 ? new string(buffer, 0, len) : string.Empty;
    }

    [SupportedOSPlatform("windows5.0")]
    private static unsafe string ReadWindowTitle(HWND hwnd)
    {
        var length = PInvoke.GetWindowTextLength(hwnd);
        if (length <= 0 || length > 512)
            return string.Empty;

        var buffer = stackalloc char[length + 1];
        var read = PInvoke.GetWindowText(hwnd, new PWSTR(buffer), length + 1);
        return read > 0 ? new string(buffer, 0, read) : string.Empty;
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
                    _savedRect = PInvoke.GetWindowRect(hwnd, out var rect)
                        ? rect
                        : new RECT { left = 160, top = 80, right = 880, bottom = 260 };
                    _savedExStyle = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
                    _hasSavedWindowState = true;
                }

                // 仅移出屏幕并加 TOOLWINDOW，切勿调用 SW_HIDE，否则系统或浏览器会暂停渲染字幕文本。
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

    private sealed record DetectedBrowserInfo(string DisplayName, string ExecutablePath, bool IsEdge);

    private static List<DetectedBrowserInfo> DetectChromiumBrowsers(string target)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        }.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();

        var candidates = new (string Category, string Name, bool IsEdge, string[] RelPaths)[]
        {
            (BrowserCaptionTargets.Edge, "Microsoft Edge", true, [@"Microsoft\Edge\Application\msedge.exe"]),
            (BrowserCaptionTargets.Chrome, "Google Chrome", false, [@"Google\Chrome\Application\chrome.exe"]),
            (BrowserCaptionTargets.Chromium, "Brave", false, [@"BraveSoftware\Brave-Browser\Application\brave.exe"]),
            (BrowserCaptionTargets.Chromium, "Vivaldi", false, [@"Vivaldi\Application\vivaldi.exe"]),
            (BrowserCaptionTargets.Chromium, "Opera", false, [@"Programs\Opera\opera.exe", @"Opera\opera.exe"]),
            (BrowserCaptionTargets.Chromium, "Chromium", false, [@"Chromium\Application\chrome.exe"]),
            (BrowserCaptionTargets.Chromium, "360极速浏览器", false, [@"360Chrome\Chrome\Application\360chrome.exe", @"360ChromeX\Chrome\Application\360chrome.exe"])
        };

        var results = new List<DetectedBrowserInfo>();
        foreach (var item in candidates)
        {
            if (target == BrowserCaptionTargets.Edge && item.Category != BrowserCaptionTargets.Edge)
                continue;
            if (target == BrowserCaptionTargets.Chrome && item.Category != BrowserCaptionTargets.Chrome)
                continue;

            foreach (var root in roots)
            {
                var found = item.RelPaths
                    .Select(rel => Path.Combine(root, rel))
                    .FirstOrDefault(File.Exists);
                if (found is not null)
                {
                    results.Add(new DetectedBrowserInfo(item.Name, found, item.IsEdge));
                    break;
                }
            }
        }

        return results;
    }

    private static bool DetectAnySodaModelDirectory(string target)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return false;

        var dirs = new List<string>();
        if (target is BrowserCaptionTargets.Auto or BrowserCaptionTargets.Edge or BrowserCaptionTargets.Chromium)
            dirs.Add(Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "SODA"));
        if (target is BrowserCaptionTargets.Auto or BrowserCaptionTargets.Chrome or BrowserCaptionTargets.Chromium)
            dirs.Add(Path.Combine(localAppData, "Google", "Chrome", "User Data", "SODA"));
        if (target is BrowserCaptionTargets.Auto or BrowserCaptionTargets.Chromium)
        {
            dirs.Add(Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "SODA"));
            dirs.Add(Path.Combine(localAppData, "Vivaldi", "User Data", "SODA"));
            dirs.Add(Path.Combine(localAppData, "Chromium", "User Data", "SODA"));
        }

        return dirs.Any(d => Directory.Exists(d) && Directory.EnumerateFileSystemEntries(d).Any());
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
