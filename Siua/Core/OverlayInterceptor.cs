using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Core;

/// <summary>执行已配置的自定义与报错自学习遮罩规则，并支持报错后自动解析与即时恢复。</summary>
public sealed class OverlayInterceptor
{
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly string _platform;

    public OverlayInterceptor(GlobalSettings settings, ILogService logService, string platform)
    {
        _settings = settings;
        _logService = logService;
        _platform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform;
    }

    public async Task<bool> TryDismissVisibleOverlaysAsync(IPage page, CancellationToken cancellationToken = default)
    {
        if (!_settings.EnableOverlayInterceptor || page.IsClosed)
            return false;

        var customRules = GetApplicableCustomRules();
        if (customRules.Count == 0)
            return false;

        var handledAny = false;
        for (var pass = 0; pass < 4; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handledInPass = false;

            foreach (var rule in customRules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await TryApplyRuleInPageOrFramesAsync(page, rule, cancellationToken))
                {
                    handledInPass = true;
                    handledAny = true;
                }
            }

            if (!handledInPass)
                break;
        }

        return handledAny;
    }

    public async Task<bool> HasMatchingVisibleCustomOverlayAsync(IPage page)
    {
        if (!_settings.EnableOverlayInterceptor || page.IsClosed)
            return false;

        var customRules = GetApplicableCustomRules();
        if (customRules.Count == 0)
            return false;

        foreach (var rule in customRules)
        {
            foreach (var scope in GetSearchScopes(page))
            {
                try
                {
                    var container = await FindMatchingContainerAsync(scope.Locator, rule);
                    if (container is not null)
                        return true;
                }
                catch
                {
                }
            }
        }

        return false;
    }

    public async Task<bool> TryAutoLearnAndDismissAsync(
        IPage page,
        Exception exception,
        string contextMessage,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.EnableOverlayInterceptor || !_settings.AutoLearnOverlayOnError || page.IsClosed)
            return false;

        if (!OverlayHtmlParser.IsOverlayBlockingError(exception, contextMessage))
            return false;

        var diagnostic = await PageErrorDiagnostics.ReportErrorAsync(
            page,
            _settings,
            _logService,
            _platform == LearningPlatformCatalog.ZhiHuiShu ? "Zhs" : "Xxt",
            $"{contextMessage}：{exception.Message}",
            exception,
            _platform,
            cancellationToken);

        if (diagnostic.LearnedRule is not null)
        {
            if (await TryApplyRuleInPageOrFramesAsync(page, diagnostic.LearnedRule, cancellationToken))
                return true;
        }

        if (diagnostic.LearnedRule is not null || diagnostic.OverlayAlreadyKnown)
            return await TryDismissVisibleOverlaysAsync(page, cancellationToken);

        return false;
    }

    private IReadOnlyList<OverlayRule> GetApplicableCustomRules() =>
        _settings.GetOverlayRulesSnapshot()
            .Where(r => r.IsEnabled &&
                        r.Source != OverlayRuleSource.BuiltIn &&
                        !string.IsNullOrWhiteSpace(r.ContainerSelector) &&
                        (string.Equals(r.Platform, OverlayPlatforms.All, StringComparison.Ordinal) ||
                         string.Equals(r.Platform, _platform, StringComparison.Ordinal)))
            .ToArray();

    private async Task<bool> TryApplyRuleInPageOrFramesAsync(
        IPage page,
        OverlayRule rule,
        CancellationToken cancellationToken)
    {
        foreach (var scope in GetSearchScopes(page))
        {
            if (await TryApplyRuleInScopeAsync(scope.Locator, rule, cancellationToken))
                return true;
        }
        return false;
    }

    private async Task<bool> TryApplyRuleInScopeAsync(
        Func<string, ILocator> locate,
        OverlayRule rule,
        CancellationToken cancellationToken)
    {
        ILocator? container;
        try
        {
            container = await FindMatchingContainerAsync(locate, rule);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        if (container is null)
            return false;

        try
        {
            if (rule.Kind == OverlayRuleKind.Quiz)
            {
                await ExecuteQuizRuleAsync(container, rule, cancellationToken);
                _logService.AddLog(LogLevel.Info, "Overlay", $"已通过答题遮罩规则「{rule.Name}」处理遮罩");
            }
            else
            {
                await ExecuteCloseRuleAsync(container, rule, cancellationToken);
                _logService.AddLog(LogLevel.Info, "Overlay", $"已通过遮罩规则「{rule.Name}」关闭遮罩");
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<ILocator?> FindMatchingContainerAsync(Func<string, ILocator> locate, OverlayRule rule)
    {
        var matches = locate(rule.ContainerSelector);
        var count = await matches.CountAsync();
        if (count == 0)
            return null;

        var keywords = string.IsNullOrWhiteSpace(rule.MatchKeywords)
            ? []
            : rule.MatchKeywords.Split(['|', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = 0; i < count; i++)
        {
            var candidate = matches.Nth(i);
            if (!await candidate.IsVisibleAsync())
                continue;

            if (keywords.Length > 0)
            {
                var innerText = await candidate.InnerTextAsync();
                if (!keywords.Any(k => innerText.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            return candidate;
        }

        return null;
    }

    private static async Task ExecuteCloseRuleAsync(
        ILocator container,
        OverlayRule rule,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rule.CloseSelector))
            throw new InvalidOperationException($"遮罩规则「{rule.Name}」缺少关闭按钮选择器");

        var closeLocator = ResolveCloseLocator(container, rule);
        await closeLocator.ClickAsync(new LocatorClickOptions { Timeout = 1_000 }).WaitAsync(cancellationToken);
        await WaitHiddenIfStillPresentAsync(container, cancellationToken);
    }

    private static async Task ExecuteQuizRuleAsync(
        ILocator container,
        OverlayRule rule,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rule.OptionSelector))
            throw new InvalidOperationException($"答题遮罩规则「{rule.Name}」缺少选项选择器");

        var questionScope = string.IsNullOrWhiteSpace(rule.QuestionSelector)
            ? container
            : container.Locator(rule.QuestionSelector).Filter(new LocatorFilterOptions { Visible = true });

        var blocks = await questionScope.AllAsync();
        if (blocks.Count == 0)
            blocks = [container];

        var clickedAnyOption = false;
        foreach (var block in blocks)
        {
            var options = block.Locator(rule.OptionSelector).Filter(new LocatorFilterOptions { Visible = true });
            var count = await options.CountAsync();
            if (count == 0)
                continue;

            await options.Nth(Random.Shared.Next(count))
                .ClickAsync(new LocatorClickOptions { Timeout = 1_000 })
                .WaitAsync(cancellationToken);
            clickedAnyOption = true;
        }

        if (!clickedAnyOption)
            throw new InvalidOperationException($"答题遮罩规则「{rule.Name}」未找到可点击的可见选项");

        if (!string.IsNullOrWhiteSpace(rule.SubmitSelector))
        {
            var submit = container.Locator(rule.SubmitSelector).First;
            if (await submit.CountAsync() > 0 && await submit.IsVisibleAsync())
            {
                await submit.ClickAsync(new LocatorClickOptions { Timeout = 1_000 }).WaitAsync(cancellationToken);
                await Task.Delay(500, cancellationToken);
            }
        }

        if (await container.CountAsync() > 0 && await container.IsVisibleAsync() &&
            !string.IsNullOrWhiteSpace(rule.CloseSelector))
        {
            var close = ResolveCloseLocator(container, rule);
            if (await close.CountAsync() > 0 && await close.IsVisibleAsync())
                await close.ClickAsync(new LocatorClickOptions { Timeout = 1_000 }).WaitAsync(cancellationToken);
        }

        await WaitHiddenIfStillPresentAsync(container, cancellationToken);
    }

    private static ILocator ResolveCloseLocator(ILocator container, OverlayRule rule)
    {
        var baseLocator = container.Locator(rule.CloseSelector);
        if (!string.IsNullOrWhiteSpace(rule.CloseButtonText))
            return baseLocator.Filter(new LocatorFilterOptions { HasTextString = rule.CloseButtonText }).First;

        return baseLocator.Last;
    }

    private static async Task WaitHiddenIfStillPresentAsync(ILocator container, CancellationToken cancellationToken)
    {
        if (await container.CountAsync() > 0 && await container.IsVisibleAsync())
        {
            await container.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Hidden,
                Timeout = 5_000
            }).WaitAsync(cancellationToken);
        }
    }

    private static IEnumerable<(Func<string, ILocator> Locator, bool IsMain)> GetSearchScopes(IPage page)
    {
        yield return (selector => page.Locator(selector), true);
        foreach (var frame in page.Frames)
        {
            if (ReferenceEquals(frame, page.MainFrame) || frame.IsDetached)
                continue;
            var targetFrame = frame;
            yield return (selector => targetFrame.Locator(selector), false);
        }
    }
}
