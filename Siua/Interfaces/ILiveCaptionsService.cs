using System;
using System.Threading;
using System.Threading.Tasks;

namespace Siua.Interfaces;

/// <summary>音频识别底层方案标识。</summary>
public static class AudioRecognitionProviders
{
    public const string BrowserLiveCaption = "BrowserLiveCaption";
    public const string WindowsLiveCaptions = "WindowsLiveCaptions";
    /// <summary>本地 faster-whisper 离线转写：下载音频后本地识别，不需要实时播放。</summary>
    public const string LocalWhisper = "LocalWhisper";

    public static string Normalize(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, BrowserLiveCaption, StringComparison.OrdinalIgnoreCase))
            return BrowserLiveCaption;
        if (string.Equals(trimmed, LocalWhisper, StringComparison.OrdinalIgnoreCase))
            return LocalWhisper;
        return WindowsLiveCaptions;
    }
}

/// <summary>浏览器内置实时字幕识别的目标内核筛选。</summary>
public static class BrowserCaptionTargets
{
    public const string Auto = "Auto";
    public const string Edge = "Edge";
    public const string Chrome = "Chrome";
    public const string Chromium = "Chromium";

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "edge" or "msedge" => Edge,
        "chrome" => Chrome,
        "chromium" => Chromium,
        _ => Auto
    };
}

/// <summary>描述当前系统的音频识别方案可用性与运行状态。</summary>
public sealed record LiveCaptionsEnvironmentSnapshot(
    bool IsWindows,
    int OsBuild,
    string OsDisplayText,
    bool IsWindows11Supported,
    bool HasExecutable,
    string ExecutablePath,
    bool IsUiaAvailable,
    bool IsSupported,
    bool IsProcessRunning,
    bool IsCaptionElementReady,
    string UnsupportedReason,
    string ActiveProvider = AudioRecognitionProviders.WindowsLiveCaptions,
    string ProviderDisplayName = "Windows 11 系统实时字幕",
    string DetectedBrowsersSummary = "",
    bool HasBrowserSodaModel = false);

/// <summary>表示一次听力音频播放期间的字幕捕获结果。</summary>
public sealed record LiveCaptionsCaptureResult(
    bool Success,
    string Transcript,
    string? ErrorMessage = null);

/// <summary>封装多方案音频识别（Win11 系统实时字幕 / Chromium 浏览器实时字幕）的生命周期、窗口隐藏与文本拦截能力。</summary>
public interface ILiveCaptionsService : IDisposable
{
    string ActiveProvider => AudioRecognitionProviders.WindowsLiveCaptions;
    LiveCaptionsEnvironmentSnapshot CheckEnvironment();
    LiveCaptionsEnvironmentSnapshot CheckEnvironment(string? providerOverride) => CheckEnvironment();
    bool IsRunning { get; }
    bool IsCapturing { get; }
    bool IsWindowHidden { get; }
    string LatestCaptionText { get; }
    string AccumulatedText { get; }

    event Action<string>? CaptionTextUpdated;
    event Action? StateChanged;

    Task<bool> EnsureRunningAsync(bool hideWindow, CancellationToken cancellationToken = default);
    Task StopAsync(bool closeProcess = false);
    bool SetWindowHidden(bool hidden);
    bool ShowLiveCaptionsWindow();
    void ResetTranscript();
    Task<LiveCaptionsCaptureResult> CaptureDuringAsync(
        Func<CancellationToken, Task> playbackAction,
        int tailDelayMs,
        bool hideWindow,
        CancellationToken cancellationToken = default);
}
