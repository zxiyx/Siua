using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

public sealed record AudioOptionItem(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>管理多方案音频识别（本地 Whisper / 浏览器实时字幕 / Windows 11 系统实时字幕）、环境检测与实时识别测试。</summary>
public partial class LiveCaptionsViewModel : PageBase, IDisposable
{
    private readonly GlobalSettings _settings;
    private readonly ILiveCaptionsService _liveCaptionsService;
    private readonly SpeechTranscriptionService _speechService;
    private readonly ILogService _logService;
    private readonly ToastService? _toastService;
    private bool _initialized;
    private bool _disposed;

    public GlobalSettings Settings => _settings;

    public IReadOnlyList<AudioOptionItem> BrowserTargetOptions { get; } =
    [
        new(BrowserCaptionTargets.Auto, "自动匹配（Edge / Chrome / Chromium 内核）"),
        new(BrowserCaptionTargets.Edge, "仅 Microsoft Edge"),
        new(BrowserCaptionTargets.Chrome, "仅 Google Chrome"),
        new(BrowserCaptionTargets.Chromium, "所有 Chromium 内核浏览器")
    ];

    public AudioOptionItem? SelectedBrowserTargetOption
    {
        get => BrowserTargetOptions.FirstOrDefault(o =>
            string.Equals(o.Value, _settings.BrowserCaptionTarget, StringComparison.OrdinalIgnoreCase))
            ?? BrowserTargetOptions[0];
        set
        {
            if (value is null || string.Equals(_settings.BrowserCaptionTarget, value.Value, StringComparison.Ordinal))
                return;
            _settings.BrowserCaptionTarget = value.Value;
            OnPropertyChanged();
            RefreshEnvironment();
        }
    }

    public bool IsBrowserProvider =>
        string.Equals(_settings.AudioRecognitionProvider, AudioRecognitionProviders.BrowserLiveCaption, StringComparison.OrdinalIgnoreCase);

    public bool IsLocalWhisperProvider =>
        string.Equals(_settings.AudioRecognitionProvider, AudioRecognitionProviders.LocalWhisper, StringComparison.Ordinal);

    public bool IsWindows11Provider => !IsBrowserProvider && !IsLocalWhisperProvider;

    public LiveCaptionsViewModel(
        GlobalSettings settings,
        ILiveCaptionsService liveCaptionsService,
        SpeechTranscriptionService speechService,
        ILogService logService,
        ToastService? toastService = null)
        : base("音频识别", MaterialIconKind.Headphones, 5)
    {
        _settings = settings;
        _liveCaptionsService = liveCaptionsService;
        _speechService = speechService;
        _logService = logService;
        _toastService = toastService;

        _liveCaptionsService.StateChanged += OnServiceStateChanged;
        _liveCaptionsService.CaptionTextUpdated += OnCaptionTextUpdated;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    public Func<string, Task>? ClipboardCopyHandler { get; set; }

    // ---- 本地 Whisper ----
    public bool IsWhisperReady => _speechService.IsReady;
    public bool IsWhisperMissing => !IsWhisperReady;
    public string WhisperBadgeText => IsWhisperReady ? "已就绪" : "未安装";
    public string WhisperStatusText => IsWhisperReady
        ? "本地转写环境与模型已就绪，听力题将下载音频后离线识别，无需实时播放"
        : "首次使用需下载独立 Python 环境与 large-v3-turbo 模型（约 1.6GB），仅下载一次";
    public string WhisperInstallButtonText => IsInstallingWhisper ? "安装中…" : "安装";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallWhisperCommand))]
    [NotifyPropertyChangedFor(nameof(WhisperInstallButtonText))]
    private bool _isInstallingWhisper;

    private bool CanInstallWhisper() => !IsInstallingWhisper && !IsWhisperReady;

    [RelayCommand(CanExecute = nameof(CanInstallWhisper))]
    public async Task InstallWhisperAsync()
    {
        IsInstallingWhisper = true;
        try
        {
            var ok = await _speechService.InstallAsync();
            if (ok)
            {
                _toastService?.Show("本地 Whisper 安装完成，已可用于听力题");
                _settings.AudioRecognitionProvider = AudioRecognitionProviders.LocalWhisper;
            }
            else
            {
                ErrorMessage = _speechService.ErrorMessage ?? "本地 Whisper 安装失败，请查看运行日志。";
            }
        }
        finally
        {
            IsInstallingWhisper = false;
            RefreshEnvironment();
        }
    }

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
    [ObservableProperty] private string _osSubtitle = "检查 Windows 版本与当前音频识别方案支持情况";
    public string OsBadgeText => IsSupported ? "已支持" : "不可用";
    public string EnvReadyStatusText => IsSupported
        ? (IsLocalWhisperProvider ? "本地离线方案" : IsBrowserProvider ? "Win10 / Win11 通用方案" : "Win11 系统方案")
        : "当前环境不支持";
    public string MuteStrategyStatusText => IsLocalWhisperProvider
        ? "无需放声（下载后本地识别）"
        : _settings.IsMuted
            ? "静音模式（仅听力题临时放声）"
            : "全程有声播放";
    public string ChannelReadyStatusText => IsRunning
        ? (IsCaptionElementReady ? "已连接字幕控件" : "监听中 · 等待音频产生字幕")
        : IsLocalWhisperProvider
            ? (IsWhisperReady ? "已就绪（执行听力题时自动下载并转写）" : "未安装（将回退到实时字幕方案）")
            : "未启动（执行听力题时会自动开启）";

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

    [ObservableProperty] private string _componentTitle = "实时字幕组件";
    [ObservableProperty] private string _componentSubtitle = "未检测";
    public string ComponentBadgeText => IsRunning
        ? "监听中"
        : HasExecutable ? "已就绪" : "缺失";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptionStateBadgeText))]
    private bool _isCaptionElementReady;

    [ObservableProperty] private string _captionStateTitle = "字幕捕获与设置";
    [ObservableProperty] private string _captionStateSubtitle = "通过 UI Automation 拦截字幕窗口文本，无需额外安装 Python 或本地模型";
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
    private async Task SelectProviderAsync(string? provider)
    {
        var normalized = AudioRecognitionProviders.Normalize(provider);
        if (string.Equals(_settings.AudioRecognitionProvider, normalized, StringComparison.Ordinal))
            return;

        if (IsRunning)
            await StopListeningAsync();

        _settings.AudioRecognitionProvider = normalized;
        OnPropertyChanged(nameof(IsBrowserProvider));
        OnPropertyChanged(nameof(IsWindows11Provider));
        OnPropertyChanged(nameof(IsLocalWhisperProvider));
        RefreshEnvironment();
    }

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
                    ? "未能启动音频识别监听，请检查对应实时字幕设置。"
                    : env.UnsupportedReason;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"启动音频识别失败：{ex.Message}";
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
            await _liveCaptionsService.StopAsync(closeProcess: IsWindows11Provider);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"停止音频识别失败：{ex.Message}";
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
            ErrorMessage = IsBrowserProvider
                ? "当前未检测到正在显示的浏览器实时字幕浮窗，请在播放音频时再试。"
                : "未检测到运行中的系统实时字幕窗口。";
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

    [RelayCommand]
    private void OpenBrowserCaptionSettings(string? target)
    {
        ErrorMessage = string.Empty;
        if (_liveCaptionsService is LiveCaptionsService svc && svc.OpenBrowserCaptionSettingsPage(target))
            return;

        ErrorMessage = "未检测到对应浏览器的本地安装路径，可手动在浏览器地址栏打开 edge://settings/accessibility 或 chrome://settings/captions 开启实时字幕。";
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
                    ? "启动音频识别失败。"
                    : env.UnsupportedReason;
                return;
            }
            IsTestingCapture = true;
            _logService.AddLog(LogLevel.Info, "LiveCaptions", $"已开启音频识别测试（方案：{(_settings.AudioRecognitionProvider == AudioRecognitionProviders.BrowserLiveCaption ? "浏览器实时字幕" : "Win11 系统实时字幕")}），请播放英文音频");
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
            _toastService?.Success("已复制识别文本到剪贴板");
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
        _toastService?.Info("已清空识别预览");
    }

    private void ApplySnapshot(LiveCaptionsEnvironmentSnapshot env)
    {
        if (IsLocalWhisperProvider)
        {
            ApplyWhisperSnapshot();
            return;
        }

        IsSupported = env.IsSupported;
        HasExecutable = env.HasExecutable;
        UnsupportedReason = env.UnsupportedReason;
        OsDisplayText = env.OsDisplayText;

        if (env.ActiveProvider == AudioRecognitionProviders.BrowserLiveCaption)
        {
            OsSubtitle = env.IsSupported
                ? "浏览器实时字幕方案支持 Windows 10 与 Windows 11（Chrome / Edge / Chromium 内核）"
                : "需要 Windows 10 及以上系统";
            ComponentTitle = "Chromium 浏览器与离线语音模型";
            ComponentSubtitle = string.IsNullOrWhiteSpace(env.DetectedBrowsersSummary)
                ? "支持 Edge、Chrome 及其他 Chromium 内核浏览器"
                : $"已检测：{env.DetectedBrowsersSummary}{(env.HasBrowserSodaModel ? " · 已检测到本地 SODA 语音包" : " · 播放英文音频时浏览器将自动拉取 SODA 语音包")}";
            CaptionStateTitle = "浏览器字幕设置与浮窗";
            CaptionStateSubtitle = "请在浏览器无障碍设置中开启「实时字幕」；播放音频产生字幕浮窗后将自动拦截";
        }
        else
        {
            OsSubtitle = env.IsWindows11Supported
                ? "符合 Windows 11 (22H2 / Build 22621+) 要求"
                : "Win11 系统方案需要 Windows 11 22H2 及以上版本；Win10 可切换上方「浏览器实时字幕」";
            ComponentTitle = "Windows Live Captions 组件";
            ComponentSubtitle = env.HasExecutable
                ? $"System32 组件就绪（{env.ExecutablePath}）"
                : "未找到系统 LiveCaptions.exe 组件";
            CaptionStateTitle = "系统语音包与窗口控制";
            CaptionStateSubtitle = "首次使用请在「Windows 设置 → 辅助功能 → 字幕」中启用并下载英语离线语音包";
        }

        IsCaptionElementReady = env.IsCaptionElementReady;
        OnPropertyChanged(nameof(EnvReadyStatusText));
        OnPropertyChanged(nameof(ChannelReadyStatusText));
        OnPropertyChanged(nameof(MuteStrategyStatusText));
        if (!env.IsSupported && _settings.EnableListeningTranscription)
            _settings.EnableListeningTranscription = false;
    }

    private void ApplyWhisperSnapshot()
    {
        IsSupported = true;
        HasExecutable = IsWhisperReady;
        UnsupportedReason = string.Empty;
        OsDisplayText = "本地 Whisper 离线转写";
        OsSubtitle = "下载听力音频后在本地识别，不依赖系统字幕、不需要实时播放，速度远快于实时方案";
        ComponentTitle = "faster-whisper large-v3-turbo";
        ComponentSubtitle = IsWhisperReady
            ? "运行环境与模型已就绪"
            : "尚未安装；点击右侧「安装」下载独立环境与模型（约 1.6GB）";
        CaptionStateTitle = "识别方式";
        CaptionStateSubtitle = "下载音频 → 本地转写 → 作为答题上下文；失败时自动回退到上方实时字幕方案";
        IsCaptionElementReady = IsWhisperReady;

        OnPropertyChanged(nameof(IsWhisperReady));
        OnPropertyChanged(nameof(IsWhisperMissing));
        OnPropertyChanged(nameof(WhisperBadgeText));
        OnPropertyChanged(nameof(WhisperStatusText));
        OnPropertyChanged(nameof(EnvReadyStatusText));
        OnPropertyChanged(nameof(ChannelReadyStatusText));
        OnPropertyChanged(nameof(MuteStrategyStatusText));
        InstallWhisperCommand.NotifyCanExecuteChanged();
    }

    private void SyncRuntimeFlags()
    {
        IsRunning = _liveCaptionsService.IsRunning;
        IsWindowHidden = _liveCaptionsService.IsWindowHidden;
        var env = _liveCaptionsService.CheckEnvironment();
        IsCaptionElementReady = env.IsCaptionElementReady;
        OnPropertyChanged(nameof(ChannelReadyStatusText));
        OnPropertyChanged(nameof(MuteStrategyStatusText));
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
        else if (e.PropertyName is nameof(GlobalSettings.AudioRecognitionProvider) or nameof(GlobalSettings.BrowserCaptionTarget))
        {
            OnPropertyChanged(nameof(IsBrowserProvider));
            OnPropertyChanged(nameof(IsWindows11Provider));
            OnPropertyChanged(nameof(IsLocalWhisperProvider));
            OnPropertyChanged(nameof(SelectedBrowserTargetOption));
            RefreshEnvironment();
        }
        else if (e.PropertyName == nameof(GlobalSettings.IsMuted))
        {
            OnPropertyChanged(nameof(MuteStrategyStatusText));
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
