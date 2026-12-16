using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.Core.Xxt;

/// <summary>组织学习通课程任务的完整执行流程。</summary>
public sealed class XxtRunner
{
    private const string LogSource = "Xxt";
    private const int MaxRandomRetries = 5;
    // AI 重做每轮都会重新请求 AI，限制次数以免持续消耗额度。
    private const int MaxAiRetries = 3;

    private readonly IPage _page;
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private string? _lastFailureUrl;
    private int _failureRetries;
    private int _emptyChapterSkips;
    private readonly XxtChapterRecoveryGuard _recoveryGuard = new();
    private readonly HashSet<string> _processedChapterIdentities = new(StringComparer.Ordinal);
    private readonly StringBuilder _chapterTranscript = new();
    private readonly Pix2TextService _ocrService;
    private readonly AiControlService _aiControlService;
    private readonly ILiveCaptionsService? _liveCaptionsService;
    private readonly OverlayInterceptor _overlayInterceptor;
    private readonly AnsweringPolicy _answering;

    public bool CompletedSuccessfully { get; private set; }

    private bool RandomTestActive => _answering.RandomTestActive;
    private bool AnsweringEnabled => _answering.AnsweringEnabled;

    public XxtRunner(
        IPage page,
        GlobalSettings settings,
        ILogService logService,
        Pix2TextService ocrService,
        AiControlService aiControlService,
        ILiveCaptionsService? liveCaptionsService = null)
    {
        _page = page;
        _settings = settings;
        _logService = logService;
        _ocrService = ocrService;
        _aiControlService = aiControlService;
        _liveCaptionsService = liveCaptionsService;
        _overlayInterceptor = new OverlayInterceptor(settings, logService, LearningPlatformCatalog.XueXiTong);
        _answering = new AnsweringPolicy(settings);
    }

    public async Task<ChapterResult> RunAsync(CancellationToken cancellationToken = default)
    {
        CompletedSuccessfully = false;
        XxtChapterContext? chapter = null;
        try
        {
            _chapterTranscript.Clear();
            cancellationToken.ThrowIfCancellationRequested();
            await _page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
            var resolver = new XxtPageResolver(_page, _settings, _logService);
            if (!await resolver.WaitLoadingAsync(cancellationToken))
            {
                return ChapterResult.Failed;
            }

            // 新版 cards iframe 偶发整页空壳：检测到空内容时刷新整页重试（最多 3 次）。
            // 内容出现需要时间（内部 iframe 链式加载），先等待渲染再判定，避免把加载中误判为空壳。
            var shellState = await _page.EvaluateAsync<string?>(@"() => new Promise(resolve => {
                const started = Date.now();
                const frameText = (win, depth) => {
                    let total = 0;
                    try {
                        const d = win.document;
                        if (d && d.body) total += d.body.innerText.length;
                    } catch (e) { return 0; }
                    if (depth < 4) {
                        for (let i = 0; i < win.frames.length; i++) {
                            try { total += frameText(win.frames[i], depth + 1); } catch (e) {}
                        }
                    }
                    return total;
                };
                const check = () => {
                    // 测验内容常在第二层 iframe 里，必须递归所有同源子 frame。
                    const f = document.querySelector('div.course_main iframe');
                    if (f && f.contentWindow && frameText(f.contentWindow, 0) > 0) { resolve('CONTENT'); return; }
                    if (Date.now() - started > 20000) { resolve('EMPTY'); return; }
                    setTimeout(check, 1000);
                };
                check();
            })");
            if (shellState != "EMPTY")
            {
                _emptyChapterSkips = 0;
            }
            if (shellState == "EMPTY")
            {
                _failureRetries = _lastFailureUrl == _page.Url ? _failureRetries + 1 : 1;
                _lastFailureUrl = _page.Url;
                if (_failureRetries >= 3)
                {
                    // 已完成或无任务的章节，超星 cards 页面内容为空：跳到下一节而不是终止。
                    // 连续多章全空才停，防止把风控空页面误当正常章节快速跳过。
                    _emptyChapterSkips++;
                    if (_emptyChapterSkips >= 10)
                    {
                        LogError($"连续{_emptyChapterSkips}个章节无内容，疑似风控拦截，当前任务已停止");
                        return ChapterResult.Failed;
                    }
                    LogInfo($"章节无内容（可能已完成或无任务点），跳到下一节（连续第{_emptyChapterSkips}章）...");
                    var skipChapter = new XxtChapterContext(_page, resolver.MainFrame, cancellationToken);
                    try
                    {
                        if (!await resolver.NextPageAsync(skipChapter.Token, beforeNavigation: () =>
                        {
                            skipChapter.Token.ThrowIfCancellationRequested();
                            skipChapter.StopObserving();
                        }))
                        {
                            CompletedSuccessfully = resolver.ReachedCourseEnd;
                            return ChapterResult.Complete;
                        }
                    }
                    finally { skipChapter.Dispose(); }
                    _lastFailureUrl = null;
                    _failureRetries = 0;
                    await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
                    return ChapterResult.Continue;
                }
                LogInfo($"章节内容加载为空壳，刷新整页重试（第{_failureRetries}次）...");
                await _page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                return ChapterResult.Continue;
            }

            chapter = new XxtChapterContext(_page, resolver.MainFrame, cancellationToken);
            var chapterToken = chapter.Token;
            await resolver.ResolvePageAsync(chapterToken);
            chapterToken.ThrowIfCancellationRequested();
            if (resolver.HasResolutionErrors)
            {
                await LogErrorWithPageAsync("课程任务未能完整解析，已停止以避免漏掉章节测试", cancellationToken: cancellationToken);
                return ChapterResult.Failed;
            }

            var resolvedTestResult = await ProcessResolvedTestsAsync(resolver, chapterToken);
            if (resolvedTestResult != ChapterResult.Continue)
                return resolvedTestResult;

            if (!await ProcessVideosAsync(resolver.Videos, chapterToken))
                return ChapterResult.Failed;
            if (!await ProcessAudiosAsync(resolver.Audios, chapterToken))
                return ChapterResult.Failed;
            if (!await ProcessDocumentsAsync(resolver.Docs, chapterToken))
                return ChapterResult.Failed;
            if (!await ProcessZtTasksAsync(resolver.ZtTasks, chapterToken))
                return ChapterResult.Failed;

            // The test card is a separate outer tab; switch only after task cards.
            if (await resolver.HasTestTabAsync(cancellationToken))
            {
                LogInfo("检测到章节测验标签，切换到测验卡片");
                chapter.StopObserving();
                chapter.Dispose();
                chapter = null;

                if (!await resolver.OpenTestTabAsync(cancellationToken))
                {
                    LogError("章节测验标签切换失败，当前任务已停止");
                    return ChapterResult.Failed;
                }

                chapter = new XxtChapterContext(_page, resolver.MainFrame, cancellationToken);
                var testToken = chapter.Token;
                await resolver.ResolvePageAsync(testToken);
                testToken.ThrowIfCancellationRequested();
                if (resolver.HasResolutionErrors)
                {
                    LogError("章节测验未能完整解析，已停止以避免漏题");
                    return ChapterResult.Failed;
                }

                var tabTestResult = await ProcessResolvedTestsAsync(resolver, testToken);
                if (tabTestResult != ChapterResult.Continue)
                    return tabTestResult;
            }

            var navigationToken = chapter!.Token;
            navigationToken.ThrowIfCancellationRequested();
            var chapterIdentity = await resolver.GetChapterIdentityAsync();
            if (!string.IsNullOrWhiteSpace(chapterIdentity) &&
                _processedChapterIdentities.Contains(chapterIdentity))
            {
                LogError($"检测到同一章节被重复处理（{chapterIdentity}），已停止以避免死循环");
                return ChapterResult.Failed;
            }
            try
            {
                await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, navigationToken);
                if (!await resolver.NextPageAsync(navigationToken, beforeNavigation: () =>
                {
                    navigationToken.ThrowIfCancellationRequested();
                    chapter.StopObserving();
                }))
                {
                    CompletedSuccessfully = resolver.ReachedCourseEnd;
                    return ChapterResult.Complete;
                }
            }
            catch (InvalidOperationException exception) when (
                exception.Message.Contains("任务点未完成", StringComparison.Ordinal))
            {
                return await RecoverPendingTestAsync(resolver, chapterIdentity ?? _page.Url, cancellationToken);
            }
            // 只有真正进入下一节后才把旧章节记为已处理；提交后页面短暂停留不能误判死循环。
            if (!string.IsNullOrWhiteSpace(chapterIdentity) && !resolver.LastNavigationSameChapter)
                _processedChapterIdentities.Add(chapterIdentity);
            _recoveryGuard.Reset();
            _answering.ResetForNextChapter();
            LogInfo("已进入下一节");
            _lastFailureUrl = null;
            _failureRetries = 0;
            await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
            return ChapterResult.Continue;
        }
        catch (Exception exception) when (chapter is { HasChanged: true } && !_page.IsClosed &&
            exception is OperationCanceledException or PlaywrightException or TimeoutException or InvalidOperationException)
        {
            // 结束旧章节，交给主循环重新解析当前页面；不得继续点击旧章节的“下一节”。
            cancellationToken.ThrowIfCancellationRequested();
            LogInfo("检测到章节切换，正在重新加载当前章节...");
            return ChapterResult.Continue;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is PlaywrightException or TimeoutException && !_page.IsClosed)
        {
            // Frame detached、瞬时加载失败等竞态：重试当前章节，最多 3 次后停止。
            _failureRetries = _lastFailureUrl == _page.Url ? _failureRetries + 1 : 1;
            _lastFailureUrl = _page.Url;
            if (_failureRetries >= 3)
            {
                await LogErrorWithPageAsync(
                    $"学习通页面处理失败，已重试{_failureRetries}次，当前任务已停止：{exception}", exception, cancellationToken);
                return ChapterResult.Failed;
            }
            LogInfo($"页面处理出现瞬时错误，第{_failureRetries}次重试当前章节：{exception.Message}");
            try { await _page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded }); }
            catch { /* 刷新失败交给下一轮重试 */ }
            return ChapterResult.Continue;
        }
        finally { chapter?.Dispose(); }
    }

    private async Task<ChapterResult> ProcessResolvedTestsAsync(
        XxtPageResolver resolver,
        CancellationToken cancellationToken)
    {
        if (!resolver.HasTest)
            return ChapterResult.Continue;
        if (!AnsweringEnabled)
        {
            LogError($"检测到章节测验，但{_answering.GetUnavailableReason()}；未作答也未跳过");
            return ChapterResult.Failed;
        }
        return await ProcessTestsAsync(resolver, cancellationToken)
            ? ChapterResult.Continue
            : ChapterResult.Failed;
    }

    private async Task<ChapterResult> RecoverPendingTestAsync(
        XxtPageResolver resolver,
        string recoveryIdentity,
        CancellationToken cancellationToken)
    {
        if (!_recoveryGuard.TryBegin(recoveryIdentity))
        {
            LogError($"同一章节已尝试恢复待完成测验但仍无法继续（{recoveryIdentity}），已停止以避免死循环");
            return ChapterResult.Failed;
        }

        LogInfo("平台提示章节任务点未完成，正在打开待完成的章节测验");
        if (!await resolver.OpenPendingTestNodeAsync(cancellationToken))
        {
            LogError("未找到可打开的待完成章节测验，已停止");
            return ChapterResult.Failed;
        }
        if (!resolver.HasTest)
        {
            LogError("已切换页面但未识别到章节测验，已停止以避免跳过任务");
            return ChapterResult.Failed;
        }

        LogInfo("已接管待完成测验的答题页面");
        var result = await ProcessResolvedTestsAsync(resolver, cancellationToken);
        if (result != ChapterResult.Continue)
            return result;
        LogInfo("待完成测验已处理，将重新检查章节任务状态");
        return ChapterResult.Continue;
    }

    private async Task<bool> ProcessVideosAsync(
        IReadOnlyList<XxtVideo> videos,
        CancellationToken cancellationToken)
    {
        foreach (var video in videos)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_settings.JumpCompleted && await video.IsCompletedAsync())
                    continue;

                LogInfo("播放视频中...");
                await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
                await video.InitializeAsync(cancellationToken);
                var transcript = await video.GetTranscriptAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(transcript))
                    _chapterTranscript.AppendLine(transcript);
                await video.PlayAsync(cancellationToken);

                if (_settings.TryFinishVideo)
                {
                    var finished = await video.TryFinishAsync(cancellationToken);
                    LogInfo(finished
                        ? "操控视频进度成功，视频播放完毕"
                        : "操控视频进度失败，正常播放视频");
                }

                if (!await video.WaitForEndAsync(cancellationToken: cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await LogErrorWithPageAsync("视频结束检测超时，已停止以避免跳过未完成视频", cancellationToken: cancellationToken);
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                LogInfo("播放完毕");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is PlaywrightException or TimeoutException or InvalidOperationException &&
                !_page.IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await LogErrorWithPageAsync($"视频处理失败，已停止以避免跳过未完成视频：{exception}", exception, cancellationToken);
                return false;
            }
        }
        return true;
    }

    private async Task<bool> ProcessAudiosAsync(
        IReadOnlyList<XxtAudio> audios,
        CancellationToken cancellationToken)
    {
        foreach (var audio in audios)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_settings.JumpCompleted && await audio.IsCompletedAsync())
                    continue;

                var label = string.IsNullOrWhiteSpace(audio.DisplayName) ? "录音" : audio.DisplayName;
                LogInfo($"正在播放音频任务：{label}");
                await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
                await audio.InitializeAsync(cancellationToken);

                if (!await audio.PlayToEndAsync(
                        cancellationToken: cancellationToken,
                        handlePopups: () => _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken),
                        onPlaybackStalled: () => _overlayInterceptor.TryDiscoverAndDismissAsync(_page, "学习通音频停滞", cancellationToken)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await LogErrorWithPageAsync("音频结束检测超时，已停止以避免跳过未完成任务", cancellationToken: cancellationToken);
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                LogInfo($"音频任务播放完成：{label}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is PlaywrightException or TimeoutException or InvalidOperationException &&
                !_page.IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await LogErrorWithPageAsync($"音频任务处理失败，已停止：{exception}", exception, cancellationToken);
                return false;
            }
        }
        return true;
    }

    private async Task<bool> ProcessDocumentsAsync(
        IReadOnlyList<XxtDocument> documents,
        CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
            return true;

        LogInfo("检测到文档...");
        foreach (var document in documents)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await document.ReadRequirementsAsync(cancellationToken);
                if (_settings.JumpCompleted && document.MinimumStay == TimeSpan.Zero &&
                    await document.IsCompletedAsync())
                    continue;

                if (document.IsInnerBook)
                {
                    LogInfo($"教材要求至少停留 {document.MinimumStay.TotalSeconds:0} 秒，并阅读到任务目标页");
                    await document.CompleteInnerBookAsync(cancellationToken);
                    LogInfo("教材任务点已完成");
                    continue;
                }

                if (document.MinimumStay == TimeSpan.Zero && document.HasInstructionRegion)
                {
                    LogInfo("正在通过 Pix2Text 补充识别页面阅读要求...");
                    await document.ReadVisualRequirementsAsync(_ocrService.RecognizeAsync, cancellationToken);
                }
                if (document.MinimumStay > TimeSpan.Zero)
                    LogInfo($"页面要求至少停留 {document.MinimumStay.TotalSeconds:0} 秒，将累计停留后检查任务状态");
                LogInfo("完成文档中...");
                await document.ScrollToEndAsync(cancellationToken);
                LogInfo(document.IsCompleted ? "完成文档" : "文档已浏览（无任务点标记）");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException && !_page.IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogError($"文档任务未完成，已停止本章：{exception}{Environment.NewLine}脱敏诊断：{await document.GetDiagnosticAsync()}");
                return false;
            }
        }
        return true;
    }

    private async Task<bool> ProcessZtTasksAsync(
        IReadOnlyList<XxtZtTask> tasks,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0) return true;
        foreach (var task in tasks)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogInfo("检测到专题翻页任务，正在模拟翻页...");
                await task.CompleteAsync(cancellationToken);
                LogInfo("专题翻页任务已完成");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogError($"专题翻页任务未完成，已停止本章：{exception}");
                return false;
            }
        }
        return true;
    }

    private async Task<bool> ProcessTestsAsync(
        XxtPageResolver resolver,
        CancellationToken cancellationToken)
    {
        var totalTests = resolver.Tests.Count;
        var usedLiveCaptions = false;
        try
        {
            for (var testIndex = 0; testIndex < totalTests; testIndex++)
            {
                var chapterTest = resolver.Tests[testIndex];
                if (totalTests > 1)
                    LogInfo($"本节共 {totalTests} 份章节测试，开始处理第 {testIndex + 1}/{totalTests} 份");
                var retries = 0;
                while (true)
                {
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await chapterTest.LoadQuestionsAsync(cancellationToken);
                        if (chapterTest.IsCompleted)
                        {
                            LogInfo($"该章节测试{chapterTest.SubmissionStatus}，无需重复答题（{chapterTest.SourceUrl}）");
                            break;
                        }

                        if (!chapterTest.HasQuestion)
                        {
                            LogError("章节测试尚未完成，但未识别到题目，已停止以避免跳过测试");
                            return false;
                        }

                        if (!await PrepareListeningContextAsync(chapterTest, cancellationToken, () => usedLiveCaptions = true))
                            return false;

                        if (_settings.RegionScreenshot && !RandomTestActive)
                        {
                            if (!await AnswerChapterAsync(chapterTest, cancellationToken))
                                return false;
                            await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
                        }
                        else
                        {
                            for (var index = 0; index < chapterTest.Questions.Count; index++)
                            {
                                if (!await AnswerQuestionAsync(chapterTest.Questions[index], index + 1, cancellationToken))
                                    return false;
                                if (!RandomTestActive)
                                    await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
                            }
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        if (RandomTestActive)
                        {
                            await chapterTest.VerifyQuestionListAsync(cancellationToken);
                            for (var index = 0; index < chapterTest.Questions.Count; index++)
                            {
                                if (!await FillRandomQuestionAsync(chapterTest.Questions[index], index + 1,
                                        cancellationToken, prepare: false))
                                    return false;
                            }
                            // 修补后再只读核对一遍，避免后一道题的回调清空前一道题。
                            await chapterTest.VerifyQuestionListAsync(cancellationToken);
                            for (var index = 0; index < chapterTest.Questions.Count; index++)
                            {
                                try { await chapterTest.Questions[index].VerifyRandomAnswerAsync(cancellationToken); }
                                catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    LogError($"第 {index + 1} 题随机答案最终复核失败，已停止提交：{exception}");
                                    return false;
                                }
                            }
                        }
                        LogInfo("正在提交章节测试...");
                        await chapterTest.SubmitAnswerAsync(cancellationToken);
                        var submitted = await chapterTest.ConfirmSubmissionAsync(cancellationToken);
                        if (!submitted)
                            submitted = await resolver.ConfirmTestSubmissionAsync(cancellationToken);
                        if (submitted)
                        {
                            LogInfo("已确认提交，正在检查提交结果...");
                            submitted = await chapterTest.WaitForSubmissionAsync(cancellationToken);
                        }
                        if (!submitted)
                        {
                            var maxRetries = RandomTestActive ? MaxRandomRetries : MaxAiRetries;
                            if (retries >= maxRetries)
                            {
                                LogError(RandomTestActive
                                    ? $"随机答题重做 {maxRetries} 次后仍未达到及格线，已停止，请手动检查测试"
                                    : $"AI 答题重做 {maxRetries} 次后仍未达到及格线，已停止，请手动检查测试");
                                return false;
                            }
                            await chapterTest.ConfirmRetryAsync(cancellationToken);
                            retries++;
                            LogInfo(RandomTestActive
                                ? $"未达到及格线，正在重新随机答题（第 {retries}/{maxRetries} 次重做）"
                                : $"未达到及格线，正在让 AI 重新答题（第 {retries}/{maxRetries} 次重做，已答对的题保留原答案）");
                            await Task.Delay(500, cancellationToken);
                            continue;
                        }
                        LogInfo($"该章节测试提交成功（{chapterTest.SubmissionStatus}），继续后续任务");
                        await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception) when (
                        exception is PlaywrightException or TimeoutException && !_page.IsClosed)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await LogErrorWithPageAsync($"章节测试控件处理失败，已停止以避免跳过测试：{exception}", exception, cancellationToken);
                        return false;
                    }
                }
            }
        }
        finally
        {
            if (usedLiveCaptions && _settings.AutoStopLiveCaptionsAfterTest && _liveCaptionsService is not null)
            {
                try { await _liveCaptionsService.StopAsync(closeProcess: true); }
                catch { }
            }
        }

        return true;
    }

    private async Task<bool> PrepareListeningContextAsync(
        XxtChapterTest chapterTest,
        CancellationToken cancellationToken,
        Action markLiveCaptionsUsed)
    {
        if (RandomTestActive || !_settings.EnableListeningTranscription) return true;
        if (_liveCaptionsService is null) return true;

        var sharedAudios = await chapterTest.DiscoverSharedAudiosAsync(cancellationToken);
        if (sharedAudios.Count == 0) return true;

        var sharedTranscript = await CaptureTranscriptsAsync(sharedAudios, "试卷共享音频", cancellationToken);
        if (sharedTranscript is null) return false;
        markLiveCaptionsUsed();
        _chapterTranscript.AppendLine("【听力音频识别文本】").AppendLine(sharedTranscript);
        return true;
    }

    private async Task<string?> CaptureTranscriptsAsync(
        IReadOnlyList<XxtAudioTarget> audios,
        string label,
        CancellationToken cancellationToken)
    {
        if (_liveCaptionsService is null)
        {
            DisableAutoTest("已检测到听力音频，但音频识别服务未初始化，已停止自动答题");
            return null;
        }

        var env = _liveCaptionsService.CheckEnvironment();
        if (!env.IsSupported)
        {
            DisableAutoTest($"已检测到听力音频，但当前音频识别方案不可用（不支持实时字幕）：{env.UnsupportedReason}");
            return null;
        }

        var parts = new List<string>(audios.Count);
        for (var i = 0; i < audios.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = audios[i];
            var itemLabel = audios.Count > 1 ? $"{label}（{i + 1}/{audios.Count}）" : label;
            if (!string.IsNullOrWhiteSpace(target.DisplayName))
                itemLabel += $" {target.DisplayName}";

            LogInfo($"开始播放并监听：{itemLabel}");
            var options = new XxtAudioPlaybackOptions(
                ForTranscription: true,
                IsMuted: false,
                PlaybackRate: 1.0,
                TryFinish: false);

            LiveCaptionsCaptureResult capture;
            try
            {
                capture = await _liveCaptionsService.CaptureDuringAsync(
                    async ct =>
                    {
                        var ended = await XxtAudioPlayer.PlayToEndAsync(
                            target,
                            options,
                            ct,
                            handlePopups: () => _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, ct),
                            onPlaybackStalled: () => _overlayInterceptor.TryDiscoverAndDismissAsync(_page, "学习通听力停滞", ct));
                        if (!ended)
                            throw new TimeoutException($"播放 {itemLabel} 超时，未能等待音频结束。");
                    },
                    _settings.LiveCaptionsTailDelayMs,
                    _settings.HideLiveCaptionsWindow,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                DisableAutoTest($"听力音频播放失败：{ex.Message}");
                return null;
            }

            if (!capture.Success || string.IsNullOrWhiteSpace(capture.Transcript))
            {
                DisableAutoTest(capture.ErrorMessage ?? $"未能捕获 {itemLabel} 的实时字幕，已停止自动答题");
                return null;
            }

            parts.Add(capture.Transcript.Trim());
        }

        var combined = string.Join("\n", parts);
        var wordCount = combined.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        LogInfo($"{label}识别完成，共提取 {wordCount} 个词，已附带发送给 AI 作答");
        return combined;
    }

    private async Task<bool> AnswerQuestionAsync(
        XxtQuestion question,
        int questionIndex,
        CancellationToken cancellationToken)
    {
        if (RandomTestActive)
            return await FillRandomQuestionAsync(question, questionIndex, cancellationToken, prepare: true);
        await question.LoadAnswersAsync(cancellationToken);

        if (question.IsFillInBlank && question.BlankCount == 0)
            return DisableAutoTest("已识别为填空题，但未找到可填写的答题框，已关闭自动答题");

        if (question.IsMatching && question.MatchRowCount == 0)
            return DisableAutoTest("已识别为连线题，但未找到可选择的匹配行，已关闭自动答题");

        if (!question.IsFillInBlank && !question.IsTextAnswer && !question.IsMatching &&
            question.Answers.Count == 0)
            return DisableAutoTest($"题型 {question.QuestionType ?? "未知"} 未识别到支持的答题控件，请手动处理，已关闭自动答题");

        byte[] image;
        try
        {
            image = await question.CaptureImageAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or PlaywrightException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LogErrorWithPageAsync($"第 {DisplayNumber(question, questionIndex)} 题截图失败，任务已停止：{exception}", exception, cancellationToken);
            return false;
        }

        var questionText = await _ocrService.RecognizeAsync(image, cancellationToken);
        if (questionText is null)
        {
            // 识别服务失效时 RecognizeAsync 已停掉坏进程，重试一次拉起干净实例。
            await Task.Delay(1000, cancellationToken);
            questionText = await _ocrService.RecognizeAsync(image, cancellationToken);
        }
        if (questionText is null)
        {
            return DisableAutoTest("OCR 识图异常，已关闭自动答题并结束刷课");
        }

        var context = _chapterTranscript.Length > 0 ? _chapterTranscript.ToString() : null;
        var answer = question.IsTextAnswer
            ? await _aiControlService.GetTextAnswer(questionText, context)
            : question.IsMatching
            ? await _aiControlService.GetMatchingAnswer(
                question.Title,
                question.MatchRowCount, question.MatchOptionValues, context)
            : question.IsFillInBlank
            ? await _aiControlService.GetFillInBlankAnswer(questionText, question.BlankCount, context)
            : question.QuestionType == "3"
            ? await _aiControlService.GetJudgementAnswer(questionText, context)
            : await _aiControlService.GetAnswer(
                questionText,
                question.Answers.Select(option => (option.Marker, option.Text)).ToArray(),
                question.AllowsMultipleAnswers,
                context);
        if (string.IsNullOrWhiteSpace(answer))
            return DisableAutoTest(context is null
                ? "AI 配置异常，已关闭自动答题"
                : "AI 未能从课程转写中返回有效答案，已关闭自动答题");

        LogInfo(AnswerLogFormatter.Format(question.Number, questionIndex, answer,
            question.IsMatching ? question.MatchRowCount : question.BlankCount));

        return await ApplyAnswerAsync(question, answer, cancellationToken);
    }

    private async Task<bool> ApplyAnswerAsync(XxtQuestion question, string answer, CancellationToken cancellationToken)
    {
        if (question.IsTextAnswer)
        {
            await question.FillTextAnswerAsync(answer, cancellationToken);
            return true;
        }
        if (question.IsFillInBlank)
        {
            if (!FillInBlankAnswerParser.TryParse(answer, question.BlankCount, out var blanks))
                return DisableAutoTest($"填空题答案格式错误或与 {question.BlankCount} 个空不匹配，已关闭自动答题");

            await question.FillBlanksAsync(blanks, cancellationToken);
            return true;
        }
        if (question.IsMatching)
        {
            if (!FillInBlankAnswerParser.TryParse(answer, question.MatchRowCount, out var matches))
                return DisableAutoTest($"连线题答案格式错误或与 {question.MatchRowCount} 行不匹配，已关闭自动答题");

            try
            {
                await question.FillMatchingAsync(matches, cancellationToken);
            }
            catch (PlaywrightException exception)
            {
                return DisableAutoTest($"连线题填写失败：{exception.Message}");
            }
            return true;
        }

        if (!AnswerMatcher.IsAnswerWithinOptions(
                answer,
                question.Answers.Select(option => option.Marker).ToArray(),
                question.AllowsMultipleAnswers))
            return RejectUnmatchedAnswer(question, answer);

        var selectedCount = 0;
        foreach (var option in question.Answers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AnswerMatcher.SelectsOption(answer, option.Marker, option.Text))
                continue;

            await option.Target.ClickAsync();
            selectedCount++;
        }

        if (selectedCount == 0)
            return RejectUnmatchedAnswer(question, answer);
        return true;
    }

    private bool RejectUnmatchedAnswer(XxtQuestion question, string answer)
    {
        var options = string.Join(" | ", question.Answers.Select(option => option.Marker + "." + option.Text));
        LogError($"AI 答案无法匹配选项：AI={answer}；选项=[{options}]");
        return DisableAutoTest("AI 返回的答案包含不存在的选项或不符合题型，已关闭自动答题");
    }

    private async Task<bool> AnswerChapterAsync(XxtChapterTest chapterTest, CancellationToken cancellationToken)
    {
        var specs = new List<ChapterQuestionSpec>();
        foreach (var question in chapterTest.Questions)
        {
            await question.LoadAnswersAsync(cancellationToken);
            if ((question.IsFillInBlank && question.BlankCount == 0) ||
                (question.IsTextAnswer && question.TextAnswerInputCount != 1) ||
                (question.IsMatching && question.MatchRowCount == 0) ||
                (!question.IsFillInBlank && !question.IsTextAnswer && !question.IsMatching && question.Answers.Count == 0))
                return DisableAutoTest($"区域截图发现第 {specs.Count + 1} 题的题型或答题控件不受支持，已停止答题");
            specs.Add(new ChapterQuestionSpec(specs.Count + 1, question.Number, question.BlankCount,
                question.AllowsMultipleAnswers, question.Answers.Select(option => option.Marker).ToArray(), question.IsTextAnswer));
        }

        LogInfo($"区域截图：一次识别并回答 {specs.Count} 道学习通章节测试题");
        var hasListeningContext = _chapterTranscript.ToString().Contains("【课程音频本地转写】", StringComparison.Ordinal) ||
                                  _chapterTranscript.ToString().Contains("【听力音频识别文本】", StringComparison.Ordinal);
        var text = hasListeningContext
            ? await chapterTest.GetReadableQuestionTextAsync(cancellationToken)
            : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            var image = await chapterTest.CaptureRegionAsync(cancellationToken);
            text = await _ocrService.RecognizeAsync(image, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(text))
            return DisableAutoTest("章节测试区域 OCR 识别失败，已关闭自动答题");
        var context = _chapterTranscript.Length > 0 ? _chapterTranscript.ToString() : null;
        var response = await _aiControlService.GetChapterAnswers(text, specs, context);

        cancellationToken.ThrowIfCancellationRequested();
        if (!ChapterAnswerParser.TryParse(response, specs, out var answers))
            return DisableAutoTest("整份试卷答案格式、题号、选项或空数不匹配，未填写或提交，已关闭自动答题");

        for (var index = 0; index < chapterTest.Questions.Count; index++)
        {
            var question = chapterTest.Questions[index];
            var values = answers[index + 1];
            LogInfo(AnswerLogFormatter.Format(question.Number, index + 1, values, question.IsFillInBlank));
            if (question.IsTextAnswer)
                await question.FillTextAnswerAsync(values[0], cancellationToken);
            else if (question.IsFillInBlank)
                await question.FillBlanksAsync(values, cancellationToken);
            else
            {
                foreach (var option in question.Answers.Where(option => values.Contains(option.Marker)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await option.Target.ClickAsync();
                }
            }
        }
        LogInfo($"已批量填写 {specs.Count} 道题");
        return true;
    }

    private async Task<bool> FillRandomQuestionAsync(
        XxtQuestion question, int questionIndex,
        CancellationToken cancellationToken, bool prepare)
    {
        try
        {
            if (prepare) await question.PrepareRandomAnswerAsync(cancellationToken);
            await question.EnsureRandomAnswerAsync(cancellationToken);
            if (prepare) LogInfo($"第 {questionIndex} 题随机答案已填写并验证");
            return true;
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException && !_page.IsClosed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LogErrorWithPageAsync(
                $"第 {questionIndex} 题随机答题{(prepare ? "填写" : "提交前复核")}失败，已停止提交：{exception}",
                exception, cancellationToken);
            return false;
        }
    }

    private static string DisplayNumber(XxtQuestion question, int questionIndex)
    {
        var match = Regex.Match(question.Number ?? string.Empty, @"^\s*(?:第\s*)?(\d+)");
        return match.Success ? match.Groups[1].Value : questionIndex.ToString();
    }

    private bool DisableAutoTest(string message)
        => _answering.Disable(message, LogError);

    private void LogInfo(string message) =>
        _logService.AddLog(LogLevel.Info, LogSource, message);

    private void LogError(string message) =>
        _logService.AddLog(LogLevel.Error, LogSource, message);

    private Task<ErrorDiagnosticResult> LogErrorWithPageAsync(
        string message,
        Exception? exception = null,
        CancellationToken cancellationToken = default) =>
        PageErrorDiagnostics.ReportErrorAsync(
            _page,
            _settings,
            _logService,
            LogSource,
            message,
            exception,
            LearningPlatformCatalog.XueXiTong,
            cancellationToken);
}
