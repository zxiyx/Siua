using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Core;

/// <summary>执行已配置的自定义与自学习遮罩规则，支持运行时主动探测、先验证后保存与录制规则入库。</summary>
public sealed class OverlayInterceptor
{
    private static readonly TimeSpan FailedCandidateCooldown = TimeSpan.FromSeconds(30);

    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly string _platform;
    private readonly object _cooldownLock = new();
    private readonly Dictionary<string, DateTimeOffset> _failedCandidateCooldowns = new(StringComparer.OrdinalIgnoreCase);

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
                if (await TryApplyRuleInPageOrFramesAsync(page, rule, cancellationToken, emitLog: false))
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

    /// <summary>主动扫描运行时可见遮罩并先验证关闭有效，再写入规则库（方案 1 + 方案 2）。</summary>
    public async Task<bool> TryDiscoverAndDismissAsync(
        IPage page,
        string triggerReason,
        CancellationToken cancellationToken = default,
        bool blockingOnly = false)
    {
        if (!_settings.EnableOverlayInterceptor || !_settings.AutoLearnOverlayOnError || page.IsClosed)
            return false;

        if (await TryDismissVisibleOverlaysAsync(page, cancellationToken))
            return true;

        var candidates = await OverlayRuntimeProbe.ScanVisibleOverlaysAsync(page, _platform, cancellationToken);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (blockingOnly && !candidate.IsHitAtCenter)
                continue;
            if (candidate.IsProtected || _settings.HasBuiltInContainer(candidate.ContainerSelector, _platform))
                continue;

            if (IsInCooldown(candidate.ContainerSelector))
                continue;

            var rule = OverlayRuntimeProbe.BuildRuleFromCandidate(
                candidate,
                _platform,
                OverlayRuleSource.AutoError);
            if (rule is null)
            {
                MarkCandidateFailed(candidate.ContainerSelector);
                continue;
            }

            if (await TryApplyRuleInPageOrFramesAsync(page, rule, cancellationToken, emitLog: false))
            {
                if (_settings.TryAddOverlayRule(rule, out var existing))
                {
                    _logService.AddLog(
                        LogLevel.Info,
                        "Overlay",
                        $"[{triggerReason}] 已自动识别并添加遮罩规则「{rule.Name}」（{rule.KindLabel}：{rule.SelectorSummary}）");
                }
                else if (existing is not null)
                {
                    _logService.AddLog(
                        LogLevel.Info,
                        "Overlay",
                        $"[{triggerReason}] 已通过已有遮罩规则「{existing.Name}」关闭遮罩");
                }

                ClearCandidateCooldown(candidate.ContainerSelector);
                return true;
            }

            MarkCandidateFailed(candidate.ContainerSelector);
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
            cancellationToken,
            skipAutoLearn: true);

        if (await TryDismissVisibleOverlaysAsync(page, cancellationToken))
            return true;

        // 优先使用运行时几何 + 命中探测并先验证关闭有效再入库
        var candidates = await OverlayRuntimeProbe.ScanVisibleOverlaysAsync(page, _platform, cancellationToken);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.IsProtected || _settings.HasBuiltInContainer(candidate.ContainerSelector, _platform))
                continue;

            var tempRule = OverlayRuntimeProbe.BuildRuleFromCandidate(candidate, _platform, OverlayRuleSource.AutoError);
            if (tempRule is null)
                continue;

            if (await TryApplyRuleInPageOrFramesAsync(page, tempRule, cancellationToken, emitLog: false))
            {
                if (_settings.TryAddOverlayRule(tempRule, out _))
                {
                    _logService.AddLog(
                        LogLevel.Info,
                        "Overlay",
                        $"检测到遮罩拦截报错，已自动解析并添加遮罩规则「{tempRule.Name}」（{tempRule.KindLabel}：{tempRule.SelectorSummary}）");
                }
                return true;
            }
        }

        // 回退到对已保存的报错页面 HTML 做静态解析（同样必须先验证能关闭再入库）
        if (!string.IsNullOrWhiteSpace(diagnostic.HtmlFilePath))
        {
            try
            {
                var savedHtml = await System.IO.File.ReadAllTextAsync(diagnostic.HtmlFilePath, cancellationToken);
                var parseResult = OverlayHtmlParser.TryParseFromPageHtml(
                    savedHtml,
                    exception.Message,
                    _platform);
                if (parseResult.Success &&
                    parseResult.Rule is not null &&
                    !_settings.HasBuiltInContainer(parseResult.Rule.ContainerSelector, _platform) &&
                    await TryApplyRuleInPageOrFramesAsync(page, parseResult.Rule, cancellationToken, emitLog: false))
                {
                    if (_settings.TryAddOverlayRule(parseResult.Rule, out _))
                    {
                        _logService.AddLog(
                            LogLevel.Info,
                            "Overlay",
                            $"检测到遮罩拦截报错，已自动解析并添加遮罩规则「{parseResult.Rule.Name}」（{parseResult.Rule.KindLabel}：{parseResult.Rule.SelectorSummary}）");
                    }
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return false;
    }

    public async Task<bool> TryTestAndSaveRuleAsync(
        IPage page,
        OverlayRule rule,
        CancellationToken cancellationToken = default)
    {
        if (page.IsClosed || rule is null || string.IsNullOrWhiteSpace(rule.ContainerSelector))
            return false;

        if (_settings.HasBuiltInContainer(rule.ContainerSelector, _platform))
            return false;

        if (!await TryApplyRuleInPageOrFramesAsync(page, rule, cancellationToken))
            return false;

        _settings.TryAddOverlayRule(rule, out _);
        return true;
    }

    public bool TrySaveRecordedRule(OverlayRule? rule)
    {
        if (rule is null || string.IsNullOrWhiteSpace(rule.ContainerSelector))
            return false;

        if (_settings.HasBuiltInContainer(rule.ContainerSelector, _platform))
            return false;

        if (!_settings.TryAddOverlayRule(rule, out _))
            return false;

        _logService.AddLog(
            LogLevel.Info,
            "Overlay",
            $"已录制并保存遮罩规则「{rule.Name}」（{rule.KindLabel}：{rule.SelectorSummary}）");
        return true;
    }

    private IReadOnlyList<OverlayRule> GetApplicableCustomRules() =>
        _settings.GetOverlayRulesSnapshot()
            .Where(r => r.IsEnabled &&
                        r.Source != OverlayRuleSource.BuiltIn &&
                        !string.IsNullOrWhiteSpace(r.ContainerSelector) &&
                        !(r.Source == OverlayRuleSource.AutoError && _settings.HasBuiltInContainer(r.ContainerSelector, _platform)) &&
                        (string.Equals(r.Platform, OverlayPlatforms.All, StringComparison.Ordinal) ||
                         string.Equals(r.Platform, _platform, StringComparison.Ordinal)))
            .ToArray();

    private bool IsInCooldown(string containerSelector)
    {
        lock (_cooldownLock)
        {
            if (!_failedCandidateCooldowns.TryGetValue(containerSelector, out var until))
                return false;
            if (DateTimeOffset.UtcNow < until)
                return true;
            _failedCandidateCooldowns.Remove(containerSelector);
            return false;
        }
    }

    private void MarkCandidateFailed(string containerSelector)
    {
        lock (_cooldownLock)
        {
            _failedCandidateCooldowns[containerSelector] = DateTimeOffset.UtcNow + FailedCandidateCooldown;
        }
    }

    private void ClearCandidateCooldown(string containerSelector)
    {
        lock (_cooldownLock)
        {
            _failedCandidateCooldowns.Remove(containerSelector);
        }
    }

    private async Task<bool> TryApplyRuleInPageOrFramesAsync(
        IPage page,
        OverlayRule rule,
        CancellationToken cancellationToken,
        bool emitLog = true)
    {
        foreach (var scope in GetSearchScopes(page))
        {
            if (await TryApplyRuleInScopeAsync(scope.Locator, rule, cancellationToken, emitLog))
                return true;
        }
        return false;
    }

    private async Task<bool> TryApplyRuleInScopeAsync(
        Func<string, ILocator> locate,
        OverlayRule rule,
        CancellationToken cancellationToken,
        bool emitLog = true)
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
                if (emitLog)
                    _logService.AddLog(LogLevel.Info, "Overlay", $"已通过答题遮罩规则「{rule.Name}」处理遮罩");
            }
            else
            {
                await ExecuteCloseRuleAsync(container, rule, cancellationToken);
                if (emitLog)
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

        await ClickCloseWithFallbackAsync(container, rule, cancellationToken);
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

        var containerText = await container.InnerTextAsync();
        var isMultiChoiceHint = containerText.Contains("多选", StringComparison.OrdinalIgnoreCase);

        var clickedAnyOption = false;
        foreach (var block in blocks)
        {
            var options = block.Locator(rule.OptionSelector).Filter(new LocatorFilterOptions { Visible = true });
            var count = await options.CountAsync();
            if (count == 0)
                continue;

            var hasCheckbox = await block.Locator("input[type='checkbox']").CountAsync() > 0;
            var picksNeeded = (isMultiChoiceHint || hasCheckbox) && count >= 2 ? 2 : 1;
            var pickedIndices = Enumerable.Range(0, count)
                .OrderBy(_ => Random.Shared.Next())
                .Take(picksNeeded)
                .ToArray();

            foreach (var index in pickedIndices)
            {
                await options.Nth(index)
                    .ClickAsync(new LocatorClickOptions { Timeout = 1_000 })
                    .WaitAsync(cancellationToken);
                clickedAnyOption = true;
            }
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
        else
        {
            // 没有独立提交按钮时留出选项选中态与反馈渲染时间
            await Task.Delay(400, cancellationToken);
        }

        if (await container.CountAsync() > 0 && await container.IsVisibleAsync() &&
            !string.IsNullOrWhiteSpace(rule.CloseSelector))
        {
            await ClickCloseWithFallbackAsync(container, rule, cancellationToken);
        }

        await WaitHiddenIfStillPresentAsync(container, cancellationToken);
    }

    private static async Task ClickCloseWithFallbackAsync(
        ILocator container,
        OverlayRule rule,
        CancellationToken cancellationToken)
    {
        var baseLocator = container.Locator(rule.CloseSelector);
        if (!string.IsNullOrWhiteSpace(rule.CloseButtonText))
        {
            var filtered = baseLocator.Filter(new LocatorFilterOptions { HasTextString = rule.CloseButtonText }).First;
            if (await filtered.CountAsync() > 0 && await filtered.IsVisibleAsync())
            {
                await filtered.ClickAsync(new LocatorClickOptions { Timeout = 1_000 }).WaitAsync(cancellationToken);
                return;
            }
        }

        var count = await baseLocator.CountAsync();
        if (count <= 0)
            throw new InvalidOperationException($"未在遮罩中找到关闭按钮：{rule.CloseSelector}");

        // 优先从最后一个可见匹配点击，若关闭后容器仍可见则依次回退尝试其它候选按钮（如右上角 ×）
        for (var i = count - 1; i >= 0; i--)
        {
            var candidate = baseLocator.Nth(i);
            if (!await candidate.IsVisibleAsync())
                continue;

            await candidate.ClickAsync(new LocatorClickOptions { Timeout = 1_000 }).WaitAsync(cancellationToken);
            await Task.Delay(150, cancellationToken);
            if (await container.CountAsync() == 0 || !await container.IsVisibleAsync())
                return;
        }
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
