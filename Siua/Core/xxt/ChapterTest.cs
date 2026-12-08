using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>封装学习通章节测试的题目加载与提交操作。</summary>
public sealed class XxtChapterTest
{
    private readonly ILocator _container;
    private readonly List<XxtQuestion> _questions = [];
    private ILocator? _testPanel;
    private IFrame? _testFrame;
    private string[] _questionKeys = [];

    public XxtChapterTest(ILocator container)
    {
        _container = container;
    }

    public IReadOnlyList<XxtQuestion> Questions => _questions;
    public bool IsCompleted { get; private set; }
    public string SubmissionStatus { get; private set; } = string.Empty;
    public bool HasQuestion => _questions.Count > 0;

    public async Task<byte[]> CaptureRegionAsync(CancellationToken cancellationToken = default)
    {
        if (_testFrame is null || _testPanel is null)
            throw new PlaywrightException("章节测试尚未加载，无法截图。");
        var region = _testFrame.Locator("div#ZyBoom");
        // 新页面的 ZyBoom 包含完整试卷；旧版页面仍使用 ZyBottom。
        if (await region.CountAsync() != 1 ||
            await region.Locator("div.TiMu.newTiMu").CountAsync() != _questions.Count)
            region = _testPanel.Locator("form #ZyBottom");
        return await ChapterRegionCapture.CaptureAsync(_testFrame, region, cancellationToken);
    }

    public async Task SubmitAnswerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testPanel is null)
        {
            throw new PlaywrightException("学习通章节测试尚未加载，无法提交。");
        }
        var submitContainer = _testPanel.Locator("div.ZY_sub.clearfix");
        if (await submitContainer.CountAsync() == 0 || !await submitContainer.IsVisibleAsync())
        {
            throw new PlaywrightException("学习通章节测试没有找到可见的提交区域。");
        }
        var submitButton = submitContainer.Locator("a.btnSubmit").First;
        if (await submitButton.CountAsync() == 0 || !await submitButton.IsVisibleAsync())
        {
            throw new PlaywrightException("学习通章节测试没有找到可见的提交按钮。");
        }
        await submitButton.ClickAsync();
    }

    public async Task<IReadOnlyList<XxtAudioTarget>> DiscoverSharedAudiosAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testPanel is null)
            return [];

        return await XxtAudioPlayer.DiscoverTargetsAsync(_testPanel, cancellationToken, "div.TiMu.newTiMu");
    }

    public async Task LoadQuestionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _questions.Clear();
        var frame = await GetRequiredContentFrameAsync(
            _container.Locator("iframe").First,
            cancellationToken);
        var innerFrame = await GetRequiredTestContentFrameAsync(frame, cancellationToken);
        _testFrame = innerFrame;

        SubmissionStatus = await ReadSubmissionStatusAsync(innerFrame);
        IsCompleted = SubmissionStatus.Length > 0;
        _testPanel = innerFrame.Locator("div.radiusBG > div.CeYan");
        if (IsCompleted)
        {
            return;
        }

        var questionsContainer = _testPanel.Locator("form #ZyBottom");
        await questionsContainer.Locator("div.TiMu.newTiMu").First.WaitForAsync();
        var questionLocators = questionsContainer.Locator("div.TiMu.newTiMu");
        _questionKeys = await ReadQuestionKeysAsync(questionLocators);
        var count = await questionLocators.CountAsync();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _questions.Add(new XxtQuestion(questionLocators.Nth(index)));
        }
    }

    private static Task<string[]> ReadQuestionKeysAsync(ILocator questions) => questions.EvaluateAllAsync<string[]>("""
        nodes => nodes.map(node => JSON.stringify([
            node.id, node.getAttribute('data'),
            node.querySelector('.Zy_TItle')?.textContent,
            [...node.querySelectorAll('input[type=hidden][name^=type], input[type=hidden][name^=questionId]')]
                .map(input => [input.name, input.value])
        ]))
        """);

    public async Task VerifyQuestionListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_testPanel is null) throw new PlaywrightException("章节测试尚未加载。");
        var keys = await ReadQuestionKeysAsync(_testPanel.Locator("form #ZyBottom div.TiMu.newTiMu"));
        if (!System.Linq.Enumerable.SequenceEqual(keys, _questionKeys))
            throw new PlaywrightException("章节测试题目数量、顺序或内容发生变化，已停止提交以避免漏题。");
    }

    public static async Task<bool> IsBelowPassingScoreAsync(IPage page)
    {
        var message = page.Locator("#workpop:visible #popcontent");
        if (await message.CountAsync() == 0) return false;
        var text = (await message.First.InnerTextAsync()).Replace(" ", "").Trim().TrimEnd('。', '！', '!');
        // 学习通按课程设置分别使用 tasktips1 / tasktips2 / backdohereV2 三种文案。
        return text is "未达到及格线，请重做" or "很遗憾，未达到及格线，请重做" or "未达到通过标准，请重做";
    }

    public async Task ConfirmRetryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = _container.Page;
        if (!await IsBelowPassingScoreAsync(page))
            throw new PlaywrightException("未达及格线提示已变化，已停止重做。");

        // 点“确定”后平台会把测试 iframe 跳到重做页（backUrl）。先给旧文档打标记并监听导航，
        // 确认新文档加载完成后再重新读题，避免在旧页面上答题或中途被刷新打断。
        var watched = new List<IFrame>();
        if (_testFrame is { IsDetached: false } inner)
        {
            watched.Add(inner);
            if (inner.ParentFrame is { } outer && outer != page.MainFrame) watched.Add(outer);
            try { await inner.EvaluateAsync("() => { window.__siuaRetryPending = true; }"); }
            catch (PlaywrightException) { /* 文档可能已在切换，后续按导航结果等待。 */ }
        }

        var navigating = 0;
        void OnRequest(object? sender, IRequest request)
        {
            try
            {
                if (request.IsNavigationRequest && watched.Contains(request.Frame))
                    Interlocked.Exchange(ref navigating, 1);
            }
            catch (PlaywrightException) { /* Service Worker 等请求没有所属 frame。 */ }
        }

        page.Request += OnRequest;
        try
        {
            var popup = page.Locator("#workpop:visible");
            await popup.Locator("#popok").ClickAsync(new() { Timeout = 5_000 }).WaitAsync(cancellationToken);
            await popup.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 5_000 }).WaitAsync(cancellationToken);

            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 1_500 && Volatile.Read(ref navigating) == 0)
                await Task.Delay(100, cancellationToken);
            if (Volatile.Read(ref navigating) == 1)
                await WaitForRetryPageAsync(cancellationToken);
        }
        finally { page.Request -= OnRequest; }
    }

    private async Task WaitForRetryPageAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 30_000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outer = await TryGetContentFrameAsync(_container.Locator("iframe").First);
                var inner = outer is null ? null : await TryGetTestContentFrameAsync(outer);
                if (inner is { IsDetached: false } && await inner.EvaluateAsync<bool>("""
                        () => !window.__siuaRetryPending && document.readyState !== 'loading' &&
                            !!document.querySelector('div.TiMu.newTiMu, .testTit_status_complete')
                        """))
                    return;
            }
            catch (PlaywrightException) when (!_container.Page.IsClosed) { /* 导航期间旧文档会失效。 */ }
            catch (TimeoutException) when (!_container.Page.IsClosed) { }
            await Task.Delay(200, cancellationToken);
        }
        throw new TimeoutException("已确认重做，但重做页面未在 30 秒内加载出题目，已停止以避免漏题。");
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
                    var current = await TryGetTestContentFrameAsync(outer) ?? outer;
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

    private static async Task<IFrame> GetRequiredTestContentFrameAsync(
        IFrame outerFrame,
        CancellationToken cancellationToken)
    {
        var preferred = outerFrame.Locator("iframe#frame_content").First;
        var target = await preferred.CountAsync().WaitAsync(cancellationToken) > 0
            ? preferred
            : outerFrame.Locator("iframe").First;
        return await GetRequiredContentFrameAsync(target, cancellationToken);
    }

    private static async Task<IFrame?> TryGetTestContentFrameAsync(IFrame outerFrame)
    {
        var preferred = outerFrame.Locator("iframe#frame_content").First;
        var target = await preferred.CountAsync() > 0 ? preferred : outerFrame.Locator("iframe").First;
        return await TryGetContentFrameAsync(target);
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

    private sealed record BlankInput(
        ILocator Input,
        bool RequiresEditor,
        string? FieldId = null,
        string? MirrorId = null,
        ILocator? EditorFrame = null,
        ILocator? Mirror = null);

    public XxtQuestion(ILocator container)
    {
        _container = container;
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

    /// <summary>重做页上每题的上次批改结果；true 对、false 错或半对、null 没有批改标记。</summary>
    public bool? PreviousAttemptCorrect { get; private set; }

    /// <summary>页面当前已选中的选项标号（重做页会保留上次的选择）。</summary>
    public IReadOnlyList<string> PreviousSelection { get; private set; } = [];

    /// <summary>上次已答对的选择题直接保留，不再调用 AI，也不改动选项。</summary>
    public bool CanKeepPreviousAnswer =>
        PreviousAttemptCorrect == true && !IsFillInBlank && !IsTextAnswer && _answers.Count > 0 &&
        PreviousSelection.Count > 0 && (AllowsMultipleAnswers || PreviousSelection.Count == 1);

    /// <summary>上次答错时附加给 AI 的提示，避免重做时原样交回错误答案。</summary>
    public string? RetryHint => PreviousAttemptCorrect != false
        ? null
        : PreviousSelection.Count > 0
            ? $"（提示：本题上次作答“{string.Join(string.Empty, PreviousSelection)}”已被判为错误，请重新分析，不要给出与之完全相同的答案）"
            : "（提示：本题上次作答已被判为错误，请重新分析后作答）";

    public async Task<IReadOnlyList<XxtAudioTarget>> DiscoverAudiosAsync(CancellationToken cancellationToken = default) =>
        await XxtAudioPlayer.DiscoverTargetsAsync(_container, cancellationToken);

    public async Task LoadAnswersAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _answers.Clear();
        _blanks.Clear();
        AllowsMultipleAnswers = false;
        IsFillInBlank = false;
        IsTextAnswer = false;
        PreviousAttemptCorrect = null;
        PreviousSelection = [];
        var titleLocator = _container.Locator("div.Zy_TItle.clearfix").First;
        await titleLocator.WaitForAsync();
        Title = await titleLocator.InnerTextAsync();
        var number = titleLocator.Locator("i").First;
        Number = await number.CountAsync() > 0 ? (await number.InnerTextAsync()).Trim() : string.Empty;
        PreviousAttemptCorrect = await ReadPreviousResultAsync();

        // 学习通题型 2 为填空题。题型字段缺失时再使用题干中的题型提示，
        // 避免把问答题、编辑器工具栏中的输入框当作填空。
        var questionType = _container.Locator(
            "input[type=hidden][name^=type i], input[type=hidden][id^=type i], " +
            "input[type=hidden][name^=answertype i], input[type=hidden][id^=answertype i], " +
            "input[type=hidden][name=questionType i]").First;
        var type = await questionType.CountAsync() > 0
            ? await questionType.GetAttributeAsync("value")
            : await _container.GetAttributeAsync("data");
        QuestionType = type;
        IsFillInBlank = type == "2" ||
            (string.IsNullOrWhiteSpace(type) && Title.Contains("填空题", StringComparison.Ordinal));
        if (IsFillInBlank)
        {
            await LoadBlanksAsync(cancellationToken);
            return;
        }

        // 题型 4 为简答题，题型 8 为其它题：两者均为完整主观文本答案，不是填空，也不能把编辑器工具栏当成选项。
        // 注意：题型 7（计算题）等其余未适配题型必须保持未识别状态，避免误填提交。
        IsTextAnswer = type is "4" or "8" ||
            (string.IsNullOrWhiteSpace(type) && Title.Contains("简答题", StringComparison.Ordinal));
        if (IsTextAnswer)
        {
            await LoadTextAnswerAsync(cancellationToken);
            return;
        }

        // 其余未适配题型不能按选择题处理。
        if (!string.IsNullOrWhiteSpace(type) && type is not ("0" or "1" or "3"))
            return;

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
                _answers.Add(new XxtAnswerOption(label, (await marker.InnerTextAsync()).Trim(), answerText));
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

        var previous = new List<string>();
        foreach (var option in _answers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ReadSelectedAsync(option) == true)
                previous.Add(option.Marker);
        }
        PreviousSelection = previous;
    }

    // 重做页在每题下方展示“我的答案”和对错图标（marking_dui / marking_cuo）。
    private Task<bool?> ReadPreviousResultAsync() => _container.EvaluateAsync<bool?>("""
        node => {
            const root = node.closest('.singleQuesId') || node;
            const box = root.querySelector('.newAnswerBx');
            if (!box) return null;
            if (box.querySelector('.marking_cuo, .marking_bandui, .marking_bdui, .marking_half')) return false;
            if (box.querySelector('.marking_dui')) return true;
            return null;
        }
        """);

    /// <summary>
    /// 把选项状态调整为恰好等于目标答案。重做页会保留上次的选择，而学习通的 addChoice/addMultipleChoice
    /// 会在再次点击时取消选中，所以只点击状态不一致的选项。状态无法读取时沿用原逻辑只点目标项。
    /// </summary>
    public async Task<bool> SelectOptionsAsync(
        Func<XxtAnswerOption, bool> shouldSelect,
        CancellationToken cancellationToken = default)
    {
        var desired = _answers.Select(shouldSelect).ToArray();
        if (!AllowsMultipleAnswers)
        {
            // 单选题与原来“依次点击、最后一项生效”的结果保持一致。
            var last = Array.LastIndexOf(desired, true);
            for (var index = 0; index < desired.Length; index++)
                desired[index] = index == last;
        }
        if (!desired.Contains(true))
            return false;

        for (var index = 0; index < _answers.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = await ReadSelectedAsync(_answers[index]);
            if (selected == desired[index])
                continue;
            // 单选题选中目标即会清除其它项，不能再点旧项（那会打乱状态）。
            if (!desired[index] && (selected is null || !AllowsMultipleAnswers))
                continue;
            await _answers[index].Target.ClickAsync().WaitAsync(cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var states = new bool?[_answers.Count];
            for (var index = 0; index < _answers.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                states[index] = await ReadSelectedAsync(_answers[index]);
            }
            // 读不出任何选中项说明该布局的表单格式无法解析，沿用原逻辑信任点击结果，避免误停。
            if (!states.Contains(true))
                return true;
            var mismatch = -1;
            for (var index = 0; index < states.Length && mismatch < 0; index++)
            {
                if (states[index] is { } state && state != desired[index])
                    mismatch = index;
            }
            if (mismatch < 0)
                return true;
            // 部分页面在 setTimeout 中才回写表单字段，稍等后再确认一次。
            if (attempt == 0)
            {
                await Task.Delay(400, cancellationToken);
                continue;
            }
            throw new PlaywrightException($"选项 {_answers[mismatch].Marker} 的选中状态与答案不一致，已停止提交。");
        }
    }

    private async Task LoadTextAnswerAsync(CancellationToken cancellationToken)
    {
        var ulTk = _container.Locator(".Zy_ulTk");
        var scope = await ulTk.CountAsync().WaitAsync(cancellationToken) > 0 ? ulTk : _container;
        var answerFields = scope.Locator("textarea[id^=answer], textarea[name^=answer]");
        var frames = scope.Locator(".edui-editor-iframeholder iframe, iframe[id^=ueditor_]");
        var editorContainers = scope.Locator(".edui-editor, .edui-editor-iframeholder");

        if (await frames.CountAsync().WaitAsync(cancellationToken) > 0 ||
            await editorContainers.CountAsync().WaitAsync(cancellationToken) > 0)
        {
            var mirror = scope.Locator(".InpDIV").First;
            var hasMirror = await mirror.CountAsync().WaitAsync(cancellationToken) > 0;
            if (hasMirror)
                await ActivateBlankEditorAsync(frames.First, mirror, cancellationToken);
            else
                await frames.First.WaitForAsync().WaitAsync(cancellationToken);

            if (await answerFields.CountAsync().WaitAsync(cancellationToken) != 1 ||
                await frames.CountAsync().WaitAsync(cancellationToken) != 1)
                throw new PlaywrightException("简答题/其它题没有唯一的文本编辑器和答案字段，停止填写。");

            await AddEditorBlankAsync(
                frames.First,
                await answerFields.First.GetAttributeAsync("id"),
                null,
                cancellationToken,
                hasMirror ? mirror : null);
            return;
        }

        var visibleTextareas = await CollectWritableTextareasAsync(answerFields, cancellationToken);
        if (visibleTextareas.Count == 0)
            visibleTextareas = await CollectWritableTextareasAsync(scope.Locator("textarea"), cancellationToken);

        if (visibleTextareas.Count != 1)
            throw new PlaywrightException("简答题/其它题没有唯一的文本答题框，停止填写。");

        var target = visibleTextareas[0];
        _blanks.Add(new BlankInput(target, false, await target.GetAttributeAsync("id")));
    }

    private static async Task<List<ILocator>> CollectWritableTextareasAsync(
        ILocator candidates,
        CancellationToken cancellationToken)
    {
        var results = new List<ILocator>();
        var count = await candidates.CountAsync().WaitAsync(cancellationToken);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = candidates.Nth(index);
            if (!await candidate.IsVisibleAsync().WaitAsync(cancellationToken))
                continue;
            var writable = await candidate.EvaluateAsync<bool>("""
                element => !element.disabled && !element.readOnly &&
                    !element.closest('.Zy_TItle, .edui-toolbar, .edui-editor-toolbarbox, .edui-popup, .edui-dialog, .latex-inline-pop')
                """).WaitAsync(cancellationToken);
            if (writable)
                results.Add(candidate);
        }
        return results;
    }

    private async Task LoadBlanksAsync(CancellationToken cancellationToken)
    {
        var sizes = _container.Locator("input[type=hidden][name^=tiankongsize]");
        var blankItems = _container.Locator(".Zy_ulTk .blankItemDiv");
        var (expectedCount, invalid) = await ReadDeclaredBlankCountAsync(sizes, cancellationToken);
        var itemCount = await blankItems.CountAsync().WaitAsync(cancellationToken);
        if (invalid && !await HasNumberedBlankItemsAsync(blankItems, cancellationToken))
            throw new PlaywrightException("填空题的空格数量字段无效，且没有可确认的连续编号答题区，停止填写。");

        if (itemCount > 0 ||
            (expectedCount.HasValue && await _container.Locator(".Zy_ulTk").CountAsync() > 0))
        {
            if (expectedCount.HasValue)
                await blankItems.Nth(expectedCount.Value - 1).WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Attached
                }).WaitAsync(cancellationToken);

            var count = await blankItems.CountAsync().WaitAsync(cancellationToken);
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = blankItems.Nth(index);
                var fields = item.Locator("textarea[id^=answerEditor]");
                var mirror = item.Locator(".InpDIV").First;
                var fieldCount = await fields.CountAsync().WaitAsync(cancellationToken);
                if (fieldCount > 0)
                {
                    var frames = item.Locator(".edui-editor-iframeholder iframe, iframe[id^=ueditor_]");
                    if (fieldCount != 1)
                        throw new PlaywrightException($"填空题第 {index + 1} 个空有多个提交字段，停止填写。");
                    await ActivateBlankEditorAsync(frames.First, mirror, cancellationToken);
                    if (await frames.CountAsync().WaitAsync(cancellationToken) != 1)
                        throw new PlaywrightException($"填空题第 {index + 1} 个空没有唯一的编辑器，停止填写。");
                    await AddEditorBlankAsync(
                        frames.First,
                        await fields.First.GetAttributeAsync("id"),
                        await mirror.CountAsync() > 0 ? await mirror.GetAttributeAsync("id") : null,
                        cancellationToken, mirror);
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

        if (invalid)
        {
            // 编辑器激活期间可能补齐数量字段或增减答题区，重新核对后再交给答题流程。
            var (updatedCount, _) = await ReadDeclaredBlankCountAsync(sizes, cancellationToken);
            expectedCount = updatedCount;
            if (await blankItems.CountAsync().WaitAsync(cancellationToken) != BlankCount ||
                !await HasNumberedBlankItemsAsync(blankItems, cancellationToken))
                throw new PlaywrightException("填空题答题区在加载期间发生变化，停止填写。");
        }
        if (expectedCount.HasValue && expectedCount.Value != BlankCount)
            throw new PlaywrightException($"填空题声明 {expectedCount} 个空，实际识别到 {BlankCount} 个答题框，停止填写。");
    }

    private static async Task<(int? Count, bool Invalid)> ReadDeclaredBlankCountAsync(
        ILocator fields, CancellationToken cancellationToken)
    {
        var values = await fields.EvaluateAllAsync<string[]>("fields => fields.map(field => field.value)")
            .WaitAsync(cancellationToken);
        int? count = null;
        foreach (var value in values)
        {
            if (!int.TryParse(value, out var candidate) || candidate <= 0) continue;
            if (count.HasValue && count != candidate)
                throw new PlaywrightException("填空题有多个互相冲突的空格数量字段，停止填写。");
            count = candidate;
        }
        return (count, values.Length > 0 && !count.HasValue);
    }

    private static Task<bool> HasNumberedBlankItemsAsync(ILocator items, CancellationToken cancellationToken) =>
        items.EvaluateAllAsync<bool>("""
            items => items.length > 0 && items.every((item, index) => {
                const label = item.querySelector(':scope > .tiankong');
                const number = /^\s*第\s*(\d+)\s*空\s*[:：]?\s*$/.exec(label?.textContent || '');
                return number !== null && Number(number[1]) === index + 1;
            })
            """).WaitAsync(cancellationToken);

    private static async Task ActivateBlankEditorAsync(ILocator frame, ILocator mirror, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 只有当前空的编辑器可见时，通过该空的预览区重新激活。
        if (!await frame.IsVisibleAsync() && await mirror.IsVisibleAsync())
            await mirror.ClickAsync().WaitAsync(cancellationToken);
        await frame.WaitForAsync().WaitAsync(cancellationToken);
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
        CancellationToken cancellationToken,
        ILocator? mirror = null)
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
        _blanks.Add(new BlankInput(frame.Locator("body"), true, fieldId, mirrorId, iframe, mirror));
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
            throw new PlaywrightException("学习通简答题/其它题没有唯一的文本答题框，停止填写。");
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
            if (blank.EditorFrame is not null && blank.Mirror is not null)
                await ActivateBlankEditorAsync(blank.EditorFrame, blank.Mirror, cancellationToken);
            await blank.Input.FillAsync(answers[index]);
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
        // 文本题只截取题干，编辑器工具栏及已有答案不应混入 OCR。
        var target = IsFillInBlank || IsTextAnswer ? _container.Locator("div.Zy_TItle.clearfix").First : _container;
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
