using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Core.Xxt;

/// <summary>解析学习通课程页面中的各类任务点。</summary>
public sealed class XxtPageResolver
{
    private const string MainFrameSelector = "div.course_main > iframe";
    private const string VideoContainerSelector = "div.videoContainer";
    private const string AttachmentContainerSelector = "div.ans-attach-ct:not(.videoContainer)";

    private readonly IPage _page;
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly List<XxtVideo> _videos = [];
    private readonly List<XxtChapterTest> _tests = [];
    private readonly List<XxtDocument> _docs = [];
    private readonly List<XxtZtTask> _ztTasks = [];
    private readonly List<XxtAudio> _audios = [];
    private IFrame? _mainFrame;

    public XxtPageResolver(
        IPage page,
        GlobalSettings settings,
        ILogService logService)
    {
        _page = page;
        _settings = settings;
        _logService = logService;
    }

    public IReadOnlyList<XxtVideo> Videos => _videos;
    public IReadOnlyList<XxtDocument> Docs => _docs;
    public IReadOnlyList<XxtChapterTest> Tests => _tests;
    public IReadOnlyList<XxtZtTask> ZtTasks => _ztTasks;
    public IReadOnlyList<XxtAudio> Audios => _audios;
    public bool HasTest => _tests.Count > 0;
    public bool HasResolutionErrors { get; private set; }
    internal bool LastNavigationSameChapter { get; private set; }
    public bool ReachedCourseEnd { get; private set; }

    internal IFrame MainFrame => _mainFrame ?? throw new InvalidOperationException("章节尚未加载。");

    public async Task<bool> WaitLoadingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _mainFrame = await WaitForStableChapterAsync(cancellationToken, 90_000);
            return true;
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _mainFrame = null;
            await PageErrorDiagnostics.ReportErrorAsync(
                _page,
                _settings,
                _logService,
                "Xxt",
                $"章节内容加载失败：{exception}",
                exception,
                LearningPlatformCatalog.XueXiTong,
                cancellationToken);
            return false;
        }
    }

    public async Task ResolvePageAsync(CancellationToken cancellationToken = default)
    {
        _videos.Clear();
        _docs.Clear();
        _tests.Clear();
        _audios.Clear();
        HasResolutionErrors = false;

        if (_mainFrame is null)
        {
            HasResolutionErrors = true;
            return;
        }

        // 任务点容器由内层卡片脚本异步插入；刚进入章节时数量为 0，此时解析会把有待完成测验的
        // 章节误判为“无任务”。先等容器数量稳定再解析。
        await WaitForAttachmentsStableAsync(cancellationToken);

        var videoContainers = _mainFrame.Locator(VideoContainerSelector);
        var videoCount = await videoContainers.CountAsync();
        for (var index = 0; index < videoCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _videos.Add(new XxtVideo(videoContainers.Nth(index), _settings));
        }

        var attachmentContainers = _mainFrame.Locator(AttachmentContainerSelector);
        var attachmentCount = await attachmentContainers.CountAsync();
        for (var index = 0; index < attachmentCount; index++)
        {
            var container = attachmentContainers.Nth(index);
            var isKnownDocument = false;
            try
            {
                var iframe = container.Locator("iframe").First;
                await iframe.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
                var module = await GetAttachmentModuleAsync(iframe);
                var jobId = await iframe.GetAttributeAsync("jobid");
                if (module is "insertbbs" or "downloadfile")
                {
                    _logService.AddLog(LogLevel.Info, "Xxt", "检测到讨论或下载附件，已略过");
                    continue;
                }

                if (module == "zt")
                {
                    var data = await iframe.GetAttributeAsync("data") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(jobId) && !HasZtJob(data))
                    {
                        _logService.AddLog(LogLevel.Info, "Xxt", "检测到专题附件（无任务点），已略过");
                        continue;
                    }

                    _ztTasks.Add(new XxtZtTask(container));
                    continue;
                }

                var iframeClass = await iframe.GetAttributeAsync("class") ?? string.Empty;
                if (module is "insertaudio" or "audio" ||
                    iframeClass.Contains("ans-insertaudio", StringComparison.OrdinalIgnoreCase))
                {
                    var audioName = await container.GetAttributeAsync("aria-label")
                        ?? await iframe.GetAttributeAsync("name")
                        ?? string.Empty;
                    _audios.Add(new XxtAudio(container, _settings, audioName));
                    continue;
                }

                if (module == "work" || jobId?.StartsWith("work-", StringComparison.OrdinalIgnoreCase) == true)
                {
                    _tests.Add(new XxtChapterTest(container));
                    continue;
                }

                var isDocumentModule = module is "ppt" or "pdf" or "doc" or "document" or "innerbook";
                isKnownDocument = isDocumentModule;
                if (module.Length > 0 && !isDocumentModule)
                {
                    var textDocument = await new XxtDocumentResolver(container).ResolveAsync();
                    if (textDocument is not null)
                        _docs.Add(textDocument);
                    else
                    {
                        HasResolutionErrors = true;
                        _logService.AddLog(LogLevel.Info, "Xxt", $"未支持的附件模块 {module}，任务尚未确认");
                    }
                    continue;
                }

                var documentResolver = new XxtDocumentResolver(container);
                isKnownDocument |= module == "innerbook" || await documentResolver.HasDocumentContainerAsync();
                var document = await documentResolver.ResolveAsync(isKnownDocument && module != "innerbook");
                if (document is not null)
                {
                    _docs.Add(document);
                }
                else if (await ContainsChapterTestAsync(iframe))
                {
                    _tests.Add(new XxtChapterTest(container));
                }
                else
                {
                    HasResolutionErrors = true;
                    _logService.AddLog(LogLevel.Info, "Xxt", "附件中未识别到支持的文档或章节测试，任务尚未确认");
                }
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 已确认的文档失败不能被当成潜在的章节测试；未知附件仍保留保护。
                HasResolutionErrors = true;
                _logService.AddLog(
                    LogLevel.Error,
                    "Xxt",
                    isKnownDocument
                        ? $"文档解析失败，当前任务尚未确认：{exception}"
                        : $"任务点解析失败，当前页面仍有未确认任务：{exception}");
            }
        }

        // 新版 cards 模板的测验 iframe 不在 .ans-attach-ct 容器里（旧识别完全看不到）。
        // 兜底：按内容特征探测所有未被旧路径覆盖的 iframe，命中测验标记就按章节测试处理。
        var sweepFrames = _mainFrame.Locator("iframe");
        var sweepCount = await sweepFrames.CountAsync();
        for (var index = 0; index < sweepCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var iframe = sweepFrames.Nth(index);
            try
            {
                var source = await iframe.GetAttributeAsync("src") ?? string.Empty;
                if (source.Contains("modules/video", StringComparison.OrdinalIgnoreCase) ||
                    source.Contains("modules/download", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var inKnownContainer = await iframe.EvaluateAsync<bool>("e => !!e.closest('.ans-attach-ct, div.videoContainer')");
                if (inKnownContainer)
                {
                    continue;
                }

                if (await ContainsChapterTestAsync(iframe))
                {
                    _logService.AddLog(LogLevel.Info, "Xxt", "新版模板：通过内容探测识别到章节测试");
                    _tests.Add(new XxtChapterTest(iframe.Locator("xpath=..")));
                }
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logService.AddLog(LogLevel.Info, "Xxt", $"章节测试兜底探测跳过一个框架：{exception.Message}");
            }
        }
    }

    private async Task WaitForAttachmentsStableAsync(CancellationToken cancellationToken)
    {
        var attachmentLocator = _mainFrame!.Locator(AttachmentContainerSelector);
        var stableCount = -1;
        var stableReads = 0;
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 15_000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count;
            try
            {
                count = await attachmentLocator.CountAsync();
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException && !_page.IsClosed)
            {
                // 卡片切换会短暂重建 iframe，下一轮重新读取。
                count = -1;
            }

            if (count > 0 && count == stableCount)
            {
                stableReads++;
                if (stableReads >= 5) return;
            }
            else
            {
                stableCount = count;
                stableReads = 0;
            }

            await Task.Delay(200, cancellationToken);
        }

        _logService.AddLog(
            LogLevel.Info,
            "Xxt",
            stableCount > 0
                ? $"任务点容器仍在变化，按当前 {stableCount} 个继续解析"
                : "15 秒内未出现任务点容器，将继续探测测验标签与内容");
    }

    private static async Task<string> GetAttachmentModuleAsync(ILocator iframe)
    {
        var module = await iframe.GetAttributeAsync("module");
        if (!string.IsNullOrWhiteSpace(module))
        {
            return module.Trim().ToLowerInvariant();
        }

        var source = await iframe.GetAttributeAsync("src") ?? string.Empty;
        var path = source.Split('?', '#')[0];
        const string modulePrefix = "/ananas/modules/";
        var start = path.IndexOf(modulePrefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return string.Empty;
        }

        var modulePath = path[(start + modulePrefix.Length)..];
        var end = modulePath.IndexOf('/');
        return (end < 0 ? modulePath : modulePath[..end]).ToLowerInvariant();
    }

    private static bool HasZtJob(string data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        try
        {
            using var document = JsonDocument.Parse(data);
            return new[] { "jobid", "_jobid" }.Any(name =>
                document.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<bool> ContainsChapterTestAsync(ILocator iframe, int depth = 0)
    {
        var element = await iframe.ElementHandleAsync();
        IFrame? frame;
        try { frame = element is null ? null : await element.ContentFrameAsync(); }
        finally { if (element is not null) await element.DisposeAsync(); }
        if (frame is null)
        {
            throw new PlaywrightException("无法进入附件 iframe 以识别章节测试。");
        }

        await WaitForFrameContentAsync(frame, iframe);
        if (await frame.Locator("div.CeYan, div.TiMu, div.testTit_status_complete").CountAsync() > 0)
        {
            return true;
        }

        // 兼容没有模块 URL 的旧页面，但不再把任意附件当作章节测试。
        if (depth < 2)
        {
            var innerFrames = frame.Locator("iframe");
            var count = await innerFrames.CountAsync();
            for (var index = 0; index < count; index++)
            {
                if (await ContainsChapterTestAsync(innerFrames.Nth(index), depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static async Task WaitForFrameContentAsync(IFrame frame, ILocator iframe)
    {
        // iframe 元素已出现并不代表它已离开初始的 about:blank 文档。
        var source = await iframe.GetAttributeAsync("src");
        if (frame.Url == "about:blank" &&
            !string.IsNullOrWhiteSpace(source) &&
            !source.StartsWith("about:", StringComparison.OrdinalIgnoreCase) &&
            !source.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            await frame.WaitForURLAsync(url => url != "about:blank", new FrameWaitForURLOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded
            });
        }

        await frame.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
    }

    public async Task<bool> HasTestTabAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await _page.Locator("span#dct2").CountAsync() > 0;
    }

    public async Task<bool> OpenTestTabAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousFrame = _mainFrame;
        var previousUrl = previousFrame?.Url;
        await _page.Locator("span#dct2").ClickAsync(new() { Timeout = 10_000 });
        _mainFrame = await WaitForStableChapterAsync(cancellationToken, 30_000, previousFrame, previousUrl);
        return _mainFrame.Url.Contains("num=1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>平台提示任务点未完成时，直接打开页面上的待完成测验任务卡。</summary>
    public async Task<bool> OpenPendingTestNodeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (await TryRegisterLoadedTestAsync(cancellationToken, 4))
            return true;

        var previousFrame = _mainFrame;
        var previousUrl = previousFrame?.Url;
        var clicked = await _page.EvaluateAsync<bool>("""
            () => {
                const visible = el => el && el.getClientRects().length > 0;
                const clickable = el => el.closest('a,button,li,[onclick],[role=button]');
                const search = (win, depth) => {
                    let doc;
                    try { doc = win.document; } catch { return false; }
                    const testTab = [...doc.querySelectorAll('a, li, span, div')]
                        .filter(el => {
                            const text = (el.innerText || '').replace(/\s+/g, '');
                            return visible(el) && text.length > 0 && text.length < 80 &&
                                text.includes('章节测验') &&
                                !el.closest('.TiMu, .Zy_TItle, .question, .answer');
                        })
                        .sort((left, right) =>
                            (left.innerText || '').length - (right.innerText || '').length);
                    for (const element of testTab) {
                        const target = clickable(element) ||
                            (element.parentElement && clickable(element.parentElement)) || element;
                        if (!visible(target)) continue;
                        target.click();
                        return true;
                    }
                    const work = doc.querySelector('iframe[src*="modules/work"], iframe[src*="/work/"]');
                    if (work) {
                        const container = work.closest('.ans-attach-ct') || work.parentElement;
                        const target = (work.closest('li,[role=button],[onclick]')) ||
                            (container && clickable(container)) || container || work;
                        if (target && visible(target)) { target.click(); return true; }
                    }
                    if (depth < 5) {
                        for (let i = 0; i < win.frames.length; i++) {
                            if (search(win.frames[i], depth + 1)) return true;
                        }
                    }
                    return false;
                };
                return search(window, 0);
            }
            """);
        if (!clicked)
        {
            await DumpCourseTreeAsync(cancellationToken);
            return false;
        }
        // 点击后 knowledge/cards 可能被重建；必须重新获取主 iframe，不能继续使用旧句柄。
        // 真正题目在 work -> doHomeWorkNew 里加载，出现后直接接管，不等待主 iframe URL 变化。
        if (await TryRegisterLoadedTestAsync(cancellationToken, 40))
            return true;
        try
        {
            // 同一章节内的卡片切换不会改变 chapterId，只比较内容 iframe 的 URL。
            _mainFrame = await WaitForStableChapterAsync(
                cancellationToken, 20_000, previousFrame, previousUrl, null);
            await ResolvePageAsync(cancellationToken);
            if (!HasResolutionErrors && HasTest)
                return true;
            if (await TryRegisterLoadedTestAsync(cancellationToken, 4))
                return true;
            await DumpCourseTreeAsync(cancellationToken);
            return false;
        }
        catch (TimeoutException)
        {
            await DumpCourseTreeAsync(cancellationToken);
            return false;
        }
    }

    private async Task<bool> TryRegisterLoadedTestAsync(
        CancellationToken cancellationToken,
        int attempts = 1)
    {
        if (HasTest)
            return true;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var mainFrame = await TryGetCurrentMainFrameAsync(cancellationToken);
                if (mainFrame is null)
                {
                    await Task.Delay(500, cancellationToken);
                    continue;
                }
                _mainFrame = mainFrame;

                var workFrames = mainFrame.Locator("iframe[src*='modules/work'], iframe[src*='/work/']");
                var count = await workFrames.CountAsync();
                for (var index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var workFrame = workFrames.Nth(index);
                    var workHandle = await workFrame.ElementHandleAsync();
                    IFrame? workContent;
                    try { workContent = workHandle is null ? null : await workHandle.ContentFrameAsync(); }
                    finally { if (workHandle is not null) await workHandle.DisposeAsync(); }
                    if (workContent is null)
                        continue;

                    var innerFrame = workContent.Locator("iframe").First;
                    if (await innerFrame.CountAsync() == 0)
                        continue;
                    var innerHandle = await innerFrame.ElementHandleAsync();
                    IFrame? testContent;
                    try { testContent = innerHandle is null ? null : await innerHandle.ContentFrameAsync(); }
                    finally { if (innerHandle is not null) await innerHandle.DisposeAsync(); }
                    if (testContent is null ||
                        (!testContent.Url.Contains("/work/doHomeWorkNew", StringComparison.OrdinalIgnoreCase) &&
                         !testContent.Url.Contains("/work/selectWorkQuestion", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (await testContent.Locator("div.TiMu, div#ZyBoom, div#ZyBottom").CountAsync() == 0)
                        continue;

                    var container = workFrame.Locator("xpath=ancestor::*[contains(@class,'ans-attach')][1]");
                    if (await container.CountAsync() == 0)
                        container = workFrame.Locator("xpath=..");
                    _tests.Add(new XxtChapterTest(container));
                    _logService.AddLog(LogLevel.Info, "Xxt", "已识别到待完成测验的答题 iframe");
                    return true;
                }
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            await Task.Delay(500, cancellationToken);
        }

        return false;
    }

    private async Task<IFrame?> TryGetCurrentMainFrameAsync(CancellationToken cancellationToken)
    {
        var iframe = _page.Locator(MainFrameSelector).First;
        if (await iframe.CountAsync() == 0)
            return null;
        var handle = await iframe.ElementHandleAsync(new LocatorElementHandleOptions { Timeout = 1000 });
        if (handle is null)
            return null;
        IFrame? frame;
        try { frame = await handle.ContentFrameAsync(); }
        finally { await handle.DisposeAsync(); }
        if (frame is null || frame.IsDetached)
            return null;
        await WaitForFrameContentAsync(frame, iframe);
        return frame;
    }

    // 课程树结构诊断：只记录章节标题与节点属性，供适配选择器。
    private async Task DumpCourseTreeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var tree = await _page.EvaluateAsync<string>("""
                () => JSON.stringify({
                    active: document.querySelector('#coursetree .posCatalog_active')?.id || null,
                    tabs: [...document.querySelectorAll('span[id^=dct]')].map(e => ({
                        id: e.id, cls: e.className, text: (e.innerText || '').trim().slice(0, 20),
                        visible: e.getClientRects().length > 0 })),
                    taskCandidates: [...document.querySelectorAll('a, li, div, span')].filter(el => {
                        const text = (el.innerText || '').replace(/\s+/g, '');
                        return el.getClientRects().length > 0 && text.length < 60 && text.includes('章节测验');
                    }).slice(0, 15).map(el => ({
                        tag: el.tagName, id: el.id, cls: el.className,
                        text: (el.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 50),
                        parent: el.parentElement ? el.parentElement.className : null,
                        onclick: !!el.getAttribute('onclick')
                    })),
                    frames: (() => {
                        const result = [];
                        const walk = (win, depth) => {
                            if (depth > 5) return;
                            for (let index = 0; index < win.frames.length; index++) {
                                try {
                                    const child = win.frames[index];
                                    const doc = child.document;
                                    result.push({
                                        depth,
                                        url: child.location.href.split('?')[0],
                                        workFrames: doc.querySelectorAll('iframe[src*="modules/work"]').length,
                                        testText: /章节测验/.test(doc.body ? doc.body.innerText : '')
                                    });
                                    walk(child, depth + 1);
                                } catch (error) { result.push({ depth, error: String(error).slice(0, 60) }); }
                            }
                        };
                        walk(window, 0);
                        return result;
                    })(),
                    items: [...document.querySelectorAll('#coursetree li')].slice(0, 80).map((li, index) => ({
                        index,
                        id: li.id,
                        cls: li.className,
                        text: (li.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 40),
                        icons: [...li.querySelectorAll('[class*=icon], [class*=job], img')].slice(0, 5)
                            .map(e => e.className || e.getAttribute('src')?.split('/').pop()),
                        hasTest: /测验|测试/.test(li.innerText || '')
                    }))
                })
                """).WaitAsync(cancellationToken);
            var path = Path.Combine(AppContext.BaseDirectory, "Log", $"CourseTree-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.AppendAllTextAsync(path, tree, new UTF8Encoding(false), cancellationToken);
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException or IOException)
        {
        }
    }

    public async Task<bool> ConfirmTestSubmissionAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var popup = _page.Locator("div.maskDiv > div.popDiv.wid440.Marking").First;
        await popup.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.PopupTimeout
        });

        var submitButton = popup.Locator("#popok").First;
        await submitButton.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.PopupTimeout
        });
        cancellationToken.ThrowIfCancellationRequested();
        if (await XxtChapterTest.IsBelowPassingScoreAsync(_page)) return false;
        await submitButton.ClickAsync();
        return true;
    }

    public async Task<bool> NextPageAsync(CancellationToken cancellationToken = default, int timeout = 30_000,
        Action? beforeNavigation = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousChapterIdentity = await GetChapterIdentityAsync();
        if (await IsAtCourseEndAsync())
        {
            _logService.AddLog(LogLevel.Info, "Xxt",
                $"已到课程目录最后一节，结束本次学习（{await DescribeCoursePositionAsync()}）");
            ReachedCourseEnd = true;
            return false;
        }

        var nextButton = _page.Locator("#prevNextFocus > #prevNextFocusNext:visible").First;
        try
        {
            await nextButton.WaitForAsync(new LocatorWaitForOptions { Timeout = timeout }).WaitAsync(cancellationToken);
        }
        catch (TimeoutException exception)
        {
            // 目录可能在等待期间加载完成，重新核实；隐藏按钮本身不足以证明已到末尾。
            if (await IsAtCourseEndAsync())
            {
                _logService.AddLog(LogLevel.Info, "Xxt",
                    $"已到课程目录最后一节，结束本次学习（{await DescribeCoursePositionAsync()}）");
                ReachedCourseEnd = true;
                return false;
            }
            // 新版 knowledge/cards 模板：下一节是 a.nextChapter（可能隐藏在完成任务弹窗中），通过 JS 触发。
            var modernButton = _page.Locator("a.nextChapter").First;
            var previousFrameModern = _mainFrame;
            var previousUrlModern = previousFrameModern?.Url;
            try
            {
                await modernButton.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000, State = WaitForSelectorState.Attached }).WaitAsync(cancellationToken);
                _logService.AddLog(LogLevel.Info, "Xxt", "检测到新版模板，通过 nextChapter 进入下一节");
                cancellationToken.ThrowIfCancellationRequested();
                beforeNavigation?.Invoke();
                await _page.EvaluateAsync("() => { const b = document.querySelector('a.nextChapter'); if (b) b.click(); }");
                await CloseChapterNoticeAsync(cancellationToken);
            }
            catch (TimeoutException modernTimeout) when (modernTimeout != exception)
            {
                throw new TimeoutException("下一节按钮不可用，尚未确认到达课程末尾；请检查页面提示或章节目录。", exception);
            }
            _mainFrame = await WaitForStableChapterAsync(
                cancellationToken, timeout, previousFrameModern, previousUrlModern, previousChapterIdentity);
            return true;
        }

        var previousFrame = _mainFrame;
        var previousUrl = previousFrame?.Url;
        cancellationToken.ThrowIfCancellationRequested();
        if (previousFrame is null &&
            Uri.TryCreate(_page.Url, UriKind.Absolute, out var currentUri) &&
            currentUri.AbsolutePath.EndsWith("/mycourse/stu", StringComparison.OrdinalIgnoreCase))
        {
            throw new TimeoutException(
                "当前位于学习通课程首页（/mycourse/stu），未进入章节学习页；请点进具体章节后再复制课程地址，或在浏览器中手动进入章节页面。");
        }
        _logService.AddLog(LogLevel.Info, "Xxt", "准备进入下一节...");
        beforeNavigation?.Invoke();
        await nextButton.ClickAsync(new LocatorClickOptions { Timeout = timeout });
        await CloseChapterNoticeAsync(cancellationToken);

        // 学习通通过 AJAX 替换 mainid 或只修改内容 iframe 的 src，外层 DOMContentLoaded 不会再次触发。
        _mainFrame = await WaitForStableChapterAsync(
            cancellationToken, timeout, previousFrame, previousUrl, previousChapterIdentity);
        return true;
    }

    private async Task<IFrame> WaitForStableChapterAsync(CancellationToken cancellationToken, int timeout,
        IFrame? previousFrame = null, string? previousUrl = null, string? previousChapterIdentity = null)
    {
        LastNavigationSameChapter = false;
        var timer = Stopwatch.StartNew();
        var chapterReadySince = -1L;
        while (timer.ElapsedMilliseconds < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var iframe = _page.Locator(MainFrameSelector).First;
            if (await iframe.CountAsync() > 0)
            {
                try
                {
                    var element = await iframe.ElementHandleAsync(new LocatorElementHandleOptions { Timeout = 500 });
                    IFrame? frame;
                    try { frame = element is null ? null : await element.ContentFrameAsync(); }
                    finally { if (element is not null) await element.DisposeAsync(); }
                    if (frame is not null && !frame.IsDetached &&
                        (frame != previousFrame || frame.Url != previousUrl))
                    {
                        // 附件或视频 iframe 重建不代表章节已切换；目录当前章节必须真正改变。
                        var chapterIdentity = await GetChapterIdentityAsync();
                        var sameChapter = !string.IsNullOrWhiteSpace(previousChapterIdentity) &&
                            chapterIdentity == previousChapterIdentity;
                        var source = await iframe.GetAttributeAsync("src");
                        var sourceDocument = await iframe.GetAttributeAsync("srcdoc");
                        var isInitialBlank = frame.Url == "about:blank" &&
                            (sourceDocument is not null || (!string.IsNullOrWhiteSpace(source) &&
                             !source.StartsWith("about:", StringComparison.OrdinalIgnoreCase) &&
                             !source.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)));
                        if (!isInitialBlank && await frame.EvaluateAsync<bool>(
                                "() => document.readyState !== 'loading' && document.body !== null && document.body.childNodes.length > 0"))
                        {
                            if (chapterReadySince < 0)
                                chapterReadySince = timer.ElapsedMilliseconds;
                            // DOM 就绪后再观察一小段时间，避免绑定到连续替换中的过渡 iframe。
                            if (timer.ElapsedMilliseconds - chapterReadySince >= 500)
                            {
                                LastNavigationSameChapter = sameChapter;
                                return frame;
                            }
                            await Task.Delay(100, cancellationToken);
                            continue;
                        }
                    }
                }
                catch (Exception exception) when (exception is PlaywrightException or TimeoutException && !_page.IsClosed)
                {
                    // AJAX 替换 iframe 时会短暂失去执行上下文，下一轮读取新控件。
                }
            }
            await Task.Delay(100, cancellationToken);
        }
        throw new TimeoutException(previousFrame is null
            ? "章节内容未在限定时间内完成加载，请检查当前页面。"
            : "已点击下一节，但章节内容未完成切换；已停止以避免重复处理旧章节。");
    }

    public Task<string?> GetChapterIdentityAsync() => _page.EvaluateAsync<string?>("""
        () => {
            const chapter = document.querySelector('#chapterIdid')?.value?.trim() ||
                document.querySelector('#knowledgeid')?.value?.trim() ||
                document.querySelector('#chapterId')?.value?.trim();
            if (chapter) return 'chapter:' + chapter;
            const active = document.querySelector('#coursetree .posCatalog_active')?.id;
            if (active?.startsWith('cur') && active.length > 3) return 'chapter:' + active.slice(3);
            const fromUrl = new URL(location.href).searchParams.get('chapterId') ||
                new URL(location.href).searchParams.get('knowledgeid');
            return fromUrl ? 'chapter:' + fromUrl : null;
        }
        """);

    private Task<bool> IsAtCourseEndAsync() => _page.EvaluateAsync<bool>("""
        () => {
            // 对齐页面 hideChangeBtn：目录最后一个章节 + 最后一张内容卡片。
            // 搜索过滤后的目录和未同步的章节标记不能作为课程末尾依据。
            if (document.querySelector('#searchChapterListByName')?.value?.trim()) return false;
            const items = [...document.querySelectorAll('#coursetree li')];
            const last = items.at(-1)?.querySelector(':scope > .posCatalog_select');
            const chapter = document.querySelector('#chapterIdid')?.value;
            if (!last?.classList.contains('posCatalog_active') || !chapter || last.id !== 'cur' + chapter) return false;
            const lists = [...document.querySelectorAll('.prev_list')];
            if (lists.length && !lists.some(list => list.querySelector(':scope > ul > li:last-child')?.classList.contains('active')))
                return false;
            const buttons = [...document.querySelectorAll('#prevNextFocus > #prevNextFocusNext')];
            return buttons.length > 0 && buttons.every(button =>
                button.getClientRects().length === 0 || getComputedStyle(button).visibility === 'hidden');
        }
        """);

    private Task<string> DescribeCoursePositionAsync() => _page.EvaluateAsync<string>("""
        () => {
            const items = [...document.querySelectorAll('#coursetree li')]
                .map(li => li.querySelector(':scope > .posCatalog_select'))
                .filter(Boolean);
            const index = items.findIndex(sel => sel.classList.contains('posCatalog_active'));
            const title = index >= 0 ? (items[index].innerText || '').replace(/\s+/g, ' ').trim().slice(0, 40) : '';
            return `当前第 ${index + 1}/${items.length} 节：${title}`;
        }
        """);

    private async Task CloseChapterNoticeAsync(CancellationToken cancellationToken = default)
    {
        // 未完成任务弹窗直接终止：InvalidOperationException 不会被上层当瞬时错误重试。
        var jobNotice = _page.Locator("div.popDiv.wid440:visible")
            .Filter(new LocatorFilterOptions { HasText = "当前章节还有任务点未完成" }).First;
        if (await jobNotice.CountAsync() > 0)
        {
            throw new InvalidOperationException("学习通明确提示当前章节任务点未完成，已停止，不再尝试跳章。");
        }

        // 弹窗在限定时间内出现才处理；未出现是正常路径，不用异常表达。
        var popup = _page.Locator("div.popHead > #popHeadFocus");
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < _settings.PopupTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await popup.CountAsync() > 0 && await popup.IsVisibleAsync())
            {
                var nextButton = _page.Locator("div.popBottom > a.jb_btn.nextChapter").First;
                if (await nextButton.CountAsync() > 0 && await nextButton.IsVisibleAsync())
                {
                    await nextButton.ClickAsync();
                }
                return;
            }
            await Task.Delay(100, cancellationToken);
        }
    }

}
