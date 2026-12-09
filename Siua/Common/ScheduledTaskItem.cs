using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;

namespace Siua.Common;

public enum ScheduledTaskRepeatMode
{
    Once,
    Daily,
    Weekly
}

public enum ScheduledTaskPostAction
{
    None,
    CloseApp,
    ShutdownComputer
}

/// <summary>表示一条定时刷课任务及其调度、课程队列和完成后操作配置。</summary>
public partial class ScheduledTaskItem : ObservableObject
{
    private static readonly string[] WeekdayNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    [ObservableProperty] private string _id = Guid.NewGuid().ToString("N");
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private string _platform = LearningPlatformCatalog.XueXiTong;
    [ObservableProperty] private bool _useAutoLogin;
    [ObservableProperty] private string? _accountId;
    [ObservableProperty] private string _accountDisplayName = string.Empty;
    [ObservableProperty] private List<string> _courses = [];
    [ObservableProperty] private ScheduledTaskRepeatMode _repeatMode = ScheduledTaskRepeatMode.Daily;
    [ObservableProperty] private DateTime? _scheduledDateTime;
    [ObservableProperty] private string _timeOfDay = "22:00";
    [ObservableProperty] private int[] _daysOfWeek = [1, 2, 3, 4, 5];
    [ObservableProperty] private ScheduledTaskPostAction _postAction = ScheduledTaskPostAction.None;
    [ObservableProperty] private DateTime? _lastRunAt;
    [ObservableProperty] private string _lastRunSummary = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isRunningNow;

    [ObservableProperty]
    [property: JsonIgnore]
    private string _liveProgressText = string.Empty;

    partial void OnNameChanged(string value) => NotifyDisplayProperties();
    partial void OnDescriptionChanged(string value) => NotifyDisplayProperties();
    partial void OnIsEnabledChanged(bool value) => NotifyDisplayProperties();
    partial void OnPlatformChanged(string value) => NotifyDisplayProperties();
    partial void OnUseAutoLoginChanged(bool value) => NotifyDisplayProperties();
    partial void OnAccountDisplayNameChanged(string value) => NotifyDisplayProperties();
    partial void OnCoursesChanged(List<string> value) => NotifyDisplayProperties();
    partial void OnRepeatModeChanged(ScheduledTaskRepeatMode value) => NotifyDisplayProperties();
    partial void OnScheduledDateTimeChanged(DateTime? value) => NotifyDisplayProperties();
    partial void OnTimeOfDayChanged(string value) => NotifyDisplayProperties();
    partial void OnDaysOfWeekChanged(int[] value) => NotifyDisplayProperties();
    partial void OnPostActionChanged(ScheduledTaskPostAction value) => NotifyDisplayProperties();
    partial void OnLastRunAtChanged(DateTime? value) => NotifyDisplayProperties();
    partial void OnLastRunSummaryChanged(string value) => NotifyDisplayProperties();
    partial void OnIsRunningNowChanged(bool value) => NotifyDisplayProperties();
    partial void OnLiveProgressTextChanged(string value) => NotifyDisplayProperties();

    public void NotifyDisplayProperties()
    {
        OnPropertyChanged(nameof(ScheduleBadgeText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(TargetMetaText));
        OnPropertyChanged(nameof(NextRunText));
        OnPropertyChanged(nameof(PostActionBadgeText));
        OnPropertyChanged(nameof(HasPostActionBadge));
        OnPropertyChanged(nameof(IsShutdownAction));
        OnPropertyChanged(nameof(HasLastRunSummary));
    }

    [JsonIgnore]
    public string ScheduleBadgeText => RepeatMode switch
    {
        ScheduledTaskRepeatMode.Once => ScheduledDateTime is { } dt ? $"单次 · {dt:MM-dd HH:mm}" : "单次",
        ScheduledTaskRepeatMode.Daily => $"每天 {NormalizeTimeOfDay(TimeOfDay):hh\\:mm}",
        ScheduledTaskRepeatMode.Weekly => FormatWeeklyBadge(),
        _ => "定时"
    };

    [JsonIgnore]
    public string SummaryText => !string.IsNullOrWhiteSpace(Description)
        ? Description.Trim()
        : Courses.Count > 0
            ? $"按顺序执行 {Courses.Count} 门{Platform}课程：{string.Join("；", Courses.Take(2))}"
            : "尚未选择课程";

    [JsonIgnore]
    public string TargetMetaText
    {
        get
        {
            var accountPart = UseAutoLogin && !string.IsNullOrWhiteSpace(AccountDisplayName)
                ? $"账号：{AccountDisplayName}"
                : UseAutoLogin
                    ? "自动登录"
                    : "手动登录";
            return $"{Platform} · {accountPart} · {Courses.Count} 门课程";
        }
    }

    [JsonIgnore]
    public string NextRunText
    {
        get
        {
            if (IsRunningNow)
                return string.IsNullOrWhiteSpace(LiveProgressText) ? "正在执行中…" : LiveProgressText;
            if (!IsEnabled)
                return "已停用";
            var now = DateTime.Now;
            var next = ComputeNextRunTime(now);
            return next is { } dt
                ? $"下次执行：{dt:yyyy/M/d HH:mm:ss}（{FormatRelativeCountdown(now, dt)}）"
                : "暂无后续计划";
        }
    }

    public static string FormatRelativeCountdown(DateTime now, DateTime target)
    {
        var diff = target - now;
        if (diff.TotalMinutes < 1)
            return "不到 1 分钟后";
        if (diff.TotalHours < 1)
            return $"{(int)Math.Ceiling(diff.TotalMinutes)} 分钟后";
        if (diff.TotalDays < 1)
            return $"约 {diff.Hours} 小时 {diff.Minutes} 分钟后";
        return $"约 {diff.Days} 天 {diff.Hours} 小时后";
    }

    [JsonIgnore] public bool HasPostActionBadge => PostAction != ScheduledTaskPostAction.None;
    [JsonIgnore] public bool IsShutdownAction => PostAction == ScheduledTaskPostAction.ShutdownComputer;
    [JsonIgnore] public bool HasLastRunSummary => !string.IsNullOrWhiteSpace(LastRunSummary);

    [JsonIgnore]
    public string PostActionBadgeText => PostAction switch
    {
        ScheduledTaskPostAction.CloseApp => "完成后退出程序",
        ScheduledTaskPostAction.ShutdownComputer => "完成后关机",
        _ => string.Empty
    };

    public DateTime? ComputeNextRunTime(DateTime now)
    {
        if (RepeatMode == ScheduledTaskRepeatMode.Once)
        {
            if (ScheduledDateTime is not { } target)
                return null;
            var normalized = TrimSeconds(target);
            if (LastRunAt is { } lastRun && lastRun >= normalized)
                return null;
            return normalized > now ? normalized : null;
        }

        var time = NormalizeTimeOfDay(TimeOfDay);
        if (RepeatMode == ScheduledTaskRepeatMode.Daily)
        {
            var today = now.Date.Add(time);
            if (today > now && !AlreadyRanForSlot(today))
                return today;
            return today.AddDays(1);
        }

        var allowedDays = NormalizeDaysOfWeek(DaysOfWeek);
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = now.Date.AddDays(offset);
            if (!allowedDays.Contains((int)date.DayOfWeek))
                continue;
            var candidate = date.Add(time);
            if (candidate > now && !AlreadyRanForSlot(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>判断在当前时间点是否到达一次尚未执行的触发槽（允许同一分钟内补触一次）。</summary>
    public bool IsDueAt(DateTime now)
    {
        if (!IsEnabled || IsRunningNow || Courses.Count == 0)
            return false;

        DateTime? slot;
        if (RepeatMode == ScheduledTaskRepeatMode.Once)
        {
            if (ScheduledDateTime is not { } target)
                return false;
            slot = TrimSeconds(target);
        }
        else
        {
            var time = NormalizeTimeOfDay(TimeOfDay);
            var candidate = now.Date.Add(time);
            if (RepeatMode == ScheduledTaskRepeatMode.Weekly)
            {
                var allowedDays = NormalizeDaysOfWeek(DaysOfWeek);
                if (!allowedDays.Contains((int)now.DayOfWeek))
                    return false;
            }
            slot = candidate;
        }

        var delta = (now - slot.Value).TotalSeconds;
        if (delta is < 0 or >= 60)
            return false;

        return LastRunAt is not { } lastRun || lastRun < slot.Value;
    }

    private bool AlreadyRanForSlot(DateTime slot) =>
        LastRunAt is { } lastRun && lastRun >= slot;

    private string FormatWeeklyBadge()
    {
        var days = NormalizeDaysOfWeek(DaysOfWeek);
        var timeText = $"{NormalizeTimeOfDay(TimeOfDay):hh\\:mm}";
        if (days.Length == 7)
            return $"每天 {timeText}";
        if (days.SequenceEqual([1, 2, 3, 4, 5]))
            return $"工作日 {timeText}";
        return $"{string.Join("、", days.Select(d => WeekdayNames[d]))} {timeText}";
    }

    public static TimeSpan NormalizeTimeOfDay(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            TimeSpan.TryParseExact(value.Trim(), ["hh\\:mm", "h\\:mm", "hh\\:mm\\:ss"], CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
        {
            return new TimeSpan(parsed.Hours, parsed.Minutes, 0);
        }

        return new TimeSpan(22, 0, 0);
    }

    public static int[] NormalizeDaysOfWeek(IEnumerable<int>? days)
    {
        var valid = (days ?? [])
            .Where(d => d is >= 0 and <= 6)
            .Distinct()
            .OrderBy(d => d == 0 ? 7 : d)
            .ToArray();
        return valid.Length > 0 ? valid : [0, 1, 2, 3, 4, 5, 6];
    }

    private static DateTime TrimSeconds(DateTime dt) =>
        new(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0, dt.Kind);

    public ScheduledTaskItem Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        IsEnabled = IsEnabled,
        Platform = Platform,
        UseAutoLogin = UseAutoLogin,
        AccountId = AccountId,
        AccountDisplayName = AccountDisplayName,
        Courses = [.. Courses],
        RepeatMode = RepeatMode,
        ScheduledDateTime = ScheduledDateTime,
        TimeOfDay = TimeOfDay,
        DaysOfWeek = NormalizeDaysOfWeek(DaysOfWeek),
        PostAction = PostAction,
        LastRunAt = LastRunAt,
        LastRunSummary = LastRunSummary
    };
}
