using System;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理课程启动、执行策略与 OCR 服务操作。</summary>
public partial class StartViewModel : PageBase
{
    [ObservableProperty] private string _selectedPlatform;
    [ObservableProperty] private bool _isRunning = false;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallPix2TextCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartPix2TextCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopPix2TextCommand))]
    [NotifyPropertyChangedFor(nameof(Pix2TextInstallButtonText))]
    [NotifyPropertyChangedFor(nameof(IsPix2TextBusy))]
    private bool _isInstallingPix2Text;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallPix2TextCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartPix2TextCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopPix2TextCommand))]
    [NotifyPropertyChangedFor(nameof(Pix2TextStartButtonText))]
    [NotifyPropertyChangedFor(nameof(IsPix2TextBusy))]
    private bool _isStartingPix2Text;
    private bool _mainLoopRunning = false;
    [ObservableProperty]
    private GlobalSettings _settings;
    private readonly ICoreService _coreService;
    private readonly CourseTaskScheduler _scheduler;
    private readonly ActiveBrowserRegistry _browserRegistry;
    private readonly ILogService _logService;
    private CancellationTokenSource? _pickerCts;
    public ObservableCollection<CourseChoice> CourseChoices { get; } = [];
    public ObservableCollection<CourseTask> Tasks => _scheduler.Tasks;
    public bool HasTasks => Tasks.Count > 0;
    public bool IsMultiCourseMode => Settings.MultiCourseMode;
    public bool ShowSingleCoursePicker => HasConfiguredCourse && !IsMultiCourseMode;
    public bool ShowMultiCoursePicker => HasConfiguredCourse && IsMultiCourseMode;
    public bool IsPix2TextBusy => IsInstallingPix2Text || IsStartingPix2Text;
    public string Pix2TextInstallButtonText => IsInstallingPix2Text ? "安装中…" : "安装";
    public string Pix2TextStartButtonText => IsStartingPix2Text ? "启动中…" : "启动";
    public int SelectedCourseCount => CourseChoices.Count(c => c.IsSelected);
    public int RunningTaskCount => Tasks.Count(t => !t.IsFinished && t.Status != "排队中");
    public int FinishedTaskCount => Tasks.Count(t => t.Status == "处理完成");
    public int QueuedTaskCount => Tasks.Count(t => t.Status == "排队中");
    public string SelectionSummary => IsMultiCourseMode ? $"已选择 {SelectedCourseCount} / {CourseChoices.Count} 门课程" : $"{Settings.Courses.Count} 门可用课程";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTaskTab))]
    [NotifyPropertyChangedFor(nameof(IsStrategyTab))]
    [NotifyPropertyChangedFor(nameof(IsOverlayTab))]
    private int _workspaceTab;
    public bool IsTaskTab => WorkspaceTab == 0;
    public bool IsStrategyTab => WorkspaceTab == 1;
    public bool IsOverlayTab => WorkspaceTab == 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayScanMode))]
    [NotifyPropertyChangedFor(nameof(IsOverlayPickerMode))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHtmlMode))]
    private int _overlayAddMode;
    public bool IsOverlayScanMode => OverlayAddMode == 0;
    public bool IsOverlayPickerMode => OverlayAddMode == 1;
    public bool IsOverlayHtmlMode => OverlayAddMode == 2;

    public ObservableCollection<ActiveBrowserPageOption> ActiveBrowserPages { get; } = [];
    [ObservableProperty] private ActiveBrowserPageOption? _selectedBrowserPage;
    public bool HasActiveBrowserPages => ActiveBrowserPages.Count > 0;
    public ObservableCollection<ScannedOverlayItem> ScannedOverlays { get; } = [];
    public bool HasScannedOverlays => ScannedOverlays.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanBrowserOverlaysCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartBrowserOverlayPickerCommand))]
    private bool _isOverlayAssistBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanBrowserOverlaysCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartBrowserOverlayPickerCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelBrowserOverlayPickerCommand))]
    private bool _isBrowserPickerActive;

    [ObservableProperty] private string _overlayPickerStatusText = "选择运行中的浏览器页面后点击「开始拾取」";

    public string[] OverlayPlatformOptions { get; } =
        [OverlayPlatforms.All, LearningPlatformCatalog.XueXiTong, LearningPlatformCatalog.ZhiHuiShu];
    public string[] OverlayKindOptions { get; } = ["自动识别", "普通关闭遮罩", "答题遮罩"];
    [ObservableProperty] private string _overlayRuleName = string.Empty;
    [ObservableProperty] private string _overlayRulePlatform = OverlayPlatforms.All;
    [ObservableProperty] private string _overlayRuleKindOption = "自动识别";
    [ObservableProperty] private string _overlayHtmlInput = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOverlayFeedback))]
    private string _overlayFeedbackMessage = string.Empty;
    [ObservableProperty] private NotificationType _overlayFeedbackSeverity = NotificationType.Information;
    public bool HasOverlayFeedback => !string.IsNullOrWhiteSpace(OverlayFeedbackMessage);
    public int TotalOverlayRuleCount => Settings.OverlayRules.Count;
    public int EnabledOverlayRuleCount => Settings.OverlayRules.Count(r => r.IsEnabled);
    public int CustomOverlayRuleCount => Settings.OverlayRules.Count(r => r.Source != OverlayRuleSource.BuiltIn);
    public bool HasOverlayRules => Settings.OverlayRules.Count > 0;

    public bool IsStopAction => IsRunning && _mainLoopRunning;
    public string StatusPillText => IsRunning ? $"运行中 · {RunningTaskCount} 个任务" : SelectedPlatform;
    public string StrategyModeSummary => Settings.AutoTest ? "AI 自动答题" : Settings.RandomTest ? "随机答题" : "仅视频与文档";
    public string StrategyVideoSummary => $"{Settings.VideoPlayRate:0.##}x · {(Settings.IsMuted ? "静音" : "有声")}{(Settings.TryFinishVideo ? " · 快速完成" : "")}";
    public string StrategyFlowSummary => $"{(Settings.JumpCompleted ? "跳过已完成" : "逐项执行")} · 间隔 {Settings.ChapterJumpInterval}ms";

    public string[] Platforms { get; } = [LearningPlatformCatalog.XueXiTong, LearningPlatformCatalog.ZhiHuiShu];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTaskMessage))]
    private string _taskMessage = "";
    public bool HasTaskMessage => !string.IsNullOrWhiteSpace(TaskMessage);
    private readonly Pix2TextService _pix2TextService;
    private readonly PageNavigationService _pageNavigationService;
    private readonly ILiveCaptionsService? _liveCaptionsService;
    private readonly SpeechTranscriptionService? _speechService;
    [ObservableProperty] private bool _isLiveCaptionsSupported;
    [ObservableProperty] private string _listeningTranscriptionDescription = string.Empty;
    private readonly Dictionary<string, string> _selectedCourseByPlatform =
        new(StringComparer.Ordinal);
    private ObservableCollection<string> _observedCourses;
    private LoginPreferences _observedLogin;
    private bool _refreshingAccounts;
    public ObservableCollection<LoginAccount> LoginAccounts { get; } = [];
    [ObservableProperty] private LoginAccount? _selectedLoginAccount;
    public bool IsAutoLoginSupported => LearningPlatformCatalog.IsSupported(SelectedPlatform);
    public bool CanConfigureAutoLogin => !IsRunning && IsAutoLoginSupported;
    public bool CanSelectLoginAccount => CanConfigureAutoLogin && Settings.Login.Enabled && LoginAccounts.Count > 0;
    public string AutoLoginDescription => !IsAutoLoginSupported ? "当前平台需手动登录，可在设置中预先保存账号"
        : !Settings.Login.Enabled ? "本次在浏览器中手动登录。"
        : LoginAccounts.Count == 0 ? "请先在「账号管理」中添加账号"
        : Settings.Login.Enabled && SelectedLoginAccount is null ? "请选择用于本次登录的账号"
        : "优先使用已保存的登录状态；无密码时手动登录，验证码需手动完成";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartRunningCommand))]
    private string? _selectedCourse;

    [ObservableProperty]
    private CourseChoice? _selectedSingleCourseChoice;

    private bool _syncingSingleCourse;
    public bool IsSelectedPlatformSupported => LearningPlatformCatalog.IsSupported(SelectedPlatform);
    public bool HasConfiguredCourse => Settings.Courses.Count > 0;
    public string PlatformAvailabilityText => !IsSelectedPlatformSupported
        ? "适配中 · 敬请期待"
        : HasConfiguredCourse
            ? "已就绪 · 可以开始"
            : "已适配 · 需先添加课程";
    public string RunButtonText => IsRunning
        ? _mainLoopRunning ? IsMultiCourseMode ? "停止全部任务" : "停止任务" : "正在停止"
        : IsMultiCourseMode ? "开始所选课程" : "开始刷课";

    public StartViewModel(GlobalSettings globalSettings, ICoreService coreService, Pix2TextService pix2TextService,
        PageNavigationService pageNavigationService, CourseTaskScheduler scheduler,
        ActiveBrowserRegistry? browserRegistry = null, ILogService? logService = null,
        ILiveCaptionsService? liveCaptionsService = null,
        SpeechTranscriptionService? speechService = null) : base("开始", MaterialIconKind.Application, 0)
    {
        _settings = globalSettings;
        _liveCaptionsService = liveCaptionsService;
        _speechService = speechService;
        RefreshLiveCaptionsCapability();
        _selectedPlatform = LearningPlatformCatalog.IsSupported(globalSettings.CurrentPlatform)
            ? globalSettings.CurrentPlatform
            : LearningPlatformCatalog.XueXiTong;
        if (!string.Equals(globalSettings.CurrentPlatform, _selectedPlatform, StringComparison.Ordinal))
            globalSettings.CurrentPlatform = _selectedPlatform;
        _coreService = coreService;
        _scheduler = scheduler;
        _browserRegistry = browserRegistry ?? ActiveBrowserRegistry.Default;
        _logService = logService ?? NullLogService.Instance;
        foreach (var existingTask in Tasks)
            existingTask.PropertyChanged += OnTaskPropertyChanged;
        Tasks.CollectionChanged += (_, args) =>
        {
            if (args.NewItems is not null)
                foreach (CourseTask task in args.NewItems) task.PropertyChanged += OnTaskPropertyChanged;
            if (args.OldItems is not null)
                foreach (CourseTask task in args.OldItems) task.PropertyChanged -= OnTaskPropertyChanged;
            ScheduleRefreshTaskCounts();
        };
        _pix2TextService = pix2TextService;
        _pageNavigationService = pageNavigationService;
        _observedCourses = Settings.Courses;
        _observedCourses.CollectionChanged += OnCoursesChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.CourseAliasesChanged += RefreshCourseChoices;
        _observedLogin = Settings.Login;
        _observedLogin.PropertyChanged += OnLoginChanged;
        Settings.Accounts.CollectionChanged += (_, _) => RefreshLoginAccounts();
        foreach (var existingRule in Settings.OverlayRules)
            existingRule.PropertyChanged += OnOverlayRulePropertyChanged;
        Settings.OverlayRules.CollectionChanged += OnOverlayRulesCollectionChanged;
        _browserRegistry.ActivePagesChanged += ScheduleRefreshActiveBrowserPages;
        RefreshActiveBrowserPages();
        RefreshLoginAccounts();
        RefreshSelectedCourse();
        RefreshCourseChoices();
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs args) => ScheduleRefreshTaskCounts();

    private void ScheduleRefreshTaskCounts()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshTaskCounts();
        else
            Dispatcher.UIThread.Post(RefreshTaskCounts);
    }

    partial void OnSelectedPlatformChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        Settings.CurrentPlatform = value;
        OnPropertyChanged(nameof(IsSelectedPlatformSupported));
        OnPropertyChanged(nameof(PlatformAvailabilityText));
        OnPropertyChanged(nameof(StatusPillText));
        RefreshSelectedCourse();
        RefreshLoginAccounts();
        StartRunningCommand.NotifyCanExecuteChanged();
        RetryTaskCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedCourseChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            _selectedCourseByPlatform.Remove(SelectedPlatform);
        else
            _selectedCourseByPlatform[SelectedPlatform] = value;

        if (!_syncingSingleCourse)
        {
            _syncingSingleCourse = true;
            try
            {
                SelectedSingleCourseChoice = CourseChoices.FirstOrDefault(c => string.Equals(c.Url, value, StringComparison.Ordinal));
            }
            finally
            {
                _syncingSingleCourse = false;
            }
        }
    }

    partial void OnSelectedSingleCourseChoiceChanged(CourseChoice? value)
    {
        if (_syncingSingleCourse)
            return;

        _syncingSingleCourse = true;
        try
        {
            if (value is not null)
                SelectedCourse = value.Url;
        }
        finally
        {
            _syncingSingleCourse = false;
        }
    }

    partial void OnIsRunningChanged(bool value)
    {
        RetryTaskCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(IsStopAction));
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(CanConfigureAutoLogin));
        OnPropertyChanged(nameof(CanSelectLoginAccount));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    private bool CanStartRunning() => IsRunning
        ? _mainLoopRunning
        : IsSelectedPlatformSupported &&
          (IsMultiCourseMode ? CourseChoices.Any(c => c.IsSelected) : SelectedCourse is not null && Settings.Courses.Contains(SelectedCourse)) &&
          (!IsAutoLoginSupported || !Settings.Login.Enabled || SelectedLoginAccount is not null);

    partial void OnSelectedLoginAccountChanged(LoginAccount? value)
    {
        if (!_refreshingAccounts) Settings.Login.SelectedAccountId = value?.Id;
        NotifyLoginState();
    }

    private void OnLoginChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(LoginPreferences.SelectedAccountId)) RefreshLoginAccounts();
        else NotifyLoginState();
    }

    private void RefreshLoginAccounts()
    {
        if (_refreshingAccounts) return;
        _refreshingAccounts = true;
        try
        {
            var selectedId = Settings.Login.SelectedAccountId;
            LoginAccounts.Clear();
            foreach (var account in Settings.Accounts.Where(a => a.Platform == Settings.CurrentPlatform)) LoginAccounts.Add(account);
            SelectedLoginAccount = LoginAccounts.FirstOrDefault(a => a.Id == selectedId);
        }
        finally { _refreshingAccounts = false; }
        NotifyLoginState();
    }

    private void NotifyLoginState()
    {
        OnPropertyChanged(nameof(IsAutoLoginSupported));
        OnPropertyChanged(nameof(CanConfigureAutoLogin));
        OnPropertyChanged(nameof(CanSelectLoginAccount));
        OnPropertyChanged(nameof(AutoLoginDescription));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectWorkspaceTab(string? tabIndex)
    {
        if (int.TryParse(tabIndex, out var index))
            WorkspaceTab = index;
    }

    [RelayCommand]
    private void SelectOverlayAddMode(string? modeIndex)
    {
        if (int.TryParse(modeIndex, out var index) && index is >= 0 and <= 2)
            OverlayAddMode = index;
    }

    partial void OnSelectedBrowserPageChanged(ActiveBrowserPageOption? value)
    {
        if (value is not null && OverlayPlatformOptions.Contains(value.Platform))
            OverlayRulePlatform = value.Platform;
    }

    private void ScheduleRefreshActiveBrowserPages()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshActiveBrowserPages();
        else
            Dispatcher.UIThread.Post(RefreshActiveBrowserPages);
    }

    [RelayCommand]
    private void RefreshActiveBrowserPages()
    {
        var previousId = SelectedBrowserPage?.SessionId;
        var entries = _browserRegistry.GetActivePages();
        ActiveBrowserPages.Clear();
        foreach (var entry in entries)
            ActiveBrowserPages.Add(new ActiveBrowserPageOption(entry));

        SelectedBrowserPage = ActiveBrowserPages.FirstOrDefault(p => p.SessionId == previousId)
            ?? ActiveBrowserPages.FirstOrDefault();
        OnPropertyChanged(nameof(HasActiveBrowserPages));
    }

    private bool CanRunOverlayAssist() => !IsOverlayAssistBusy && !IsBrowserPickerActive;
    private bool CanCancelBrowserPicker() => IsBrowserPickerActive;

    [RelayCommand(CanExecute = nameof(CanRunOverlayAssist))]
    private async Task ScanBrowserOverlaysAsync()
    {
        if (SelectedBrowserPage is null || SelectedBrowserPage.Page.IsClosed)
            RefreshActiveBrowserPages();

        var target = SelectedBrowserPage;
        if (target is null || target.Page.IsClosed)
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = "当前没有运行中的浏览器页面，请先在「课程任务」中启动刷课任务";
            return;
        }

        IsOverlayAssistBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var candidates = await OverlayRuntimeProbe.ScanVisibleOverlaysAsync(target.Page, target.Platform, cts.Token);
            ScannedOverlays.Clear();
            foreach (var candidate in candidates)
                ScannedOverlays.Add(new ScannedOverlayItem(candidate));
            OnPropertyChanged(nameof(HasScannedOverlays));

            if (ScannedOverlays.Count == 0)
            {
                OverlayFeedbackSeverity = NotificationType.Information;
                OverlayFeedbackMessage = "当前页面未扫描到可见遮罩浮层（已自动跳过受保护的成绩/交卷窗口）";
            }
            else
            {
                OverlayFeedbackSeverity = NotificationType.Success;
                OverlayFeedbackMessage = $"扫描完成，共发现 {ScannedOverlays.Count} 个可见浮层，可选择对应控件后直接添加或实测关闭并添加";
            }
        }
        catch (Exception ex)
        {
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = $"扫描页面浮层失败：{ex.Message}";
        }
        finally
        {
            IsOverlayAssistBusy = false;
        }
    }

    [RelayCommand]
    private void AddScannedOverlayRule(ScannedOverlayItem? item)
    {
        if (item is null)
            return;

        var platform = SelectedBrowserPage?.Platform ?? OverlayRulePlatform;
        var rule = OverlayRuntimeProbe.BuildRuleFromCandidate(
            item.Candidate,
            platform,
            OverlayRuleSource.BrowserPicked,
            item.SelectedAction?.Action,
            item.RuleName);
        if (rule is null)
        {
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = "未从该浮层识别到可用的安全操作控件，请尝试改用「点击拾取」模式";
            return;
        }

        if (Settings.HasBuiltInContainer(rule.ContainerSelector, rule.Platform))
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = $"容器 {rule.ContainerSelector} 已有内置规则管理，无需重复添加";
            return;
        }

        if (!Settings.TryAddOverlayRule(rule, out var existing))
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = $"已存在相同遮罩规则「{existing?.Name ?? rule.Name}」，无需重复添加";
            return;
        }

        OverlayFeedbackSeverity = NotificationType.Success;
        OverlayFeedbackMessage = $"已添加{rule.KindLabel}规则「{rule.Name}」：{rule.SelectorSummary}";
        RefreshOverlayCounts();
    }

    [RelayCommand]
    private async Task TestAndAddScannedOverlayRuleAsync(ScannedOverlayItem? item)
    {
        if (item is null)
            return;

        if (SelectedBrowserPage is null || SelectedBrowserPage.Page.IsClosed)
            RefreshActiveBrowserPages();

        var target = SelectedBrowserPage;
        if (target is null || target.Page.IsClosed)
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = "目标浏览器页面已关闭，无法实测关闭";
            return;
        }

        var rule = OverlayRuntimeProbe.BuildRuleFromCandidate(
            item.Candidate,
            target.Platform,
            OverlayRuleSource.BrowserPicked,
            item.SelectedAction?.Action,
            item.RuleName);
        if (rule is null)
        {
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = "未从该浮层识别到可用的安全操作控件";
            return;
        }

        if (Settings.HasBuiltInContainer(rule.ContainerSelector, rule.Platform))
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = $"容器 {rule.ContainerSelector} 已有内置规则管理，无需重复添加";
            return;
        }

        IsOverlayAssistBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var interceptor = new OverlayInterceptor(Settings, _logService, target.Platform);
            if (!await interceptor.TryTestAndSaveRuleAsync(target.Page, rule, cts.Token))
            {
                OverlayFeedbackSeverity = NotificationType.Warning;
                OverlayFeedbackMessage = "实测未能关闭该遮罩，规则未写入规则库；请更换动作控件或使用「点击拾取」";
                return;
            }

            ScannedOverlays.Remove(item);
            OnPropertyChanged(nameof(HasScannedOverlays));
            RefreshOverlayCounts();
            OverlayFeedbackSeverity = NotificationType.Success;
            OverlayFeedbackMessage = $"已实测关闭遮罩并保存规则「{rule.Name}」：{rule.SelectorSummary}";
        }
        catch (Exception ex)
        {
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = $"测试遮罩规则失败：{ex.Message}";
        }
        finally
        {
            IsOverlayAssistBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunOverlayAssist))]
    private async Task StartBrowserOverlayPickerAsync()
    {
        if (SelectedBrowserPage is null || SelectedBrowserPage.Page.IsClosed)
            RefreshActiveBrowserPages();

        var target = SelectedBrowserPage;
        if (target is null || target.Page.IsClosed)
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = "当前没有运行中的浏览器页面，请先启动刷课任务后再进行点击拾取";
            return;
        }

        OverlayRuleKind? forcedKind = OverlayRuleKindOption switch
        {
            "普通关闭遮罩" => OverlayRuleKind.Close,
            "答题遮罩" => OverlayRuleKind.Quiz,
            _ => null
        };

        _pickerCts?.Cancel();
        _pickerCts?.Dispose();
        _pickerCts = new CancellationTokenSource();

        IsBrowserPickerActive = true;
        OverlayPickerStatusText = "请在浏览器中点击目标弹窗的关闭按钮或选项（按 Esc 取消）";
        try
        {
            var result = await OverlayRuntimeProbe.PickOverlayInBrowserAsync(
                target.Page,
                OverlayRulePlatform,
                forcedKind,
                OverlayRuleName,
                _pickerCts.Token);

            if (result.Cancelled)
            {
                OverlayPickerStatusText = "已取消拾取";
                OverlayFeedbackSeverity = NotificationType.Information;
                OverlayFeedbackMessage = result.Summary ?? "已取消页面拾取";
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage) || result.Rule is null)
            {
                OverlayPickerStatusText = "拾取未完成，请重试";
                OverlayFeedbackSeverity = NotificationType.Error;
                OverlayFeedbackMessage = result.ErrorMessage ?? "未能生成遮罩规则";
                return;
            }

            if (Settings.HasBuiltInContainer(result.Rule.ContainerSelector, result.Rule.Platform))
            {
                OverlayPickerStatusText = "已有内置规则管理";
                OverlayFeedbackSeverity = NotificationType.Warning;
                OverlayFeedbackMessage = $"容器 {result.Rule.ContainerSelector} 已有内置规则管理，无需重复添加";
                return;
            }

            if (!Settings.TryAddOverlayRule(result.Rule, out var existing))
            {
                OverlayPickerStatusText = "规则已存在";
                OverlayFeedbackSeverity = NotificationType.Warning;
                OverlayFeedbackMessage = $"已存在相同规则「{existing?.Name ?? result.Rule.Name}」，无需重复添加";
                return;
            }

            OverlayRuleName = string.Empty;
            RefreshOverlayCounts();
            OverlayPickerStatusText = $"已添加「{result.Rule.Name}」";
            OverlayFeedbackSeverity = NotificationType.Success;
            OverlayFeedbackMessage = $"已通过页面拾取添加{result.Rule.KindLabel}规则「{result.Rule.Name}」：{result.Rule.SelectorSummary}";
        }
        catch (Exception ex)
        {
            OverlayPickerStatusText = "拾取失败，请重试";
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = $"页面拾取失败：{ex.Message}";
        }
        finally
        {
            IsBrowserPickerActive = false;
            _pickerCts?.Dispose();
            _pickerCts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelBrowserPicker))]
    private void CancelBrowserOverlayPicker()
    {
        _pickerCts?.Cancel();
        OverlayPickerStatusText = "正在取消…";
    }

    [RelayCommand]
    private void ParseAndAddOverlayRule()
    {
        OverlayRuleKind? forcedKind = OverlayRuleKindOption switch
        {
            "普通关闭遮罩" => OverlayRuleKind.Close,
            "答题遮罩" => OverlayRuleKind.Quiz,
            _ => null
        };

        var result = OverlayHtmlParser.TryParseSnippet(
            OverlayHtmlInput,
            OverlayRuleName,
            OverlayRulePlatform,
            forcedKind,
            OverlayRuleSource.Manual);

        if (!result.Success || result.Rule is null)
        {
            OverlayFeedbackSeverity = NotificationType.Error;
            OverlayFeedbackMessage = result.Message;
            return;
        }

        if (!Settings.TryAddOverlayRule(result.Rule, out var existing))
        {
            OverlayFeedbackSeverity = NotificationType.Warning;
            OverlayFeedbackMessage = $"已存在相同遮罩规则「{existing?.Name ?? result.Rule.Name}」，无需重复添加";
            return;
        }

        OverlayFeedbackSeverity = NotificationType.Success;
        OverlayFeedbackMessage = $"已添加{result.Rule.KindLabel}规则「{result.Rule.Name}」：{result.Rule.SelectorSummary}";
        OverlayRuleName = string.Empty;
        OverlayHtmlInput = string.Empty;
        RefreshOverlayCounts();
    }

    [RelayCommand]
    private void ClearOverlayInput()
    {
        OverlayRuleName = string.Empty;
        OverlayHtmlInput = string.Empty;
        OverlayFeedbackMessage = string.Empty;
    }

    [RelayCommand]
    private void DismissOverlayFeedback() => OverlayFeedbackMessage = string.Empty;

    [RelayCommand]
    private void RemoveOverlayRule(OverlayRule? rule)
    {
        if (rule is null)
            return;

        if (Settings.RemoveOverlayRule(rule))
        {
            OverlayFeedbackSeverity = NotificationType.Information;
            OverlayFeedbackMessage = $"已删除遮罩规则「{rule.Name}」";
            RefreshOverlayCounts();
        }
    }

    private void OnOverlayRulesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.NewItems is not null)
            foreach (OverlayRule item in args.NewItems) item.PropertyChanged += OnOverlayRulePropertyChanged;
        if (args.OldItems is not null)
            foreach (OverlayRule item in args.OldItems) item.PropertyChanged -= OnOverlayRulePropertyChanged;
        ScheduleRefreshOverlayCounts();
    }

    private void OnOverlayRulePropertyChanged(object? sender, PropertyChangedEventArgs args) => ScheduleRefreshOverlayCounts();

    private void ScheduleRefreshOverlayCounts()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshOverlayCounts();
        else
            Dispatcher.UIThread.Post(RefreshOverlayCounts);
    }

    private void RefreshOverlayCounts()
    {
        OnPropertyChanged(nameof(TotalOverlayRuleCount));
        OnPropertyChanged(nameof(EnabledOverlayRuleCount));
        OnPropertyChanged(nameof(CustomOverlayRuleCount));
        OnPropertyChanged(nameof(HasOverlayRules));
    }

    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartRunning))]
    public async Task StartRunning()
    {
        if (!IsSelectedPlatformSupported)
            return;

        if (IsRunning)
        {
            _mainLoopRunning = false;
            OnPropertyChanged(nameof(RunButtonText));
            OnPropertyChanged(nameof(IsStopAction));
            StartRunningCommand.NotifyCanExecuteChanged();
            _scheduler.StopAll();
            _coreService.Dispose();
            return;
        }

        if (!CanStartRunning()) return;
        var courseUrl = SelectedCourse;

        _mainLoopRunning = true;
        IsRunning = true;
        OnPropertyChanged(nameof(IsStopAction));
        try
        {
            TaskMessage = "";
            if (IsMultiCourseMode)
            {
                await _scheduler.RunAsync(Settings, CourseChoices.Where(c => c.IsSelected).Select(c => c.Url), Settings.MaxConcurrentCourses);
                return;
            }
            _pageNavigationService.RequestNavigation<LogViewModel>();
            if (!await _coreService.LoadPlaywright(courseUrl!))
                return;

            while (_mainLoopRunning &&
                   _coreService.IsSessionActive &&
                   await _coreService.ParsePage())
            {
            }
            await _coreService.SaveLoginStateAsync();
        }
        catch (Exception exception) { TaskMessage = $"任务未启动或已停止：{exception.GetType().Name}"; }
        finally
        {
            _mainLoopRunning = false;
            _coreService.Dispose();
            IsRunning = false;
            OnPropertyChanged(nameof(IsStopAction));
        }
    }

    private bool CanRetryTask(CourseTask? task) => !IsRunning && task is { CanRetry: true };

    [RelayCommand(CanExecute = nameof(CanRetryTask))]
    private async Task RetryTask(CourseTask task)
    {
        TaskMessage = "";
        _mainLoopRunning = true;
        IsRunning = true;
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(IsStopAction));
        StartRunningCommand.NotifyCanExecuteChanged();
        try { await _scheduler.RetryAsync(task, Settings); }
        catch (Exception exception) { TaskMessage = $"重试失败：{exception.Message}"; }
        finally
        {
            _mainLoopRunning = false;
            IsRunning = false;
            OnPropertyChanged(nameof(IsStopAction));
        }
    }

    [RelayCommand]
    private void NavigateToCourses() => _pageNavigationService.RequestNavigation("courses");

    [RelayCommand]
    private void NavigateToAccounts() => _pageNavigationService.RequestNavigation("accounts");

    [RelayCommand]
    private void NavigateToPix2Text() => _pageNavigationService.RequestNavigation("pix2text");

    [RelayCommand]
    private void NavigateToLiveCaptions() => _pageNavigationService.RequestNavigation("livecaptions");

    private void RefreshCourseChoices()
    {
        var selected = CourseChoices.Where(c => c.IsSelected).Select(c => c.Url).ToHashSet();
        foreach (var choice in CourseChoices) choice.PropertyChanged -= OnCourseChoiceChanged;
        CourseChoices.Clear();
        foreach (var url in Settings.Courses)
        {
            var choice = new CourseChoice(url, Settings.GetCourseAlias(url)) { IsSelected = selected.Contains(url) };
            choice.PropertyChanged += OnCourseChoiceChanged;
            CourseChoices.Add(choice);
        }
        _syncingSingleCourse = true;
        try
        {
            SelectedSingleCourseChoice = CourseChoices.FirstOrDefault(c => string.Equals(c.Url, SelectedCourse, StringComparison.Ordinal));
        }
        finally
        {
            _syncingSingleCourse = false;
        }
        OnPropertyChanged(nameof(SelectedCourseCount));
        OnPropertyChanged(nameof(SelectionSummary));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    private void OnCourseChoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        OnPropertyChanged(nameof(SelectedCourseCount));
        OnPropertyChanged(nameof(SelectionSummary));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    private void RefreshTaskCounts()
    {
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(RunningTaskCount));
        OnPropertyChanged(nameof(FinishedTaskCount));
        OnPropertyChanged(nameof(QueuedTaskCount));
        OnPropertyChanged(nameof(StatusPillText));
    }

    [RelayCommand]
    private void SelectAllCourses() { foreach (var course in CourseChoices) course.IsSelected = true; }

    [RelayCommand]
    private void ClearCourseSelection() { foreach (var course in CourseChoices) course.IsSelected = false; }

    private bool CanManagePix2Text() => !IsInstallingPix2Text && !IsStartingPix2Text;

    [RelayCommand(CanExecute = nameof(CanManagePix2Text))]
    public async Task InstallPix2Text()
    {
        IsInstallingPix2Text = true;
        try
        {
            await _pix2TextService.InstallAsync();
        }
        finally
        {
            IsInstallingPix2Text = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePix2Text))]
    public async Task StartPix2Text()
    {
        IsStartingPix2Text = true;
        try
        {
            await _pix2TextService.EnsureReadyAsync();
        }
        catch (OperationCanceledException)
        {
            // 用户停止或修改服务地址会取消启动，属于正常操作。
        }
        finally
        {
            IsStartingPix2Text = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManagePix2Text))]
    public async Task StopPix2Text() => await _pix2TextService.StopAsync();

    private void OnCoursesChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        RefreshCourseChoices();
        RefreshSelectedCourse();
        OnPropertyChanged(nameof(HasConfiguredCourse));
        OnPropertyChanged(nameof(ShowSingleCoursePicker));
        OnPropertyChanged(nameof(ShowMultiCoursePicker));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(PlatformAvailabilityText));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(GlobalSettings.CurrentPlatform) && SelectedPlatform != Settings.CurrentPlatform)
            SelectedPlatform = Settings.CurrentPlatform;
        if (eventArgs.PropertyName == nameof(GlobalSettings.MultiCourseMode))
        {
            OnPropertyChanged(nameof(IsMultiCourseMode));
            OnPropertyChanged(nameof(ShowSingleCoursePicker));
            OnPropertyChanged(nameof(ShowMultiCoursePicker));
            OnPropertyChanged(nameof(SelectionSummary));
            OnPropertyChanged(nameof(RunButtonText));
            StartRunningCommand.NotifyCanExecuteChanged();
        }
        if (eventArgs.PropertyName is nameof(GlobalSettings.AutoTest) or nameof(GlobalSettings.RandomTest))
            OnPropertyChanged(nameof(StrategyModeSummary));
        if (eventArgs.PropertyName is nameof(GlobalSettings.VideoPlayRate) or nameof(GlobalSettings.IsMuted) or nameof(GlobalSettings.TryFinishVideo))
        {
            OnPropertyChanged(nameof(StrategyVideoSummary));
            if (eventArgs.PropertyName == nameof(GlobalSettings.IsMuted))
                RefreshLiveCaptionsCapability();
        }
        if (eventArgs.PropertyName is nameof(GlobalSettings.JumpCompleted) or nameof(GlobalSettings.ChapterJumpInterval))
            OnPropertyChanged(nameof(StrategyFlowSummary));
        if (eventArgs.PropertyName == nameof(GlobalSettings.Login))
        {
            _observedLogin.PropertyChanged -= OnLoginChanged;
            _observedLogin = Settings.Login;
            _observedLogin.PropertyChanged += OnLoginChanged;
            RefreshLoginAccounts();
        }
        if (eventArgs.PropertyName is nameof(GlobalSettings.AudioRecognitionProvider) or nameof(GlobalSettings.BrowserCaptionTarget))
            RefreshLiveCaptionsCapability();
        if (eventArgs.PropertyName != nameof(GlobalSettings.Courses))
            return;

        _observedCourses.CollectionChanged -= OnCoursesChanged;
        _observedCourses = Settings.Courses;
        _observedCourses.CollectionChanged += OnCoursesChanged;
        RefreshCourseChoices();
        RefreshSelectedCourse();
        OnPropertyChanged(nameof(HasConfiguredCourse));
        OnPropertyChanged(nameof(ShowSingleCoursePicker));
        OnPropertyChanged(nameof(ShowMultiCoursePicker));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(PlatformAvailabilityText));
        StartRunningCommand.NotifyCanExecuteChanged();
    }

    private void RefreshLiveCaptionsCapability()
    {
        if (Settings.AudioRecognitionProvider == AudioRecognitionProviders.LocalWhisper)
        {
            IsLiveCaptionsSupported = true;
            var whisperNote = _speechService?.IsReady == true
                ? "已安装本地 Whisper，下载音频后离线转写"
                : "本地 Whisper 尚未安装，将回退到实时字幕方案；可在「音频识别」页面安装";
            ListeningTranscriptionDescription =
                $"遇到学习通英语听力题时自动提取听力原文并与题目一并发送给 AI。{whisperNote}";
            return;
        }

        var liveEnv = _liveCaptionsService?.CheckEnvironment();
        IsLiveCaptionsSupported = liveEnv?.IsSupported ?? false;
        if (IsLiveCaptionsSupported)
        {
            var modeName = Settings.AudioRecognitionProvider == AudioRecognitionProviders.BrowserLiveCaption
                ? "浏览器实时字幕（Win10/11）"
                : "Win11 系统实时字幕";
            var muteNote = Settings.IsMuted ? "（普通视频仍保持静音，听力题会自动临时放声识别）" : string.Empty;
            ListeningTranscriptionDescription = $"遇到学习通英语听力题时自动播放音频，使用「{modeName}」提取文本并与题目一并发送给 AI{muteNote}";
        }
        else
        {
            ListeningTranscriptionDescription = liveEnv?.UnsupportedReason ?? "当前环境不支持所选音频识别方案，可在「音频识别」页面切换方案";
            if (Settings.EnableListeningTranscription)
                Settings.EnableListeningTranscription = false;
        }
    }

    private void RefreshSelectedCourse()
    {
        if (_selectedCourseByPlatform.TryGetValue(SelectedPlatform, out var previous) &&
            Settings.Courses.Contains(previous))
        {
            SelectedCourse = previous;
            return;
        }

        SelectedCourse = Settings.Courses.FirstOrDefault();
    }

    private sealed class NullLogService : ILogService
    {
        public static NullLogService Instance { get; } = new();
        public event Action<LogEntry>? OnLogAdded { add { } remove { } }
        public event Action? OnLogCleared { add { } remove { } }
        public void AddLog(string message) { }
        public void AddLog(LogLevel level, string source, string message) { }
        public void Clear() { }
    }
}
