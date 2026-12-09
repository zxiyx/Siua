using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>提供关于页面的导航、版本信息、手动检查更新及 GitHub Release 更新说明展示。</summary>
public partial class AboutViewModel : PageBase, IDisposable
{
    private const string MissingReleaseNotesText = "该版本暂未提供详细更新说明，可前往 GitHub Releases 查看。";

    private readonly UpdateCheckService? _updateCheckService;
    private bool _disposed;

    public string VersionText => _updateCheckService is not null
        ? $"v{_updateCheckService.CurrentVersion.TrimStart('v', 'V')}"
        : "v1.2.2";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(CheckUpdateButtonText))]
    private bool _isCheckingUpdate;

    public string CheckUpdateButtonText => IsCheckingUpdate ? "检查中…" : "检查更新";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateStatusText))]
    private string _updateStatusText = string.Empty;

    public bool HasUpdateStatusText => !string.IsNullOrWhiteSpace(UpdateStatusText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableUpdate))]
    [NotifyPropertyChangedFor(nameof(LatestVersionBadgeText))]
    [NotifyPropertyChangedFor(nameof(ReleaseTitleText))]
    [NotifyPropertyChangedFor(nameof(HasReleaseTitle))]
    [NotifyPropertyChangedFor(nameof(ReleaseNotesMarkdown))]
    private AppUpdateInfo? _availableUpdate;

    public bool HasAvailableUpdate => AvailableUpdate is not null;

    public string LatestVersionBadgeText => AvailableUpdate is null
        ? string.Empty
        : $"v{AvailableUpdate.LatestVersion.TrimStart('v', 'V')}";

    public string ReleaseTitleText
    {
        get
        {
            if (AvailableUpdate is null || string.IsNullOrWhiteSpace(AvailableUpdate.ReleaseTitle))
                return string.Empty;

            string title = AvailableUpdate.ReleaseTitle.Trim();
            string bareVersion = AvailableUpdate.LatestVersion.TrimStart('v', 'V');
            if (title.Equals(bareVersion, StringComparison.OrdinalIgnoreCase) ||
                title.Equals($"v{bareVersion}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return title;
        }
    }

    public bool HasReleaseTitle => !string.IsNullOrWhiteSpace(ReleaseTitleText);

    public string ReleaseNotesMarkdown
    {
        get
        {
            if (AvailableUpdate is null)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(AvailableUpdate.ReleaseNotesMarkdown))
                return AvailableUpdate.ReleaseNotesMarkdown;
            if (!string.IsNullOrWhiteSpace(AvailableUpdate.ReleaseSummary))
                return AvailableUpdate.ReleaseSummary;
            if (!string.IsNullOrWhiteSpace(AvailableUpdate.ReleaseTitle))
                return AvailableUpdate.ReleaseTitle.Trim();
            return MissingReleaseNotesText;
        }
    }

    /// <summary>记录启动时发现的更新是否已播放过一次正方形到展开卡片的入场动画。</summary>
    public bool HasPlayedInitialReveal { get; set; }

    public AboutViewModel(UpdateCheckService? updateCheckService = null)
        : base("关于", MaterialIconKind.Information, 3)
    {
        _updateCheckService = updateCheckService;
        if (_updateCheckService is not null)
        {
            if (_updateCheckService.LatestAvailableUpdate is { } existing)
            {
                AvailableUpdate = existing;
                UpdateStatusText = $"发现新版本 v{existing.LatestVersion.TrimStart('v', 'V')}";
            }

            _updateCheckService.LatestAvailableUpdateChanged += OnLatestAvailableUpdateChanged;
        }
    }

    private void OnLatestAvailableUpdateChanged(AppUpdateInfo? update)
    {
        if (_disposed)
            return;

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyLatestAvailableUpdate(update));
            return;
        }

        ApplyLatestAvailableUpdate(update);
    }

    private void ApplyLatestAvailableUpdate(AppUpdateInfo? update)
    {
        if (_disposed)
            return;

        AvailableUpdate = update;
        if (update is not null)
        {
            UpdateStatusText = $"发现新版本 v{update.LatestVersion.TrimStart('v', 'V')}";
        }
        else
        {
            HasPlayedInitialReveal = false;
        }
    }

    public void ApplyAvailableUpdateForPreview(AppUpdateInfo? update, bool skipEntranceAnimation = true)
    {
        HasPlayedInitialReveal = update is not null && skipEntranceAnimation;
        AvailableUpdate = update;
        UpdateStatusText = update is not null
            ? $"发现新版本 v{update.LatestVersion.TrimStart('v', 'V')}"
            : string.Empty;
    }

    private bool CanCheckForUpdate() => !IsCheckingUpdate;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdate))]
    private async Task CheckForUpdateAsync()
    {
        if (_updateCheckService is null)
        {
            AvailableUpdate = null;
            HasPlayedInitialReveal = false;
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
                    AvailableUpdate = result.UpdateInfo;
                    UpdateStatusText = $"发现新版本 v{result.UpdateInfo.LatestVersion.TrimStart('v', 'V')}";
                    break;
                case UpdateCheckStatus.UpToDate:
                    AvailableUpdate = null;
                    HasPlayedInitialReveal = false;
                    UpdateStatusText = $"当前已是最新版本（{VersionText}）";
                    break;
                default:
                    AvailableUpdate = null;
                    HasPlayedInitialReveal = false;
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
    private void OpenReleasePage()
    {
        string url = string.IsNullOrWhiteSpace(AvailableUpdate?.ReleaseUrl)
            ? UpdateCheckService.LatestReleaseFallbackUrl
            : AvailableUpdate.ReleaseUrl;
        OpenUrl(url);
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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_updateCheckService is not null)
            _updateCheckService.LatestAvailableUpdateChanged -= OnLatestAvailableUpdateChanged;
    }
}
