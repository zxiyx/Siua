using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>封装学习通章节测试的题目加载与提交操作。</summary>
public sealed class XxtChapterTest
{
    // 阅读理解组题（题型 15）外层容器会包含多道子题的 .TiMu；只处理叶子题目。
    internal const string LeafQuestionSelector = "div.TiMu:not(:has(div.TiMu))";
    private const string FlattenedQuestionSelector =
        "div.TiMu:not([data='15']):not([data='20']), " +
        "div.TiMu[data='15'] .readCompreHensionItem, " +
        "div.TiMu[data='20'] .B-answer-ct";
    private readonly ILocator _container;
    private readonly List<XxtQuestion> _questions = [];
    private IFrame? _testFrame;
    private string[] _questionKeys = [];
    private string _questionSelector = LeafQuestionSelector;

    public XxtChapterTest(ILocator container)
    {
        _container = container;
    }

    public IReadOnlyList<XxtQuestion> Questions => _questions;
    public bool IsCompleted { get; private set; }
    public string SubmissionStatus { get; private set; } = string.Empty;
    public bool HasQuestion => _questions.Count > 0;
    // 跳过已完成测验时写入日志，便于与课程页任务点状态核对。
    public string SourceUrl { get; private set; } = string.Empty;

    /// <summary>查找试卷内所有可播放的音频目标，供实时字幕方案逐条播放识别。</summary>
    public async Task<IReadOnlyList<XxtAudioTarget>> DiscoverSharedAudiosAsync(
        CancellationToken cancellationToken = default)
    {
        if (_testFrame is null) return [];
        return await XxtAudioPlayer.DiscoverTargetsAsync(
            _testFrame.Locator("body"), cancellationToken, "div.TiMu.newTiMu");
    }

    public async Task<IReadOnlyList<string>> GetAudioSourcesAsync(CancellationToken cancellationToken = default)
    {
        if (_testFrame is null) return [];
        cancellationToken.ThrowIfCancellationRequested();
        var sources = new List<string>(await _testFrame.EvaluateAsync<string[]>("""
            () => [...document.querySelectorAll('audio')].flatMap(audio => {
                const sources = [];
                if (audio.currentSrc || audio.src) sources.push(audio.currentSrc || audio.src);
                for (const source of audio.querySelectorAll('source[src]')) sources.push(source.src);
                return sources;
            }).filter((url, index, all) => url && all.indexOf(url) === index)
            """));

        // 课文音频在 audioplay 子 iframe 内，直接查测试页的 audio 会漏掉。
        var audioFrames = _testFrame.Locator(
            "iframe.ans-insertaudio-module, iframe[src*='audioplay'], iframe[src*='audio']");
        var count = await audioFrames.CountAsync();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var iframe = audioFrames.Nth(index);
            var handle = await iframe.ElementHandleAsync();
            IFrame? frame;
            try { frame = handle is null ? null : await handle.ContentFrameAsync(); }
            finally { if (handle is not null) await handle.DisposeAsync(); }
            if (frame is null)
                continue;
            try
            {
                await XxtPageResolver.WaitForFrameContentAsync(frame, iframe);
                var nested = await frame.EvaluateAsync<string[]>("""
                    () => [...document.querySelectorAll('audio')].flatMap(audio => {
                        const sources = [];
                        if (audio.currentSrc || audio.src) sources.push(audio.currentSrc || audio.src);
                        for (const source of audio.querySelectorAll('source[src]')) sources.push(source.src);
                        return sources;
                    }).filter((url, index, all) => url && all.indexOf(url) === index)
                    """);
                sources.AddRange(nested);
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return sources.Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<string> GetReadableQuestionTextAsync(CancellationToken cancellationToken = default)
    {
        if (_testFrame is null) throw new PlaywrightException("章节测试尚未加载，无法读取题目。");
        cancellationToken.ThrowIfCancellationRequested();
        var region = _testFrame.Locator("div#ZyBoom");
        if (await region.CountAsync() != 1 ||
            await region.Locator(_questionSelector).CountAsync() != _questions.Count)
            region = _testFrame.Locator("div#ZyBottom");
        var text = await region.InnerTextAsync();
        return string.Join('\n', text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
    }

    public async Task<byte[]> CaptureRegionAsync(CancellationToken cancellationToken = default)
    {
        if (_testFrame is null)
            throw new PlaywrightException("章节测试尚未加载，无法截图。");
        var region = _testFrame.Locator("div#ZyBoom");
        // 新页面的 ZyBoom 包含完整试卷；旧版页面仍使用 ZyBottom。
        if (await region.CountAsync() != 1 ||
            await region.Locator(_questionSelector).CountAsync() != _questions.Count)
            region = _testFrame.Locator("div#ZyBottom");
        return await ChapterRegionCapture.CaptureAsync(_testFrame, region, cancellationToken);
    }

    public async Task SubmitAnswerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testFrame is null)
        {
            throw new PlaywrightException("学习通章节测试尚未加载，无法提交。");
        }
        var submitContainer = _testFrame.Locator("div.ZY_sub.clearfix");
        ILocator submitButton = submitContainer.Locator("a.btnSubmit").First;
        if (await submitButton.CountAsync() == 0 || !await submitButton.IsVisibleAsync())
            submitButton = _testFrame.Locator("a.Btn_blue_1[onclick*=btnBlueSubmit]").First;
        if (await submitButton.CountAsync() == 0 || !await submitButton.IsVisibleAsync())
        {
            throw new PlaywrightException("学习通章节测试没有找到可见的提交按钮。");
        }
        await submitButton.ClickAsync();
    }

    public async Task<bool> ConfirmSubmissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testFrame is null) return false;
        var confirm = _testFrame.Locator("div.con03 a.bluebtn[onclick*=submitCheckTimes]").First;
        if (await confirm.CountAsync() == 0) return false;
        try
        {
            await confirm.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 3_000 });
        }
        catch (TimeoutException)
        {
            // 新模板确认弹窗渲染在主页面，测试 iframe 内只剩隐藏模板，交给页面级兜底。
            return false;
        }
        await confirm.ClickAsync();
        return true;
    }

    public async Task LoadQuestionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _questions.Clear();
        var frame = await GetRequiredContentFrameAsync(
            _container.Locator("iframe").First,
            cancellationToken);
        var innerFrame = await GetRequiredContentFrameAsync(
            frame.Locator("iframe").First,
            cancellationToken);
        _testFrame = innerFrame;
        SourceUrl = innerFrame.Url;

        SubmissionStatus = await ReadSubmissionStatusAsync(innerFrame);
        IsCompleted = SubmissionStatus.Length > 0;
        if (IsCompleted)
        {
            return;
        }

        // 题目容器不依赖 radiusBG/CeYan/form 包装（实测旧样式页面不满足该假设），
        // 直接在测试 iframe 内定位题目。
        var questionLocators = _testFrame.Locator(LeafQuestionSelector);
        if (await questionLocators.CountAsync() == 0)
        {
            // 兼容没有嵌套子题的旧页面。
            _questionSelector = "div.TiMu";
            questionLocators = _testFrame.Locator(_questionSelector);
        }
        try
        {
            await questionLocators.First.WaitForAsync(new() { Timeout = 120_000 });
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("章节测试题目未在限定时间内出现。诊断信息：" +
                await DumpDiagnosticsAsync(innerFrame));
        }
        _questionKeys = await ReadQuestionKeysAsync(questionLocators);
        var count = await questionLocators.CountAsync();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var question = questionLocators.Nth(index);
            var type = await question.GetAttributeAsync("data");
            if (type == "15")
            {
                await AddReadingComprehensionQuestionsAsync(question, cancellationToken);
            }
            else if (type == "20")
            {
                await AddSharedOptionQuestionsAsync(question, cancellationToken);
            }
            else
            {
                _questions.Add(new XxtQuestion(question));
            }
        }

        // 组题会展开成多个 XxtQuestion；校验和整卷模式必须使用同一层级的定位器。
        var flattened = _testFrame.Locator(FlattenedQuestionSelector);
        var flattenedCount = await flattened.CountAsync();
        if (flattenedCount == _questions.Count)
        {
            _questionSelector = FlattenedQuestionSelector;
            _questionKeys = await ReadQuestionKeysAsync(flattened);
        }
        else if (count != _questions.Count)
        {
            throw new PlaywrightException(
                $"章节测试题目层级与解析结果不一致：顶层 {count}，展开后 {_questions.Count}，定位到 {flattenedCount}。");
        }
    }

    private async Task AddReadingComprehensionQuestionsAsync(
        ILocator group,
        CancellationToken cancellationToken)
    {
        var items = group.Locator(".readCompreHensionItem");
        var count = await items.CountAsync();
        if (count == 0)
            throw new PlaywrightException("阅读理解组题没有识别到子题，停止答题。");

        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items.Nth(index);
            var typeInput = item.Locator("input[name='readCompreHension-childType']").First;
            var type = await typeInput.CountAsync() > 0
                ? await typeInput.GetAttributeAsync("value") ?? "0"
                : "0";
            var indexText = await item.Locator("i.index").First.InnerTextAsync();
            var numberMatch = Regex.Match(indexText, @"\((\d+)\)");
            var number = numberMatch.Success ? numberMatch.Groups[1].Value : (index + 1).ToString();
            var title = (await item.Locator("div.clear").First.InnerTextAsync()).Trim();
            _questions.Add(new XxtQuestion(item, title, number, type));
        }
    }

    private async Task AddSharedOptionQuestionsAsync(
        ILocator group,
        CancellationToken cancellationToken)
    {
        var items = group.Locator(".B-answer-ct");
        var count = await items.CountAsync();
        if (count == 0)
            throw new PlaywrightException("共用选项组题没有识别到子题，停止答题。");

        var sharedOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sharedItems = group.Locator(".mark_letter li");
        var sharedCount = await sharedItems.CountAsync();
        for (var index = 0; index < sharedCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = (await sharedItems.Nth(index).InnerTextAsync()).Trim();
            var match = Regex.Match(text, @"^([A-H])(?:[.．、]|\s)\s*(.+)$");
            if (match.Success)
                sharedOptions[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }

        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items.Nth(index);
            var title = (await item.Locator(".B-tit").First.InnerTextAsync()).Trim();
            var numberMatch = Regex.Match(title, @"\((\d+)\)");
            var number = numberMatch.Success ? numberMatch.Groups[1].Value : (index + 1).ToString();
            _questions.Add(new XxtQuestion(item, title, number, "0", sharedOptions, labelOnly: true));
        }
    }

    private static Task<string[]> ReadQuestionKeysAsync(ILocator questions) => questions.EvaluateAllAsync<string[]>("""
        nodes => nodes.map(node => {
            const normalize = value => (value || '').replace(/\s+/g, ' ').trim();
            const childId = node.querySelector('input[name="readCompreHension-childId"]')?.value || '';
            const childType = node.querySelector('input[name="readCompreHension-childType"]')?.value || '';
            const title = node.querySelector('.Zy_TItle')?.innerText ||
                node.querySelector('.B-tit')?.innerText || node.innerText || '';
            return JSON.stringify([
                node.id, node.getAttribute('data'), normalize(node.className),
                childId, childType, normalize(title).slice(0, 200)
            ]);
        })
        """);

    private static async Task<string> DumpDiagnosticsAsync(IFrame frame)
    {
        try
        {
            var url = frame.Url;
            var body = await frame.EvaluateAsync<string>("""
                () => {
                const q = s => document.querySelectorAll(s).length;
                return JSON.stringify({
                  ready: document.readyState,
                  text: document.body ? document.body.innerText.slice(0, 400).replace(/\n/g, '|') : 'NO_BODY',
                  timu: q('.TiMu'), zyBottom: q('#ZyBottom'), ceYan: q('.CeYan'), radiusBG: q('.radiusBG'),
                  buttons: [...document.querySelectorAll('a,button')].map(b => (b.textContent || '').trim()).filter(t => t && t.length < 20).slice(0, 15),
                  iframes: [...document.querySelectorAll('iframe')].map(f => f.src.slice(0, 100)),
                  html: document.body ? document.body.innerHTML.slice(0, 1500) : ''
                });
                }
                """);
            return $"frameUrl={url}; {body}";
        }
        catch (Exception exception)
        {
            return "诊断转储失败：" + exception.Message;
        }
    }

    public async Task VerifyQuestionListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testFrame is null) throw new PlaywrightException("章节测试尚未加载。");
        var keys = await ReadQuestionKeysAsync(_testFrame.Locator(_questionSelector));
        if (!System.Linq.Enumerable.SequenceEqual(keys, _questionKeys))
            throw new PlaywrightException("章节测试题目数量、顺序或内容发生变化，已停止提交以避免漏题。");
    }

    public static async Task<bool> IsBelowPassingScoreAsync(IPage page)
    {
        var message = page.Locator("#workpop:visible #popcontent");
        return await message.CountAsync() > 0 &&
            (await message.InnerTextAsync()).Replace(" ", "").Trim().TrimEnd('。', '！', '!') == "未达到及格线，请重做";
    }

    public async Task ConfirmRetryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await IsBelowPassingScoreAsync(_container.Page))
            throw new PlaywrightException("未达及格线提示已变化，已停止重做。");
        var popup = _container.Page.Locator("#workpop:visible");
        await popup.Locator("#popok").ClickAsync(new() { Timeout = 5_000 }).WaitAsync(cancellationToken);
        await popup.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 5_000 }).WaitAsync(cancellationToken);
    }

    // false 表示平台明确要求重做；其它未知结果仍按原有逻辑超时停止。
    public async Task<bool> WaitForSubmissionAsync(
        CancellationToken cancellationToken = default, int timeoutMs = 30_000)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testFrame is null)
        {
            throw new PlaywrightException("学习通章节测试尚未加载，无法确认提交结果。");
        }

        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await IsBelowPassingScoreAsync(_container.Page)) return false;
                // 提交可能刷新或替换内层 iframe，不能一直等待旧文档的单一完成标记。
                var outer = await TryGetContentFrameAsync(_container.Locator("iframe").First);
                if (outer is not null)
                {
                    var current = await TryGetContentFrameAsync(outer.Locator("iframe").First) ?? outer;
                    SubmissionStatus = await ReadSubmissionStatusAsync(current);
                    if (SubmissionStatus.Length > 0)
                    {
                        _testFrame = current;
                        IsCompleted = true;
                        return true;
                    }
                }
            }
            catch (PlaywrightException exception) when (
                !_container.Page.IsClosed &&
                (exception.Message.Contains("detached", StringComparison.OrdinalIgnoreCase) ||
                 exception.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase)))
            {
                // 仅重试文档切换期间的失效引用，保留其它错误。
            }
            catch (TimeoutException) when (!_container.Page.IsClosed)
            {
                // 元素计数与取 iframe 句柄之间，旧 iframe 可能刚好被替换。
            }
            await Task.Delay(200, cancellationToken);
        }

        throw new PlaywrightException(
            "已确认提交，但未检测到“已提交”“待批阅”或“已完成”状态。请检查页面提示或网络；已停止以避免重复提交或跳过测试。");
    }

    private static async Task<IFrame?> TryGetContentFrameAsync(ILocator locator)
    {
        if (await locator.CountAsync() == 0)
            return null;
        var handle = await locator.ElementHandleAsync(new LocatorElementHandleOptions { Timeout = 1000 });
        if (handle is null)
            return null;
        try { return await handle.ContentFrameAsync(); }
        finally { await handle.DisposeAsync(); }
    }

    private static Task<string> ReadSubmissionStatusAsync(IFrame frame) => frame.EvaluateAsync<string>("""
        () => {
            const excluded = '.TiMu, .singleQuesId, .Zy_TItle, .Zy_ulTk, .edui-editor, a, button, [role="button"], [contenteditable="true"]';
            const visibleStatus = element => {
                if (element.closest(excluded))
                    return false;
                const style = getComputedStyle(element);
                return style.display !== 'none' && style.visibility !== 'hidden' && element.getClientRects().length > 0;
            };
            // 忽略题干/选项中的同名文字、隐藏模板和“查看已提交作业”等按钮。
            // 待批阅也是提交成功，不能等待教师批阅后才继续学习。
            for (const element of document.querySelectorAll('div, span, p, strong, b, em, h1, h2, h3')) {
                if (!visibleStatus(element) || element.querySelector(excluded)) continue;
                const text = (element.textContent || '').replace(/\s+/g, '');
                const match = text.match(/^(?:(?:本次)?(?:章节测试|测试|作业))?(?:状态[:：]?)?(已提交|提交成功|已完成|已批阅|已批改|待批阅|待批改|等待批阅|待教师批阅)(?:[，,（(]?(?:待批阅|待批改|等待批阅|待教师批阅)[）)]?)?[。！!]?$/);
                if (match) return match[1];
            }
            // selectWorkQuestionYiPiYue is the graded review page; an answer row proves this attempt is submitted.
            if (location.pathname.includes('/work/selectWorkQuestionYiPiYue') &&
                document.querySelector('.TiMu .Py_answer')) return '已提交';
            return [...document.querySelectorAll('.testTit_status_complete')].some(visibleStatus) ? '已完成' : '';
        }
        """);

    private static async Task<IFrame> GetRequiredContentFrameAsync(
        ILocator locator,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await locator.WaitForAsync();
        var element = await locator.ElementHandleAsync()
            ?? throw new PlaywrightException("无法获取测试 iframe 元素。");
        IFrame frame;
        try { frame = await element.ContentFrameAsync() ?? throw new PlaywrightException("无法进入测试 iframe。"); }
        finally { await element.DisposeAsync(); }
        await XxtPageResolver.WaitForFrameContentAsync(frame, locator);
        return frame;
    }
}

/// <summary>表示一道学习通题目及其选择项、填空或文本答题控件。</summary>
public sealed partial class XxtQuestion
{
    private readonly ILocator _container;
    private readonly List<XxtAnswerOption> _answers = [];
    private readonly List<BlankInput> _blanks = [];
    private readonly string? _titleOverride;
    private readonly string? _numberOverride;
    private readonly string? _typeOverride;
    private readonly IReadOnlyDictionary<string, string>? _sharedOptions;
    private readonly bool _labelOnly;
    private readonly List<ILocator> _matchSelects = [];
    private string[] _matchValues = [];
    private string _matchFieldId = string.Empty;

    private sealed record BlankInput(
        ILocator Input,
        bool RequiresEditor,
        string? FieldId = null,
        string? MirrorId = null);

    public XxtQuestion(ILocator container)
    {
        _container = container;
    }

    internal XxtQuestion(
        ILocator container,
        string title,
        string number,
        string type,
        IReadOnlyDictionary<string, string>? sharedOptions = null,
        bool labelOnly = false)
    {
        _container = container;
        _titleOverride = title;
        _numberOverride = number;
        _typeOverride = type;
        _sharedOptions = sharedOptions;
        _labelOnly = labelOnly;
    }

    public string Title { get; private set; } = string.Empty;
    public string Number { get; private set; } = string.Empty;
    public bool AllowsMultipleAnswers { get; private set; }
    public string? QuestionType { get; private set; }
    public bool IsFillInBlank { get; private set; }
    public bool IsTextAnswer { get; private set; }
    public int BlankCount => IsFillInBlank ? _blanks.Count : 0;
    public int TextAnswerInputCount => IsTextAnswer ? _blanks.Count : 0;
    public IReadOnlyList<XxtAnswerOption> Answers => _answers;
    public bool IsMatching { get; private set; }
    public int MatchRowCount => IsMatching ? _matchSelects.Count : 0;
    public IReadOnlyList<string> MatchOptionValues => _matchValues;

    public async Task LoadAnswersAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _answers.Clear();
        _blanks.Clear();
        _matchSelects.Clear();
        _matchValues = [];
        AllowsMultipleAnswers = false;
        IsFillInBlank = false;
        IsTextAnswer = false;
        IsMatching = false;
        if (_titleOverride is not null)
        {
            Title = _titleOverride;
            Number = _numberOverride ?? string.Empty;
        }
        else
        {
            var titleLocator = _container.Locator("div.Zy_TItle.clearfix").First;
            await titleLocator.WaitForAsync();
            Title = await titleLocator.InnerTextAsync();
            var number = titleLocator.Locator("i").First;
            Number = await number.CountAsync() > 0 ? (await number.InnerTextAsync()).Trim() : string.Empty;
        }

        // 学习通题型 2 为填空题。题型字段缺失时再使用题干中的题型提示，
        // 避免把问答题、编辑器工具栏中的输入框当作填空。
        var type = _typeOverride;
        if (type is null)
        {
            var questionType = _container.Locator(
                "input[type=hidden][name^=type i], input[type=hidden][id^=type i], " +
                "input[type=hidden][name^=answertype i], input[type=hidden][id^=answertype i], " +
                "input[type=hidden][name=questionType i]").First;
            type = await questionType.CountAsync() > 0
                ? await questionType.GetAttributeAsync("value")
                : await _container.GetAttributeAsync("data");
        }
        QuestionType = type;
        IsMatching = type == "11" ||
            (string.IsNullOrWhiteSpace(type) && Title.Contains("连线题", StringComparison.Ordinal));
        if (IsMatching)
        {
            await LoadMatchingAsync(cancellationToken);
            return;
        }
        IsFillInBlank = type == "2" ||
            (string.IsNullOrWhiteSpace(type) && Title.Contains("填空题", StringComparison.Ordinal));
        if (IsFillInBlank)
        {
            await LoadBlanksAsync(cancellationToken);
            return;
        }

        // 其它题是一个完整文本答案，不是填空，也不能把编辑器工具栏当成选项。
        // 题型 4 简答题与 8 其它题同为编辑器文本作答。
        IsTextAnswer = type is "8" or "4" ||
            (string.IsNullOrWhiteSpace(type) && Title.Contains("简答题", StringComparison.Ordinal));
        if (IsTextAnswer)
        {
            var scope = _container.Locator(".Zy_ulTk");
            var fields = scope.Locator("textarea[id^=answer]");
            var frames = scope.Locator(".edui-editor-iframeholder iframe, iframe[id^=ueditor_]");
            await frames.First.WaitForAsync();
            if (await fields.CountAsync() != 1 || await frames.CountAsync() != 1)
                throw new PlaywrightException("其它题没有唯一的文本编辑器和答案字段，停止填写。");
            await AddEditorBlankAsync(frames.First, await fields.First.GetAttributeAsync("id"), null, cancellationToken);
            return;
        }

        // 判断题优先按 role=radio 布局解析；部分题库仍渲染成普通 A/B 选项，交给通用逻辑兜底。
        if (type == "3" || Title.Contains("判断题", StringComparison.Ordinal))
        {
            var options = _container.Locator("ul.Zy_ulBottom > li[role=radio]");
            var optionCount = await options.CountAsync();
            if (optionCount == 2)
            {
                for (var index = 0; index < optionCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var option = options.Nth(index);
                    var text = (await option.Locator("label b").First.InnerTextAsync()).Trim();
                    _answers.Add(new XxtAnswerOption(option.Locator("label").First, text, text));
                }
                return;
            }
        }

        if (_labelOnly)
        {
            var labels = _container.Locator(".B-answerCon label");
            var labelCount = await labels.CountAsync();
            for (var index = 0; index < labelCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var label = labels.Nth(index);
                var markerElement = label.Locator("span.num_option").First;
                if (await markerElement.CountAsync() == 0)
                    continue;
                var marker = (await markerElement.GetAttributeAsync("data") ??
                    await markerElement.InnerTextAsync()).Trim().ToUpperInvariant();
                if (marker.Length != 1 || marker[0] is < 'A' or > 'H')
                    continue;
                var text = _sharedOptions is not null && _sharedOptions.TryGetValue(marker, out var shared)
                    ? shared
                    : marker;
                _answers.Add(new XxtAnswerOption(label, marker, text));
            }
            return;
        }

        // 其余未适配题型不能按选择题处理。
        if (!string.IsNullOrWhiteSpace(type) && type is not ("0" or "1" or "3"))
        {
            await DumpUnknownQuestionAsync(type, cancellationToken);
            return;
        }

        AllowsMultipleAnswers = type == "1" || Title.Contains("多选题", StringComparison.Ordinal);

        var answerItems = _container.Locator("li");
        var count = await answerItems.CountAsync();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = answerItems.Nth(index);
            var label = item.Locator("label").First;
            var answer = item.Locator("a").First;
            if (await label.CountAsync() == 0 || await answer.CountAsync() == 0)
            {
                continue;
            }
            AllowsMultipleAnswers |= await item.Locator("input[type=checkbox]").CountAsync() > 0 ||
                                     await item.GetAttributeAsync("qtype") == "1" ||
                                     await item.GetAttributeAsync("role") == "checkbox";
            var marker = item.Locator(".num_option").First;
            var labelText = (await label.InnerTextAsync()).Trim();
            var answerText = (await answer.InnerTextAsync()).Trim();
            if (await marker.CountAsync() > 0)
            {
                var markerText = (await marker.InnerTextAsync()).Trim();
                _answers.Add(type == "3"
                    ? new XxtAnswerOption(label, answerText, answerText)
                    : new XxtAnswerOption(label, markerText, answerText));
            }
            else if (labelText.Length == 1 && labelText[0] is >= 'A' and <= 'H')
            {
                _answers.Add(new XxtAnswerOption(label, labelText, answerText));
            }
            else
            {
                // 兼容旧布局：label 是选项内容、a 是选项字母。
                _answers.Add(new XxtAnswerOption(label, answerText, labelText));
            }
        }
    }

    // 未知题型只写结构诊断，供后续适配；不记录题干正文，避免把课程内容落盘。
    private async Task DumpUnknownQuestionAsync(string? type, CancellationToken cancellationToken)
    {
        try
        {
            var structure = await _container.EvaluateAsync<string>("""
                element => {
                    const tags = [...element.querySelectorAll('input, textarea, li, label, a, iframe')]
                        .slice(0, 80)
                        .map(node => [node.tagName, node.className, node.getAttribute('role'),
                            node.getAttribute('type'), node.getAttribute('name'), node.getAttribute('id')])
                    return JSON.stringify({ cls: element.className, data: element.getAttribute('data'), tags })
                }
                """).WaitAsync(cancellationToken);
            var path = Path.Combine(AppContext.BaseDirectory, "Log", $"QuestionDump-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.AppendAllTextAsync(path,
                $"类型={type}{Environment.NewLine}{structure}{Environment.NewLine}", new UTF8Encoding(false),
                cancellationToken);
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException or IOException)
        {
        }
    }

    private async Task LoadMatchingAsync(CancellationToken cancellationToken)
    {
        var rows = _container.Locator("li.lineOption");
        var rowCount = await rows.CountAsync();
        if (rowCount == 0)
            throw new PlaywrightException("连线题没有识别到待匹配行，停止答题。");

        var firstSelect = rows.First.Locator("select").First;
        await firstSelect.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        _matchValues = await firstSelect.EvaluateAsync<string[]>("""
            select => [...select.options].map(option => option.value)
                .filter(value => value && value.trim().length > 0)
            """);
        if (_matchValues.Length == 0)
            throw new PlaywrightException("连线题下拉框没有可选项，停止答题。");

        for (var index = 0; index < rowCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var select = rows.Nth(index).Locator("select").First;
            if (await select.CountAsync() == 0)
                throw new PlaywrightException($"连线题第 {index + 1} 行没有下拉框，停止答题。");
            _matchSelects.Add(select);
        }

        var field = _container.Locator("input[type=hidden][id^=answer]").First;
        _matchFieldId = await field.CountAsync() > 0
            ? await field.GetAttributeAsync("id") ?? string.Empty
            : string.Empty;

        var leftItems = _container.Locator("ul.firstUlList li:not(.groupTitile)");
        var rightItems = _container.Locator("ul.secondUlList li:not(.groupTitile)");
        var left = new List<string>();
        var right = new List<string>();
        for (var index = 0; index < await leftItems.CountAsync(); index++)
            left.Add((await leftItems.Nth(index).InnerTextAsync()).Trim());
        for (var index = 0; index < await rightItems.CountAsync(); index++)
            right.Add((await rightItems.Nth(index).InnerTextAsync()).Trim());
        Title += $"\n第一组：{string.Join("；", left)}\n第二组：{string.Join("；", right)}" +
            $"\n请按第一组第 1 到第 {rowCount} 项的顺序，从第二组标号 [{string.Join(",", _matchValues)}] 中选择匹配项。";
    }

    public async Task FillMatchingAsync(
        IReadOnlyList<string> values,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMatching || _matchSelects.Count == 0 || values.Count != _matchSelects.Count)
            throw new PlaywrightException(
                $"连线题答案数量不匹配：识别到 {_matchSelects.Count} 行，收到 {values.Count} 个答案。");
        if (values.Any(value => !_matchValues.Contains(value, StringComparer.OrdinalIgnoreCase)))
            throw new PlaywrightException("连线题答案包含不存在的选项标号，停止填写。");

        for (var index = 0; index < _matchSelects.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = values[index].Trim().ToUpperInvariant();
            var error = await _matchSelects[index].EvaluateAsync<string?>("""
                (select, args) => {
                    const view = select.ownerDocument.defaultView;
                    const option = [...select.options].find(item =>
                        item.value.trim().toUpperCase() === args.expected);
                    if (!option) return '连线题下拉框缺少选项 ' + args.expected;
                    const row = select.closest('li.lineOption') || select.closest('.lineOption');
                    if (row && !row.getAttribute('index'))
                        row.setAttribute('index', String(args.index + 1));
                    select.setAttribute('value', option.value);
                    select.value = option.value;
                    if (typeof view.jQuery === 'function') view.jQuery(select).trigger('change');
                    else select.dispatchEvent(new view.Event('change', { bubbles: true }));
                    if (select.value.trim().toUpperCase() !== args.expected)
                        return '连线题第 ' + (args.index + 1) + ' 行选择后状态不一致。';
                    return null;
                }
                """, new { expected, index });
            if (error is not null)
                throw new PlaywrightException(error);
        }

        var syncError = await _container.EvaluateAsync<string?>("""
            element => {
                const view = element.ownerDocument.defaultView;
                if (typeof view.setConnLineAnswer === 'function') {
                    view.setConnLineAnswer();
                    return null;
                }

                const rows = [...element.querySelectorAll('li.lineOption')];
                const answer = rows.map((row, index) => {
                    const select = row.querySelector('select');
                    return {
                        name: row.getAttribute('index') || String(index + 1),
                        content: select?.getAttribute('value') || select?.value || ''
                    };
                });
                const field = element.querySelector('input[type=hidden][id^=answer]');
                if (!field) return '没有找到连线题的答案汇总字段。';
                field.value = JSON.stringify(answer);
                return null;
            }
            """);
        if (syncError is not null)
            throw new PlaywrightException(syncError);

        if (_matchFieldId.Length == 0)
            return;
        var fieldError = await _container.EvaluateAsync<string?>("""
            (element, args) => {
                const field = element.ownerDocument.getElementById(args.fieldId);
                if (!field || typeof field.value !== 'string')
                    return '没有找到连线题的答案汇总字段。';
                const value = field.value.trim();
                if (!value) return '连线题选择后答案汇总字段仍为空，页面可能未同步。';
                return null;
            }
            """, new { fieldId = _matchFieldId });
        if (fieldError is not null)
            throw new PlaywrightException(fieldError);
    }

    private async Task LoadBlanksAsync(CancellationToken cancellationToken)
    {
        var size = _container.Locator("input[type=hidden][name^=tiankongsize]").First;
        int? expectedCount = null;
        if (await size.CountAsync() > 0)
        {
            if (!int.TryParse(await size.GetAttributeAsync("value"), out var count) || count <= 0)
                throw new PlaywrightException("填空题的空格数量字段无效，停止填写。");
            expectedCount = count;
        }

        var blankItems = _container.Locator(".Zy_ulTk .blankItemDiv");
        if (await blankItems.CountAsync() > 0 ||
            (expectedCount.HasValue && await _container.Locator(".Zy_ulTk").CountAsync() > 0))
        {
            if (expectedCount.HasValue)
                await blankItems.Nth(expectedCount.Value - 1).WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Attached
                });

            var count = await blankItems.CountAsync();
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = blankItems.Nth(index);
                var field = item.Locator("textarea[id^=answerEditor]").First;
                var mirror = item.Locator(".InpDIV").First;
                if (await field.CountAsync() > 0)
                {
                    var editorFrame = item.Locator(".edui-editor-iframeholder iframe, iframe[id^=ueditor_]").First;
                    // 未激活的编辑器可能先显示答案预览，点击该空后才创建/显示 iframe。
                    if (!await editorFrame.IsVisibleAsync() && await mirror.IsVisibleAsync())
                        await mirror.ClickAsync();
                    await editorFrame.WaitForAsync();
                    await AddEditorBlankAsync(
                        editorFrame,
                        await field.GetAttributeAsync("id"),
                        await mirror.CountAsync() > 0 ? await mirror.GetAttributeAsync("id") : null,
                        cancellationToken);
                }
                else
                {
                    var before = _blanks.Count;
                    await LoadBlankControlsAsync(item, cancellationToken);
                    if (_blanks.Count != before + 1)
                        throw new PlaywrightException($"填空题第 {index + 1} 个空没有唯一的可填写控件。");
                }
            }
        }
        else
        {
            await LoadBlankControlsAsync(_container, cancellationToken);
        }

        if (expectedCount.HasValue && expectedCount.Value != BlankCount)
            throw new PlaywrightException($"填空题声明 {expectedCount} 个空，但只识别到 {BlankCount} 个答题框，停止填写。");
    }

    private async Task LoadBlankControlsAsync(ILocator scope, CancellationToken cancellationToken)
    {
        // CSS 联合选择器保留 DOM 顺序；只枚举可见编辑区，隐藏的表单 textarea
        // 由 UEditor.sync() 回写，不再作为另一个空格计数。
        var controls = scope.Locator(
            "input[type=text], input:not([type]), textarea, " +
            "[contenteditable=true], [contenteditable=plaintext-only], " +
            ".edui-editor-iframeholder iframe, iframe[id^=ueditor_]");
        var count = await controls.CountAsync();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var control = controls.Nth(index);
            if (!await control.IsVisibleAsync() || !await control.EvaluateAsync<bool>("""
                element => !element.disabled && !element.readOnly &&
                    !element.closest('.Zy_TItle, .edui-toolbar, .edui-editor-toolbarbox, .edui-popup, .edui-dialog, .latex-inline-pop') &&
                    !element.parentElement?.closest('[contenteditable=true], [contenteditable=plaintext-only]')
                """))
            {
                continue;
            }

            var isFrame = await control.EvaluateAsync<bool>("element => element.tagName === 'IFRAME'");
            if (isFrame)
            {
                await AddEditorBlankAsync(control, null, null, cancellationToken);
            }
            else
            {
                var isEditor = await control.EvaluateAsync<bool>(
                    "element => element.isContentEditable && !!element.closest('.edui-editor')");
                _blanks.Add(new BlankInput(control, isEditor));
            }
        }
    }

    private async Task AddEditorBlankAsync(
        ILocator iframe,
        string? fieldId,
        string? mirrorId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = await iframe.ElementHandleAsync();
        IFrame? frame;
        try { frame = handle is null ? null : await handle.ContentFrameAsync(); }
        finally { if (handle is not null) await handle.DisposeAsync(); }
        if (frame is null)
            throw new PlaywrightException("无法进入学习通答题用的富文本编辑器。");

        // 真实 iframe 初始只有 body.view，UE._setup(document) 完成后才能输入。
        await frame.WaitForFunctionAsync("""
            () => document.body?.isContentEditable &&
                Object.values(window.parent.UE?.instants || {}).some(editor =>
                    editor.body === document.body && editor.isReady !== false &&
                    typeof editor.sync === 'function')
            """);
        cancellationToken.ThrowIfCancellationRequested();
        _blanks.Add(new BlankInput(frame.Locator("body"), true, fieldId, mirrorId));
    }

    public async Task FillBlanksAsync(
        IReadOnlyList<string> answers,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFillInBlank || BlankCount == 0 || answers.Count != BlankCount)
        {
            throw new PlaywrightException($"学习通填空题答案数量不匹配：识别到 {BlankCount} 个空，收到 {answers.Count} 个答案。");
        }
        await FillInputsAsync(answers, cancellationToken);
    }

    public async Task FillTextAnswerAsync(string answer, CancellationToken cancellationToken = default)
    {
        if (!IsTextAnswer || TextAnswerInputCount != 1)
            throw new PlaywrightException("学习通其它题没有唯一的文本答题框，停止填写。");
        await FillInputsAsync([answer], cancellationToken);
    }

    private async Task FillInputsAsync(IReadOnlyList<string> answers, CancellationToken cancellationToken,
        bool onlyMismatches = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < answers.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(answers[index]))
            {
                throw new PlaywrightException($"学习通文本答题框第 {index + 1} 个答案为空，停止填写。");
            }
        }

        for (var index = 0; index < _blanks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blank = _blanks[index];
            if (onlyMismatches && await BlankMatchesAsync(blank, answers[index]))
                continue;
            if (blank.RequiresEditor)
            {
                // 同一页面只有一个 UEditor 可见；其余编辑器直接写内容，避免 fill 的可见性检查超时。
                await blank.Input.EvaluateAsync("""
                    (element, answer) => {
                        const view = element.ownerDocument.defaultView;
                        element.focus();
                        element.innerHTML = '';
                        element.textContent = answer;
                        const EventType = view.Event;
                        for (const name of ['input', 'change', 'keyup', 'blur'])
                            element.dispatchEvent(new EventType(name, { bubbles: true }));
                    }
                    """, answers[index]);
            }
            else
            {
                await blank.Input.FillAsync(answers[index]);
            }
            // fill 会触发 input，但部分页面在 change/blur 或 UEditor contentchange
            // 时才保存答案。富文本必须同步并检查真实表单值，不能只改 iframe DOM。
            var error = await blank.Input.EvaluateAsync<string?>("""
                (element, args) => {
                    const view = element.ownerDocument.defaultView;
                    const emit = target => {
                        const EventType = target.ownerDocument.defaultView.Event;
                        for (const name of ['input', 'change', 'blur'])
                            target.dispatchEvent(new EventType(name, { bubbles: true }));
                    };
                    emit(element);
                    element.blur();
                    if (!element.isContentEditable) return null;

                    const views = [view];
                    try { if (view.parent !== view && view.parent.document) views.push(view.parent); }
                    catch { /* 跨域编辑器无法通过父页面访问实例。 */ }
                    const editor = views.flatMap(owner => Object.values(owner.UE?.instants || {}))
                        .find(item => item.body === element || item.body?.contains(element));
                    if (!editor)
                        return args.requiresEditor ? '没有找到答题编辑器的 UEditor 实例，无法同步表单。' : null;
                    if (typeof editor.sync !== 'function')
                        return '答题编辑器不支持同步表单。';
                    editor.fireEvent?.('contentChange');
                    editor.sync();

                    const form = editor.container?.closest('form') || editor.iframe?.closest('form');
                    const owner = editor.container?.ownerDocument || view.parent.document;
                    const field = args.fieldId ? owner.getElementById(args.fieldId)
                        : editor.textarea || (editor.key && form?.elements.namedItem(editor.key));
                    if (!field || typeof field.value !== 'string')
                        return '没有找到答题编辑器对应的表单字段。';
                    emit(field);
                    const normalize = text => text.replace(/\s+/g, ' ').trim();
                    const readText = html => {
                        const decoded = element.ownerDocument.createElement('div');
                        decoded.innerHTML = html;
                        // textContent 不保留 <br> 或段落边界；比较前还原换行。
                        for (const node of decoded.querySelectorAll('br, p, div, li')) {
                            if (node.tagName !== 'BR') node.before('\n');
                            node.after('\n');
                        }
                        return normalize(decoded.textContent || '');
                    };
                    if (readText(field.value) !== normalize(args.answer))
                        return '答题编辑器内容没有正确同步到表单字段。';
                    if (args.mirrorId) {
                        const mirror = owner.getElementById(args.mirrorId);
                        if (!mirror || readText(mirror.innerHTML) !== normalize(args.answer))
                            return '填空编辑器内容没有正确同步到答案预览字段。';
                    }
                    return null;
                }
                """, new
                {
                    answer = answers[index], requiresEditor = blank.RequiresEditor,
                    fieldId = blank.FieldId, mirrorId = blank.MirrorId
                });
            if (error is not null)
            {
                throw new PlaywrightException(error);
            }
            if (onlyMismatches) await Task.Delay(250, cancellationToken);
        }
    }

    public async Task<byte[]> CaptureImageAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 可见性等待与截图共用预算，避免两个步骤各等待 10 秒。
        const int timeout = 10_000;
        var timer = Stopwatch.StartNew();
        // 顶层填空题/文本题只截题干；组题子题没有 .Zy_TItle，直接截自己的容器。
        var target = _titleOverride is not null
            ? _container
            : IsFillInBlank || IsTextAnswer
                ? _container.Locator("div.Zy_TItle.clearfix").First
                : _container;
        await target.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = timeout
        }).WaitAsync(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        var remaining = timeout - timer.Elapsed.TotalMilliseconds;
        if (remaining <= 0)
            throw new TimeoutException("题目可见性等待与截图已超过 10000ms 的总时限。");

        return await target.ScreenshotAsync(new LocatorScreenshotOptions
        {
            Animations = ScreenshotAnimations.Disabled,
            Type = ScreenshotType.Png,
            Timeout = (float)remaining
        }).WaitAsync(cancellationToken);
    }
}

public sealed record XxtAnswerOption(ILocator Target, string Marker, string Text);
