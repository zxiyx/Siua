using System;
using System.Threading;
using System.Threading.Tasks;

namespace Siua.Interfaces;

/// <summary>描述当前系统的 Windows Live Captions 可用性与运行状态。</summary>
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
    string UnsupportedReason);

/// <summary>表示一次听力音频播放期间的字幕捕获结果。</summary>
public sealed record LiveCaptionsCaptureResult(
    bool Success,
    string Transcript,
    string? ErrorMessage = null);

/// <summary>封装 Windows 11 系统实时字幕的生命周期、窗口隐藏与文本拦截能力。</summary>
public interface ILiveCaptionsService : IDisposable
{
    LiveCaptionsEnvironmentSnapshot CheckEnvironment();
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
