using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理数据目录、代理、下载镜像源与运行环境故障排除。</summary>
public partial class AdvancedSettingsViewModel : PageBase
{
    private readonly Pix2TextService _pix2TextService;
    private readonly ILogService _logService;

    public GlobalSettings Settings { get; }

    public AdvancedSettingsViewModel(
        GlobalSettings settings,
        Pix2TextService pix2TextService,
        ILogService logService)
        : base("高级设置", MaterialIconKind.TuneVariant, 5)
    {
        Settings = settings;
        _pix2TextService = pix2TextService;
        _logService = logService;

        DataDirectory = settings.StorageDirectory;
        ProxyUrl = settings.ProxyUrl;
        ProxyPort = settings.ProxyPort;
        ProxyUsername = settings.ProxyUsername;
        ProxyPassword = settings.ProxyPassword;
        GitHubMirrorUrl = settings.GitHubMirrorUrl;
        PyPiMirrorUrl = settings.PyPiMirrorUrl;
        HuggingFaceMirrorUrl = settings.HuggingFaceMirrorUrl;

        Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(GlobalSettings.UseChinaMirrorAcceleration))
            {
                OnPropertyChanged(nameof(IsChinaAccelerated));
                OnPropertyChanged(nameof(CanEditNetworkConfig));
            }
        };
    }

    [ObservableProperty] private string _dataDirectory = string.Empty;
    [ObservableProperty] private string _proxyUrl = string.Empty;
    [ObservableProperty] private string _proxyPort = string.Empty;
    [ObservableProperty] private string _proxyUsername = string.Empty;
    [ObservableProperty] private string _proxyPassword = string.Empty;
    [ObservableProperty] private string _gitHubMirrorUrl = string.Empty;
    [ObservableProperty] private string _pyPiMirrorUrl = string.Empty;
    [ObservableProperty] private string _huggingFaceMirrorUrl = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanAndRebuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearBrowserDataCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearVirtualEnvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearPythonCacheCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairPix2TextCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearLogsDirectoryCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusBannerMessage = string.Empty;
    [ObservableProperty] private NotificationType _statusBannerSeverity = NotificationType.Information;
    [ObservableProperty] private bool _isStatusBannerOpen;
    [ObservableProperty] private bool _isClearVirtualEnvConfirmOpen;

    public bool IsChinaAccelerated => Settings.UseChinaMirrorAcceleration;
    public bool CanEditNetworkConfig => !Settings.UseChinaMirrorAcceleration;

    private bool CanRunTroubleshooting() => !IsBusy;

    [RelayCommand]
    private void OpenDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            Process.Start(new ProcessStartInfo(DataDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBanner($"无法打开数据目录：{ex.Message}", NotificationType.Error);
        }
    }

    [RelayCommand]
    private void OpenErrorHtmlDirectory()
    {
        try
        {
            var dir = PageErrorDiagnostics.ResolveErrorHtmlDirectory(Settings.StorageDirectory);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBanner($"无法打开报错页面目录：{ex.Message}", NotificationType.Error);
        }
    }

    public void ApplyDataDirectory(string targetDirectory)
    {
        if (SettingsStorageService.TrySetCustomDataDirectory(targetDirectory, Settings.SettingsFilePath, out string? error))
        {
            DataDirectory = Path.GetFullPath(targetDirectory.Trim());
            ShowBanner("数据目录已更新，重启软件后生效", NotificationType.Success);
        }
        else
        {
            ShowBanner($"更改数据目录失败：{error}", NotificationType.Error);
        }
    }

    [RelayCommand]
    private void SaveProxy()
    {
        string url = ProxyUrl?.Trim() ?? string.Empty;
        string port = ProxyPort?.Trim() ?? string.Empty;

        if (!string.IsNullOrEmpty(port) && (!int.TryParse(port, out int p) || p is < 1 or > 65535))
        {
            ShowBanner("代理端口无效，请输入 1–65535 之间的数字", NotificationType.Error);
            return;
        }

        if (!string.IsNullOrEmpty(url) &&
            url.Contains("://", StringComparison.Ordinal) &&
            !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            ShowBanner("代理地址格式无效，例如 http://127.0.0.1 或 socks5://127.0.0.1", NotificationType.Error);
            return;
        }

        Settings.ProxyUrl = url;
        Settings.ProxyPort = port;
        Settings.ProxyUsername = ProxyUsername?.Trim() ?? string.Empty;
        Settings.ProxyPassword = ProxyPassword ?? string.Empty;
        _ = Settings.SaveToJson();
        ShowBanner(string.IsNullOrEmpty(url) ? "已清除代理配置，将使用系统默认网络" : "代理配置已保存", NotificationType.Success);
    }

    [RelayCommand]
    private void SaveGitHubMirror()
    {
        if (!TryNormalizeOptionalUrl(GitHubMirrorUrl, out string normalized, out string? error))
        {
            ShowBanner(error!, NotificationType.Error);
            return;
        }

        Settings.GitHubMirrorUrl = normalized;
        GitHubMirrorUrl = normalized;
        _ = Settings.SaveToJson();
        ShowBanner(string.IsNullOrEmpty(normalized) ? "已恢复 GitHub 官方地址" : "GitHub 代理地址已保存", NotificationType.Success);
    }

    [RelayCommand]
    private void SavePyPiMirror()
    {
        if (!TryNormalizeOptionalUrl(PyPiMirrorUrl, out string normalized, out string? error))
        {
            ShowBanner(error!, NotificationType.Error);
            return;
        }

        Settings.PyPiMirrorUrl = normalized;
        PyPiMirrorUrl = normalized;
        _ = Settings.SaveToJson();
        ShowBanner(string.IsNullOrEmpty(normalized) ? "已恢复 PyPI 官方源" : "PyPI 镜像源已保存", NotificationType.Success);
    }

    [RelayCommand]
    private void SaveHuggingFaceMirror()
    {
        if (!TryNormalizeOptionalUrl(HuggingFaceMirrorUrl, out string normalized, out string? error))
        {
            ShowBanner(error!, NotificationType.Error);
            return;
        }

        Settings.HuggingFaceMirrorUrl = normalized;
        HuggingFaceMirrorUrl = normalized;
        _ = Settings.SaveToJson();
        ShowBanner(string.IsNullOrEmpty(normalized) ? "已恢复 HuggingFace 官方源" : "HuggingFace 镜像源已保存", NotificationType.Success);
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private async Task ScanAndRebuildAsync()
    {
        IsBusy = true;
        try
        {
            string result = await _pix2TextService.ScanAndRebuildEnvironmentAsync();
            ShowBanner(result, NotificationType.Success);
        }
        catch (Exception ex)
        {
            ShowBanner($"扫描重建失败：{ex.Message}", NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private async Task ClearBrowserDataAsync()
    {
        IsBusy = true;
        try
        {
            await Task.Run(() =>
            {
                if (Directory.Exists(Settings.UserDataDir))
                    Directory.Delete(Settings.UserDataDir, recursive: true);
                Directory.CreateDirectory(Settings.UserDataDir);
            });
            _logService.AddLog("已清空浏览器缓存数据目录（UserData）");
            ShowBanner("已清空浏览器数据目录（UserData）", NotificationType.Success);
        }
        catch (Exception ex)
        {
            ShowBanner($"清空浏览器数据失败，请先停止所有运行中的课程任务：{ex.Message}", NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private void ClearVirtualEnv() => IsClearVirtualEnvConfirmOpen = true;

    [RelayCommand]
    private void CancelClearVirtualEnv() => IsClearVirtualEnvConfirmOpen = false;

    [RelayCommand]
    private async Task ConfirmClearVirtualEnvAsync()
    {
        IsClearVirtualEnvConfirmOpen = false;
        IsBusy = true;
        try
        {
            bool ok = await _pix2TextService.UninstallRuntimeAsync();
            ShowBanner(ok ? "已清空 Pix2Text 虚拟环境" : (_pix2TextService.ErrorMessage ?? "清空虚拟环境失败"),
                ok ? NotificationType.Success : NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private async Task ClearPythonCacheAsync()
    {
        IsBusy = true;
        try
        {
            bool ok = await _pix2TextService.ClearUvCacheAsync();
            ShowBanner(ok ? "已清空 uv / Python 下载缓存" : (_pix2TextService.ErrorMessage ?? "清空缓存失败"),
                ok ? NotificationType.Success : NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private async Task RepairPix2TextAsync()
    {
        IsBusy = true;
        try
        {
            bool ok = await _pix2TextService.InstallVersionAsync(
                Pix2TextVersionCatalogService.RecommendedVersion,
                forceReinstall: true);
            ShowBanner(ok ? "Pix2Text 运行环境修复完成" : (_pix2TextService.ErrorMessage ?? "修复 Pix2Text 环境失败"),
                ok ? NotificationType.Success : NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTroubleshooting))]
    private async Task ClearLogsDirectoryAsync()
    {
        IsBusy = true;
        try
        {
            _logService.Clear();
            await Task.Run(() =>
            {
                CleanLogFolder(Path.Combine(Settings.StorageDirectory, "Log"));
                CleanLogFolder(Path.Combine(_pix2TextService.InstallRootDirectory, "Log"));
            });
            ShowBanner("已清空运行日志与磁盘日志文件", NotificationType.Success);
        }
        catch (Exception ex)
        {
            ShowBanner($"清空日志目录失败：{ex.Message}", NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void DismissBanner() => IsStatusBannerOpen = false;

    private static void CleanLogFolder(string logDir)
    {
        if (!Directory.Exists(logDir))
            return;

        foreach (string file in Directory.EnumerateFiles(logDir))
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
                // 忽略正被占用的日志文件。
            }
        }
    }

    private static bool TryNormalizeOptionalUrl(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        string trimmed = raw?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
            return true;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = "镜像源地址需以 http:// 或 https:// 开头";
            return false;
        }

        normalized = trimmed.TrimEnd('/');
        return true;
    }

    private void ShowBanner(string message, NotificationType severity)
    {
        StatusBannerMessage = message;
        StatusBannerSeverity = severity;
        IsStatusBannerOpen = true;
    }
}
