using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Services;

namespace Siua.Core.Xxt;

/// <summary>等待学习通认证与跳转完成，确保延迟重定向不会跳过自动登录。</summary>
public static class XxtLoginNavigator
{
    private const string CourseMarkersSelector =
        "div.course_main > iframe, #coursetree, .posCatalog_box, .chapter_td, .prev_title";

    public static bool IsAuthenticationPage(string url)
    {
        if (!TryParse(url, out var uri))
            return false;

        if (!IsChaoxingOrXuexitongHost(uri.Host))
            return false;

        return uri.Host.Contains("passport", StringComparison.OrdinalIgnoreCase) ||
               uri.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) ||
               uri.AbsolutePath.StartsWith("/wunitlogin", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPersonalHomePage(string url) =>
        TryParse(url, out var uri) &&
        (uri.Host.Equals("i.chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("i.mooc.chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("i.xuexitong.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("i.mooc.xuexitong.com", StringComparison.OrdinalIgnoreCase));

    public static bool IsCourseHost(string url)
    {
        if (!TryParse(url, out var uri) || IsAuthenticationPage(url) || IsPersonalHomePage(url))
            return false;

        return IsChaoxingOrXuexitongHost(uri.Host) &&
               (uri.Host.StartsWith("mooc1", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.StartsWith("mooc2-ans", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task OpenCourseAsync(
        IPage page,
        string courseUrl,
        Action<string> log,
        CancellationToken cancellationToken = default,
        int loginTimeoutMilliseconds = 300_000,
        int courseTimeoutMilliseconds = 30_000,
        Func<IPage, CancellationToken, Task>? submitLogin = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(loginTimeoutMilliseconds);
        var token = deadline.Token;
        var timer = Stopwatch.StartNew();
        var waitingForLogin = false;
        var loggedWaiting = false;
        var loginAttempted = false;
        var returnAttempts = 0;
        var returnedFromHome = false;
        var courseStarted = 0L;
        var readySince = -1L;
        var homeSince = -1L;
        var lastUrl = string.Empty;
        Exception? lastNavigationError = null;

        async Task NavigateToCourseAsync()
        {
            courseStarted = timer.ElapsedMilliseconds;
            readySince = -1;
            try
            {
                await page.GotoAsync(courseUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.Commit,
                    Timeout = courseTimeoutMilliseconds
                }).WaitAsync(token);
            }
            catch (TimeoutException exception)
            {
                lastNavigationError = exception;
            }
            catch (PlaywrightException exception) when (!page.IsClosed && IsNavigationRace(exception))
            {
                lastNavigationError = exception;
            }
        }

        try
        {
            log("正在打开学习通课程，等待登录和课程加载...");
            await NavigateToCourseAsync();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (page.IsClosed)
                    throw new InvalidOperationException("等待学习通登录时浏览器页面已关闭。");

                string url = page.Url;
                if (!string.Equals(url, lastUrl, StringComparison.Ordinal))
                {
                    readySince = -1;
                    homeSince = -1;
                    lastUrl = url;
                }

                if (IsAuthenticationPage(url))
                {
                    waitingForLogin = true;
                    readySince = -1;
                    returnedFromHome = false;
                    if (!loggedWaiting)
                    {
                        log("检测到学习通登录页面，等待登录中...");
                        loggedWaiting = true;
                    }

                    if (!loginAttempted &&
                        submitLogin is not null &&
                        XxtLoginService.IsTrustedLoginUrl(url) &&
                        await IsLoginFormReadyAsync(page, token))
                    {
                        // 单次任务仅填写并提交一次，验证码、滑块或报错交由用户手动处理。
                        loginAttempted = true;
                        await submitLogin(page, token);
                    }
                }
                else
                {
                    if (waitingForLogin)
                    {
                        courseStarted = timer.ElapsedMilliseconds;
                        waitingForLogin = false;
                    }

                    if (IsPersonalHomePage(url))
                    {
                        readySince = -1;
                        if (homeSince < 0)
                            homeSince = timer.ElapsedMilliseconds;
                        if (!returnedFromHome &&
                            timer.ElapsedMilliseconds - homeSince >= 500 &&
                            await IsDocumentReadyAsync(page, token))
                        {
                            if (++returnAttempts > 3)
                                throw new InvalidOperationException("学习通登录后反复跳转回个人主页，请检查课程权限和登录状态后重试。");

                            returnedFromHome = true;
                            log("已到达学习通个人空间，正在返回目标课程...");
                            await NavigateToCourseAsync();
                        }
                    }
                    else if (IsCourseHost(url) && await IsCourseReadyAsync(page, token))
                    {
                        if (readySince < 0)
                            readySince = timer.ElapsedMilliseconds;

                        // 等待短暂稳定窗口，避免把即将 JS 跳转到 passport 的未登录页误判为已登录。
                        if (timer.ElapsedMilliseconds - readySince >= 1_000 && IsCourseHost(page.Url))
                            return;
                    }
                    else
                    {
                        readySince = -1;
                    }

                    if (timer.ElapsedMilliseconds - courseStarted >= courseTimeoutMilliseconds)
                        throw new TimeoutException("学习通目标课程加载失败：未能进入指定课程页面。", lastNavigationError);
                }

                await Task.Delay(200, token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(waitingForLogin
                ? "等待学习通登录超时，请完成登录后重新启动任务。"
                : "学习通目标课程加载超时，未确认课程页面就绪。", lastNavigationError);
        }
    }

    private static async Task<bool> IsLoginFormReadyAsync(IPage page, CancellationToken token)
    {
        if (!await IsDocumentReadyAsync(page, token))
            return false;

        try
        {
            var phone = page.Locator("#phone");
            var loginBtn = page.Locator("#loginBtn");
            return await phone.CountAsync().WaitAsync(token) > 0 &&
                   await loginBtn.CountAsync().WaitAsync(token) > 0 &&
                   await phone.IsVisibleAsync().WaitAsync(token) &&
                   await loginBtn.IsVisibleAsync().WaitAsync(token);
        }
        catch (PlaywrightException exception) when (!page.IsClosed && IsNavigationRace(exception))
        {
            return false;
        }
    }

    private static async Task<bool> IsCourseReadyAsync(IPage page, CancellationToken token)
    {
        if (!await IsDocumentReadyAsync(page, token))
            return false;

        try
        {
            if (await page.Locator(CourseMarkersSelector).CountAsync().WaitAsync(token) > 0)
                return true;

            return await page.EvaluateAsync<bool>("document.readyState === 'complete'").WaitAsync(token);
        }
        catch (PlaywrightException exception) when (!page.IsClosed && IsNavigationRace(exception))
        {
            return false;
        }
    }

    private static async Task<bool> IsDocumentReadyAsync(IPage page, CancellationToken token)
    {
        try
        {
            return await page.EvaluateAsync<bool>("document.readyState !== 'loading'").WaitAsync(token);
        }
        catch (PlaywrightException exception) when (!page.IsClosed && IsNavigationRace(exception))
        {
            return false;
        }
    }

    private static bool IsNavigationRace(PlaywrightException exception) =>
        exception.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("interrupted by another navigation", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("Cannot find context", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("ERR_ABORTED", StringComparison.OrdinalIgnoreCase);

    private static bool IsChaoxingOrXuexitongHost(string host) =>
        host.Equals("chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("xuexitong.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".xuexitong.com", StringComparison.OrdinalIgnoreCase);

    private static bool TryParse(string url, out Uri uri) =>
        Uri.TryCreate(url, UriKind.Absolute, out uri!) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
