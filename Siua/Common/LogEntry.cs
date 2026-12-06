using System;

namespace Siua.Common;

public enum LogLevel
{
    Info,
    Error,
    Browser
}

/// <summary>表示一条带来源和等级的运行日志。</summary>
public sealed class LogEntry
{
    public DateTime Time { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; } = LogLevel.Info;
    public string Source { get; init; } = "App";
    public string Message { get; init; } = string.Empty;
    public string? TaskLabel { get; init; }
    public string DisplayMessage => TaskLabel is null ? Message : $"[{TaskLabel}] {Message}";
    public string DatePrefix => $"[{Time:yyyy-MM-dd}][{Time:HH:mm:ss}]";
    public string ConsoleLevelTag => Level switch
    {
        LogLevel.Info => "[INFO]",
        LogLevel.Error => "[ERROR]",
        LogLevel.Browser => "[BROWSER]",
        _ => $"[{Level.ToString().ToUpperInvariant()}]"
    };
    public string SourceTag => TaskLabel is null ? $"[{Source}]" : $"[{Source}::{TaskLabel}]";
    public bool IsInfo => Level == LogLevel.Info;
    public bool IsError => Level == LogLevel.Error;
    public bool IsBrowser => Level == LogLevel.Browser;

    public string LevelText => Level switch
    {
        LogLevel.Info => "信息",
        LogLevel.Error => "错误",
        LogLevel.Browser => "浏览器",
        _ => Level.ToString()
    };
}
