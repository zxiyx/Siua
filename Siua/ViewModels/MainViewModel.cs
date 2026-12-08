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

/// <summary>管理主窗口导航与页面状态。</summary>
public partial class MainViewModel : ViewModelBase
{
    public AvaloniaList<PageBase> Pages { get; set; }
    public PageNavigationService PageNavigationService { get; }
    public StartViewModel? Workbench { get; }

    [ObservableProperty] private string _siuaVersion = "v2.0.1";
    [ObservableProperty] private PageBase? _activePage;
    public NavigationEntry[] Navigation { get; } =
    [
        new("start", "开始刷课", MaterialIconKind.PlayCircleOutline),
        new("logs", "运行日志", MaterialIconKind.TextBoxOutline),
        new("courses", "课程管理", MaterialIconKind.BookOpenVariant),
        new("accounts", "账号管理", MaterialIconKind.AccountOutline),
        new("ai", "AI 模型", MaterialIconKind.RobotOutline),
        new("pix2text", "Pix2Text", MaterialIconKind.CubeOutline),
        new("livecaptions", "实时字幕", MaterialIconKind.ClosedCaptionOutline),
        new("settings", "常规设置", MaterialIconKind.CogOutline),
        new("advanced", "高级设置", MaterialIconKind.TuneVariant),
        new("about", "关于", MaterialIconKind.InformationOutline)
    ];

    public NavigationEntry[] PrimaryNavigation => Navigation[..2];
    public NavigationEntry[] ConfigNavigation => Navigation[2..9];
    public NavigationEntry AboutNavigation => Navigation[9];
    public string ActivePageTitle => SelectedNavigation?.Title ?? "开始刷课";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivePageTitle))]
    private NavigationEntry? _selectedNavigation;
    private bool _navigating;

    private readonly ILogService _log;
    private readonly GlobalSettings? _settings;
    private readonly UpdateCheckService? _updateCheckService;
    private string _updateReleaseUrl = UpdateCheckService.LatestReleaseFallbackUrl;

    [ObservableProperty] private bool _isUpdateDialogOpen;
    [ObservableProperty] private string _updateDialogTitle = "发现新版本";
    [ObservableProperty] private string _updateCurrentVersion = string.Empty;
    [ObservableProperty] private string _updateLatestVersion = string.Empty;
    [ObservableProperty] private string _updateSummary = string.Empty;
    [ObservableProperty] private bool _hasUpdateSummary;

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
        UpdateCheckService? updateCheckService = null)
    {
        _log = logService;
        _updateCheckService = updateCheckService;
        if (_updateCheckService is not null)
            _updateCheckService.UpdateAvailable += OnUpdateAvailable;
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
                SelectedNavigation = entry;
        };
        ActivePage = Pages.FirstOrDefault();
        if (settingsVm is not null)
            settingsVm.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(SettingsViewModel.ActiveSubPage)) SyncNavigation(); };
        SyncNavigation();
        _log.AddLog("程序已就绪");
    }

    partial void OnSelectedNavigationChanged(NavigationEntry? value)
    {
        UpdateSelectionFlags(value);
        if (_navigating || value is null) return;
        _navigating = true;
        try
        {
            CancelAiProbeIfLeaving(value.Key);
            if (value.Key == "start") ActivePage = Pages.OfType<StartViewModel>().FirstOrDefault();
            else if (value.Key == "logs") ActivePage = Pages.OfType<LogViewModel>().FirstOrDefault();
            else if (value.Key == "pix2text") ActivePage = Pages.OfType<Pix2TextViewModel>().FirstOrDefault();
            else if (value.Key == "livecaptions") ActivePage = Pages.OfType<LiveCaptionsViewModel>().FirstOrDefault();
            else if (value.Key == "advanced") ActivePage = Pages.OfType<AdvancedSettingsViewModel>().FirstOrDefault();
            else if (value.Key == "about") ActivePage = Pages.OfType<AboutViewModel>().FirstOrDefault();
            else if (Pages.OfType<SettingsViewModel>().FirstOrDefault() is { } settings)
            {
                ActivePage = settings;
                settings.ActiveSubPage = value.Key switch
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
        if (entry is not null)
            SelectedNavigation = entry;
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
        _updateReleaseUrl = string.IsNullOrWhiteSpace(update.ReleaseUrl)
            ? UpdateCheckService.LatestReleaseFallbackUrl
            : update.ReleaseUrl;
        UpdateDialogTitle = "发现新版本";
        UpdateCurrentVersion = $"v{update.CurrentVersion.TrimStart('v', 'V')}";
        UpdateLatestVersion = $"v{update.LatestVersion.TrimStart('v', 'V')}";
        string? summary = string.IsNullOrWhiteSpace(update.ReleaseSummary)
            ? update.ReleaseTitle
            : update.ReleaseSummary;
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
}
