using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

public partial class WeekdayChoice : ObservableObject
{
    public int DayValue { get; }
    public string Label { get; }
    [ObservableProperty] private bool _isSelected;

    public WeekdayChoice(int dayValue, string label, bool isSelected = false)
    {
        DayValue = dayValue;
        Label = label;
        _isSelected = isSelected;
    }
}

public partial class ScheduledCourseCandidate : ObservableObject
{
    public string Url { get; }
    public string Alias { get; }
    public bool HasAlias => !string.IsNullOrWhiteSpace(Alias);
    public string DisplayTitle => HasAlias ? Alias : Url;
    [ObservableProperty] private bool _isSelected;

    public ScheduledCourseCandidate(string url, string? alias, bool isSelected = false)
    {
        Url = url;
        Alias = alias ?? string.Empty;
        _isSelected = isSelected;
    }
}

public sealed record QueuedCourseEntry(int OrderNumber, string Url, string DisplayTitle, bool HasAlias);

/// <summary>新建与编辑定时刷课任务的独立表单页面 ViewModel。</summary>
public partial class ScheduledTaskEditorViewModel : PageBase
{
    private readonly GlobalSettings _settings;
    private readonly PageNavigationService _navigationService;
    private readonly ILogService _logService;
    private readonly ToastService? _toastService;
    private string? _editingTaskId;

    public string[] Platforms { get; } = [LearningPlatformCatalog.XueXiTong, LearningPlatformCatalog.ZhiHuiShu];

    public ObservableCollection<WeekdayChoice> Weekdays { get; } =
    [
        new(1, "周一", true),
        new(2, "周二", true),
        new(3, "周三", true),
        new(4, "周四", true),
        new(5, "周五", true),
        new(6, "周六", false),
        new(0, "周日", false)
    ];

    public ObservableCollection<LoginAccount> PlatformAccounts { get; } = [];
    public ObservableCollection<ScheduledCourseCandidate> AvailableCourses { get; } = [];
    public ObservableCollection<QueuedCourseEntry> OrderedCourses { get; } = [];
    private readonly List<string> _selectedCourseQueue = [];
    private bool _syncingSelection;

    public ScheduledTaskEditorViewModel(
        GlobalSettings settings,
        PageNavigationService navigationService,
        ILogService logService,
        ToastService? toastService = null)
        : base("编辑定时任务", MaterialIconKind.CalendarClockOutline, 11)
    {
        _settings = settings;
        _navigationService = navigationService;
        _logService = logService;
        _toastService = toastService;

        foreach (var day in Weekdays)
            day.PropertyChanged += (_, _) => UpdateNextRunPreview();

        BeginNewTask();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageHeading))]
    [NotifyPropertyChangedFor(nameof(PageSubheading))]
    private bool _isNewTask = true;

    public string PageHeading => IsNewTask ? "新建定时任务" : "编辑定时任务";
    public string PageSubheading => "设置自动启动时间、账号与按序执行的课程列表，支持完成后自动退出或关机";

    [ObservableProperty] private string _taskName = string.Empty;
    [ObservableProperty] private string _taskDescription = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnceMode))]
    [NotifyPropertyChangedFor(nameof(IsDailyMode))]
    [NotifyPropertyChangedFor(nameof(IsWeeklyMode))]
    private ScheduledTaskRepeatMode _repeatMode = ScheduledTaskRepeatMode.Daily;

    public bool IsOnceMode => RepeatMode == ScheduledTaskRepeatMode.Once;
    public bool IsDailyMode => RepeatMode == ScheduledTaskRepeatMode.Daily;
    public bool IsWeeklyMode => RepeatMode == ScheduledTaskRepeatMode.Weekly;

    [ObservableProperty] private DateTime? _onceDate = DateTime.Today;
    [ObservableProperty] private decimal? _hourValue = 22;
    [ObservableProperty] private decimal? _minuteValue = 0;
    [ObservableProperty] private string _nextRunPreviewText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsXueXiTongPlatform))]
    [NotifyPropertyChangedFor(nameof(IsZhiHuiShuPlatform))]
    private string _selectedPlatform = LearningPlatformCatalog.XueXiTong;

    public bool IsXueXiTongPlatform => string.Equals(SelectedPlatform, LearningPlatformCatalog.XueXiTong, StringComparison.Ordinal);
    public bool IsZhiHuiShuPlatform => string.Equals(SelectedPlatform, LearningPlatformCatalog.ZhiHuiShu, StringComparison.Ordinal);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectAccount))]
    [NotifyPropertyChangedFor(nameof(AccountStatusNote))]
    private bool _useAutoLogin = true;
    [ObservableProperty] private LoginAccount? _selectedAccount;
    public bool HasPlatformAccounts => PlatformAccounts.Count > 0;
    public bool CanSelectAccount => UseAutoLogin && HasPlatformAccounts;
    public string AccountStatusNote => !UseAutoLogin
        ? "未启用自动登录；任务启动浏览器后需自行保持本地缓存登录状态"
        : PlatformAccounts.Count == 0
            ? $"尚未添加「{SelectedPlatform}」账号，请先前往「账号管理」添加或关闭自动登录"
            : "优先使用加密保存的登录状态并自动填充账号密码";

    [ObservableProperty] private string _newCourseUrl = string.Empty;
    public bool HasAvailableCourses => AvailableCourses.Count > 0;
    public bool HasOrderedCourses => OrderedCourses.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPostActionNone))]
    [NotifyPropertyChangedFor(nameof(IsPostActionCloseApp))]
    [NotifyPropertyChangedFor(nameof(IsPostActionShutdown))]
    private ScheduledTaskPostAction _postAction = ScheduledTaskPostAction.None;

    public bool IsPostActionNone => PostAction == ScheduledTaskPostAction.None;
    public bool IsPostActionCloseApp => PostAction == ScheduledTaskPostAction.CloseApp;
    public bool IsPostActionShutdown => PostAction == ScheduledTaskPostAction.ShutdownComputer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    private string _validationError = string.Empty;
    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    partial void OnRepeatModeChanged(ScheduledTaskRepeatMode value) => UpdateNextRunPreview();
    partial void OnOnceDateChanged(DateTime? value) => UpdateNextRunPreview();
    partial void OnHourValueChanged(decimal? value) => UpdateNextRunPreview();
    partial void OnMinuteValueChanged(decimal? value) => UpdateNextRunPreview();

    partial void OnSelectedPlatformChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        RefreshPlatformAccounts(preferredAccountId: null);
        RefreshAvailableCourses(preserveQueue: false);
    }

    public void BeginNewTask()
    {
        _editingTaskId = null;
        IsNewTask = true;
        ValidationError = string.Empty;
        TaskName = $"定时刷课任务 {_settings.ScheduledTasks.Count + 1}";
        TaskDescription = string.Empty;
        IsEnabled = true;
        RepeatMode = ScheduledTaskRepeatMode.Daily;
        var defaultTime = DateTime.Now.AddMinutes(30);
        OnceDate = defaultTime.Date;
        HourValue = defaultTime.Hour;
        MinuteValue = defaultTime.Minute;
        foreach (var day in Weekdays)
            day.IsSelected = day.DayValue is >= 1 and <= 5;
        PostAction = ScheduledTaskPostAction.None;

        var defaultPlatform = LearningPlatformCatalog.IsSupported(_settings.CurrentPlatform)
            ? _settings.CurrentPlatform
            : LearningPlatformCatalog.XueXiTong;
        SelectedPlatform = defaultPlatform;
        UseAutoLogin = _settings.Login.Enabled;
        RefreshPlatformAccounts(_settings.Login.SelectedAccountId);
        _selectedCourseQueue.Clear();
        RefreshAvailableCourses(preserveQueue: false);
        RebuildOrderedCourses();
        NewCourseUrl = string.Empty;
        UpdateNextRunPreview();
    }

    public void BeginEditTask(ScheduledTaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        _editingTaskId = task.Id;
        IsNewTask = false;
        ValidationError = string.Empty;
        TaskName = task.Name;
        TaskDescription = task.Description;
        IsEnabled = task.IsEnabled;
        RepeatMode = task.RepeatMode;

        if (task.ScheduledDateTime is { } dt)
        {
            OnceDate = dt.Date;
            HourValue = dt.Hour;
            MinuteValue = dt.Minute;
        }
        else
        {
            var t = ScheduledTaskItem.NormalizeTimeOfDay(task.TimeOfDay);
            OnceDate = DateTime.Today;
            HourValue = t.Hours;
            MinuteValue = t.Minutes;
        }

        var days = ScheduledTaskItem.NormalizeDaysOfWeek(task.DaysOfWeek).ToHashSet();
        foreach (var w in Weekdays)
            w.IsSelected = days.Contains(w.DayValue);

        PostAction = task.PostAction;

        var platform = LearningPlatformCatalog.IsSupported(task.Platform)
            ? task.Platform
            : LearningPlatformCatalog.XueXiTong;
        SelectedPlatform = platform;
        UseAutoLogin = task.UseAutoLogin;
        RefreshPlatformAccounts(task.AccountId);

        _selectedCourseQueue.Clear();
        foreach (var url in (task.Courses ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal))
            _selectedCourseQueue.Add(url);

        RefreshAvailableCourses(preserveQueue: true);
        RebuildOrderedCourses();
        NewCourseUrl = string.Empty;
        UpdateNextRunPreview();
    }

    [RelayCommand]
    private void SetRepeatMode(string? modeText)
    {
        if (Enum.TryParse<ScheduledTaskRepeatMode>(modeText, out var parsed))
            RepeatMode = parsed;
    }

    [RelayCommand]
    private void ApplyQuickPreset(string? preset)
    {
        var now = DateTime.Now;
        switch (preset)
        {
            case "In10Min":
            {
                var target = now.AddMinutes(10);
                RepeatMode = ScheduledTaskRepeatMode.Once;
                OnceDate = target.Date;
                HourValue = target.Hour;
                MinuteValue = target.Minute;
                break;
            }
            case "Tonight23":
            {
                HourValue = 23;
                MinuteValue = 0;
                if (RepeatMode == ScheduledTaskRepeatMode.Once)
                {
                    var today23 = now.Date.AddHours(23);
                    OnceDate = today23 > now ? now.Date : now.Date.AddDays(1);
                }
                break;
            }
            case "Tomorrow08":
            {
                HourValue = 8;
                MinuteValue = 0;
                if (RepeatMode == ScheduledTaskRepeatMode.Once)
                    OnceDate = now.Date.AddDays(1);
                break;
            }
        }
    }

    [RelayCommand]
    private void ToggleWeekday(WeekdayChoice? day)
    {
        if (day is not null)
            day.IsSelected = !day.IsSelected;
    }

    [RelayCommand]
    private void SetPostAction(string? actionText)
    {
        if (Enum.TryParse<ScheduledTaskPostAction>(actionText, out var parsed))
            PostAction = parsed;
    }

    [RelayCommand]
    private void SetPlatform(string? platform)
    {
        if (!string.IsNullOrWhiteSpace(platform))
            SelectedPlatform = platform;
    }

    [RelayCommand]
    private void SelectAllCourses()
    {
        foreach (var item in AvailableCourses)
            item.IsSelected = true;
    }

    [RelayCommand]
    private void ClearAllCourses()
    {
        foreach (var item in AvailableCourses)
            item.IsSelected = false;
        _selectedCourseQueue.Clear();
        RebuildOrderedCourses();
    }

    [RelayCommand]
    private void AddQuickCourse()
    {
        ValidationError = string.Empty;
        var raw = NewCourseUrl.Trim();
        if (!LearningPlatformCatalog.TryValidateCourseUrl(SelectedPlatform, raw, out var normalized, out var error))
        {
            ValidationError = error;
            return;
        }

        _settings.AddCourseForPlatform(SelectedPlatform, normalized);
        if (!_selectedCourseQueue.Contains(normalized, StringComparer.Ordinal))
            _selectedCourseQueue.Add(normalized);

        RefreshAvailableCourses(preserveQueue: true);
        RebuildOrderedCourses();
        NewCourseUrl = string.Empty;
    }

    [RelayCommand]
    private void MoveCourseUp(QueuedCourseEntry? entry)
    {
        if (entry is null) return;
        var idx = _selectedCourseQueue.IndexOf(entry.Url);
        if (idx <= 0) return;
        (_selectedCourseQueue[idx - 1], _selectedCourseQueue[idx]) = (_selectedCourseQueue[idx], _selectedCourseQueue[idx - 1]);
        RebuildOrderedCourses();
    }

    [RelayCommand]
    private void MoveCourseDown(QueuedCourseEntry? entry)
    {
        if (entry is null) return;
        var idx = _selectedCourseQueue.IndexOf(entry.Url);
        if (idx < 0 || idx >= _selectedCourseQueue.Count - 1) return;
        (_selectedCourseQueue[idx + 1], _selectedCourseQueue[idx]) = (_selectedCourseQueue[idx], _selectedCourseQueue[idx + 1]);
        RebuildOrderedCourses();
    }

    [RelayCommand]
    private void RemoveQueuedCourse(QueuedCourseEntry? entry)
    {
        if (entry is null) return;
        _selectedCourseQueue.Remove(entry.Url);
        _syncingSelection = true;
        try
        {
            var match = AvailableCourses.FirstOrDefault(c => string.Equals(c.Url, entry.Url, StringComparison.Ordinal));
            if (match is not null)
                match.IsSelected = false;
        }
        finally
        {
            _syncingSelection = false;
        }
        RebuildOrderedCourses();
    }

    [RelayCommand]
    private void SaveTask()
    {
        ValidationError = string.Empty;
        var trimmedName = TaskName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            ValidationError = "请填写定时任务名称。";
            return;
        }

        if (_selectedCourseQueue.Count == 0)
        {
            ValidationError = "请至少选择或添加一门需要执行的课程。";
            return;
        }

        if (UseAutoLogin && SelectedAccount is null)
        {
            ValidationError = $"当前启用了自动登录，但尚未选择「{SelectedPlatform}」账号。";
            return;
        }

        var days = Weekdays.Where(d => d.IsSelected).Select(d => d.DayValue).ToArray();
        if (RepeatMode == ScheduledTaskRepeatMode.Weekly && days.Length == 0)
        {
            ValidationError = "每周循环模式下请至少选择一天。";
            return;
        }

        var hour = Math.Clamp((int)(HourValue ?? 22), 0, 23);
        var minute = Math.Clamp((int)(MinuteValue ?? 0), 0, 59);
        var timeOfDay = $"{hour:D2}:{minute:D2}";
        DateTime? scheduledAt = null;
        if (RepeatMode == ScheduledTaskRepeatMode.Once)
        {
            var baseDate = (OnceDate ?? DateTime.Today).Date;
            scheduledAt = new DateTime(baseDate.Year, baseDate.Month, baseDate.Day, hour, minute, 0);
            if (IsEnabled && scheduledAt.Value <= DateTime.Now)
            {
                ValidationError = "单次定时任务的执行时间必须晚于当前时间。";
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(_editingTaskId) &&
            _settings.ScheduledTasks.FirstOrDefault(t => string.Equals(t.Id, _editingTaskId, StringComparison.Ordinal)) is { } existing)
        {
            existing.Name = trimmedName;
            existing.Description = TaskDescription.Trim();
            existing.IsEnabled = IsEnabled;
            existing.Platform = SelectedPlatform;
            existing.UseAutoLogin = UseAutoLogin;
            existing.AccountId = UseAutoLogin ? SelectedAccount?.Id : null;
            existing.AccountDisplayName = UseAutoLogin ? SelectedAccount?.DisplayName ?? string.Empty : string.Empty;
            existing.Courses = [.. _selectedCourseQueue];
            existing.RepeatMode = RepeatMode;
            existing.ScheduledDateTime = scheduledAt;
            existing.TimeOfDay = timeOfDay;
            existing.DaysOfWeek = ScheduledTaskItem.NormalizeDaysOfWeek(days);
            existing.PostAction = PostAction;
            existing.NotifyDisplayProperties();
            _logService.AddLog(LogLevel.Info, "Schedule", $"已更新定时任务「{existing.Name}」（{existing.Courses.Count} 门课程）");
            _toastService?.Success($"已保存定时任务「{existing.Name}」");
        }
        else
        {
            var created = new ScheduledTaskItem
            {
                Name = trimmedName,
                Description = TaskDescription.Trim(),
                IsEnabled = IsEnabled,
                Platform = SelectedPlatform,
                UseAutoLogin = UseAutoLogin,
                AccountId = UseAutoLogin ? SelectedAccount?.Id : null,
                AccountDisplayName = UseAutoLogin ? SelectedAccount?.DisplayName ?? string.Empty : string.Empty,
                Courses = [.. _selectedCourseQueue],
                RepeatMode = RepeatMode,
                ScheduledDateTime = scheduledAt,
                TimeOfDay = timeOfDay,
                DaysOfWeek = ScheduledTaskItem.NormalizeDaysOfWeek(days),
                PostAction = PostAction
            };
            _settings.ScheduledTasks.Add(created);
            _logService.AddLog(LogLevel.Info, "Schedule", $"已新建定时任务「{created.Name}」（{created.Courses.Count} 门课程）");
            _toastService?.Success($"已创建定时任务「{created.Name}」");
        }

        _ = _settings.SaveToJson();
        _navigationService.RequestNavigation<ScheduledTasksViewModel>();
    }

    [RelayCommand]
    private void Cancel() => _navigationService.RequestNavigation<ScheduledTasksViewModel>();

    private void RefreshPlatformAccounts(string? preferredAccountId)
    {
        PlatformAccounts.Clear();
        foreach (var account in _settings.Accounts.Where(a => string.Equals(a.Platform, SelectedPlatform, StringComparison.Ordinal)))
            PlatformAccounts.Add(account);

        SelectedAccount = !string.IsNullOrWhiteSpace(preferredAccountId)
            ? PlatformAccounts.FirstOrDefault(a => string.Equals(a.Id, preferredAccountId, StringComparison.Ordinal))
            : PlatformAccounts.FirstOrDefault();

        OnPropertyChanged(nameof(HasPlatformAccounts));
        OnPropertyChanged(nameof(CanSelectAccount));
        OnPropertyChanged(nameof(AccountStatusNote));
    }

    private void RefreshAvailableCourses(bool preserveQueue)
    {
        _syncingSelection = true;
        try
        {
            if (!preserveQueue)
                _selectedCourseQueue.Clear();

            AvailableCourses.Clear();
            var allUrls = _settings.GetCoursesForPlatform(SelectedPlatform)
                .Concat(_selectedCourseQueue)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.Ordinal);

            foreach (var url in allUrls)
            {
                var selected = _selectedCourseQueue.Contains(url, StringComparer.Ordinal);
                var candidate = new ScheduledCourseCandidate(url, _settings.GetCourseAlias(url), selected);
                candidate.PropertyChanged += (_, args) =>
                {
                    if (_syncingSelection || args.PropertyName != nameof(ScheduledCourseCandidate.IsSelected))
                        return;
                    if (candidate.IsSelected)
                    {
                        if (!_selectedCourseQueue.Contains(candidate.Url, StringComparer.Ordinal))
                            _selectedCourseQueue.Add(candidate.Url);
                    }
                    else
                    {
                        _selectedCourseQueue.Remove(candidate.Url);
                    }
                    RebuildOrderedCourses();
                };
                AvailableCourses.Add(candidate);
            }
            OnPropertyChanged(nameof(HasAvailableCourses));
        }
        finally
        {
            _syncingSelection = false;
        }
        RebuildOrderedCourses();
    }

    private void RebuildOrderedCourses()
    {
        OrderedCourses.Clear();
        for (var i = 0; i < _selectedCourseQueue.Count; i++)
        {
            var url = _selectedCourseQueue[i];
            var alias = _settings.GetCourseAlias(url);
            OrderedCourses.Add(new QueuedCourseEntry(i + 1, url, string.IsNullOrWhiteSpace(alias) ? url : alias, !string.IsNullOrWhiteSpace(alias)));
        }
        OnPropertyChanged(nameof(HasOrderedCourses));
    }

    private void UpdateNextRunPreview()
    {
        var hour = Math.Clamp((int)(HourValue ?? 22), 0, 23);
        var minute = Math.Clamp((int)(MinuteValue ?? 0), 0, 59);
        var temp = new ScheduledTaskItem
        {
            IsEnabled = true,
            RepeatMode = RepeatMode,
            ScheduledDateTime = RepeatMode == ScheduledTaskRepeatMode.Once
                ? new DateTime((OnceDate ?? DateTime.Today).Year, (OnceDate ?? DateTime.Today).Month, (OnceDate ?? DateTime.Today).Day, hour, minute, 0)
                : null,
            TimeOfDay = $"{hour:D2}:{minute:D2}",
            DaysOfWeek = Weekdays.Where(d => d.IsSelected).Select(d => d.DayValue).ToArray()
        };

        var next = temp.ComputeNextRunTime(DateTime.Now);
        NextRunPreviewText = next is { } dt
            ? $"预计下次触发时间：{dt:yyyy/MM/dd HH:mm:ss}"
            : RepeatMode == ScheduledTaskRepeatMode.Once
                ? "指定的时间已过，请调整到未来的日期与时间"
                : "请至少选择一个执行日期";
    }
}
