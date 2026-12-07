using System;
using System.Diagnostics;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>提供关于页面的导航、版本信息与手动检查更新功能。</summary>
public partial class AboutViewModel : PageBase
{
    private readonly UpdateCheckService? _updateCheckService;

    public string VersionText => "v2.0.1";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(CheckUpdateButtonText))]
    private bool _isCheckingUpdate;

    public string CheckUpdateButtonText => IsCheckingUpdate ? "检查中…" : "检查更新";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateStatusText))]
    private string _updateStatusText = string.Empty;

    public bool HasUpdateStatusText => !string.IsNullOrWhiteSpace(UpdateStatusText);

    public AboutViewModel(UpdateCheckService? updateCheckService = null)
        : base("关于", MaterialIconKind.Information, 3)
    {
        _updateCheckService = updateCheckService;
    }

    private bool CanCheckForUpdate() => !IsCheckingUpdate;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdate))]
    private async Task CheckForUpdateAsync()
    {
        if (_updateCheckService is null)
        {
            UpdateStatusText = "当前无法检查更新";
            return;
        }

        IsCheckingUpdate = true;
        UpdateStatusText = string.Empty;
        try
        {
            UpdateCheckResult result = await _updateCheckService.CheckForUpdateWithStatusAsync();
            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when result.UpdateInfo is not null:
                    UpdateStatusText = $"发现新版本 v{result.UpdateInfo.LatestVersion}";
                    _updateCheckService.NotifyUpdateAvailable(result.UpdateInfo);
                    break;
                case UpdateCheckStatus.UpToDate:
                    UpdateStatusText = $"当前已是最新版本（{VersionText}）";
                    break;
                default:
                    UpdateStatusText = "暂无法连接 GitHub，请稍后重试";
                    break;
            }
        }
        finally
        {
            IsCheckingUpdate = false;
        }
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
        catch (Exception)
        {
            // Ignore browser launch failures on About links.
        }
    }
}
