using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>浏览文档到实际底部，并核对页面的任务点状态。</summary>
public sealed class XxtDocument
{
    private readonly IFrame _frame;
    private readonly ILocator? _container;
    private readonly Stopwatch _activeTimer = new();
    private bool _isJob;

    public XxtDocument(IFrame frame, bool isCompleted, ILocator? container = null)
    {
        _frame = frame;
        _container = container;
        IsCompleted = isCompleted;
    }

    public bool IsCompleted { get; private set; }
    public bool IsJob => _isJob;
    public string InstructionText { get; private set; } = string.Empty;
    public TimeSpan MinimumStay { get; private set; }
    public bool HasInstructionRegion { get; private set; }
    public TimeSpan ActiveTime => _activeTimer.Elapsed;

    public async Task<bool> IsCompletedAsync()
    {
        if (_container is not null)
            IsCompleted = await ReadTaskStateAsync() == "completed";
        return IsCompleted;
    }

    private Task<string> ReadTaskStateAsync() => _container is null
        ? Task.FromResult("none")
        : _container.EvaluateAsync<string>("""
            element => {
                const scope = element.closest('.ans-attach-ct')?.parentElement || element;
                const icons = [...scope.querySelectorAll('.ans-job-icon')];
                const nodes = [scope, ...icons];
                const state = nodes.map(node => [node.getAttribute('aria-label'), node.getAttribute('title'), node.className].filter(Boolean).join(' ')).join(' ');
                if (icons.some(icon => /ans-job-icon-clear|未完成/.test([icon.className, icon.getAttribute('aria-label'), icon.getAttribute('title')].filter(Boolean).join(' ')))) return 'pending';
                if (element.classList.contains('ans-job-finished') || icons.length > 0 && icons.every(icon => /ans-job-finished|job-finish|finished|complete|已完成/.test([icon.className, icon.getAttribute('aria-label'), icon.getAttribute('title')].filter(Boolean).join(' ')))) return 'completed';
                if (/未完成|待完成/.test(state)) return 'pending';
                return 'none';
            }
            """);

    public async Task<string> GetDiagnosticAsync()
    {
        if (_container is null) return "无任务容器";
        var container = await _container.EvaluateAsync<System.Text.Json.JsonElement>("""
            element => ({
                nodes: [...element.querySelectorAll('iframe, .ans-job-icon')].map(node => ({
                    tag: node.tagName, cls: node.className, aria: node.getAttribute('aria-label'),
                    title: node.getAttribute('title'), module: node.getAttribute('module'),
                    src: node.getAttribute('src')?.split('?')[0], jobid: node.getAttribute('jobid')
                })),
                scroll: [element, element.parentElement, ...element.querySelectorAll('iframe, div')].filter(node => node && node.scrollHeight > node.clientHeight + 20)
                    .map(node => ({tag:node.tagName,cls:node.className,h:node.clientHeight,sh:node.scrollHeight,top:node.scrollTop}))
            })
            """);
        var frame = await _frame.EvaluateAsync<System.Text.Json.JsonElement>("""
            () => ({url: location.pathname, iframes: [...document.querySelectorAll('iframe')].map(e => ({src:e.src.split('?')[0],cls:e.className})),
                buttons: [...document.querySelectorAll('button,a')].filter(e => /下一|继续|完成|阅读/.test(e.textContent || '')).slice(0,10).map(e => ({tag:e.tagName,cls:e.className,id:e.id})),
                scroll: [...document.querySelectorAll('body,div,main,article')]
                .filter(e => e.scrollHeight > e.clientHeight + 40 && e.clientHeight > 80)
                .slice(0,10).map(e => ({tag:e.tagName,id:e.id,cls:e.className,h:e.clientHeight,sh:e.scrollHeight,top:e.scrollTop}))})
            """);
        return $"container={container}; frame={frame}";
    }

    public bool IsInnerBook => _frame.Url.Contains("/readsvr/book/", StringComparison.OrdinalIgnoreCase);

    public async Task CompleteInnerBookAsync(CancellationToken cancellationToken = default)
    {
        if (!IsInnerBook) return;
        var module = _frame.Page.Frames.FirstOrDefault(frame =>
            frame.Url.Contains("/ananas/modules/innerbook/", StringComparison.OrdinalIgnoreCase))
            ?? throw new PlaywrightException("未找到教材任务模块。");
        var timing = await module.EvaluateAsync<string>(
            "() => window.frameElement?.getAttribute('timing') || ''");
        if (int.TryParse(timing, out var timingSeconds) && timingSeconds > 0)
        {
            var required = TimeSpan.FromSeconds(timingSeconds);
            if (required > MinimumStay) MinimumStay = required;
        }
        var target = await module.EvaluateAsync<string>("() => window.frameElement?.getAttribute('end') || ''");
        if (!int.TryParse(target, out var targetPage) || targetPage <= 0)
            throw new PlaywrightException("教材未提供有效的目标阅读页。");

        while (ActiveTime < MinimumStay)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(250, cancellationToken);
        }
        await _frame.EvaluateAsync("(page) => new Promise(resolve => require(['reader'], reader => { reader.goPage(page, 5); resolve(); }))", targetPage)
            .WaitAsync(cancellationToken);

        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 15_000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completed = await module.EvaluateAsync<bool>("() => window.frameElement?.parentElement?.classList.contains('ans-job-finished') === true");
            if (completed)
            {
                IsCompleted = true;
                return;
            }
            await Task.Delay(250, cancellationToken);
        }
        throw new TimeoutException($"已阅读到教材目标页 {targetPage}，但平台尚未确认任务完成。");
    }

    public async Task ReadRequirementsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _activeTimer.Start();
        if (_container is not null)
        {
            var jobId = await _container.EvaluateAsync<string?>(
                "element => element.querySelector('iframe')?.getAttribute('jobid')");
            _isJob = !string.IsNullOrWhiteSpace(jobId);
        }
        var texts = new System.Collections.Generic.List<string>();
        if (_container is not null)
        {
            texts.Add(await _container.EvaluateAsync<string>("""
                element => {
                    const scope = element.closest('.ans-attach-ct')?.parentElement || element;
                    return [scope, ...scope.querySelectorAll('[class*=tip], [class*=notice], [class*=desc], [class*=title]')]
                        .map(node => node.innerText || '').join('\n');
                }
                """));
            texts.Add(await _container.Page.Locator("body").InnerTextAsync());
        }
        var frames = _frame.Page.Frames.Where(frame =>
        {
            for (var current = frame; current is not null; current = current.ParentFrame)
                if (current == _frame) return true;
            return false;
        });
        foreach (var frame in frames)
        {
            try
            {
                var text = await frame.EvaluateAsync<string>("""
                    () => [...document.querySelectorAll('p, li, .tip, .tips, .notice, .prompt, .instruction, .requirement, [class*=tip], [class*=notice]')]
                        .map(node => node.innerText?.trim()).filter(text => text && text.length < 500).join('\n')
                    """);
                texts.Add(text);
            }
            catch (PlaywrightException) { }
        }
        var requirementLines = texts.SelectMany(text => text.Split('\n'))
            .Where(line => line.Length < 300 && ReadingRequirement.GetMinimumStay(line) is not null)
            .Distinct().ToArray();
        InstructionText = string.Join('\n', requirementLines);
        MinimumStay = ReadingRequirement.GetMinimumStay(InstructionText) ?? TimeSpan.Zero;
        if (_container is not null)
        {
            var instruction = _container.Locator(
                ".tip, .tips, .notice, .prompt, .instruction, .requirement, [class*=tip], [class*=notice], [class*=require], [class*=desc]")
                .Filter(new LocatorFilterOptions
                {
                    HasTextRegex = new System.Text.RegularExpressions.Regex("停留|阅读|浏览|学习|完成|秒|分钟"),
                    HasNotTextRegex = new System.Text.RegularExpressions.Regex("Hi,|课程章节详情|任务点中")
                }).First;
            HasInstructionRegion = await instruction.CountAsync() > 0 && await instruction.IsVisibleAsync();
        }
    }

    public async Task<string> ReadVisualRequirementsAsync(
        Func<byte[], CancellationToken, Task<string?>> recognizeAsync,
        CancellationToken cancellationToken = default)
    {
        if (_container is null || !HasInstructionRegion) return string.Empty;
        var image = await _container.ScreenshotAsync(new LocatorScreenshotOptions
        {
            Type = ScreenshotType.Png,
            Timeout = 15_000
        }).WaitAsync(cancellationToken);
        var text = await recognizeAsync(image, cancellationToken);
        if (string.IsNullOrWhiteSpace(text)) return InstructionText;
        var requirement = ReadingRequirement.GetMinimumStay(text);
        if (requirement is not null && requirement > MinimumStay)
        {
            MinimumStay = requirement.Value;
            InstructionText = string.Join('\n', text.Split('\n').Where(line => ReadingRequirement.GetMinimumStay(line) is not null).Distinct());
        }
        return InstructionText;
    }

    public async Task ScrollToEndAsync(CancellationToken cancellationToken = default)
    {
        // 普通文本任务不一定有文档阅读器；优先滚动真正的滚动容器，逐屏触发页面自己的阅读回调。
        var timer = Stopwatch.StartNew();
        var lastProgress = 0L;
        var previousPosition = -1.0;
        var scrollTimeout = Math.Max(60_000, MinimumStay.TotalMilliseconds + 30_000);
        var reachedEnd = false;
        while (timer.ElapsedMilliseconds < scrollTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await _frame.EvaluateAsync<double[]>("""
                () => {
                    const root = document.scrollingElement || document.documentElement;
                    const candidates = [root, ...document.querySelectorAll('.fileBox, .ans-cc, .chapterContent, .content, article, main, div')];
                    const target = candidates.find(element => element.scrollHeight > element.clientHeight + 40 &&
                        element.clientHeight > 80 && getComputedStyle(element).overflowY !== 'hidden') || root;
                    const before = target.scrollTop;
                    const step = Math.max(200, target.clientHeight * 0.8);
                    target.scrollTop = Math.min(target.scrollTop + step, target.scrollHeight);
                    if (target === root) window.scrollTo({ top: target.scrollTop, behavior: 'instant' });
                    else {
                        target.dispatchEvent(new Event('scroll', { bubbles: true }));
                        window.dispatchEvent(new Event('scroll'));
                    }
                    return [before, target.scrollTop, target.scrollHeight - target.scrollTop - target.clientHeight];
                }
                """).WaitAsync(cancellationToken);
            if (state[1] > previousPosition + 1 || state[2] > 40)
                lastProgress = timer.ElapsedMilliseconds;
            previousPosition = state[1];
            if (state[2] <= 40 && timer.ElapsedMilliseconds - lastProgress >= 1_200)
            {
                reachedEnd = true;
                break;
            }
            if (timer.ElapsedMilliseconds - lastProgress >= 8_000)
                break;
            await Task.Delay(450, cancellationToken);
        }

        if (!reachedEnd)
            throw new TimeoutException("尚未确认内容浏览到底，已停止本章。");

        // 无 jobid 的附件（测验卡里挂的课本预览）不是任务点，直接放行去做题；
        // 有 jobid 的独立文档任务仍必须等平台确认完成。
        if (!_isJob)
        {
            IsCompleted = await ReadTaskStateAsync() == "completed";
            return;
        }

        timer.Restart();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await ReadTaskStateAsync();
            if (state == "completed")
            {
                IsCompleted = true;
                return;
            }
            if (state == "pending" && timer.ElapsedMilliseconds >= 10_000)
                throw new TimeoutException("平台明确标记文档任务点未完成，已停止本章。");
            if (state != "pending" && ActiveTime >= MinimumStay)
                return;
            await Task.Delay(250, cancellationToken);
        }
    }
}
