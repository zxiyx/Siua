using System;

namespace Siua.Services;

public enum ToastSeverity
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>表示一条全局右上/右下轻量提示消息。</summary>
public sealed record ToastNotification(string Message, ToastSeverity Severity, int DurationMs);

/// <summary>分发应用内的操作反馈 Toast。</summary>
public sealed class ToastService
{
    public event Action<ToastNotification>? ToastRequested;

    public void Show(string message, ToastSeverity severity = ToastSeverity.Success, int durationMs = 2600)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        ToastRequested?.Invoke(new ToastNotification(message.Trim(), severity, Math.Clamp(durationMs, 1200, 8000)));
    }

    public void Success(string message, int durationMs = 2400) => Show(message, ToastSeverity.Success, durationMs);
    public void Info(string message, int durationMs = 2600) => Show(message, ToastSeverity.Info, durationMs);
    public void Warning(string message, int durationMs = 3000) => Show(message, ToastSeverity.Warning, durationMs);
    public void Error(string message, int durationMs = 3600) => Show(message, ToastSeverity.Error, durationMs);
}
