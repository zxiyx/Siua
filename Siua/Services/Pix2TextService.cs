using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Services;

/// <summary>表示要安装或修复的 Pix2Text 运行组件。</summary>
public enum Pix2TextInstallComponent
{
    All,
    Uv,
    Python,
    Dependencies
}

/// <summary>表示 Pix2Text 安装或启动阶段的实时进度。</summary>
public sealed record Pix2TextProgress(string Stage, double? Percent, bool IsIndeterminate);

/// <summary>描述本地 Pix2Text 运行环境与组件的检测快照。</summary>
public sealed record Pix2TextEnvironmentSnapshot(
    bool IsServiceRunning,
    bool IsServiceInstalled,
    bool IsUvInstalled,
    bool IsLocalUvManaged,
    string? UvPath,
    bool IsPythonInstalled,
    string? PythonPath,
    string? PythonVersion,
    bool AreDependenciesReady,
    string? InstalledPix2TextVersion,
    string RuntimeDirectory,
    string EndpointText);

/// <summary>管理 Pix2Text 的安装、运行和图像识别请求。</summary>
public sealed class Pix2TextService : IDisposable
{
    private const string LogSource = "Pix2Text";

    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _recognitionLock = new(1, 1);
    private readonly HttpClient _httpClient;
    private Pix2TextProcessService? _process;
    private readonly object _operationSync = new();
    private CancellationTokenSource? _activeOperation;
    private readonly Func<ProcessStartInfo, Process> _processFactory;
    private readonly TimeSpan _startupTimeout;
    private readonly string _installRoot;
    private readonly string _localToolsRoot;
    private readonly string _runtimeRoot;
    private bool _disposed;
    private DateTime _lastHealthProbeUtc;

    private const string ServerBootstrap = """
        import contextlib, json, os, sys
        from pathlib import Path
        from pix2text.serve import start_server
        from pix2text.consts import AVAILABLE_MODELS, MODEL_VERSION
        from pix2text.utils import data_dir
        from pix2text.formula_detector import find_files
        from cnstd.consts import AVAILABLE_MODELS as CNSTD_MODELS, MODEL_VERSION as CNSTD_MODEL_VERSION
        from cnstd.ppocr.consts import PP_SPACE
        from cnstd.utils import data_dir as cnstd_data_dir

        def model_prepare_lock():
            lock_path = Path(data_dir()) / '.siua-model-prepare.lock'
            lock_path.parent.mkdir(parents=True, exist_ok=True)
            try:
                from filelock import FileLock
                return FileLock(str(lock_path))
            except ImportError:
                return contextlib.nullcontext()

        def is_valid_file(path, check_json=False):
            if not path.is_file() or path.stat().st_size == 0:
                return False
            with path.open('rb') as stream:
                if stream.read(80).startswith(b'version https://git-lfs.github.com/spec/'):
                    return False
            if check_json:
                try:
                    json.loads(path.read_text(encoding='utf-8'))
                except Exception:
                    return False
            return True

        def hf_endpoints():
            return list(dict.fromkeys([
                e.strip() for e in (os.environ.get('HF_ENDPOINT'), 'https://huggingface.co', 'https://hf-mirror.com')
                if e and e.strip()
            ]))

        def safe_download(label, repo_id, directory, allow_patterns, check_ready):
            directory.mkdir(parents=True, exist_ok=True)
            print(f'[Pix2Text模型] {label}缺失或下载不完整，正在补下载...', flush=True)
            from huggingface_hub import snapshot_download
            last_error = None
            for endpoint in hf_endpoints():
                try:
                    # 仅补齐缺失或损坏的目标文件，绝不 rmtree 整个目录以免破坏其他进程持有的 .lock 锁文件。
                    snapshot_download(repo_id=repo_id, local_dir=str(directory),
                                      allow_patterns=allow_patterns, force_download=False, endpoint=endpoint)
                    result = check_ready()
                    if not result:
                        raise FileNotFoundError(f'下载后仍缺少{label}: {directory}')
                    print(f'[Pix2Text模型] {label}已补齐', flush=True)
                    return result
                except Exception as error:
                    last_error = error
                    print(f'[Pix2Text模型] {label}下载失败 ({endpoint}): {error}', file=sys.stderr, flush=True)
            raise RuntimeError(f'{label}补下载失败，请检查网络后重新启动 Pix2Text: {directory}') from last_error

        def prepare_layout():
            directory = Path(data_dir()) / MODEL_VERSION / 'layout-docyolo'
            target = directory / 'doclayout_yolo_docstructbench_imgsz1024.pt'
            if is_valid_file(target):
                return str(target)
            if target.is_file():
                target.unlink()
            return safe_download(
                '版面分析模型',
                'breezedeus/pix2text-layout-docyolo',
                directory,
                [target.name],
                lambda: str(target) if is_valid_file(target) else None,
            )

        def prepare_text_det():
            model_name = 'multi_PP-OCRv6_det_small'
            directory = Path(cnstd_data_dir()) / CNSTD_MODEL_VERSION / PP_SPACE / model_name
            target = directory / 'PP-OCRv6_det_small.onnx'
            repo_id = (
                (CNSTD_MODELS.get_value(model_name, 'onnx', 'repo') if hasattr(CNSTD_MODELS, 'get_value') else None)
                or 'breezedeus/cnstd-ppocr-multi_PP-OCRv6_det_small'
            )
            if is_valid_file(target):
                return str(target)
            if target.is_file():
                target.unlink()
            return safe_download(
                '文字检测模型',
                repo_id,
                directory,
                [target.name],
                lambda: str(target) if is_valid_file(target) else None,
            )

        def prepare_mfd():
            info = AVAILABLE_MODELS.get_info('mfd-1.5', 'onnx')
            directory = Path(data_dir()) / MODEL_VERSION / info['local_model_id']
            def candidates():
                return [Path(p) for p in find_files(directory, '.onnx') if is_valid_file(Path(p))]
            files = candidates()
            if files:
                return str(files[0])
            for path in find_files(directory, '.onnx'):
                path = Path(path)
                if path.is_file() and not is_valid_file(path):
                    path.unlink()
            return safe_download(
                '公式检测模型',
                info['hf_model_id'],
                directory,
                ['*mfd*.onnx'],
                lambda: str(ready[0]) if (ready := candidates()) else None,
            )

        def prepare_mfr():
            info = AVAILABLE_MODELS.get_info('mfr-1.5', 'onnx')
            directory = Path(data_dir()) / MODEL_VERSION / info['local_model_id']
            json_files = (
                'config.json',
                'preprocessor_config.json',
                'generation_config.json',
                'tokenizer.json',
                'tokenizer_config.json',
                'special_tokens_map.json',
            )
            onnx_files = ('encoder_model.onnx', 'decoder_model.onnx')
            required_files = json_files + onnx_files
            def missing():
                return [
                    name for name in required_files
                    if not is_valid_file(directory / name, check_json=(name in json_files))
                ]
            needed = missing()
            if not needed:
                return str(directory)
            for name in needed:
                path = directory / name
                if path.is_file():
                    path.unlink()
            return safe_download(
                '公式识别模型',
                info['hf_model_id'],
                directory,
                needed,
                lambda: str(directory) if not missing() else None,
            )

        with model_prepare_lock():
            layout_fp = prepare_layout()
            det_fp = prepare_text_det()
            mfd_path = prepare_mfd()
            mfr_dir = prepare_mfr()

        config={'total_configs':{'layout':{'model_fp':layout_fp},'text_formula':{'languages':['en','ch_sim'],'mfd':{'model_path':mfd_path},'formula':{'model_dir':mfr_dir},'text':{'det_model_fp':det_fp}}},'enable_formula':True,'enable_table':False,'device':'cpu'}
        start_server(config, 'output-md-root', host=sys.argv[1], port=int(sys.argv[2]), reload=False)
        """;

    // 1x1 透明 PNG，只用来验证识别链路真实可用（200 响应），不做文字断言。
    private static readonly byte[] HealthProbePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public bool IsReady { get; private set; }
    public string? ErrorMessage { get; private set; }
    public event Action<Pix2TextProgress>? ProgressChanged;
    public event Action? StateChanged;

    public Pix2TextService(GlobalSettings settings, ILogService logService)
        : this(settings, logService, info => new Process { StartInfo = info }, TimeSpan.FromMinutes(5))
    {
    }

    internal Pix2TextService(GlobalSettings settings, ILogService logService,
        Func<ProcessStartInfo, Process> processFactory, TimeSpan startupTimeout, string? installRoot = null, string? localToolsRoot = null,
        string? runtimeRoot = null)
    {
        _settings = settings;
        _logService = logService;
        _processFactory = processFactory;
        _startupTimeout = startupTimeout;
        _installRoot = installRoot ?? AppContext.BaseDirectory;
        _localToolsRoot = localToolsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Siua", "Tools");
        _runtimeRoot = runtimeRoot ?? _localToolsRoot;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
        _settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    public Task<bool> InstallAsync(CancellationToken cancellationToken = default) =>
        InstallCoreAsync(targetVersion: null, forceReinstall: false, Pix2TextInstallComponent.All, cancellationToken);

    public Task<bool> InstallVersionAsync(string? version, bool forceReinstall = false, CancellationToken cancellationToken = default) =>
        InstallCoreAsync(version, forceReinstall, Pix2TextInstallComponent.All, cancellationToken);

    public Task<bool> InstallUvAsync(bool forceReinstall = false, CancellationToken cancellationToken = default) =>
        InstallCoreAsync(targetVersion: null, forceReinstall, Pix2TextInstallComponent.Uv, cancellationToken);

    public Task<bool> InstallPythonAsync(bool forceReinstall = false, CancellationToken cancellationToken = default) =>
        InstallCoreAsync(targetVersion: null, forceReinstall, Pix2TextInstallComponent.Python, cancellationToken);

    public Task<bool> InstallDependenciesAsync(string? version = null, bool forceReinstall = false, CancellationToken cancellationToken = default) =>
        InstallCoreAsync(version, forceReinstall, Pix2TextInstallComponent.Dependencies, cancellationToken);

    private async Task<bool> InstallCoreAsync(
        string? targetVersion,
        bool forceReinstall,
        Pix2TextInstallComponent component,
        CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var operation = BeginOperation(cancellationToken);
        string? normalizedVersion = string.IsNullOrWhiteSpace(targetVersion)
            ? null
            : targetVersion.Trim().TrimStart('v', 'V');
        try
        {
            cancellationToken = operation.Token;
            string runtimePython = Path.Combine(RuntimeScriptsDirectory, "python.exe");

            if (component == Pix2TextInstallComponent.Uv)
            {
                ReportProgress("正在检测 uv 包管理工具…", 10, false);
                if (!forceReinstall && ResolveUvExecutable().IsInstalled)
                {
                    ErrorMessage = null;
                    LogInstallation("已安装 uv 包管理工具");
                    ReportProgress("uv 包管理工具已就绪", 100, false);
                    NotifyStateChanged();
                    return true;
                }
            }
            else if (component == Pix2TextInstallComponent.Python)
            {
                ReportProgress("正在检测 uv 与 Python 3.11 环境…", 10, false);
                if (!ResolveUvExecutable().IsInstalled)
                {
                    var result = InstallationFailed("请先安装 uv 包管理工具，再下载 Python 3.11 运行环境。");
                    NotifyStateChanged();
                    return result;
                }

                if (!forceReinstall && File.Exists(runtimePython))
                {
                    ErrorMessage = null;
                    LogInstallation("已安装 Python 3.11 运行环境");
                    ReportProgress("Python 3.11 运行环境已就绪", 100, false);
                    NotifyStateChanged();
                    return true;
                }
            }
            else if (component == Pix2TextInstallComponent.Dependencies)
            {
                ReportProgress("正在检测前置依赖与 Pix2Text 环境…", 10, false);
                if (!ResolveUvExecutable().IsInstalled)
                {
                    var result = InstallationFailed("请先安装 uv 包管理工具和 Python 3.11，再下载核心识别依赖。");
                    NotifyStateChanged();
                    return result;
                }

                var existingForPython = ResolveExecutablePath();
                bool hasPython = File.Exists(runtimePython) ||
                    (existingForPython is not null && File.Exists(Path.Combine(Path.GetDirectoryName(existingForPython)!, "python.exe")));
                if (!hasPython)
                {
                    var result = InstallationFailed("请先安装 Python 3.11 运行环境，再下载核心识别依赖。");
                    NotifyStateChanged();
                    return result;
                }

                LogInstallation("正在检测 Pix2Text 核心识别依赖...");
                if (!forceReinstall)
                {
                    var existingExecutable = ResolveExecutablePath();
                    if (existingExecutable is not null &&
                        (normalizedVersion is null || string.Equals(ReadInstalledPix2TextVersion(existingExecutable), normalizedVersion, StringComparison.OrdinalIgnoreCase)) &&
                        await HasServeDependenciesAsync(existingExecutable, cancellationToken).ConfigureAwait(false))
                    {
                        await SaveExecutablePathAsync(existingExecutable).ConfigureAwait(false);
                        ErrorMessage = null;
                        LogInstallation("已安装Pix2Text");
                        ReportProgress("Pix2Text 已安装且依赖验证通过", 100, false);
                        NotifyStateChanged();
                        return true;
                    }
                }
            }
            else
            {
                ReportProgress("正在检测 Pix2Text 运行环境…", 10, false);
                LogInstallation("正在检测 Pix2Text 是否已安装...");
                if (!forceReinstall)
                {
                    var existingExecutable = ResolveExecutablePath();
                    if (existingExecutable is not null &&
                        (normalizedVersion is null || string.Equals(ReadInstalledPix2TextVersion(existingExecutable), normalizedVersion, StringComparison.OrdinalIgnoreCase)) &&
                        await HasServeDependenciesAsync(existingExecutable, cancellationToken).ConfigureAwait(false))
                    {
                        await SaveExecutablePathAsync(existingExecutable).ConfigureAwait(false);
                        ErrorMessage = null;
                        LogInstallation("已安装Pix2Text");
                        ReportProgress("Pix2Text 已安装且依赖验证通过", 100, false);
                        NotifyStateChanged();
                        return true;
                    }
                }
            }

            // 安装与启动共用锁，升级或修改运行环境前停止本软件拥有的服务进程。
            if (component != Pix2TextInstallComponent.Uv)
                StopManagedProcess();
            var installRoot = GetInstallRoot();
            Directory.CreateDirectory(installRoot);
            var scriptPath = Path.Combine(Path.GetTempPath(), $"Siua-Pix2Text-{Guid.NewGuid():N}.ps1");
            try
            {
                ReportProgress("准备安装脚本与镜像源…", 20, false);
                await using (var source = typeof(Pix2TextService).Assembly.GetManifestResourceStream("Siua.InstallPix2Text.ps1")
                    ?? throw new FileNotFoundException("内置 Pix2Text 安装脚本缺失。"))
                await using (var target = File.Create(scriptPath))
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);

                LogInstallation(component switch
                {
                    Pix2TextInstallComponent.Uv => "正在准备安装 uv 包管理工具...",
                    Pix2TextInstallComponent.Python => "正在通过 uv 下载并配置 Python 3.11 独立环境...",
                    Pix2TextInstallComponent.Dependencies => "正在通过 uv 安装 Pix2Text 与核心识别依赖...",
                    _ => "自动准备 uv、Python 3.11 和 Pix2Text；优先使用国内镜像..."
                });
                var info = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "WindowsPowerShell", "v1.0", "powershell.exe"),
                    WorkingDirectory = installRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    scriptPath, "-InstallDirectory", installRoot, "-RuntimeDirectory", RuntimeDirectory, "-NoPause" })
                    info.ArgumentList.Add(argument);
                if (component != Pix2TextInstallComponent.All)
                {
                    info.ArgumentList.Add("-Component");
                    info.ArgumentList.Add(component.ToString());
                }
                if (normalizedVersion is not null)
                {
                    info.ArgumentList.Add("-Pix2TextVersion");
                    info.ArgumentList.Add(normalizedVersion);
                }
                if (forceReinstall)
                    info.ArgumentList.Add("-ForceReinstall");
                if (!_settings.UseChinaMirrorAcceleration)
                {
                    if (!string.IsNullOrWhiteSpace(_settings.PyPiMirrorUrl))
                    {
                        info.ArgumentList.Add("-PyPiIndexUrl");
                        info.ArgumentList.Add(_settings.PyPiMirrorUrl.Trim());
                    }
                    if (!string.IsNullOrWhiteSpace(_settings.GitHubMirrorUrl))
                    {
                        info.ArgumentList.Add("-GitHubMirrorUrl");
                        info.ArgumentList.Add(_settings.GitHubMirrorUrl.Trim());
                    }
                }
                if (_settings.IgnoreSystemPath)
                    info.ArgumentList.Add("-IgnoreSystemPath");

                using var process = _processFactory(info);
                process.Start();
                var output = RelayInstallerOutputAsync(process.StandardOutput);
                var error = RelayInstallerOutputAsync(process.StandardError);
                try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
                catch
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    throw;
                }
                finally { await Task.WhenAll(output, error).ConfigureAwait(false); }
                if (process.ExitCode != 0)
                    return InstallationFailed($"安装脚本退出码 {process.ExitCode}；详细输出见 Log 文件夹的 Pix2Text-install 日志。");

                if (component == Pix2TextInstallComponent.Uv)
                {
                    if (!ResolveUvExecutable().IsInstalled)
                        return InstallationFailed("uv 安装后验证失败，请检查日志");
                    ErrorMessage = null;
                    LogInstallation("uv 安装完成");
                    ReportProgress("uv 安装完成", 100, false);
                    NotifyStateChanged();
                    return true;
                }

                if (component == Pix2TextInstallComponent.Python)
                {
                    if (!File.Exists(runtimePython))
                        return InstallationFailed("Python 3.11 环境验证失败，请检查日志");
                    ErrorMessage = null;
                    LogInstallation("Python 3.11 环境安装完成");
                    ReportProgress("Python 3.11 安装完成", 100, false);
                    NotifyStateChanged();
                    return true;
                }

                ReportProgress("正在验证 Pix2Text 服务依赖…", 92, false);
                var executable = Path.Combine(RuntimeScriptsDirectory, "p2t.exe");
                if (!File.Exists(executable) || !await HasServeDependenciesAsync(executable, cancellationToken).ConfigureAwait(false))
                    return InstallationFailed("安装后服务依赖验证失败，请检查日志");
                await SaveExecutablePathAsync(executable).ConfigureAwait(false);
                ErrorMessage = null;
                LogInstallation("安装完成，可以直接启动 Pix2Text，无需重启电脑");
                ReportProgress("Pix2Text 安装完成", 100, false);
                NotifyStateChanged();
                return true;
            }
            finally { if (File.Exists(scriptPath)) File.Delete(scriptPath); }
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = "Pix2Text 安装已取消";
            LogInstallation("安装已取消");
            NotifyStateChanged();
            return false;
        }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LogInstallation($"安装失败：{exception}", LogLevel.Error);
            NotifyStateChanged();
            return false;
        }
        finally
        {
            EndOperation(operation);
            _startLock.Release();
        }
    }

    public async Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var operation = BeginOperation(cancellationToken);
        Pix2TextProcessService? session = null;
        try
        {
            cancellationToken = operation.Token;
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetEndpoint(out var listenAddress, out var serviceUri, out var endpointError))
            {
                ErrorMessage = endpointError;
                LogError(endpointError);
                return false;
            }

            // 每次核实接口，不让上一次的 IsReady 掩盖已退出的进程或失效端口。
            if (await IsServiceReadyAsync(serviceUri, cancellationToken).ConfigureAwait(false))
            {
                // 服务进程仍在且此前已就绪时，定期做一次真实识别探测，避免仅凭接口存活误判。
                if (_process is { WasReady: true } &&
                    DateTime.UtcNow - _lastHealthProbeUtc > TimeSpan.FromMinutes(5) &&
                    !await IsRecognitionHealthyAsync(serviceUri, cancellationToken).ConfigureAwait(false))
                {
                    LogError("Pix2Text 接口可达但识别探测失败，正在重启服务进程...");
                    StopManagedProcess();
                    _lastHealthProbeUtc = default;
                }
                else
                {
                    _process?.MarkReady();
                    IsReady = true;
                    ErrorMessage = null;
                    NotifyStateChanged();
                    return true;
                }
            }
            IsReady = false;
            NotifyStateChanged();
            ReportProgress("正在启动 Pix2Text 服务并加载模型…", null, true);
            session = _process;
            if (session is { HasExited: true })
            {
                StopManagedProcess();
                session = null;
            }
            if (session is null)
            {
                // 未确认是 Pix2Text 的监听者不强行关闭，也不再启动一个竞争同一端口的进程。
                if (IsPortInUse(_settings.Pix2TextPort))
                {
                    ErrorMessage = $"端口 {_settings.Pix2TextPort} 已被占用，且未检测到可用 Pix2Text 服务";
                    LogError(ErrorMessage);
                    return false;
                }
                var executable = ResolveExecutablePath();
                if (executable is null)
                {
                    ErrorMessage = "未找到 Pix2Text Runtime，请先点击“安装 Pix2Text”。";
                    LogError(ErrorMessage);
                    return false;
                }
                var pythonExecutable = Path.Combine(Path.GetDirectoryName(executable)!, "python.exe");
                if (!File.Exists(pythonExecutable))
                {
                    ErrorMessage = "Pix2Text Runtime 中没有找到 python.exe，请重新安装。";
                    LogError(ErrorMessage);
                    return false;
                }
                var info = CreatePythonStartInfo(
                    pythonExecutable,
                    _settings.IgnoreSystemPath,
                    ResolveHuggingFaceEndpoint(),
                    ResolveProxyUrl());
                AddProcessArguments(info, listenAddress, _settings.Pix2TextPort);
                session = new Pix2TextProcessService(_processFactory(info), pythonExecutable);
                _process = session;
                var owned = session;
                session.Start(() =>
                {
                    if (!ReferenceEquals(_process, owned)) return;
                    IsReady = false;
                    if (owned.WasReady)
                    {
                        ErrorMessage = $"Pix2Text 服务进程已退出，退出码 {owned.ExitCode}";
                        LogError(ErrorMessage);
                    }
                    NotifyStateChanged();
                });
                cancellationToken.ThrowIfCancellationRequested();
                LogInfo($"正在启动 Pix2Text（{serviceUri.Authority}），将检查并补下载缺失的识别模型，首次加载可能需要较长时间...");
            }
            else
            {
                LogInfo("Pix2Text 进程仍在运行，继续等待服务就绪，不重复启动...");
            }

            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < _startupTimeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (session.HasExited)
                {
                    ErrorMessage = $"Pix2Text 启动失败，进程退出码 {session.ExitCode}";
                    LogError($"{ErrorMessage}：{Environment.NewLine}{await session.GetStartupDetailsAsync().ConfigureAwait(false)}");
                    StopManagedProcess();
                    return false;
                }
                if (await IsServiceReadyAsync(serviceUri, cancellationToken).ConfigureAwait(false) && !session.HasExited)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    session.MarkReady();
                    IsReady = true;
                    if (session.HasExited) { IsReady = false; continue; }
                    ErrorMessage = null;
                    LogInfo("Pix2Text 已就绪，支持普通文字和数学公式识别");
                    NotifyStateChanged();
                    return true;
                }
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }

            if (session.HasExited)
            {
                ErrorMessage = $"Pix2Text 启动失败，进程退出码 {session.ExitCode}";
                LogError($"{ErrorMessage}：{Environment.NewLine}{await session.GetStartupDetailsAsync().ConfigureAwait(false)}");
                StopManagedProcess();
                return false;
            }
            // 保留仍在加载的进程，下次启动继续等待同一进程。
            ErrorMessage = "Pix2Text 模型加载超时，进程仍保留；可再次点击启动继续等待";
            LogError($"{ErrorMessage}：{Environment.NewLine}{await session.GetStartupDetailsAsync().ConfigureAwait(false)}");
            return false;
        }
        catch (OperationCanceledException)
        {
            StopManagedProcess();
            IsReady = false;
            NotifyStateChanged();
            throw;
        }
        catch (Exception exception)
        {
            IsReady = false;
            var details = session is null ? "" : await session.GetStartupDetailsAsync().ConfigureAwait(false);
            ErrorMessage = exception.Message;
            LogError($"Pix2Text 启动失败：{exception}{Environment.NewLine}{details}");
            StopManagedProcess();
            NotifyStateChanged();
            return false;
        }
        finally
        {
            EndOperation(operation);
            _startLock.Release();
        }
    }

    internal static ProcessStartInfo CreatePythonStartInfo(string executable) =>
        CreatePythonStartInfo(executable, ignoreSystemPath: false, hfEndpoint: null, proxyUrl: null);

    internal static ProcessStartInfo CreatePythonStartInfo(
        string executable,
        bool ignoreSystemPath,
        string? hfEndpoint,
        string? proxyUrl)
    {
        var directory = Path.GetDirectoryName(executable)!;
        var info = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // 显式使用虚拟环境及其 DLL 搜索路径，按设置决定是否合并系统 PATH。
        string venvScriptsAndRoot = directory + Path.PathSeparator + Path.GetDirectoryName(directory);
        info.Environment["PATH"] = ignoreSystemPath
            ? venvScriptsAndRoot
            : venvScriptsAndRoot + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        info.Environment.Remove("PYTHONHOME");
        info.Environment.Remove("PYTHONPATH");
        info.Environment["PYTHONNOUSERSITE"] = "1";
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONUNBUFFERED"] = "1";
        if (!string.IsNullOrWhiteSpace(hfEndpoint))
            info.Environment["HF_ENDPOINT"] = hfEndpoint.Trim();
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            info.Environment["HTTP_PROXY"] = proxyUrl;
            info.Environment["HTTPS_PROXY"] = proxyUrl;
        }
        return info;
    }

    private string? ResolveHuggingFaceEndpoint() =>
        _settings.UseChinaMirrorAcceleration
            ? "https://hf-mirror.com"
            : string.IsNullOrWhiteSpace(_settings.HuggingFaceMirrorUrl) ? null : _settings.HuggingFaceMirrorUrl.Trim();

    private string? ResolveProxyUrl()
    {
        if (_settings.UseChinaMirrorAcceleration || string.IsNullOrWhiteSpace(_settings.ProxyUrl))
            return null;

        string rawHost = _settings.ProxyUrl.Trim();
        if (!Uri.TryCreate(rawHost, UriKind.Absolute, out Uri? uri))
        {
            string portPart = string.IsNullOrWhiteSpace(_settings.ProxyPort) ? "" : $":{_settings.ProxyPort.Trim()}";
            rawHost = $"http://{rawHost}{portPart}";
            if (!Uri.TryCreate(rawHost, UriKind.Absolute, out uri))
                return null;
        }

        var builder = new UriBuilder(uri);
        if (builder.Port <= 0 && int.TryParse(_settings.ProxyPort?.Trim(), out int port) && port is > 0 and <= 65535)
            builder.Port = port;
        if (!string.IsNullOrWhiteSpace(_settings.ProxyUsername))
        {
            builder.UserName = _settings.ProxyUsername.Trim();
            builder.Password = _settings.ProxyPassword ?? string.Empty;
        }
        return builder.Uri.ToString();
    }

    private CancellationTokenSource BeginOperation(CancellationToken token)
    {
        lock (_operationSync)
        {
            var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (_disposed) operation.Cancel();
            _activeOperation = operation;
            return operation;
        }
    }

    private void EndOperation(CancellationTokenSource operation)
    {
        lock (_operationSync)
        {
            if (ReferenceEquals(_activeOperation, operation)) _activeOperation = null;
        }
    }

    private void CancelOperation()
    {
        lock (_operationSync) { _activeOperation?.Cancel(); }
    }

    public async Task<string?> RecognizeAsync(
        byte[] imageBytes,
        CancellationToken cancellationToken = default)
    {
        await _recognitionLock.WaitAsync(cancellationToken);
        try { return await RecognizeCoreAsync(imageBytes, cancellationToken); }
        finally { _recognitionLock.Release(); }
    }

    private async Task<string?> RecognizeCoreAsync(byte[] imageBytes, CancellationToken cancellationToken)
    {
        if (imageBytes is not { Length: > 0 })
        {
            ErrorMessage = "截图数据为空";
            LogError($"Pix2Text 识别失败：{ErrorMessage}");
            return null;
        }

        if (!await EnsureReadyAsync(cancellationToken))
            return null;

        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("text_formula"), "file_type");
            form.Add(new StringContent("768"), "resized_shape");
            form.Add(new StringContent(" $,$ "), "embed_sep");
            form.Add(new StringContent("$$\n,\n$$"), "isolated_sep");

            using var image = new ByteArrayContent(imageBytes);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(image, "image", "question.png");

            if (!TryGetEndpoint(out _, out var serviceUri, out var endpointError))
                throw new InvalidOperationException(endpointError);

            using var response = await _httpClient.PostAsync(
                new Uri(serviceUri, "pix2text"), form, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // 错误响应也可能回显题目或识别结果，不将响应正文写入日志。
                ErrorMessage = $"HTTP {(int)response.StatusCode}";
                LogError($"Pix2Text 识别失败：{ErrorMessage}");
                
                // 识别能力失效时仅看 GET / 无法发现，停掉进程让下次自动拉起干净实例。
                IsReady = false;
                StopManagedProcess();
                StopForeignPix2TextService();
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return ExtractText(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException)
        {
            ErrorMessage = "识别服务返回的数据格式无效";
            LogError($"Pix2Text 识别失败：{ErrorMessage}");
            return null;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            IsReady = false;
            LogError($"Pix2Text 识别失败：{ex}");
            return null;
        }
    }

    public bool Stop() => StopAsync().GetAwaiter().GetResult();

    public async Task<bool> StopAsync(CancellationToken cancellationToken = default)
    {
        CancelOperation();
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stopped = StopManagedProcess();
            IsReady = false;
            ErrorMessage = null;
            if (TryGetEndpoint(out _, out var serviceUri, out _) &&
                await IsServiceReadyAsync(serviceUri, cancellationToken).ConfigureAwait(false))
            {
                ErrorMessage = "该端口的 Pix2Text 服务不属于当前软件进程，请在启动它的程序中停止";
                LogError(ErrorMessage);
                NotifyStateChanged();
                return false;
            }
            LogInfo(stopped ? "Pix2Text 服务已停止" : "当前软件没有运行中的 Pix2Text 服务进程");
            NotifyStateChanged();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            LogError($"Pix2Text 停止失败：{exception}");
            return false;
        }
        finally { _startLock.Release(); }
    }

    // 只需判断端口是否有监听者，无需手动读取 TCP 表或解析进程 ID。
    private static bool IsPortInUse(int port) => OperatingSystem.IsWindows() &&
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);

    private string? ResolveExecutablePath()
    {
        var configured = _settings.Pix2TextExecutablePath;
        var desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var candidates = new[]
        {
            Path.IsPathRooted(configured) ? configured : Path.Combine(AppContext.BaseDirectory, configured),
            Path.Combine(Directory.GetCurrentDirectory(), configured),
            Path.Combine(RuntimeScriptsDirectory, "p2t.exe"),
            Path.Combine(desktopDirectory, "Pix2TextRuntime", "Scripts", "p2t.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "pix2text", ".venv", "Scripts", "p2t.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private string GetInstallRoot() => _installRoot;

    /// <summary>运行环境根目录：始终位于用户可写目录，避免 Program Files 权限导致安装失败。</summary>
    private string RuntimeRoot => _runtimeRoot;
    private string RuntimeDirectory => Path.Combine(RuntimeRoot, "Pix2TextRuntime");
    private string RuntimeScriptsDirectory => Path.Combine(RuntimeDirectory, "Scripts");

    private async Task SaveExecutablePathAsync(string executablePath)
    {
        _settings.Pix2TextExecutablePath = Path.GetFullPath(executablePath);
        await _settings.SaveToJson();
    }

    private bool InstallationFailed(string message)
    {
        ErrorMessage = message;
        LogInstallation(message, LogLevel.Error);
        return false;
    }

    private async Task<bool> HasServeDependenciesAsync(string pix2TextExecutable, CancellationToken cancellationToken)
    {
        var python = Path.Combine(Path.GetDirectoryName(pix2TextExecutable)!, "python.exe");
        if (!File.Exists(python)) return false;
        var info = CreatePythonStartInfo(python);
        info.ArgumentList.Add("-I");
        info.ArgumentList.Add("-X");
        info.ArgumentList.Add("utf8");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("import fastapi, uvicorn, multipart, pix2text.serve");
        using var session = new Pix2TextProcessService(_processFactory(info), python);
        try
        {
            session.Start(() => { });
            var timer = Stopwatch.StartNew();
            while (!session.HasExited && timer.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (session.HasExited && session.ExitCode == 0) return true;
            LogInstallation($"服务依赖检查失败（退出码 {session.ExitCode?.ToString() ?? "未退出"}）：{Environment.NewLine}" +
                await session.GetStartupDetailsAsync().ConfigureAwait(false), LogLevel.Error);
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            LogInstallation($"服务依赖检查失败：{exception}", LogLevel.Error);
            return false;
        }
    }

    private async Task RelayInstallerOutputAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string cleaned = Regex.Replace(line.Trim(), @"^(?:\[[^\]]+\]\s*)?\[Pix2Text安装\]\s*", "");
            LogInstallation(cleaned);
            UpdateProgressFromInstallerLine(cleaned);
        }
    }

    private void UpdateProgressFromInstallerLine(string line)
    {
        if (line.Contains("安装 uv", StringComparison.OrdinalIgnoreCase))
            ReportProgress("正在准备 uv 包管理器…", 32, false);
        else if (line.Contains("下载 Python", StringComparison.OrdinalIgnoreCase))
            ReportProgress("正在下载并配置 Python 3.11…", 45, false);
        else if (line.Contains("venv", StringComparison.OrdinalIgnoreCase))
            ReportProgress("正在创建独立虚拟环境…", 58, false);
        else if (line.Contains("安装 Pix2Text", StringComparison.OrdinalIgnoreCase))
            ReportProgress("正在下载安装 Pix2Text 与推理依赖…", 72, false);
        else if (line.Contains("检查依赖一致性", StringComparison.OrdinalIgnoreCase) || line.Contains("服务依赖", StringComparison.OrdinalIgnoreCase))
            ReportProgress("正在校验依赖兼容性…", 88, false);
        else if (line.Contains("安装完成", StringComparison.OrdinalIgnoreCase))
            ReportProgress("即将完成安装…", 96, false);
    }

    public async Task<Pix2TextEnvironmentSnapshot> InspectEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        string runtimeDirectory = RuntimeDirectory;
        string? executable = ResolveExecutablePath();
        string? venvRoot = executable is not null
            ? Path.GetDirectoryName(Path.GetDirectoryName(executable))
            : (Directory.Exists(runtimeDirectory) ? runtimeDirectory : null);

        string? pythonPath = executable is not null
            ? Path.Combine(Path.GetDirectoryName(executable)!, "python.exe")
            : Path.Combine(runtimeDirectory, "Scripts", "python.exe");
        bool isPythonInstalled = File.Exists(pythonPath);
        if (!isPythonInstalled)
            pythonPath = null;

        string? pythonVersion = isPythonInstalled ? ReadPythonVersionFromVenv(venvRoot ?? runtimeDirectory) : null;
        string? installedVersion = ReadInstalledPix2TextVersion(executable, venvRoot);
        bool isServiceInstalled = executable is not null && File.Exists(executable) && isPythonInstalled;
        bool areDependenciesReady = isServiceInstalled && HasSitePackageMarker(venvRoot, "fastapi");

        (bool isUvInstalled, bool isLocalUvManaged, string? uvPath) = ResolveUvExecutable();

        bool isServiceRunning = IsReady;
        if (!isServiceRunning &&
            TryGetEndpoint(out _, out var serviceUri, out _) &&
            IsPortInUse(_settings.Pix2TextPort))
        {
            isServiceRunning = await IsServiceReadyAsync(serviceUri, cancellationToken).ConfigureAwait(false);
        }

        return new Pix2TextEnvironmentSnapshot(
            isServiceRunning,
            isServiceInstalled,
            isUvInstalled,
            isLocalUvManaged,
            uvPath,
            isPythonInstalled,
            pythonPath,
            pythonVersion,
            areDependenciesReady,
            installedVersion,
            venvRoot ?? runtimeDirectory,
            $"{_settings.Pix2TextHost}:{_settings.Pix2TextPort}");
    }

    public async Task<bool> UninstallRuntimeAsync(CancellationToken cancellationToken = default)
    {
        CancelOperation();
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StopManagedProcess();
            IsReady = false;
            string runtimeDirectory = RuntimeDirectory;
            if (Directory.Exists(runtimeDirectory))
                Directory.Delete(runtimeDirectory, recursive: true);

            if (!string.IsNullOrWhiteSpace(_settings.Pix2TextExecutablePath))
            {
                string fullConfigured = Path.GetFullPath(_settings.Pix2TextExecutablePath);
                string fullRuntime = Path.GetFullPath(runtimeDirectory);
                if (fullConfigured.StartsWith(fullRuntime, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.Pix2TextExecutablePath = string.Empty;
                    await _settings.SaveToJson().ConfigureAwait(false);
                }
            }

            ErrorMessage = null;
            LogInfo("已删除 Pix2TextRuntime 运行环境");
            NotifyStateChanged();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LogError($"卸载 Pix2TextRuntime 失败：{exception}");
            NotifyStateChanged();
            return false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task<bool> RemoveLocalUvAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string localUvDirectory = Path.Combine(_localToolsRoot, "uv");
            if (Directory.Exists(localUvDirectory))
                Directory.Delete(localUvDirectory, recursive: true);

            ErrorMessage = null;
            LogInfo("已删除本地内置 uv 工具");
            NotifyStateChanged();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LogError($"删除本地 uv 失败：{exception}");
            NotifyStateChanged();
            return false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public string InstallRootDirectory => GetInstallRoot();

    public async Task<bool> ClearUvCacheAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string cacheDir = Path.Combine(RuntimeRoot, ".uv-cache");
            if (Directory.Exists(cacheDir))
                Directory.Delete(cacheDir, recursive: true);

            ErrorMessage = null;
            LogInfo("已清理 Pix2Text / uv 下载缓存");
            NotifyStateChanged();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            LogError($"清理 uv 缓存失败：{exception}");
            NotifyStateChanged();
            return false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task<string> ScanAndRebuildEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string runtimeExecutable = Path.Combine(RuntimeScriptsDirectory, "p2t.exe");
            string? resolved = File.Exists(runtimeExecutable) ? runtimeExecutable : ResolveExecutablePath();
            if (resolved is not null && File.Exists(resolved))
            {
                await SaveExecutablePathAsync(resolved).ConfigureAwait(false);
                ErrorMessage = null;
                LogInfo($"环境清单已重建：{resolved}");
                NotifyStateChanged();
                return $"已定位 Pix2Text 环境：{resolved}";
            }

            if (!string.IsNullOrWhiteSpace(_settings.Pix2TextExecutablePath))
            {
                _settings.Pix2TextExecutablePath = string.Empty;
                await _settings.SaveToJson().ConfigureAwait(false);
            }

            ErrorMessage = null;
            LogInfo("未检测到可用的 Pix2TextRuntime，已清理无效路径记录");
            NotifyStateChanged();
            return "未检测到 Pix2TextRuntime，已清理无效清单记录";
        }
        finally
        {
            _startLock.Release();
        }
    }

    private (bool IsInstalled, bool IsLocalManaged, string? Path) ResolveUvExecutable()
    {
        string localUv = Path.Combine(_localToolsRoot, "uv", "uv.exe");
        if (File.Exists(localUv))
            return (true, true, localUv);

        string? pathEnv = _settings.IgnoreSystemPath ? null : Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry.Trim('"'), "uv.exe");
                    if (File.Exists(candidate))
                        return (true, false, candidate);
                }
                catch
                {
                    // 忽略非法 PATH 片段。
                }
            }
        }

        return (false, false, null);
    }

    private static string? ReadPythonVersionFromVenv(string? venvRoot)
    {
        if (string.IsNullOrWhiteSpace(venvRoot))
            return null;

        string cfgPath = Path.Combine(venvRoot, "pyvenv.cfg");
        if (!File.Exists(cfgPath))
            return File.Exists(Path.Combine(venvRoot, "Scripts", "python.exe")) ? "3.11" : null;

        try
        {
            foreach (string line in File.ReadLines(cfgPath))
            {
                if (line.StartsWith("version", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                {
                    string value = line.Split('=', 2)[1].Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                        return value;
                }
            }
        }
        catch
        {
            // 忽略读取错误，回退默认值。
        }

        return File.Exists(Path.Combine(venvRoot, "Scripts", "python.exe")) ? "3.11" : null;
    }

    private static string? ReadInstalledPix2TextVersion(string? executable, string? venvRoot = null)
    {
        venvRoot ??= executable is not null ? Path.GetDirectoryName(Path.GetDirectoryName(executable)) : null;
        if (string.IsNullOrWhiteSpace(venvRoot))
            return null;

        string sitePackages = Path.Combine(venvRoot, "Lib", "site-packages");
        if (Directory.Exists(sitePackages))
        {
            try
            {
                string? distInfo = Directory.EnumerateDirectories(sitePackages, "pix2text-*.dist-info")
                    .FirstOrDefault();
                if (distInfo is not null)
                {
                    string metadataPath = Path.Combine(distInfo, "METADATA");
                    if (File.Exists(metadataPath))
                    {
                        foreach (string line in File.ReadLines(metadataPath))
                        {
                            if (line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                            {
                                string ver = line["Version:".Length..].Trim();
                                if (!string.IsNullOrWhiteSpace(ver))
                                    return ver;
                            }
                        }
                    }

                    string folderName = Path.GetFileName(distInfo);
                    const string prefix = "pix2text-";
                    const string suffix = ".dist-info";
                    if (folderName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        folderName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        return folderName[prefix.Length..^suffix.Length];
                    }
                }
            }
            catch
            {
                // 忽略扫描错误。
            }
        }

        return executable is not null && File.Exists(executable) ? "已安装" : null;
    }

    private static bool HasSitePackageMarker(string? venvRoot, string packagePrefix)
    {
        if (string.IsNullOrWhiteSpace(venvRoot))
            return false;

        string sitePackages = Path.Combine(venvRoot, "Lib", "site-packages");
        if (!Directory.Exists(sitePackages))
            return false;

        try
        {
            return Directory.Exists(Path.Combine(sitePackages, packagePrefix)) ||
                   Directory.EnumerateDirectories(sitePackages, $"{packagePrefix}-*.dist-info").Any();
        }
        catch
        {
            return false;
        }
    }

    private void ReportProgress(string stage, double? percent, bool isIndeterminate) =>
        ProgressChanged?.Invoke(new Pix2TextProgress(stage, percent, isIndeterminate));

    private void NotifyStateChanged() =>
        StateChanged?.Invoke();

    private async Task<bool> IsServiceReadyAsync(Uri serviceUri, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            using var response = await _httpClient.GetAsync(
                new Uri(serviceUri, "openapi.json"), timeout.Token);
            if (!response.IsSuccessStatusCode)
                return false;

            var content = await response.Content.ReadAsStringAsync(timeout.Token);
            return content.Contains("/pix2text", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private async Task<bool> IsRecognitionHealthyAsync(Uri serviceUri, CancellationToken cancellationToken)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("text_formula"), "file_type");
            form.Add(new StringContent("768"), "resized_shape");
            form.Add(new StringContent(" $,$ "), "embed_sep");
            form.Add(new StringContent("$$\n,\n$$"), "isolated_sep");
            using var image = new ByteArrayContent(HealthProbePng);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(image, "image", "probe.png");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await _httpClient.PostAsync(
                new Uri(serviceUri, "pix2text"), form, timeout.Token);
            _lastHealthProbeUtc = DateTime.UtcNow;
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    private static string? ExtractText(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("results", out var results))
            return null;

        if (results.ValueKind == JsonValueKind.String)
            return NormalizeRecognitionText(results.GetString());

        if (results.ValueKind != JsonValueKind.Array)
            return null;

        return NormalizeRecognitionText(string.Join("\n", results.EnumerateArray()
            .Select(item => item.TryGetProperty("text", out var text) ? text.GetString() : null)
            .Where(text => !string.IsNullOrWhiteSpace(text))));
    }

    private static string? NormalizeRecognitionText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var normalized = Regex.Replace(
            text,
            @"\$\$(?<math>.*?)\$\$",
            match => NormalizeMath(match.Groups["math"].Value),
            RegexOptions.Singleline);
        normalized = Regex.Replace(
            normalized,
            @"(?<!\$)\$(?!\$)(?<math>.*?)(?<!\$)\$(?!\$)",
            match => NormalizeMath(match.Groups["math"].Value));
        normalized = Regex.Replace(
            normalized,
            @"(?<![A-Za-z0-9])(?<option>[a-hA-H])\s*[)）](?=\s|$)",
            match => match.Groups["option"].Value.ToUpperInvariant());
        return normalized.Replace("$", string.Empty).Trim();
    }

    private static string NormalizeMath(string math)
    {
        var normalized = Regex.Replace(math, @"\\!", string.Empty);
        normalized = Regex.Replace(normalized, @"(?<=\d)\s+(?=\d)", string.Empty);
        normalized = Regex.Replace(normalized, @"(?<=\d)\s+(?=[A-Za-z])", string.Empty);
        normalized = Regex.Replace(normalized, @"\s*([+\-=(),])\s*", "$1");
        return Regex.Replace(normalized, @"\s+", " ").Trim();
    }

    private bool TryGetEndpoint(
        out IPAddress listenAddress,
        out Uri serviceUri,
        out string errorMessage) =>
        Pix2TextEndpoint.TryCreate(
            _settings.Pix2TextHost,
            _settings.Pix2TextPort,
            out listenAddress,
            out serviceUri,
            out errorMessage);

    private static void AddProcessArguments(
        ProcessStartInfo startInfo,
        IPAddress listenAddress,
        int port)
    {
        string[] arguments =
        [
            "-I", "-X", "utf8", "-u", "-c", ServerBootstrap, listenAddress.ToString(), port.ToString()
        ];
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
    }

    private async void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is not (nameof(GlobalSettings.Pix2TextHost) or nameof(GlobalSettings.Pix2TextPort)))
            return;
        IsReady = false;
        CancelOperation();
        await _startLock.WaitAsync().ConfigureAwait(false);
        try { StopManagedProcess(); }
        catch (Exception exception) { LogError($"Pix2Text 配置变更后停止服务失败：{exception}"); }
        finally { _startLock.Release(); }
    }

    private bool StopManagedProcess()
    {
        var session = Interlocked.Exchange(ref _process, null);
        IsReady = false;
        if (session is null) return false;
        try
        {
            var stopped = session.Stop();
            session.Dispose();
            return stopped;
        }
        catch
        {
            // 停止失败时保留归属，下一次停止仍可处理；绝不去杀占用同一端口的其他进程。
            Interlocked.CompareExchange(ref _process, session, null);
            throw;
        }
    }


    // 复用外部遗留服务识别失败时，清理占用端口的 Siua Pix2Text 进程，避免一直复用坏实例。
    private void StopForeignPix2TextService()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var info = new ProcessStartInfo("netstat", "-ano")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var netstat = Process.Start(info);
            if (netstat is null) return;
            var output = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit();
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || parts[0] != "TCP" ||
                    parts[1] != $"127.0.0.1:{_settings.Pix2TextPort}")
                    continue;
                if (!int.TryParse(parts[^1], out var pid) || pid <= 0) continue;
                KillSiuaPythonProcess(pid);
            }
        }
        catch
        {
            // 清理失败时保留原错误，不阻断后续重启。
        }
    }

    private static void KillSiuaPythonProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Equals("python", StringComparison.OrdinalIgnoreCase)) return;
            var path = process.MainModule?.FileName ?? string.Empty;
            var install = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(install, StringComparison.OrdinalIgnoreCase)) return;
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程可能已退出或无权访问，忽略。
        }
    }

    private void LogInfo(string message) =>
        _logService.AddLog(LogLevel.Info, LogSource, message);

    private void LogError(string message) =>
        _logService.AddLog(LogLevel.Error, LogSource, message);

    private void LogInstallation(string message, LogLevel level = LogLevel.Info) =>
        _logService.AddLog(level, LogSource, $"[Pix2Text安装] {message}");

    public void Dispose()
    {
        lock (_operationSync)
        {
            if (_disposed) return;
            _disposed = true;
            _activeOperation?.Cancel();
        }
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        try { StopManagedProcess(); }
        catch (Exception exception) { LogError($"Pix2Text 关闭时清理进程失败：{exception}"); }
        _httpClient.Dispose();

        // 操作取消后仍需释放此锁，因此不在 Dispose 中提前销毁它。
    }
}
