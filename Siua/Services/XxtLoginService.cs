using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Interfaces;

namespace Siua.Services;

/// <summary>仅向受信任的学习通密码登录页提交一次；验证和失败重试交给用户。</summary>
internal static class XxtLoginService
{
    internal static bool IsTrustedLoginUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        (uri.Host.Equals("passport2.chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("passport.chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("passport2.xuexitong.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("passport.xuexitong.com", StringComparison.OrdinalIgnoreCase));

    public static Task<bool> SubmitOnceAsync(
        IPage page,
        string username,
        string password,
        ILogService log,
        CancellationToken cancellationToken) =>
        SubmitOnceAsync(page, username, password, log, cancellationToken, rememberLogin: false);

    public static async Task<bool> SubmitOnceAsync(
        IPage page,
        string username,
        string password,
        ILogService log,
        CancellationToken cancellationToken,
        bool rememberLogin)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsTrustedLoginUrl(page.Url))
        {
            log.AddLog("当前页面不是支持的学习通 HTTPS 登录页，请手动登录");
            return false;
        }

        try
        {
            var phone = page.Locator("#phone");
            var pwd = page.Locator("#pwd");
            var button = page.Locator("#loginBtn");
            await phone.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10_000 }).WaitAsync(cancellationToken);
            await pwd.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10_000 }).WaitAsync(cancellationToken);
            await button.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10_000 }).WaitAsync(cancellationToken);

            await WaitForLoginScriptReadyAsync(page, button, cancellationToken);

            if (!IsTrustedLoginUrl(page.Url)) return false;
            await phone.FillAsync(username, new() { Timeout = 10_000 }).WaitAsync(cancellationToken);
            if (!IsTrustedLoginUrl(page.Url)) return false;
            await pwd.FillAsync(password, new() { Timeout = 10_000 }).WaitAsync(cancellationToken);
            if (!IsTrustedLoginUrl(page.Url)) return false;

            // 触发 onkeyup / change 事件，确保外置 login.js 的输入校验与按钮状态及时同步。
            await DispatchFieldEventsAsync(page, cancellationToken);

            if (await phone.InputValueAsync().WaitAsync(cancellationToken) != username ||
                await pwd.InputValueAsync().WaitAsync(cancellationToken) != password)
            {
                log.AddLog("登录输入框未完整接收账号或密码，请在浏览器中检查后手动登录");
                return false;
            }

            if (rememberLogin)
                await EnsureAutoLoginCheckedAsync(page, cancellationToken);

            await WaitForButtonEnabledAsync(button, cancellationToken);

            if (!IsTrustedLoginUrl(page.Url)) return false;
            cancellationToken.ThrowIfCancellationRequested();
            await button.ClickAsync(new() { Timeout = 10_000 }).WaitAsync(cancellationToken);
            log.AddLog("已填写账号并提交登录；如出现验证码、二次验证或登录错误，请在浏览器中处理");
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Playwright 的 Fill 异常可能包含输入值，不能输出原始异常或调用日志。
            log.AddLog("自动登录未能完成，请在浏览器中手动登录（不会自动重复提交）");
            return false;
        }
    }

    private static async Task WaitForLoginScriptReadyAsync(IPage page, ILocator button, CancellationToken cancellationToken)
    {
        try
        {
            string? onclick = await button.GetAttributeAsync("onclick").WaitAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(onclick) ||
                !onclick.Contains("loginByPhoneAndPwd", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await page.WaitForFunctionAsync(
                "() => document.readyState !== 'loading' && typeof window.loginByPhoneAndPwd === 'function'",
                null,
                new PageWaitForFunctionOptions { Timeout = 3_000 }).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 若页面未使用外置函数或等待超时，仍继续后续输入与点击尝试。
        }
    }

    private static async Task DispatchFieldEventsAsync(IPage page, CancellationToken cancellationToken)
    {
        try
        {
            await page.EvaluateAsync("""
                () => {
                    for (const id of ['phone', 'pwd']) {
                        const el = document.getElementById(id);
                        if (!el) continue;
                        el.dispatchEvent(new Event('change', { bubbles: true }));
                        el.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true }));
                    }
                }
                """).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 页面即将跳转时不阻断后续提交。
        }
    }

    private static async Task EnsureAutoLoginCheckedAsync(IPage page, CancellationToken cancellationToken)
    {
        try
        {
            var autoLoginBox = page.Locator(".auto-lg-next .check-input").First;
            if (await autoLoginBox.CountAsync().WaitAsync(cancellationToken) == 0 ||
                !await autoLoginBox.IsVisibleAsync().WaitAsync(cancellationToken))
            {
                return;
            }

            bool alreadyChecked = await page.EvaluateAsync<bool>("""
                () => {
                    const box = document.querySelector('.auto-lg-next .check-input');
                    const wrapper = document.querySelector('.auto-lg-next');
                    const cls = ((box?.className || '') + ' ' + (wrapper?.className || '')).toLowerCase();
                    return cls.includes('check-input-on') || cls.includes('checked') || cls.includes('selected');
                }
                """).WaitAsync(cancellationToken);

            if (!alreadyChecked)
                await autoLoginBox.ClickAsync(new() { Timeout = 3_000 }).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 页面若隐藏或未启用「下次自动登录」选项，不影响正常登录提交。
        }
    }

    private static async Task WaitForButtonEnabledAsync(ILocator button, CancellationToken cancellationToken)
    {
        try
        {
            for (int i = 0; i < 15; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? cls = await button.GetAttributeAsync("class").WaitAsync(cancellationToken);
                if (cls is null || !cls.Contains("disable", StringComparison.OrdinalIgnoreCase))
                    return;

                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 忽略状态读取异常，继续尝试点击。
        }
    }
}
