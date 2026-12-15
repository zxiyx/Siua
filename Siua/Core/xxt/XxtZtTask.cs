using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>学习通“速课/专题”任务：打开翻页页并按人类节奏翻到任务阈值。</summary>
public sealed class XxtZtTask
{
    private readonly ILocator _container;

    public XxtZtTask(ILocator container)
    {
        _container = container;
    }

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (await IsCompletedAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
            return;

        var iframe = _container.Locator("iframe").First;
        var element = await iframe.ElementHandleAsync().WaitAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new PlaywrightException("无法获取专题附件元素。");
        IFrame moduleFrame;
        try
        {
            moduleFrame = await element.ContentFrameAsync().WaitAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new PlaywrightException("无法进入专题附件。");
        }
        finally
        {
            await element.DisposeAsync().ConfigureAwait(false);
        }
        await XxtPageResolver.WaitForFrameContentAsync(moduleFrame, iframe).WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        IFrame? viewer = null;
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            viewer = FindViewer(moduleFrame);
            if (viewer is not null) break;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        if (viewer is null)
            throw new TimeoutException("未找到专题翻页页面。");

        var total = 0;
        for (var attempt = 0; attempt < 40 && total <= 0; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            total = await viewer.EvaluateAsync<int>("""
                () => {
                    if (typeof swiper !== 'undefined' && swiper && swiper.slides)
                        return swiper.slides.length;
                    return document.querySelectorAll('.swiper-slide').length;
                }
                """).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (total <= 0) await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        if (total <= 0)
            throw new TimeoutException("专题页面没有识别到可翻页内容。");

        // 平台在阅读进度达到 80% 时提交 joburl；逐页翻到最后一页即可触发。
        var target = Math.Max(1, (int)Math.Ceiling(total * 0.8));
        for (var page = 1; page < target; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await viewer.EvaluateAsync("""
                () => {
                    if (typeof swiperNext === 'function') { swiperNext(); return; }
                    const next = document.querySelector('.Page a.next');
                    if (next) next.click();
                }
                """).WaitAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(Random.Shared.Next(700, 1300), cancellationToken).ConfigureAwait(false);
            if (await IsCompletedAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
                return;
        }

        var confirm = Stopwatch.StartNew();
        while (confirm.Elapsed < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsCompletedAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
                return;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("专题已翻到任务阈值，但平台尚未确认任务完成。");
    }

    private static IFrame? FindViewer(IFrame frame)
    {
        foreach (var child in frame.ChildFrames)
        {
            if (child.Url.Contains("screen/vclass/view", StringComparison.OrdinalIgnoreCase) ||
                child.Url.Contains("vclass/page/view", StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }

            var nested = FindViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private Task<bool> IsCompletedAsync() => _container.EvaluateAsync<bool>(
        "element => element.classList.contains('ans-job-finished') || " +
        "!!element.querySelector('.ans-job-finished')");
}
