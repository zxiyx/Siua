using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.ViewModels;

/// <summary>管理 Windows 11 系统实时字幕环境检测、隐藏设置与测试拦截。</summary>
public partial class LiveCaptionsViewModel : PageBase, IDisposable
{
    private readonly GlobalSettings _settings;
    private readonly ILiveCaptionsService _liveCaptionsService;
    private readonly ILogService _logService;
    private bool _initialized;
    private bool _disposed;

    public GlobalSettings Settings => _settings;

    public LiveCaptionsViewModel(
        GlobalSettings settings,
        ILiveCaptionsService liveCaptionsService,
        ILogService logService)
        : base("实时字幕", MaterialIconKind.ClosedCaptionOutline, 5)
    {
        _settings = settings;
        _liveCaptionsService = liveCaptionsService;
        _logService = logService;

        _liveCaptionsService.StateChanged += OnServiceStateChanged;
        _liveCaptionsService.CaptionTextUpdated += OnCaptionTextUpdated;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    public Func<string, Task>? ClipboardCopyHandler { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshEnvironmentCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartListeningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopListeningCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowWindowCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleTestCaptureCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupported))]
    [NotifyPropertyChangedFor(nameof(OsBadgeText))]
    [NotifyCanExecuteChangedFor(nameof(StartListeningCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleTestCaptureCommand))]
    private bool _isSupported;

    public bool IsUnsupported => !IsSupported;

    [ObservableProperty] private string _osDisplayText = "正在检测系统环境…";
    [ObservableProperty] private string _osSubtitle = "检查 Windows 版本与系统实时字幕支持情况";
    public string OsBadgeText => IsSupported ? "已支持" : "不可用";

    [ObservableProperty] private string _unsupportedReason = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComponentBadgeText))]
    [NotifyCanExecuteChangedFor(nameof(StartListeningCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopListeningCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowWindowCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComponentBadgeText))]
    private bool _hasExecutable;

    [ObservableProperty] private string _componentSubtitle = "Windows 11 系统原生组件 · 未检测";
    public string ComponentBadgeText => IsRunning
        ? "监听中"
        : HasExecutable ? "已就绪" : "缺失";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptionStateBadgeText))]
    private bool _isCaptionElementReady;

    [ObservableProperty] private string _captionStateSubtitle = "通过 UI Automation 读取系统实时字幕，无需额外安装 Python 或模型";
    public string CaptionStateBadgeText => IsRunning
        ? IsCaptionElementReady ? "已连接" : "等待字幕"
        : "未启动";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestButtonText))]
    [NotifyCanExecuteChangedFor(nameof(StopListeningCommand))]
    private bool _isTestingCapture;

    public string TestButtonText => IsTestingCapture ? "停止测试" : "开始测试";

    [ObservableProperty] private bool _isWindowHidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewTranscript))]
    [NotifyCanExecuteChangedFor(nameof(CopyTranscriptCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearTranscriptCommand))]
    private string _previewTranscript = string.Empty;

    public bool HasPreviewTranscript => !string.IsNullOrWhiteSpace(PreviewTranscript);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string _errorMessage = string.Empty;

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    public void EnsureInitialized()
    {
        if (_initialized)
            return;
        _initialized = true;
        RefreshEnvironment();
    }

    private bool CanStartListening() => !IsBusy && IsSupported && !IsRunning;
    private bool CanStopListening() => !IsBusy && IsRunning;
    private bool CanShowWindow() => !IsBusy && IsSupported && IsRunning;
    private bool CanToggleTestCapture() => !IsBusy && IsSupported;
    private bool CanCopyOrClear() => HasPreviewTranscript;

    [RelayCommand]
    public void RefreshEnvironment()
    {
        ErrorMessage = string.Empty;
        ApplySnapshot(_liveCaptionsService.CheckEnvironment());
        SyncRuntimeFlags();
    }

    [RelayCommand(CanExecute = nameof(CanStartListening))]
    public async Task StartListeningAsync()
    {
        ErrorMessage = string.Empty;
        IsBusy = true;
        try
        {
            var ok = await _liveCaptionsService.EnsureRunningAsync(_settings.HideLiveCaptionsWindow);
            if (!ok)
            {
                var env = _liveCaptionsService.CheckEnvironment();
                ErrorMessage = string.IsNullOrWhiteSpace(env.UnsupportedReason)
                    ? "未能启动系统实时字幕，请检查 Windows 设置中的实时字幕是否可用。"
                    : env.UnsupportedReason;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"启动实时字幕失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            ApplySnapshot(_liveCaptionsService.CheckEnvironment());
            SyncRuntimeFlags();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopListening))]
    public async Task StopListeningAsync()
    {
        ErrorMessage = string.Empty;
        IsBusy = true;
        try
        {
            IsTestingCapture = false;
            await _liveCaptionsService.StopAsync(closeProcess: true);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"停止实时字幕失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            ApplySnapshot(_liveCaptionsService.CheckEnvironment());
            SyncRuntimeFlags();
        }
    }

    [RelayCommand(CanExecute = nameof(CanShowWindow))]
    private void ShowWindow()
    {
        ErrorMessage = string.Empty;
        if (!_liveCaptionsService.ShowLiveCaptionsWindow())
            ErrorMessage = "未检测到运行中的实时字幕窗口。";
        SyncRuntimeFlags();
    }

    [RelayCommand]
    private void OpenWindowsCaptionSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-closedcaptioning")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ErrorMessage = $"无法打开系统字幕设置：{ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleTestCapture))]
    public async Task ToggleTestCaptureAsync()
    {
        ErrorMessage = string.Empty;
        if (IsTestingCapture)
        {
            IsTestingCapture = false;
            return;
        }

        IsBusy = true;
        try
        {
            _liveCaptionsService.ResetTranscript();
            PreviewTranscript = string.Empty;
            var ok = await _liveCaptionsService.EnsureRunningAsync(_settings.HideLiveCaptionsWindow);
            if (!ok)
            {
                var env = _liveCaptionsService.CheckEnvironment();
                ErrorMessage = string.IsNullOrWhiteSpace(env.UnsupportedReason)
                    ? "启动系统实时字幕失败。"
                    : env.UnsupportedReason;
                return;
            }
            IsTestingCapture = true;
            _logService.AddLog(LogLevel.Info, "LiveCaptions", "已开启实时字幕测试，请播放任意英文音频");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"测试启动失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            ApplySnapshot(_liveCaptionsService.CheckEnvironment());
            SyncRuntimeFlags();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyOrClear))]
    private async Task CopyTranscriptAsync()
    {
        if (string.IsNullOrWhiteSpace(PreviewTranscript) || ClipboardCopyHandler is null)
            return;
        try
        {
            await ClipboardCopyHandler(PreviewTranscript);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"复制失败：{ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyOrClear))]
    private void ClearTranscript()
    {
        _liveCaptionsService.ResetTranscript();
        PreviewTranscript = string.Empty;
    }

    private void ApplySnapshot(LiveCaptionsEnvironmentSnapshot env)
    {
        IsSupported = env.IsSupported;
        HasExecutable = env.HasExecutable;
        UnsupportedReason = env.UnsupportedReason;
        OsDisplayText = env.OsDisplayText;
        OsSubtitle = env.IsWindows11Supported
            ? "符合 Windows 11 (22H2 / Build 22621+) 要求"
            : "需要 Windows 11 22H2 及以上版本";

        ComponentSubtitle = env.HasExecutable
            ? $"System32 组件就绪（{env.ExecutablePath}）"
            : "未找到系统 LiveCaptions.exe 组件";

        IsCaptionElementReady = env.IsCaptionElementReady;
        if (!env.IsSupported && _settings.EnableListeningTranscription)
            _settings.EnableListeningTranscription = false;
    }

    private void SyncRuntimeFlags()
    {
        IsRunning = _liveCaptionsService.IsRunning;
        IsWindowHidden = _liveCaptionsService.IsWindowHidden;
        var env = _liveCaptionsService.CheckEnvironment();
        IsCaptionElementReady = env.IsCaptionElementReady;
    }

    private void OnServiceStateChanged()
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                SyncRuntimeFlags();
        });
    }

    private void OnCaptionTextUpdated(string text)
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            if (IsTestingCapture || !string.IsNullOrWhiteSpace(text))
                PreviewTranscript = text;
        });
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GlobalSettings.HideLiveCaptionsWindow) && _liveCaptionsService.IsRunning)
        {
            _liveCaptionsService.SetWindowHidden(_settings.HideLiveCaptionsWindow);
            SyncRuntimeFlags();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _liveCaptionsService.StateChanged -= OnServiceStateChanged;
        _liveCaptionsService.CaptionTextUpdated -= OnCaptionTextUpdated;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
    }
}
