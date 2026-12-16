using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>表示本地已安装的 Pix2Text 版本条目。</summary>
public sealed record InstalledPix2TextVersionItem(
    string Version,
    string DisplayVersion,
    string LocationText,
    bool IsRecommended);

/// <summary>表示可从 PyPI 镜像下载安装的 Pix2Text 版本条目。</summary>
public sealed record DownloadablePix2TextVersionItem(
    string Version,
    string DisplayVersion,
    string Subtitle,
    bool IsRecommended,
    bool IsInstalled,
    string ActionText);

/// <summary>管理 Pix2Text 服务启停、运行环境组件与版本下载。</summary>
public partial class Pix2TextViewModel : PageBase
{
    private readonly GlobalSettings _settings;
    private readonly Pix2TextService _pix2TextService;
    private readonly Pix2TextVersionCatalogService _catalogService;
    private readonly ToastService? _toastService;
    private bool _initialized;

    public enum PendingRemoveKind { None, Runtime, LocalUv }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingRemove))]
    [NotifyPropertyChangedFor(nameof(RemoveConfirmMessage))]
    private PendingRemoveKind _pendingRemove = PendingRemoveKind.None;

    public bool HasPendingRemove => PendingRemove != PendingRemoveKind.None;
    public string RemoveConfirmMessage => PendingRemove switch
    {
        PendingRemoveKind.Runtime =>
            "确定要删除 Pix2Text 运行环境吗？删除后需要重新下载 Python 3.11 和推理依赖才能继续识别文字。",
        PendingRemoveKind.LocalUv =>
            "确定要删除 Siua 内置 uv 吗？删除后需要重新下载 uv 才能安装 Python 3.11 和推理依赖。",
        _ => string.Empty
    };

    public Pix2TextViewModel(
        GlobalSettings settings,
        Pix2TextService pix2TextService,
        Pix2TextVersionCatalogService catalogService,
        ToastService? toastService = null)
        : base("Pix2Text 环境", MaterialIconKind.CubeOutline, 4)
    {
        _settings = settings;
        _pix2TextService = pix2TextService;
        _catalogService = catalogService;
        _toastService = toastService;

        _pix2TextService.ProgressChanged += OnServiceProgressChanged;
        _pix2TextService.StateChanged += OnServiceStateChanged;

        ServiceSubtitle = $"本地文字与公式识别服务 · {_settings.Pix2TextHost}:{_settings.Pix2TextPort}";
        UvSubtitle = "uv / uvx 包管理工具 · 未检测";
        PythonSubtitle = "Python 3.11 独立虚拟环境 · 未检测";
        DependenciesSubtitle = "pix2text / cnstd / cnocr / rapidocr / optimum-onnxruntime 兼容依赖";
    }

    public ObservableCollection<InstalledPix2TextVersionItem> InstalledVersions { get; } = [];
    public ObservableCollection<DownloadablePix2TextVersionItem> AvailableVersions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressPanel))]
    [NotifyCanExecuteChangedFor(nameof(RefreshAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairEnvironmentCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUvCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairUvCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadPythonCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairPythonCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadDependenciesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairDependenciesCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallRuntimeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLocalUvCommand))]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressPanel))]
    [NotifyCanExecuteChangedFor(nameof(RefreshAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopServiceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairEnvironmentCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUvCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairUvCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadPythonCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairPythonCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadDependenciesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RepairDependenciesCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallRuntimeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLocalUvCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceBadgeText))]
    private bool _isStartingService;

    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isLoadingAvailableVersions;

    [ObservableProperty] private string _operationTitle = string.Empty;
    [ObservableProperty] private string _operationStatus = string.Empty;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isProgressIndeterminate;

    public bool ShowProgressPanel => IsBusy || IsRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string _errorMessage = string.Empty;
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoticeMessage))]
    private string _noticeMessage = string.Empty;
    public bool HasNoticeMessage => !string.IsNullOrWhiteSpace(NoticeMessage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceBadgeText))]
    private bool _isServiceRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceBadgeText))]
    private bool _isServiceInstalled;

    [ObservableProperty] private string _serviceSubtitle;

    public string ServiceBadgeText => IsStartingService
        ? "启动中"
        : IsServiceRunning
            ? "运行中"
            : IsServiceInstalled ? "已就绪" : "未安装";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UvBadgeText))]
    [NotifyPropertyChangedFor(nameof(PythonDownloadToolTip))]
    [NotifyPropertyChangedFor(nameof(DependenciesDownloadToolTip))]
    private bool _isUvInstalled;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveLocalUvCommand))]
    private bool _isLocalUvManaged;

    [ObservableProperty] private string _uvSubtitle;
    public string UvBadgeText => IsUvInstalled ? "已下载" : "未下载";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PythonBadgeText))]
    [NotifyPropertyChangedFor(nameof(DependenciesDownloadToolTip))]
    [NotifyCanExecuteChangedFor(nameof(UninstallRuntimeCommand))]
    private bool _isPythonInstalled;

    public string PythonDownloadToolTip => IsUvInstalled
        ? "下载安装 Python 3.11 独立虚拟环境"
        : "需先安装 uv 包管理工具，才能下载 Python 3.11";

    public string DependenciesDownloadToolTip => !IsUvInstalled
        ? "需先安装 uv 和 Python 3.11，才能下载核心识别依赖"
        : !IsPythonInstalled
            ? "需先安装 Python 3.11，才能下载核心识别依赖"
            : "下载安装 Pix2Text 核心识别依赖";

    [ObservableProperty] private string _pythonSubtitle;
    public string PythonBadgeText => IsPythonInstalled ? "已下载" : "未下载";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DependenciesBadgeText))]
    private bool _areDependenciesReady;

    [ObservableProperty] private string _dependenciesSubtitle;
    public string DependenciesBadgeText => AreDependenciesReady ? "已就绪" : "未安装";

    public bool HasInstalledVersions => InstalledVersions.Count > 0;
    public bool HasAvailableVersions => AvailableVersions.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCatalogNotice))]
    private string _catalogNotice = string.Empty;
    public bool HasCatalogNotice => !string.IsNullOrWhiteSpace(CatalogNotice);

    public void EnsureInitialized()
    {
        if (_initialized)
            return;
        _initialized = true;
        _ = RefreshAllAsync();
    }

    private bool CanRunEnvironmentAction() => !IsBusy && !IsRefreshing;
    private bool CanUninstallRuntime() => CanRunEnvironmentAction() && (IsPythonInstalled || IsServiceInstalled || HasInstalledVersions);
    private bool CanRemoveLocalUv() => CanRunEnvironmentAction() && IsLocalUvManaged;

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public async Task RefreshAllAsync()
    {
        if (IsRefreshing)
            return;

        NoticeMessage = string.Empty;
        IsRefreshing = true;
        IsLoadingAvailableVersions = true;
        OperationTitle = "正在刷新 Pix2Text 环境状态";
        OperationStatus = "检查本地运行环境并获取可下载版本…";
        ProgressValue = 0;
        IsProgressIndeterminate = true;

        try
        {
            var envTask = _pix2TextService.InspectEnvironmentAsync();
            var catalogTask = _catalogService.FetchAvailableVersionsAsync();

            var snapshot = await envTask;
            ApplyEnvironmentSnapshot(snapshot);

            var catalog = await catalogTask;
            ApplyVersionCatalog(catalog, snapshot.InstalledPix2TextVersion);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"刷新环境信息失败：{ex.Message}";
        }
        finally
        {
            IsLoadingAvailableVersions = false;
            IsRefreshing = false;
            if (!IsBusy)
                IsProgressIndeterminate = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public async Task StartServiceAsync()
    {
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;
        IsBusy = true;
        IsStartingService = true;
        OperationTitle = "正在启动 Pix2Text 本地服务";
        OperationStatus = "首次启动可能需要下载公式检测模型，请耐心等待…";
        ProgressValue = 0;
        IsProgressIndeterminate = true;

        try
        {
            bool ok = await _pix2TextService.EnsureReadyAsync();
            if (!ok && !string.IsNullOrWhiteSpace(_pix2TextService.ErrorMessage))
                ErrorMessage = _pix2TextService.ErrorMessage!;
        }
        catch (OperationCanceledException)
        {
            // 用户停止服务属于正常取消。
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsStartingService = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
            await InspectOnlyAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public async Task StopServiceAsync()
    {
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;
        IsBusy = true;
        OperationTitle = "正在停止 Pix2Text 服务";
        OperationStatus = "清理托管进程与端口连接…";
        IsProgressIndeterminate = true;

        try
        {
            bool ok = await _pix2TextService.StopAsync();
            if (!ok && !string.IsNullOrWhiteSpace(_pix2TextService.ErrorMessage))
                ErrorMessage = _pix2TextService.ErrorMessage!;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            await InspectOnlyAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task DownloadUvAsync() =>
        RunComponentInstallAsync(
            title: "正在下载安装 uv",
            status: "准备 uv 包管理工具…",
            action: () => _pix2TextService.InstallUvAsync(forceReinstall: false));

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task RepairUvAsync() =>
        RunComponentInstallAsync(
            title: "正在修复 uv",
            status: "重新下载并校验 uv 包管理工具…",
            action: () => _pix2TextService.InstallUvAsync(forceReinstall: true));

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task DownloadPythonAsync()
    {
        if (!IsUvInstalled)
        {
            ShowPrerequisiteNotice("请先安装 uv 包管理工具，再下载 Python 3.11 运行环境。");
            return Task.CompletedTask;
        }

        return RunComponentInstallAsync(
            title: "正在下载安装 Python 3.11",
            status: "通过 uv 下载并创建独立虚拟环境…",
            action: () => _pix2TextService.InstallPythonAsync(forceReinstall: false));
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task RepairPythonAsync()
    {
        if (!IsUvInstalled)
        {
            ShowPrerequisiteNotice("请先安装 uv 包管理工具，再修复 Python 3.11 运行环境。");
            return Task.CompletedTask;
        }

        return RunComponentInstallAsync(
            title: "正在修复 Python 3.11 环境",
            status: "通过 uv 校验或配置独立虚拟环境…",
            action: () => _pix2TextService.InstallPythonAsync(forceReinstall: true));
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task DownloadDependenciesAsync()
    {
        if (!IsUvInstalled)
        {
            ShowPrerequisiteNotice("请先安装 uv 包管理工具和 Python 3.11，再下载核心识别依赖。");
            return Task.CompletedTask;
        }

        if (!IsPythonInstalled)
        {
            ShowPrerequisiteNotice("请先安装 Python 3.11 运行环境，再下载核心识别依赖。");
            return Task.CompletedTask;
        }

        return InstallDependenciesTargetAsync(Pix2TextVersionCatalogService.RecommendedVersion, forceReinstall: false);
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task RepairDependenciesAsync()
    {
        if (!IsUvInstalled)
        {
            ShowPrerequisiteNotice("请先安装 uv 包管理工具和 Python 3.11，再修复核心识别依赖。");
            return Task.CompletedTask;
        }

        if (!IsPythonInstalled)
        {
            ShowPrerequisiteNotice("请先安装 Python 3.11 运行环境，再修复核心识别依赖。");
            return Task.CompletedTask;
        }

        return InstallDependenciesTargetAsync(Pix2TextVersionCatalogService.RecommendedVersion, forceReinstall: true);
    }

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task RepairEnvironmentAsync() =>
        InstallTargetVersionAsync(Pix2TextVersionCatalogService.RecommendedVersion, forceReinstall: true);

    [RelayCommand(CanExecute = nameof(CanRunEnvironmentAction))]
    public Task DownloadVersionAsync(DownloadablePix2TextVersionItem? item)
    {
        if (!IsUvInstalled)
        {
            ShowPrerequisiteNotice("请先在上方安装 uv 包管理工具和 Python 3.11，再下载安装 Pix2Text 版本。");
            return Task.CompletedTask;
        }

        if (!IsPythonInstalled)
        {
            ShowPrerequisiteNotice("请先在上方安装 Python 3.11 运行环境，再下载安装 Pix2Text 版本。");
            return Task.CompletedTask;
        }

        string version = item?.Version ?? Pix2TextVersionCatalogService.RecommendedVersion;
        bool forceReinstall = item?.IsInstalled == true || HasInstalledVersions;
        return InstallDependenciesTargetAsync(version, forceReinstall);
    }

    private Task InstallDependenciesTargetAsync(string version, bool forceReinstall) =>
        RunComponentInstallAsync(
            title: $"正在安装 Pix2Text v{version}",
            status: "准备核心识别依赖与服务模块…",
            action: () => _pix2TextService.InstallDependenciesAsync(version, forceReinstall));

    private async Task RunComponentInstallAsync(string title, string status, Func<Task<bool>> action)
    {
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;
        IsBusy = true;
        IsInstalling = true;
        OperationTitle = title;
        OperationStatus = status;
        ProgressValue = 5;
        IsProgressIndeterminate = false;

        try
        {
            bool ok = await action();
            if (!ok && !string.IsNullOrWhiteSpace(_pix2TextService.ErrorMessage))
                ErrorMessage = _pix2TextService.ErrorMessage!;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsInstalling = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
            await RefreshInstalledAndCatalogMarksAsync();
        }
    }

    private void ShowPrerequisiteNotice(string message)
    {
        ErrorMessage = string.Empty;
        NoticeMessage = message;
        _toastService?.Warning(message);
    }

    private async Task InstallTargetVersionAsync(string version, bool forceReinstall)
    {
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;
        IsBusy = true;
        IsInstalling = true;
        OperationTitle = $"正在安装 Pix2Text v{version}";
        OperationStatus = "准备 uv、Python 3.11 与核心依赖…";
        ProgressValue = 5;
        IsProgressIndeterminate = false;

        try
        {
            bool ok = await _pix2TextService.InstallVersionAsync(version, forceReinstall);
            if (!ok && !string.IsNullOrWhiteSpace(_pix2TextService.ErrorMessage))
                ErrorMessage = _pix2TextService.ErrorMessage!;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsInstalling = false;
            IsBusy = false;
            IsProgressIndeterminate = false;
            await RefreshInstalledAndCatalogMarksAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanUninstallRuntime))]
    public void UninstallRuntime()
    {
        PendingRemove = PendingRemoveKind.Runtime;
    }

    [RelayCommand]
    private void CancelRemove() => PendingRemove = PendingRemoveKind.None;

    [RelayCommand]
    private async Task ConfirmRemoveAsync()
    {
        var kind = PendingRemove;
        PendingRemove = PendingRemoveKind.None;
        if (kind == PendingRemoveKind.None)
            return;

        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;
        IsBusy = true;
        OperationTitle = kind == PendingRemoveKind.Runtime ? "正在清理 Pix2Text 运行环境" : "正在移除内置 uv";
        OperationStatus = kind == PendingRemoveKind.Runtime
            ? "停止服务并删除 Pix2TextRuntime…"
            : "清理 Siua 本地 uv 目录…";
        IsProgressIndeterminate = true;

        try
        {
            bool ok = kind == PendingRemoveKind.Runtime
                ? await _pix2TextService.UninstallRuntimeAsync()
                : await _pix2TextService.RemoveLocalUvAsync();
            if (!ok && !string.IsNullOrWhiteSpace(_pix2TextService.ErrorMessage))
                ErrorMessage = _pix2TextService.ErrorMessage!;
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            await RefreshInstalledAndCatalogMarksAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveLocalUv))]
    public void RemoveLocalUv()
    {
        PendingRemove = PendingRemoveKind.LocalUv;
    }

    public void SimulateProgressForPreview(string title, string status, double percent, bool isIndeterminate = false)
    {
        OperationTitle = title;
        OperationStatus = status;
        ProgressValue = percent;
        IsProgressIndeterminate = isIndeterminate;
        IsBusy = true;
    }

    private async Task InspectOnlyAsync()
    {
        var snapshot = await _pix2TextService.InspectEnvironmentAsync();
        ApplyEnvironmentSnapshot(snapshot);
    }

    private async Task RefreshInstalledAndCatalogMarksAsync()
    {
        var snapshot = await _pix2TextService.InspectEnvironmentAsync();
        ApplyEnvironmentSnapshot(snapshot);

        var currentItems = AvailableVersions.ToList();
        AvailableVersions.Clear();
        foreach (var item in currentItems)
        {
            bool installed = string.Equals(item.Version, snapshot.InstalledPix2TextVersion, StringComparison.OrdinalIgnoreCase);
            AvailableVersions.Add(item with
            {
                IsInstalled = installed,
                ActionText = installed ? "重新安装" : "下载安装"
            });
        }
        OnPropertyChanged(nameof(HasAvailableVersions));
    }

    private void ApplyEnvironmentSnapshot(Pix2TextEnvironmentSnapshot snapshot)
    {
        IsServiceRunning = snapshot.IsServiceRunning;
        IsServiceInstalled = snapshot.IsServiceInstalled;
        ServiceSubtitle = $"本地文字与公式识别服务 · {snapshot.EndpointText}";

        IsUvInstalled = snapshot.IsUvInstalled;
        IsLocalUvManaged = snapshot.IsLocalUvManaged;
        UvSubtitle = snapshot.IsUvInstalled
            ? snapshot.IsLocalUvManaged
                ? $"uv / uvx 包管理工具 · 内置路径 ({snapshot.UvPath})"
                : $"uv / uvx 包管理工具 · 系统 PATH ({snapshot.UvPath})"
            : "uv / uvx 包管理工具 · 点击右侧下载安装（安装 Python 与核心依赖前必需）";

        IsPythonInstalled = snapshot.IsPythonInstalled;
        PythonSubtitle = snapshot.IsPythonInstalled
            ? $"Python {snapshot.PythonVersion ?? "3.11"} 独立虚拟环境 · {snapshot.RuntimeDirectory}"
            : snapshot.IsUvInstalled
                ? "Python 3.11 独立虚拟环境 · uv 已就绪，点击右侧下载部署"
                : "Python 3.11 独立虚拟环境 · 需先安装 uv 包管理工具，才能下载";

        AreDependenciesReady = snapshot.AreDependenciesReady;
        DependenciesSubtitle = snapshot.AreDependenciesReady && snapshot.InstalledPix2TextVersion is not null
            ? $"pix2text {snapshot.InstalledPix2TextVersion} · cnstd 1.2.8 · rapidocr 3.9.2 · onnxruntime"
            : !snapshot.IsUvInstalled
                ? "pix2text / cnstd / cnocr / rapidocr / optimum-onnxruntime · 需先安装 uv 和 Python 3.11 后下载"
                : !snapshot.IsPythonInstalled
                    ? "pix2text / cnstd / cnocr / rapidocr / optimum-onnxruntime · 需先安装 Python 3.11 后下载"
                    : "pix2text / cnstd / cnocr / rapidocr / optimum-onnxruntime · 点击右侧下载安装";

        InstalledVersions.Clear();
        if (snapshot.IsServiceInstalled && !string.IsNullOrWhiteSpace(snapshot.InstalledPix2TextVersion))
        {
            string ver = snapshot.InstalledPix2TextVersion;
            bool recommended = string.Equals(ver, Pix2TextVersionCatalogService.RecommendedVersion, StringComparison.OrdinalIgnoreCase);
            InstalledVersions.Add(new InstalledPix2TextVersionItem(
                ver,
                ver.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? ver : $"v{ver}",
                snapshot.RuntimeDirectory,
                recommended));
        }

        OnPropertyChanged(nameof(HasInstalledVersions));
        UninstallRuntimeCommand.NotifyCanExecuteChanged();
        RemoveLocalUvCommand.NotifyCanExecuteChanged();
    }

    private void ApplyVersionCatalog(Pix2TextVersionCatalogResult catalog, string? installedVersion)
    {
        AvailableVersions.Clear();
        foreach (Pix2TextReleaseVersion entry in catalog.Versions)
        {
            bool installed = string.Equals(entry.Version, installedVersion, StringComparison.OrdinalIgnoreCase);
            string subtitle = entry.IsRecommended
                ? entry.ReleaseDate is not null
                    ? $"已通过本软件兼容性验证 · 发布于 {entry.ReleaseDate}"
                    : "已通过本软件核心依赖兼容性验证"
                : entry.ReleaseDate is not null
                    ? $"PyPI 发布日期 {entry.ReleaseDate}（核心推理依赖保持固定以兼容服务接口）"
                    : "PyPI 官方发行版";

            AvailableVersions.Add(new DownloadablePix2TextVersionItem(
                entry.Version,
                $"v{entry.Version}",
                subtitle,
                entry.IsRecommended,
                installed,
                installed ? "重新安装" : "下载安装"));
        }

        CatalogNotice = catalog.IsFallback
            ? "PyPI 镜像暂不可达，已显示经过兼容性验证的推荐版本"
            : string.Empty;
        OnPropertyChanged(nameof(HasAvailableVersions));
    }

    private void OnServiceProgressChanged(Pix2TextProgress progress)
    {
        void Update()
        {
            OperationStatus = progress.Stage;
            IsProgressIndeterminate = progress.IsIndeterminate;
            if (progress.Percent.HasValue)
                ProgressValue = progress.Percent.Value;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Update();
        else
            Dispatcher.UIThread.Post(Update);
    }

    private void OnServiceStateChanged()
    {
        if (IsBusy || IsRefreshing)
            return;

        Dispatcher.UIThread.Post(() => _ = InspectOnlyAsync());
    }
}
