using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Siua.Common;

public enum LogLevel
{
    Info,
    Error,
    Browser
}

/// <summary>表示一条带来源和等级的运行日志。</summary>
public sealed class LogEntry : INotifyPropertyChanged
{
    private DateTime _time = DateTime.Now;
    private int _repeatCount = 1;

    public event PropertyChangedEventHandler? PropertyChanged;

    public DateTime Time
    {
        get => _time;
        init => _time = value;
    }

    public LogLevel Level { get; init; } = LogLevel.Info;
    public string Source { get; init; } = "App";
    public string Message { get; init; } = string.Empty;
    public string? TaskLabel { get; init; }

    public int RepeatCount
    {
        get => _repeatCount;
        private set
        {
            if (_repeatCount == value) return;
            _repeatCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRepeats));
            OnPropertyChanged(nameof(RepeatBadge));
        }
    }

    public bool HasRepeats => RepeatCount > 1;
    public string RepeatBadge => RepeatCount > 1 ? $"  ×{RepeatCount}" : string.Empty;

    public void IncrementRepeat(DateTime latestTime)
    {
        _time = latestTime;
        RepeatCount++;
        OnPropertyChanged(nameof(Time));
        OnPropertyChanged(nameof(DatePrefix));
        OnPropertyChanged(nameof(FullTimestamp));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public string DisplayMessage => TaskLabel is null ? Message : $"[{TaskLabel}] {Message}";
    public string DatePrefix => $"{Time:HH:mm:ss}";
    public string FullTimestamp => $"{Time:yyyy-MM-dd HH:mm:ss}";

    public string ConsoleLevelTag => Level switch
    {
        LogLevel.Info => "信息",
        LogLevel.Error => "错误",
        LogLevel.Browser => "页面",
        _ => Level.ToString()
    };

    public string DisplaySource => Source switch
    {
        "App" => "系统",
        "Xxt" => "学习通",
        "Zhs" => "智慧树",
        "Browser" or "Playwright" => "浏览器",
        "Overlay" => "弹窗拦截",
        "LiveCaptions" => "音频识别",
        "Schedule" => "定时任务",
        "Pix2Text" => "Pix2Text",
        "AI" => "AI",
        "Platform" => "平台",
        "Task" => "任务",
        "Account" => "账号",
        _ => Source
    };

    public string SourceTag => TaskLabel is null ? DisplaySource : $"{DisplaySource} · {TaskLabel}";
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
