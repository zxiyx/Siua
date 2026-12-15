using System;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>解析学习通页面中的文档任务。</summary>
public sealed class XxtDocumentResolver
{

    private readonly ILocator _container;

    public XxtDocumentResolver(ILocator container)
    {
        _container = container;
    }

    public async Task<XxtDocument?> ResolveAsync(bool requireDocument = false)
    {
        var outerFrame = await GetRequiredContentFrameAsync(_container.Locator("iframe").First);
        var documentContainer = outerFrame.Locator("#docContainer");
        if (requireDocument)
        {
            await documentContainer.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        }
        else if (await documentContainer.CountAsync() == 0)
        {
            var readableFrame = await FindReadableFrameAsync(outerFrame);
            if (readableFrame is null) return null;
            return new XxtDocument(readableFrame, false, _container);
        }

        var documentFrame = await GetRequiredContentFrameAsync(outerFrame.Locator("#panView").Last);
        return new XxtDocument(documentFrame, false, _container);
    }

    private static async Task<IFrame?> FindReadableFrameAsync(IFrame frame, int depth = 0)
    {
        await frame.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        var hasReadableContent = await frame.EvaluateAsync<bool>("""
                () => {
                    const text = document.body?.innerText?.trim() || '';
                    const root = document.scrollingElement || document.documentElement;
                    const scrollable = root.scrollHeight > root.clientHeight + 40 ||
                        [...document.querySelectorAll('div, article, main, section')].some(element =>
                            element.scrollHeight > element.clientHeight + 80 && element.clientHeight > 80);
                    const reader = document.querySelector(
                        '.reader, .bookReader, .book-content, .bookContent, .chapterContent, .page-content, .text-content');
                    return (text.length > 20 && scrollable) || reader !== null;
                }
                """);
        if (hasReadableContent) return frame;
        if (depth >= 4) return null;

        var frames = frame.Locator("iframe");
        var count = await frames.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var locator = frames.Nth(index);
            var element = await locator.ElementHandleAsync();
            IFrame? child;
            try { child = element is null ? null : await element.ContentFrameAsync(); }
            finally { if (element is not null) await element.DisposeAsync(); }
            if (child is null) continue;
            try
            {
                var readable = await FindReadableFrameAsync(child, depth + 1);
                if (readable is not null) return readable;
            }
            catch (PlaywrightException)
            {
                // 跨域子框架无法读取时继续探测其它正文框架。
            }
        }
        return null;
    }

    public async Task<bool> HasDocumentContainerAsync()
    {
        var frame = await GetRequiredContentFrameAsync(_container.Locator("iframe").First);
        return await frame.Locator("#docContainer").CountAsync() > 0;
    }

    private static async Task<IFrame> GetRequiredContentFrameAsync(ILocator locator)
    {
        await locator.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        var element = await locator.ElementHandleAsync()
            ?? throw new PlaywrightException("无法获取附件 iframe 元素。");
        IFrame frame;
        try { frame = await element.ContentFrameAsync() ?? throw new PlaywrightException("无法进入附件 iframe。"); }
        finally { await element.DisposeAsync(); }
        await XxtPageResolver.WaitForFrameContentAsync(frame, locator);
        return frame;
    }
}
