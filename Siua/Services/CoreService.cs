using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Microsoft.Win32;
using Siua.Common;
using Siua.Interfaces;
using Siua.Core;
using Siua.Core.Xxt;
using Siua.Core.Zhs;

namespace Siua.Services;

/// <summary>协调浏览器生命周期与各学习平台任务。</summary>
public sealed class CoreService : ICoreService
{
    private static readonly string[] BrowserArguments =
    [
        "--disable-blink-features=AutomationControlled",
        "--disable-site-isolation-trials",
        "--no-default-browser-check"
    ];

    private readonly ILogService _logService;
    private readonly GlobalSettings _settings;
    private readonly Pix2TextService _ocrService;
    private readonly AiControlService _aiControlService;
    private readonly ILiveCaptionsService? _liveCaptionsService;
    private readonly ActiveBrowserRegistry _browserRegistry;
    private readonly string _taskLabel;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private CancellationTokenSource? _loginHeartbeatCts;
    private CancellationTokenSource? _sessionCts;
    private XxtRunner? _xxtRunner;
    private ZhsRunner? _zhsRunner;
    private string? _activePlatform;
    private string? _activeCourseUrl;
    private int _sessionEnded;
    private int _isDisposing;
    private bool _loginInProgress;
    private LoginAccount? _loginAccount;
    private long _loginEpoch;
    private long _loginVersion;
    public bool CompletedSuccessfully { get; private set; }
    // 登录恢复不能与刷课任务同时导航同一个页面。
    private readonly SemaphoreSlim _zhsPageGate = new(1, 1);
    private static readonly SemaphoreSlim ChromiumInstallGate = new(1, 1);

    public CoreService(
        ILogService logService,
        GlobalSettings settings,
        Pix2TextService pix2TextService,
        AiControlService aiControlService,
        ActiveBrowserRegistry? browserRegistry = null,
        string? taskLabel = null,
        ILiveCaptionsService? liveCaptionsService = null)
    {
        _logService = logService;
        _settings = settings;
        _ocrService = pix2TextService;
        _aiControlService = aiControlService;
        _liveCaptionsService = liveCaptionsService;
        _browserRegistry = browserRegistry ?? ActiveBrowserRegistry.Default;
        _taskLabel = taskLabel ?? string.Empty;
    }

    public async Task<bool> LoadPlaywright(string courseUrl)
    {
        DisposeBrowserResources();
        _sessionCts = new CancellationTokenSource();
        Interlocked.Exchange(ref _sessionEnded, 0);
        CompletedSuccessfully = false;
        _logService.Clear();
        var platform = _settings.CurrentPlatform;
        if (!LearningPlatformCatalog.IsSupported(platform))
        {
            _logService.AddLog(LogLevel.Error, "Platform", $"平台「{platform}」尚未适配，无法启动任务");
            DisposeBrowserResources();
            return false;
        }

        if (!LearningPlatformCatalog.TryValidateCourseUrl(
                platform, courseUrl, out var validatedCourseUrl, out var courseError))
        {
            _logService.AddLog(LogLevel.Error, "Platform", $"「{platform}」课程地址无效：{courseError}");
            DisposeBrowserResources();
            return false;
        }

        _activePlatform = platform;
        _activeCourseUrl = validatedCourseUrl;
        var autoLogin = _settings.Login.Enabled;
        var loginAccount = autoLogin ? _settings.GetSelectedLoginAccount() : null;
        if (autoLogin && loginAccount is null)
        {
            _logService.AddLog("自动登录尚未选择有效账号，请在开始页选择账号或关闭自动登录");
            DisposeBrowserResources();
            return false;
        }
        _logService.AddLog($"正在启动「{platform}」任务");

        var startupToken = GetSessionToken();
        SemaphoreSlim? loginGate = null;
        var loginGateEntered = false;
        try
        {
            _loginAccount = loginAccount is { RememberLogin: true } ? loginAccount : null;
            if (_loginAccount is not null)
            {
                _loginEpoch = _settings.RunLoginEpoch ?? _settings.LoginStates.Epoch(_loginAccount);
                loginGate = _settings.LoginStates.LoginGate(_loginAccount);
                _logService.AddLog("等待同账号登录会话...");
                await loginGate.WaitAsync(startupToken);
                loginGateEntered = true;
            }
            else if (loginAccount is { RememberLogin: false })
            {
                _logService.AddLog("当前账号未开启「记住登录状态」，本次不保存 Cookies；如需免重复登录请在「账号管理」中开启");
            }
            _playwright = await Playwright.CreateAsync();
            startupToken.ThrowIfCancellationRequested();
            var browserType = _playwright.Chromium;
            var browserOptions = CreateBrowserOptions();
            if (_settings.BrowserCannel == "系统默认" && browserOptions.ExecutablePath is null)
            {
                _logService.AddLog("未识别到可用的系统浏览器，改用 Playwright Chromium");
                await EnsureChromiumInstalledAsync(browserType.ExecutablePath, startupToken,
                    () => Microsoft.Playwright.Program.Main(["install", "chromium"]));
            }
            startupToken.ThrowIfCancellationRequested();
            _browser = await browserType.LaunchAsync(browserOptions);
            startupToken.ThrowIfCancellationRequested();
            string? storageState = null;
            if (_loginAccount is not null)
            {
                try { storageState = _settings.LoginStates.Read(_loginAccount, _loginEpoch, out _loginVersion); }
                catch { _logService.AddLog("已保存的登录状态无法读取，本次重新登录"); }
            }
            IBrowserContext context;
            try { context = await _browser.NewContextAsync(new() { StorageState = storageState }); }
            catch (PlaywrightException) when (storageState is not null && !startupToken.IsCancellationRequested)
            {
                _logService.AddLog("已保存的登录状态不可用，本次重新登录");
                context = await _browser.NewContextAsync();
            }
            startupToken.ThrowIfCancellationRequested();
            _page = await context.NewPageAsync();
            startupToken.ThrowIfCancellationRequested();
            _browserRegistry.Register(_sessionId, platform, validatedCourseUrl, _taskLabel, _page, _settings);
            RegisterSessionEvents(_browser, _page, _sessionCts);
            _loginInProgress = true;

            if (platform == LearningPlatformCatalog.ZhiHuiShu)
            {
                await _zhsPageGate.WaitAsync(GetSessionToken());
                try
                {
                    var coursePage = await ZhsLoginNavigator.OpenCourseAsync(_page, validatedCourseUrl,
                        message => _logService.AddLog(message), GetSessionToken(),
                        submitLogin: loginAccount is null ? null :
                            (page, token) => SubmitSavedLoginAsync(page, platform, loginAccount, token));
                    AdoptCoursePage(coursePage);
                }
                finally { _zhsPageGate.Release(); }
            }
            else
            {
                await XxtLoginNavigator.OpenCourseAsync(
                    _page,
                    validatedCourseUrl,
                    message => _logService.AddLog(message),
                    GetSessionToken(),
                    submitLogin: loginAccount is null ? null :
                        (page, token) => SubmitSavedLoginAsync(page, platform, loginAccount, token));
            }

            if (!IsSessionActive || IsLoginPage(_page.Url))
            {
                _logService.AddLog("登录状态异常，请重新启动");
                return false;
            }

            _logService.AddLog(platform == LearningPlatformCatalog.ZhiHuiShu
                ? "登录成功，目标课程已加载" : "登录成功");
            await ApplyBrowserFocusGuardAsync();
            try
            {
                var pageTitle = await _page.TitleAsync();
                _settings.TryCacheAutoCourseTitle(validatedCourseUrl, pageTitle);
            }
            catch
            {
            }
            _loginInProgress = false;
            await SaveLoginStateAsync();
            StartLoginHeartbeat();
            return true;
        }
        catch (OperationCanceledException) when (startupToken.IsCancellationRequested)
        {
            DisposeBrowserResources();
            return false;
        }
        catch (Exception exception) when (!IsSessionActive || exception is PlaywrightException)
        {
            await PageErrorDiagnostics.ReportErrorAsync(
                _page, _settings, _logService, "Browser", $"浏览器启动失败：{exception}", exception, platform);
            HandleSessionEnded("浏览器已关闭或连接中断，任务已终止", logReason: false);
            return false;
        }
        catch (Exception exception)
        {
            await PageErrorDiagnostics.ReportErrorAsync(
                _page, _settings, _logService, "Browser", $"浏览器启动失败：{exception}", exception, platform);
            DisposeBrowserResources();
            return false;
        }
        finally
        {
            if (loginGateEntered) loginGate!.Release();
        }
    }

    public Task SaveLoginStateAsync() => SaveLoginStateAsync(quiet: false);

    public async Task SaveLoginStateAsync(bool quiet)
    {
        var page = _page;
        var account = _loginAccount;
        if (account is null || page is null || !IsSessionActive || _loginInProgress || IsLoginPage(page.Url)) return;
        try
        {
            var state = await page.Context.StorageStateAsync();
            if (!ReferenceEquals(page, _page) || !IsSessionActive) return;
            if (_settings.LoginStates.Save(account, _loginEpoch, ref _loginVersion, state) && !quiet)
                _logService.AddLog("登录状态已在本机加密保存");
        }
        catch
        {
            if (!quiet)
                _logService.AddLog("登录状态保存失败，本次任务继续运行；下次可能需要重新登录");
        }
    }

    public bool IsSessionActive =>
        _sessionCts is { IsCancellationRequested: false } &&
        _browser is { IsConnected: true } &&
        _page is { IsClosed: false };

    private async Task SubmitSavedLoginAsync(IPage page, string platform, LoginAccount account,
        CancellationToken cancellationToken)
    {
        var password = account.Password;
        if (string.IsNullOrEmpty(password))
        {
            _logService.AddLog("此账号未保存密码，请在浏览器中完成登录");
            return;
        }
        if (platform == LearningPlatformCatalog.ZhiHuiShu)
            await ZhsLoginService.SubmitOnceAsync(page, account.Username, password, _logService, cancellationToken);
        else if (platform == LearningPlatformCatalog.XueXiTong)
            await XxtLoginService.SubmitOnceAsync(page, account.Username, password, _logService, cancellationToken, account.RememberLogin);
    }

    public async Task<bool> ParsePage()
    {
        return _activePlatform switch
        {
            LearningPlatformCatalog.XueXiTong => await RunXxtAsync(),
            LearningPlatformCatalog.ZhiHuiShu => await RunZhsAsync(),
            _ => LogUnsupportedPlatform()
        };
    }

    private bool LogUnsupportedPlatform()
    {
        _logService.AddLog(LogLevel.Error, "Platform", "当前任务没有可用的平台适配器");
        return false;
    }

    private async Task<bool> RunZhsAsync()
    {
        var page = _page;
        if (page is null || !IsSessionActive)
        {
            return false;
        }

        var entered = false;
        try
        {
            var cancellationToken = GetSessionToken();
            await _zhsPageGate.WaitAsync(cancellationToken);
            entered = true;
            if (!ReferenceEquals(page, _page) || !IsSessionActive) return false;
            _zhsRunner ??= new ZhsRunner(
                page,
                _settings,
                _logService,
                _ocrService,
                _aiControlService);
            CompletedSuccessfully = await _zhsRunner.RunAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!IsSessionActive)
        {
            return false;
        }
        catch (PlaywrightException exception) when (!IsSessionActive)
        {
            _logService.AddLog(LogLevel.Error, "Browser", $"浏览器连接已中断：{exception}");
            HandleSessionEnded("浏览器连接已中断，任务已终止", logReason: false);
        }
        catch (Exception exception)
        {
            await PageErrorDiagnostics.ReportErrorAsync(
                page,
                _settings,
                _logService,
                "Zhs",
                $"处理智慧树课程失败：{exception}",
                exception,
                LearningPlatformCatalog.ZhiHuiShu);
        }
        finally
        {
            if (entered) _zhsPageGate.Release();
        }

        return false;
    }

    private async Task<bool> RunXxtAsync()
    {
        var page = _page;
        if (page is null || !IsSessionActive)
        {
            return false;
        }
        try
        {
            var cancellationToken = GetSessionToken();
            _xxtRunner ??= new XxtRunner(
                page,
                _settings,
                _logService,
                _ocrService,
                _aiControlService,
                _liveCaptionsService);
            var more = await _xxtRunner.RunAsync(cancellationToken);
            CompletedSuccessfully = _xxtRunner.CompletedSuccessfully;
            return more && IsSessionActive;
        }
        catch (OperationCanceledException) when (!IsSessionActive)
        {
            return false;
        }
        catch (PlaywrightException exception) when (!IsSessionActive)
        {
            _logService.AddLog(LogLevel.Error, "Browser", $"浏览器连接已中断：{exception}");
            HandleSessionEnded("浏览器连接已中断，任务已终止", logReason: false);
            return false;
        }
        catch (Exception exception)
        {
            await PageErrorDiagnostics.ReportErrorAsync(
                page,
                _settings,
                _logService,
                "Xxt",
                $"处理学习通课程页面失败：{exception}",
                exception,
                LearningPlatformCatalog.XueXiTong);
            return false;
        }
    }

    public void StopLoginHeartbeat()
    {
        var heartbeat = Interlocked.Exchange(ref _loginHeartbeatCts, null);
        if (heartbeat is null)
        {
            return;
        }

        heartbeat.Cancel();
        heartbeat.Dispose();
    }

    public async Task CloseAsync()
    {
        Interlocked.Exchange(ref _isDisposing, 1);
        StopLoginHeartbeat();
        _browserRegistry.Unregister(_sessionId);
        var session = Interlocked.Exchange(ref _sessionCts, null);
        try { session?.Cancel(); }
        catch (ObjectDisposedException) { }

        var page = _page;
        var browser = _browser;
        if (page is not null && !page.IsClosed)
        {
            try { await page.CloseAsync(); }
            catch { }
        }

        if (browser is not null && browser.IsConnected)
        {
            try { await browser.CloseAsync(); }
            catch { }

            for (var wait = 0; wait < 30 && browser.IsConnected; wait++)
                await Task.Delay(100);
        }

        DisposeBrowserResources();
        session?.Dispose();
    }

    private async Task ApplyBrowserFocusGuardAsync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return;
        try
        {
            if (_browser is null)
                return;
            await using var session = await _browser.NewBrowserCDPSessionAsync();
            if (session is null)
                return;

            var response = (await session.SendAsync("SystemInfo.getProcessInfo")).GetValueOrDefault();
            if (response.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !response.TryGetProperty("processInfo", out var processes) ||
                processes.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;

            foreach (var process in processes.EnumerateArray())
            {
                if (!process.TryGetProperty("type", out var type) ||
                    type.ValueKind != System.Text.Json.JsonValueKind.String)
                    continue;
                if (type.GetString() != "browser")
                    continue;
                if (process.TryGetProperty("id", out var id) &&
                    id.ValueKind == System.Text.Json.JsonValueKind.Number &&
                    id.TryGetInt64(out var processId))
                    BrowserWindowFocusGuard.Apply(checked((int)processId));
                break;
            }
        }
        catch
        {
            // 焦点防护是体验优化，失败不影响刷课流程。
        }
    }

    public void Dispose()
    {
        StopLoginHeartbeat();
        DisposeBrowserResources();
    }

    private BrowserTypeLaunchOptions CreateBrowserOptions()
    {
        var args = _settings.EnableListeningTranscription &&
                   string.Equals(_settings.AudioRecognitionProvider, AudioRecognitionProviders.BrowserLiveCaption, StringComparison.OrdinalIgnoreCase)
            ? [
                .. BrowserArguments,
                "--enable-features=LiveCaption,LiveCaptionMultiLanguage,LiveCaptionAutomaticLanguageDownload,msLiveCaption",
                "--force-renderer-accessibility"
              ]
            : BrowserArguments;

        var options = new BrowserTypeLaunchOptions
        {
            Headless = false,
            Args = args
        };

        if (_settings.BrowserCannel == "系统默认")
        {
            var browserPath = GetDefaultBrowserPath();
            if (browserPath is not null)
            {
                options.ExecutablePath = browserPath;
            }
        }
        else
        {
            options.Channel = _settings.BrowserCannel.ToLowerInvariant() switch
            {
                "edge" => "msedge",
                "chrome" => "chrome",
                _ => null
            };
        }

        return options;
    }

    private void RegisterSessionEvents(
        IBrowser browser,
        IPage page,
        CancellationTokenSource session)
    {
        browser.Disconnected += (_, _) =>
            HandleSessionEnded(session, "检测到浏览器已关闭，当前任务已终止");
        RegisterPageEvents(page, session);
    }

    private void AdoptCoursePage(IPage page)
    {
        if (ReferenceEquals(_page, page)) return;
        _page = page;
        _zhsRunner = null; // 任务执行器持有页面引用，接管后必须在新页面上重建。
        _browserRegistry.Register(_sessionId, _activePlatform ?? _settings.CurrentPlatform, _activeCourseUrl ?? string.Empty, _taskLabel, page, _settings);
        RegisterPageEvents(page, _sessionCts!);
    }

    private void RegisterPageEvents(IPage page, CancellationTokenSource session)
    {
        page.Close += (_, _) =>
        {
            if (ReferenceEquals(_page, page) &&
                (!_loginInProgress || _activePlatform != LearningPlatformCatalog.ZhiHuiShu))
                HandleSessionEnded(session, "检测到课程页面已关闭，当前任务已终止");
        };
        page.Crash += (_, _) =>
        {
            if (ReferenceEquals(_page, page))
                HandleSessionEnded(session, "检测到课程页面崩溃，当前任务已终止");
        };
        page.Console += (_, message) =>
        {
            // 仅记录当前课程页；登录期间不转发可能包含凭据的控制台输出。
            if (ReferenceEquals(_sessionCts, session) && ReferenceEquals(_page, page) &&
                !_loginInProgress && !IsLoginPage(page.Url))
                _logService.AddLog($"[Browser] {message.Text}");
        };
    }

    private void HandleSessionEnded(string reason, bool logReason = true)
    {
        var session = _sessionCts;
        if (session is not null)
        {
            HandleSessionEnded(session, reason, logReason);
        }
    }

    private void HandleSessionEnded(CancellationTokenSource session, string reason, bool logReason = true)
    {
        if (!ReferenceEquals(_sessionCts, session))
        {
            return;
        }

        try
        {
            session.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        StopLoginHeartbeat();
        _browserRegistry.Unregister(_sessionId);
        if (Volatile.Read(ref _isDisposing) == 0 &&
            Interlocked.Exchange(ref _sessionEnded, 1) == 0 &&
            logReason)
        {
            _logService.AddLog(reason);
        }
    }

    private CancellationToken GetSessionToken()
    {
        return _sessionCts?.Token ?? new CancellationToken(canceled: true);
    }

    private void StartLoginHeartbeat()
    {
        StopLoginHeartbeat();
        var heartbeat = new CancellationTokenSource();
        _loginHeartbeatCts = heartbeat;
        _ = RunLoginHeartbeatAsync(heartbeat.Token);
    }

    private async Task RunLoginHeartbeatAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(300_000, cancellationToken);
                var page = _page;
                if (page is null || !RequiresLoginRecovery(page.Url))
                {
                    await SaveLoginStateAsync(quiet: true);
                    continue;
                }

                if (_activePlatform == LearningPlatformCatalog.ZhiHuiShu)
                {
                    if (!await _zhsPageGate.WaitAsync(0, cancellationToken))
                    {
                        _logService.AddLog("智慧树登录态失效，请完成登录后重新启动任务；当前任务执行中不自动跳转页面");
                        continue;
                    }
                    try
                    {
                        if (!ReferenceEquals(page, _page)) continue;
                        _loginInProgress = true;
                        var coursePage = await ZhsLoginNavigator.OpenCourseAsync(page, GetCourseUrl(),
                            message => _logService.AddLog(message), cancellationToken);
                        AdoptCoursePage(coursePage);
                        _logService.AddLog("智慧树登录验证通过，目标课程已重新加载，请重新启动任务");
                    }
                    finally
                    {
                        _loginInProgress = false;
                        _zhsPageGate.Release();
                    }
                    continue;
                }

                _logService.AddLog("检测到登录态失效，尝试恢复...");
                await page.GotoAsync(GetCourseUrl());
                await page.WaitForLoadStateAsync(LoadState.Load, new PageWaitForLoadStateOptions
                {
                    Timeout = 30_000
                });
                if (IsLoginPage(page.Url))
                {
                    _logService.AddLog("需要手动重新登录");
                }
                else
                {
                    await SaveLoginStateAsync();
                    _logService.AddLog("登录态已恢复，继续刷课");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logService.AddLog(LogLevel.Error, "Browser", $"登录心跳检测异常：{exception}");
            }
        }
    }

    private string GetCourseUrl()
    {
        return _activeCourseUrl
            ?? throw new InvalidOperationException("当前任务没有有效的课程地址。");
    }

    private bool IsLoginPage(string url)
    {
        return _activePlatform switch
        {
            LearningPlatformCatalog.XueXiTong =>
                XxtLoginNavigator.IsAuthenticationPage(url),
            LearningPlatformCatalog.ZhiHuiShu =>
                ZhsLoginNavigator.IsAuthenticationPage(url),
            _ => false
        };
    }

    private bool RequiresLoginRecovery(string url)
    {
        if (_activePlatform == LearningPlatformCatalog.ZhiHuiShu)
            return ZhsLoginNavigator.IsAuthenticationPage(url) || ZhsLoginNavigator.IsPersonalCoursePage(url);
        return IsLoginPage(url) ||
               (string.Equals(_activePlatform, LearningPlatformCatalog.XueXiTong, StringComparison.Ordinal) &&
                XxtLoginNavigator.IsPersonalHomePage(url));
    }

    private string? GetDefaultBrowserPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string? ReadValue(RegistryHive hive, string path, string name)
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = root.OpenSubKey(path);
                return key?.GetValue(name)?.ToString();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException or IOException)
            {
                // 单个关联无法读取时仍继续尝试其它关联和安装路径。
                _logService.AddLog(LogLevel.Error, "Browser", $"浏览器注册表读取失败（{path}）：{exception}");
                return null;
            }
        }

        return ResolveBrowserPath(ReadValue, File.Exists,
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ]);
    }

    [SupportedOSPlatform("windows")]
    private static string? ResolveBrowserPath(
        Func<RegistryHive, string, string, string?> readValue,
        Func<string, bool> fileExists,
        string[] installationRoots)
    {
        string? Resolve(string? command)
        {
            var path = ParseExecutablePath(command, fileExists);
            if (path is null) return null;
            // Chromium 驱动不能启动 Firefox、系统代理程序等非 Chromium 浏览器。
            return Path.GetFileName(path).ToLowerInvariant() is
                "chrome.exe" or "msedge.exe" or "chromium.exe" or "brave.exe" or
                "vivaldi.exe" or "opera.exe" or "360chrome.exe" or "360se.exe" or "qqbrowser.exe"
                ? path : null;
        }

        foreach (var scheme in new[] { "https", "http" })
        {
            var progId = readValue(RegistryHive.CurrentUser,
                $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice", "ProgId");
            if (string.IsNullOrWhiteSpace(progId)) continue;
            var commandPath = $@"{progId}\shell\open\command";
            var path = Resolve(readValue(RegistryHive.CurrentUser, @"Software\Classes\" + commandPath, "")) ??
                       Resolve(readValue(RegistryHive.ClassesRoot, commandPath, ""));
            if (path is not null) return path;
        }

        foreach (var scheme in new[] { "https", "http" })
        {
            var path = Resolve(readValue(RegistryHive.ClassesRoot, $@"{scheme}\shell\open\command", ""));
            if (path is not null) return path;
        }

        foreach (var executable in new[] { "chrome.exe", "msedge.exe" })
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                var path = Resolve(readValue(hive, @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + executable, ""));
                if (path is not null) return path;
            }
        }
        foreach (var root in installationRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var relative in new[] { @"Google\Chrome\Application\chrome.exe", @"Microsoft\Edge\Application\msedge.exe" })
            {
                var path = Resolve(Path.Combine(root, relative));
                if (path is not null) return path;
            }
        }
        return null;
    }

    private async Task EnsureChromiumInstalledAsync(string executable, CancellationToken cancellationToken, Func<int> install)
    {
        await ChromiumInstallGate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(executable)) return;
            _logService.AddLog("正在下载并安装 Playwright Chromium，首次安装可能需要几分钟...");
            // 与随软件分发的 playwright.ps1 使用同一入口，无需额外安装 pwsh。
            var exitCode = await Task.Run(install, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (exitCode != 0 || !File.Exists(executable))
                throw new InvalidOperationException($"Playwright Chromium 安装失败，退出码：{exitCode}，预期浏览器路径：{executable}。可在软件目录运行 playwright.ps1 install chromium 后重试。");
            _logService.AddLog("Playwright Chromium 安装完成，正在启动浏览器");
        }
        finally { ChromiumInstallGate.Release(); }
    }

    private static string? ParseExecutablePath(string? command, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var trimmedCommand = Environment.ExpandEnvironmentVariables(command.Trim());
        string path;
        if (trimmedCommand.StartsWith('"'))
        {
            var closingQuote = trimmedCommand.IndexOf('"', 1);
            if (closingQuote <= 1)
            {
                return null;
            }

            path = trimmedCommand[1..closingQuote];
        }
        else
        {
            // App Paths 和部分精简系统的命令未给含空格的路径加引号。
            var extensionEnd = trimmedCommand.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (extensionEnd < 0) return null;
            path = trimmedCommand[..(extensionEnd + 4)];
        }

        return Path.IsPathFullyQualified(path) && fileExists(path) ? path : null;
    }

    private void DisposeBrowserResources()
    {
        Interlocked.Exchange(ref _isDisposing, 1);
        try
        {
            _browserRegistry.Unregister(_sessionId);
            var session = Interlocked.Exchange(ref _sessionCts, null);
            session?.Cancel();
            StopLoginHeartbeat();
            _page = null;
            _browser = null;
            _xxtRunner = null;
            _zhsRunner = null;
            _activePlatform = null;
            _activeCourseUrl = null;
            _playwright?.Dispose();
            _playwright = null;
            session?.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _isDisposing, 0);
        }
    }
}
