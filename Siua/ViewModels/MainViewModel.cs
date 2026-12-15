using Avalonia;
using Avalonia.Collections;
using Avalonia.Styling;
using Avalonia.Threading;
using Siua.Common;
using Siua.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Siua.Interfaces;
using Material.Icons;

namespace Siua.ViewModels;

/// <summary>管理主窗口导航、全局状态横幅、Toast 反馈与关闭确认。</summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    public AvaloniaList<PageBase> Pages { get; set; }
    public PageNavigationService PageNavigationService { get; }
    public StartViewModel? Workbench { get; }

    [ObservableProperty] private string _siuaVersion = "v1.2.2";
    [ObservableProperty] private PageBase? _activePage;
    public NavigationEntry[] Navigation { get; } =
    [
        new("start", "开始刷课", MaterialIconKind.PlayCircleOutline),
        new("tasks", "后台任务", MaterialIconKind.ViewDashboardOutline),
        new("schedule", "定时任务", MaterialIconKind.ClockOutline),
        new("logs", "运行日志", MaterialIconKind.TextBoxOutline),
        new("courses", "课程管理", MaterialIconKind.BookOpenVariant),
        new("accounts", "账号管理", MaterialIconKind.AccountOutline),
        new("ai", "AI 模型", MaterialIconKind.RobotOutline),
        new("pix2text", "Pix2Text", MaterialIconKind.CubeOutline),
        new("livecaptions", "音频识别", MaterialIconKind.Headphones),
        new("settings", "常规设置", MaterialIconKind.CogOutline),
        new("advanced", "高级设置", MaterialIconKind.TuneVariant),
        new("about", "关于", MaterialIconKind.InformationOutline)
    ];

    public NavigationEntry[] PrimaryNavigation => Navigation[..4];
    public NavigationEntry[] ConfigNavigation => Navigation[4..11];
    public NavigationEntry AboutNavigation => Navigation[11];
    public string ActivePageTitle => SelectedNavigation?.Title ?? "开始刷课";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivePageTitle))]
    private NavigationEntry? _selectedNavigation;
    private bool _navigating;

    private readonly ILogService _log;
    private readonly GlobalSettings? _settings;
    private readonly UpdateCheckService? _updateCheckService;
    private readonly ScheduledTaskService? _scheduledTaskService;
    private readonly ToastService? _toastService;
    private CancellationTokenSource? _toastDismissCts;
    private string _updateReleaseUrl = UpdateCheckService.LatestReleaseFallbackUrl;
    private bool _disposed;

    public GlobalSettings? Settings => _settings;

    public event Action? MinimizeToTrayRequested;
    public event Action? ForceExitRequested;

    [ObservableProperty] private bool _isUpdateDialogOpen;
    [ObservableProperty] private string _updateDialogTitle = "发现新版本";
    [ObservableProperty] private string _updateCurrentVersion = string.Empty;
    [ObservableProperty] private string _updateLatestVersion = string.Empty;
    [ObservableProperty] private string _updateSummary = string.Empty;
    [ObservableProperty] private bool _hasUpdateSummary;

    [ObservableProperty] private bool _isScheduledTaskRunning;
    [ObservableProperty] private string _scheduledTaskBannerText = string.Empty;
    [ObservableProperty] private bool _isShutdownCountdownActive;
    [ObservableProperty] private string _shutdownCountdownBannerText = string.Empty;

    [ObservableProperty] private bool _isCloseConfirmOpen;
    [ObservableProperty] private string _closeConfirmSummary = string.Empty;

    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToastSuccess))]
    [NotifyPropertyChangedFor(nameof(IsToastWarning))]
    [NotifyPropertyChangedFor(nameof(IsToastError))]
    [NotifyPropertyChangedFor(nameof(IsToastInfo))]
    private ToastSeverity _toastSeverity = ToastSeverity.Success;

    public bool IsToastSuccess => ToastSeverity == ToastSeverity.Success;
    public bool IsToastWarning => ToastSeverity == ToastSeverity.Warning;
    public bool IsToastError => ToastSeverity == ToastSeverity.Error;
    public bool IsToastInfo => ToastSeverity == ToastSeverity.Info;

    public bool IsDarkTheme
    {
        get
        {
            if (string.Equals(_settings?.ThemeMode, "Dark", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(_settings?.ThemeMode, "System", StringComparison.OrdinalIgnoreCase))
                return Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
            return Application.Current?.ActualThemeVariant == ThemeVariant.Dark && _settings is null;
        }
    }

    public MaterialIconKind ThemeToggleIcon => IsDarkTheme ? MaterialIconKind.WhiteBalanceSunny : MaterialIconKind.WeatherNight;
    public string ThemeToggleTooltip => IsDarkTheme ? "切换至浅色主题" : "切换至深色主题";

    public MainViewModel(
        IEnumerable<PageBase> pages,
        PageNavigationService pageNavigationService,
        ILogService logService,
        UpdateCheckService? updateCheckService = null,
        ScheduledTaskService? scheduledTaskService = null,
        ToastService? toastService = null)
    {
        _log = logService;
        _updateCheckService = updateCheckService;
        _scheduledTaskService = scheduledTaskService;
        _toastService = toastService;

        if (_updateCheckService is not null)
            _updateCheckService.UpdateAvailable += OnUpdateAvailable;
        if (_scheduledTaskService is not null)
            _scheduledTaskService.StateChanged += OnScheduledTaskStateChanged;
        if (_toastService is not null)
            _toastService.ToastRequested += OnToastRequested;

        Pages = new AvaloniaList<PageBase>(pages.OrderBy(x => x.Index).ThenBy(x => x.DisplayName));
        Workbench = Pages.OfType<StartViewModel>().FirstOrDefault();
        var settingsVm = Pages.OfType<SettingsViewModel>().FirstOrDefault();
        _settings = Workbench?.Settings ?? settingsVm?.Settings;
        if (_settings is not null)
        {
            _settings.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(GlobalSettings.ThemeMode))
                    NotifyThemeChanged();
            };
        }
        if (Application.Current is { } app)
            app.ActualThemeVariantChanged += (_, _) => NotifyThemeChanged();

        PageNavigationService = pageNavigationService;
        pageNavigationService.NavigationRequested += pageType =>
        {
            var page = Pages.FirstOrDefault(x => x.GetType() == pageType);
            if (page is null || ActivePage?.GetType() == pageType) return;
            CancelAiProbeIfLeaving(targetKey: null);
            ActivePage = page;
            SyncNavigation();
        };
        pageNavigationService.KeyNavigationRequested += key =>
        {
            var entry = Navigation.FirstOrDefault(item => item.Key == key);
            if (entry is not null)
                SelectNavigation(entry);
        };

        ActivePage = Pages.FirstOrDefault();
        if (settingsVm is not null)
            settingsVm.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(SettingsViewModel.ActiveSubPage)) SyncNavigation(); };
        SyncNavigation();
        SyncScheduledTaskBanners();
        _log.AddLog("程序已就绪");
    }

    partial void OnSelectedNavigationChanged(NavigationEntry? value)
    {
        UpdateSelectionFlags(value);
        if (_navigating || value is null) return;
        NavigateToKey(value.Key);
    }

    private void NavigateToKey(string key)
    {
        if (_navigating) return;
        _navigating = true;
        try
        {
            CancelAiProbeIfLeaving(key);
            if (key == "start") ActivePage = Pages.OfType<StartViewModel>().FirstOrDefault();
            else if (key == "tasks") ActivePage = Pages.OfType<BackgroundTasksViewModel>().FirstOrDefault();
            else if (key == "schedule") ActivePage = Pages.OfType<ScheduledTasksViewModel>().FirstOrDefault();
            else if (key == "logs") ActivePage = Pages.OfType<LogViewModel>().FirstOrDefault();
            else if (key == "pix2text") ActivePage = Pages.OfType<Pix2TextViewModel>().FirstOrDefault();
            else if (key == "livecaptions") ActivePage = Pages.OfType<LiveCaptionsViewModel>().FirstOrDefault();
            else if (key == "advanced") ActivePage = Pages.OfType<AdvancedSettingsViewModel>().FirstOrDefault();
            else if (key == "about") ActivePage = Pages.OfType<AboutViewModel>().FirstOrDefault();
            else if (Pages.OfType<SettingsViewModel>().FirstOrDefault() is { } settings)
            {
                ActivePage = settings;
                settings.ActiveSubPage = key switch
                {
                    "courses" => settings.CourseEditor,
                    "accounts" => settings.AccountEditor,
                    "ai" => settings.AiSettings,
                    _ => null
                };
            }
        }
        finally { _navigating = false; }
    }

    [RelayCommand]
    private void SelectNavigation(NavigationEntry? entry)
    {
        if (entry is null)
            return;

        if (!ReferenceEquals(SelectedNavigation, entry))
        {
            SelectedNavigation = entry;
            return;
        }

        // 若处于同组子页面（如定时任务编辑页），再次点击对应导航项也要切回主页面。
        NavigateToKey(entry.Key);
        UpdateSelectionFlags(entry);
    }

    public bool HasActiveOrScheduledWork(out string summary)
    {
        var reasons = new List<string>();
        if (Workbench?.IsRunning == true)
            reasons.Add("当前有手动刷课任务正在运行");
        if (_scheduledTaskService?.IsTaskRunning == true)
            reasons.Add($"定时任务「{_scheduledTaskService.ActiveTask?.Name ?? "任务"}」正在执行中");
        if (_scheduledTaskService?.IsShutdownPending == true)
            reasons.Add($"正处于关机倒计时（剩余 {_scheduledTaskService.ShutdownCountdownRemaining} 秒）");
        else if (_settings?.ScheduledTasks.Any(t => t.IsEnabled) == true)
            reasons.Add($"当前有 {_settings.ScheduledTasks.Count(t => t.IsEnabled)} 个已启用的定时任务等待触发");

        summary = reasons.Count > 0
            ? string.Join("；", reasons) + "。建议最小化到系统托盘继续在后台运行。"
            : string.Empty;
        return reasons.Count > 0;
    }

    public void ShowCloseConfirm(string summary)
    {
        CloseConfirmSummary = summary;
        IsCloseConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelCloseDialog() => IsCloseConfirmOpen = false;

    [RelayCommand]
    private void MinimizeToTrayFromDialog()
    {
        IsCloseConfirmOpen = false;
        MinimizeToTrayRequested?.Invoke();
    }

    [RelayCommand]
    private void ForceExitFromDialog()
    {
        IsCloseConfirmOpen = false;
        ForceExitRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenScheduledTasks() => PageNavigationService.RequestNavigation<ScheduledTasksViewModel>();

    [RelayCommand]
    private void StopScheduledTask() => _scheduledTaskService?.CancelRunningTask();

    [RelayCommand]
    private void CancelPendingShutdown() => _scheduledTaskService?.CancelPendingShutdown();

    [RelayCommand]
    private void DismissToast()
    {
        _toastDismissCts?.Cancel();
        IsToastVisible = false;
    }

    private void OnScheduledTaskStateChanged()
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                SyncScheduledTaskBanners();
        });
    }

    private void SyncScheduledTaskBanners()
    {
        if (_scheduledTaskService is null)
            return;

        IsScheduledTaskRunning = _scheduledTaskService.IsTaskRunning;
        if (IsScheduledTaskRunning && _scheduledTaskService.ActiveTask is { } active)
        {
            ScheduledTaskBannerText = string.IsNullOrWhiteSpace(_scheduledTaskService.ActiveProgressText)
                ? $"定时任务「{active.Name}」正在执行中…"
                : $"定时任务「{active.Name}」· {_scheduledTaskService.ActiveProgressText}";
        }
        else
        {
            ScheduledTaskBannerText = string.Empty;
        }

        IsShutdownCountdownActive = _scheduledTaskService.IsShutdownPending;
        ShutdownCountdownBannerText = IsShutdownCountdownActive
            ? $"定时任务已完成，系统将在 {_scheduledTaskService.ShutdownCountdownRemaining} 秒后自动关机"
            : string.Empty;
    }

    private void OnToastRequested(ToastNotification notification)
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _toastDismissCts?.Cancel();
            _toastDismissCts?.Dispose();
            var cts = new CancellationTokenSource();
            _toastDismissCts = cts;

            ToastSeverity = notification.Severity;
            ToastMessage = notification.Message;
            IsToastVisible = true;
            _ = AutoDismissToastAsync(notification.DurationMs, cts);
        });
    }

    private async Task AutoDismissToastAsync(int durationMs, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(durationMs, cts.Token);
            if (!cts.IsCancellationRequested)
                IsToastVisible = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        var next = IsDarkTheme ? "Light" : "Dark";
        if (_settings is not null)
            _settings.ThemeMode = next;
        App.ApplyTheme(next);
        NotifyThemeChanged();
    }

    private void NotifyThemeChanged()
    {
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeToggleIcon));
        OnPropertyChanged(nameof(ThemeToggleTooltip));
    }

    private void CancelAiProbeIfLeaving(string? targetKey)
    {
        if (targetKey != "ai" &&
            ActivePage is SettingsViewModel { ActiveSubPage: AiSettingsViewModel ai })
        {
            ai.CancelPendingConnectionTest();
        }
    }

    private void SyncNavigation()
    {
        if (_navigating) return;
        var key = ActivePage switch
        {
            StartViewModel => "start",
            ScheduledTasksViewModel or ScheduledTaskEditorViewModel => "schedule",
            LogViewModel => "logs",
            Pix2TextViewModel => "pix2text",
            LiveCaptionsViewModel => "livecaptions",
            AdvancedSettingsViewModel => "advanced",
            AboutViewModel => "about",
            SettingsViewModel s => s.ActiveSubPage switch
            {
                CourseEditViewModel => "courses",
                AccountEditViewModel => "accounts",
                AiSettingsViewModel => "ai",
                _ => "settings"
            },
            _ => "start"
        };
        _navigating = true;
        SelectedNavigation = Navigation.First(item => item.Key == key);
        UpdateSelectionFlags(SelectedNavigation);
        _navigating = false;
    }

    private void UpdateSelectionFlags(NavigationEntry? current)
    {
        foreach (var entry in Navigation)
            entry.IsSelected = ReferenceEquals(entry, current);
        OnPropertyChanged(nameof(ActivePageTitle));
    }

    public async Task CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        if (_updateCheckService is null)
            return;

        AppUpdateInfo? update = await _updateCheckService.CheckForUpdateAsync(cancellationToken);
        if (update is not null && !cancellationToken.IsCancellationRequested)
            ShowUpdateDialog(update);
    }

    private void OnUpdateAvailable(AppUpdateInfo update)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ShowUpdateDialog(update);
        else
            Dispatcher.UIThread.Post(() => ShowUpdateDialog(update));
    }

    public void ShowUpdateDialog(AppUpdateInfo update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_updateCheckService is not null && !Equals(_updateCheckService.LatestAvailableUpdate, update))
            _updateCheckService.RecordAvailableUpdate(update);

        _updateReleaseUrl = string.IsNullOrWhiteSpace(update.ReleaseUrl)
            ? UpdateCheckService.LatestReleaseFallbackUrl
            : update.ReleaseUrl;
        UpdateDialogTitle = "发现新版本";
        UpdateCurrentVersion = $"v{update.CurrentVersion.TrimStart('v', 'V')}";
        UpdateLatestVersion = $"v{update.LatestVersion.TrimStart('v', 'V')}";
        string? summary = !string.IsNullOrWhiteSpace(update.ReleaseNotesMarkdown)
            ? update.ReleaseNotesMarkdown
            : !string.IsNullOrWhiteSpace(update.ReleaseSummary)
                ? update.ReleaseSummary
                : update.ReleaseTitle;
        UpdateSummary = string.IsNullOrWhiteSpace(summary) ? string.Empty : summary.Trim();
        HasUpdateSummary = !string.IsNullOrWhiteSpace(UpdateSummary);
        IsUpdateDialogOpen = true;
    }

    [RelayCommand]
    private void ConfirmUpdate()
    {
        string targetUrl = string.IsNullOrWhiteSpace(_updateReleaseUrl)
            ? UpdateCheckService.LatestReleaseFallbackUrl
            : _updateReleaseUrl;
        IsUpdateDialogOpen = false;
        OpenUrl(targetUrl);
    }

    [RelayCommand]
    private void CancelUpdate()
    {
        IsUpdateDialogOpen = false;
    }

    [RelayCommand]
    private void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            _log.AddLog(LogLevel.Error, "App", $"无法打开链接：{exception}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _toastDismissCts?.Cancel();
        _toastDismissCts?.Dispose();
        if (_updateCheckService is not null)
            _updateCheckService.UpdateAvailable -= OnUpdateAvailable;
        if (_scheduledTaskService is not null)
            _scheduledTaskService.StateChanged -= OnScheduledTaskStateChanged;
        if (_toastService is not null)
            _toastService.ToastRequested -= OnToastRequested;
    }
}
