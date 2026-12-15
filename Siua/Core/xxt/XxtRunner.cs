using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    private readonly Pix2TextService _ocrService;
    private readonly AiControlService _aiControlService;
    private readonly SpeechTranscriptionService _speechService;
    private readonly ILiveCaptionsService? _liveCaptionsService;
    private readonly Dictionary<string, string> _transcriptsByAudioUrl = new(StringComparer.Ordinal);
    private readonly OverlayInterceptor _overlayInterceptor;
    public bool CompletedSuccessfully { get; private set; }

    public XxtRunner(
        IPage page,
        GlobalSettings settings,
        ILogService logService,
        Pix2TextService ocrService,
        AiControlService aiControlService,
        SpeechTranscriptionService speechService,
        ILiveCaptionsService? liveCaptionsService = null)
    {
        _page = page;
        _settings = settings;
        _logService = logService;
        _ocrService = ocrService;
        _aiControlService = aiControlService;
        _speechService = speechService;
        _liveCaptionsService = liveCaptionsService;
        _overlayInterceptor = new OverlayInterceptor(settings, logService, LearningPlatformCatalog.XueXiTong);
    }

    public async Task<bool> RunAsync(CancellationToken cancellationToken = default)
    {
        CompletedSuccessfully = false;
        XxtChapterContext? chapter = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
            var resolver = new XxtPageResolver(_page, _settings, _logService);
            if (!await resolver.WaitLoadingAsync(cancellationToken))
            {
                return false;
            }

            chapter = new XxtChapterContext(_page, resolver.MainFrame, cancellationToken);
            var chapterToken = chapter.Token;
            await resolver.ResolvePageAsync(chapterToken);
            chapterToken.ThrowIfCancellationRequested();
            if (resolver.HasResolutionErrors && (_settings.AutoTest || _settings.RandomTest))
            {
                await LogErrorWithPageAsync("课程任务未能完整解析，已停止以避免漏掉章节测试", cancellationToken: cancellationToken);
                return false;
            }

            if (resolver.HasTest && (_settings.AutoTest || _settings.RandomTest) &&
                !await ProcessTestsAsync(resolver, chapterToken))
            {
                return false;
            }

            if (!await ProcessVideosAsync(resolver.Videos, chapterToken))
                return false;
            if (!await ProcessAudiosAsync(resolver.Audios, chapterToken))
                return false;
            await ProcessDocumentsAsync(resolver.Docs, chapterToken);

            chapterToken.ThrowIfCancellationRequested();
            await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, chapterToken);
            if (!await resolver.NextPageAsync(chapterToken, beforeNavigation: () =>
                {
                    chapterToken.ThrowIfCancellationRequested();
                    chapter.StopObserving();
                }))
            {
                CompletedSuccessfully = resolver.ReachedCourseEnd;
                return false;
            }
            LogInfo("已进入下一节");
            await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
            return true;
        }
        catch (Exception exception) when (chapter is { HasChanged: true } && !_page.IsClosed &&
            exception is OperationCanceledException or PlaywrightException or TimeoutException or InvalidOperationException)
        {
            // 结束旧章节，交给主循环重新解析当前页面；不得继续点击旧章节的“下一节”。
            cancellationToken.ThrowIfCancellationRequested();
            LogInfo("检测到章节切换，正在重新加载当前章节...");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is PlaywrightException or TimeoutException && !_page.IsClosed)
        {
            await LogErrorWithPageAsync($"学习通页面处理失败，当前任务已停止：{exception}", exception, cancellationToken);
            return false;
        }
        finally { chapter?.Dispose(); }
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
                await video.PlayAsync(cancellationToken);

                if (_settings.TryFinishVideo)
                {
                    var finished = await video.TryFinishAsync(cancellationToken);
                    LogInfo(finished
                        ? "已快进至视频末尾，等待完成"
                        : "操控视频进度失败，继续正常播放");
                }

                if (!await video.WaitForEndAsync(
                        cancellationToken: cancellationToken,
                        handlePopups: () => _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken),
                        onPlaybackStalled: () => _overlayInterceptor.TryDiscoverAndDismissAsync(_page, "学习通视频停滞", cancellationToken)))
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

    private async Task ProcessDocumentsAsync(
        IReadOnlyList<XxtDocument> documents,
        CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
            return;

        foreach (var document in documents)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_settings.JumpCompleted && await document.IsCompletedAsync())
                    continue;

                await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
                await document.ScrollToEndAsync(cancellationToken);
                LogInfo(document.IsCompleted ? "文档已完成" : "文档已浏览（无任务点标记）");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException && !_page.IsClosed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await LogErrorWithPageAsync($"文档处理失败，已跳过当前任务点：{exception}", exception, cancellationToken);
            }
        }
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
                        LogInfo($"该章节测试{chapterTest.SubmissionStatus}，无需重复答题");
                        break;
                    }

                    if (!chapterTest.HasQuestion)
                    {
                        LogError("章节测试尚未完成，但未识别到题目，已停止以避免跳过测试");
                        return false;
                    }

                    if (_settings.RegionScreenshot && !_settings.RandomTest)
                    {
                        if (!await AnswerChapterAsync(chapterTest, cancellationToken, () => usedLiveCaptions = true))
                            return false;
                        await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
                    }
                    else
                    {
                        IReadOnlyList<XxtAudioTarget>? sharedAudios = null;
                        string? sharedTranscript = null;
                        if (_settings.EnableListeningTranscription && !_settings.RandomTest)
                        {
                            sharedAudios = await chapterTest.DiscoverSharedAudiosAsync(cancellationToken);
                            if (sharedAudios.Count > 0)
                            {
                                sharedTranscript = await CaptureTranscriptsAsync(sharedAudios, "试卷共享音频", cancellationToken);
                                if (sharedTranscript is null)
                                    return false;
                                usedLiveCaptions = true;
                            }
                        }

                        for (var index = 0; index < chapterTest.Questions.Count; index++)
                        {
                            if (!await AnswerQuestionAsync(chapterTest.Questions[index], index + 1, cancellationToken,
                                    sharedTranscript, () => usedLiveCaptions = true))
                                return false;
                            if (!_settings.RandomTest)
                                await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_settings.RandomTest)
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
                    var submitted = await resolver.ConfirmTestSubmissionAsync(cancellationToken);
                    if (submitted)
                    {
                        submitted = await chapterTest.WaitForSubmissionAsync(cancellationToken);
                    }
                    if (!submitted)
                    {
                        var maxRetries = _settings.RandomTest ? MaxRandomRetries : MaxAiRetries;
                        if (retries >= maxRetries)
                        {
                            LogError(_settings.RandomTest
                                ? $"随机答题重做 {maxRetries} 次后仍未达到及格线，已停止，请手动检查测试"
                                : $"AI 答题重做 {maxRetries} 次后仍未达到及格线，已停止，请手动检查测试");
                            return false;
                        }
                        await chapterTest.ConfirmRetryAsync(cancellationToken);
                        retries++;
                        LogInfo(_settings.RandomTest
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

    private async Task<bool> AnswerQuestionAsync(
        XxtQuestion question,
        int questionIndex,
        CancellationToken cancellationToken,
        string? sharedTranscript = null,
        Action? markUsedLiveCaptions = null)
    {
        if (_settings.RandomTest)
            return await FillRandomQuestionAsync(question, questionIndex, cancellationToken, prepare: true);
        await question.LoadAnswersAsync(cancellationToken);

        if (question.IsFillInBlank && question.BlankCount == 0)
            return await DisableAutoTestWithPageAsync("已识别为填空题，但未找到可填写的答题框，已关闭自动答题", cancellationToken);

        if (!question.IsFillInBlank && !question.IsTextAnswer && question.Answers.Count == 0)
            return await DisableAutoTestWithPageAsync($"题型 {question.QuestionType ?? "未知"} 未识别到支持的答题控件，请手动处理，已关闭自动答题", cancellationToken);

        if (question.CanKeepPreviousAnswer)
        {
            LogInfo($"第 {DisplayNumber(question, questionIndex)} 题上次已答对，保留原答案（{string.Join(string.Empty, question.PreviousSelection)}）");
            return true;
        }

        string? questionListeningTranscript = null;
        if (_settings.EnableListeningTranscription)
        {
            var questionAudios = await question.DiscoverAudiosAsync(cancellationToken);
            if (questionAudios.Count > 0)
            {
                questionListeningTranscript = await CaptureTranscriptsAsync(
                    questionAudios,
                    $"第 {DisplayNumber(question, questionIndex)} 题听力音频",
                    cancellationToken);
                if (questionListeningTranscript is null)
                    return false;
                markUsedLiveCaptions?.Invoke();
            }
        }

        byte[] image;
        try
        {
            image = await question.CaptureImageAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or PlaywrightException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var number = Regex.Match(question.Number, @"^\s*(?:第\s*)?(\d+)");
            var questionNumber = number.Success ? number.Groups[1].Value : questionIndex.ToString();
            await LogErrorWithPageAsync($"第 {questionNumber} 题截图失败，任务已停止：{exception}", exception, cancellationToken);
            return false;
        }

        var questionText = await _ocrService.RecognizeAsync(image, cancellationToken);

        if (questionText is null)
        {
            return DisableAutoTest("OCR 识图异常，已关闭自动答题并结束刷课");
        }

        var combinedListening = CombineListeningTranscripts(sharedTranscript, questionListeningTranscript);
        if (!string.IsNullOrWhiteSpace(combinedListening))
            questionText += $"\n\n[听力音频识别文本]\n{combinedListening}";

        if (question.RetryHint is { } hint)
            questionText += "\n" + hint;

        var answer = question.IsTextAnswer
            ? await _aiControlService.GetTextAnswer(questionText)
            : question.IsFillInBlank
            ? await _aiControlService.GetFillInBlankAnswer(questionText, question.BlankCount)
            : await _aiControlService.GetAnswer(questionText);
        if (string.IsNullOrWhiteSpace(answer))
            return DisableAutoTest("AI 配置异常，已关闭自动答题");

        LogInfo(AnswerLogFormatter.Format(question.Number, questionIndex, answer, question.BlankCount));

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

        var selected = await question.SelectOptionsAsync(
            option => AnswerMatcher.SelectsOption(answer, option.Marker, option.Text), cancellationToken);
        return selected ||
               DisableAutoTest("AI 返回的答案无法匹配任何选项，已关闭自动答题");
    }

    private static string DisplayNumber(XxtQuestion question, int questionIndex)
    {
        var number = Regex.Match(question.Number, @"^\s*(?:第\s*)?(\d+)");
        return number.Success ? number.Groups[1].Value : questionIndex.ToString();
    }

    private async Task<bool> AnswerChapterAsync(
        XxtChapterTest chapterTest,
        CancellationToken cancellationToken,
        Action? markUsedLiveCaptions = null)
    {
        var specs = new List<ChapterQuestionSpec>();
        var listeningSections = new List<string>();
        foreach (var question in chapterTest.Questions)
        {
            await question.LoadAnswersAsync(cancellationToken);
            if ((question.IsFillInBlank && question.BlankCount == 0) ||
                (question.IsTextAnswer && question.TextAnswerInputCount != 1) ||
                (!question.IsFillInBlank && !question.IsTextAnswer && question.Answers.Count == 0))
                return await DisableAutoTestWithPageAsync($"区域截图发现第 {specs.Count + 1} 题的题型或答题控件不受支持，已停止答题", cancellationToken);
            specs.Add(new ChapterQuestionSpec(specs.Count + 1, question.Number, question.BlankCount,
                question.AllowsMultipleAnswers, question.Answers.Select(option => option.Marker).ToArray(), question.IsTextAnswer,
                question.PreviousAttemptCorrect is not null && question.PreviousSelection.Count > 0 ? question.PreviousSelection : null,
                question.PreviousAttemptCorrect));
        }

        if (_settings.EnableListeningTranscription)
        {
            var sharedAudios = await chapterTest.DiscoverSharedAudiosAsync(cancellationToken);
            if (sharedAudios.Count > 0)
            {
                var shared = await CaptureTranscriptsAsync(sharedAudios, "试卷共享音频", cancellationToken);
                if (shared is null)
                    return false;
                markUsedLiveCaptions?.Invoke();
                listeningSections.Add($"共享听力材料：\n{shared}");
            }

            for (var index = 0; index < chapterTest.Questions.Count; index++)
            {
                var question = chapterTest.Questions[index];
                if (question.CanKeepPreviousAnswer)
                    continue;
                var audios = await question.DiscoverAudiosAsync(cancellationToken);
                if (audios.Count == 0)
                    continue;
                var transcript = await CaptureTranscriptsAsync(
                    audios,
                    $"第 {DisplayNumber(question, index + 1)} 题听力音频",
                    cancellationToken);
                if (transcript is null)
                    return false;
                markUsedLiveCaptions?.Invoke();
                listeningSections.Add($"第 {index + 1} 题音频：\n{transcript}");
            }
        }

        LogInfo($"区域截图：一次识别并回答 {specs.Count} 道学习通章节测试题");
        var image = await chapterTest.CaptureRegionAsync(cancellationToken);
        var text = await _ocrService.RecognizeAsync(image, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
            return DisableAutoTest("章节测试区域 OCR 识别失败，已关闭自动答题");
        if (listeningSections.Count > 0)
            text += "\n\n[听力音频识别文本]\n" + string.Join("\n\n", listeningSections);
        var response = await _aiControlService.GetChapterAnswers(text, specs);

        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(response))
            return DisableAutoTest("AI 配置或请求异常，未获取到答案（请检查 API Key、接口地址和模型名），已关闭自动答题");

        if (!ChapterAnswerParser.TryParse(response, specs, out var answers))
            return DisableAutoTest("整份试卷答案格式、题号、选项或空数不匹配，未填写或提交，已关闭自动答题");

        for (var index = 0; index < chapterTest.Questions.Count; index++)
        {
            var question = chapterTest.Questions[index];
            var values = answers[index + 1];
            if (question.CanKeepPreviousAnswer)
            {
                LogInfo($"第 {DisplayNumber(question, index + 1)} 题上次已答对，保留原答案（{string.Join(string.Empty, question.PreviousSelection)}）");
                continue;
            }
            LogInfo(AnswerLogFormatter.Format(question.Number, index + 1, values, question.IsFillInBlank));
            if (question.IsTextAnswer)
                await question.FillTextAnswerAsync(values[0], cancellationToken);
            else if (question.IsFillInBlank)
                await question.FillBlanksAsync(values, cancellationToken);
            else if (!await question.SelectOptionsAsync(option => values.Contains(option.Marker), cancellationToken))
                return DisableAutoTest("AI 返回的答案无法匹配任何选项，已关闭自动答题");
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
            await LogErrorWithPageAsync($"第 {questionIndex} 题随机答题{(prepare ? "填写" : "提交前复核")}失败，已停止提交：{exception}", exception, cancellationToken);
            return false;
        }
    }

    private async Task<string?> CaptureTranscriptsAsync(
        IReadOnlyList<XxtAudioTarget> audios,
        string label,
        CancellationToken cancellationToken)
    {
        if (_settings.AudioRecognitionProvider == AudioRecognitionProviders.LocalWhisper)
        {
            if (_speechService.IsReady)
            {
                var transcript = await CaptureWhisperTranscriptsAsync(audios, label, cancellationToken);
                if (!string.IsNullOrWhiteSpace(transcript))
                    return transcript;
                LogInfo("本地 Whisper 未能完成听力转写，回退到实时字幕方案");
            }
            else
            {
                LogInfo("本地 Whisper 未安装，回退到实时字幕方案（可在「音频识别」页面安装）");
            }
        }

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

    private async Task<string?> CaptureWhisperTranscriptsAsync(
        IReadOnlyList<XxtAudioTarget> audios,
        string label,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>(audios.Count);
        foreach (var target in audios)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = await target.MediaElement.EvaluateAsync<string?>("""
                element => element.currentSrc || element.getAttribute('src') ||
                    element.querySelector('source[src]')?.getAttribute('src') || null
                """).WaitAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(source))
                return null;

            if (!_transcriptsByAudioUrl.TryGetValue(source, out var transcript))
            {
                LogInfo($"检测到课程音频，开始本地下载并转写：{label}");
                var audio = await _speechService.DownloadAudioAsync(
                    _page.Context.APIRequest, source, _page.Url, cancellationToken);
                if (audio is null || audio.Length == 0)
                    return null;

                var extension = Path.GetExtension(new Uri(source).AbsolutePath);
                transcript = await _speechService.TranscribeAsync(audio, extension, cancellationToken);
                if (string.IsNullOrWhiteSpace(transcript))
                    return null;
                _transcriptsByAudioUrl[source] = transcript;
            }
            parts.Add(transcript.Trim());
        }

        var combined = string.Join("\n", parts);
        LogInfo($"{label}本地转写完成，共提取 {combined.Length} 个字符，已附带发送给 AI 作答");
        return combined;
    }

    private static string? CombineListeningTranscripts(string? shared, string? questionSpecific)
    {
        if (string.IsNullOrWhiteSpace(shared))
            return string.IsNullOrWhiteSpace(questionSpecific) ? null : questionSpecific.Trim();
        if (string.IsNullOrWhiteSpace(questionSpecific))
            return shared.Trim();
        return $"共享音频：\n{shared.Trim()}\n\n本题音频：\n{questionSpecific.Trim()}";
    }

    private bool DisableAutoTest(string message)
    {
        _settings.AutoTest = false;
        LogError(message);
        return false;
    }

    private async Task<bool> DisableAutoTestWithPageAsync(string message, CancellationToken cancellationToken)
    {
        _settings.AutoTest = false;
        await LogErrorWithPageAsync(message, cancellationToken: cancellationToken);
        return false;
    }

    private bool DisableRandomTest(string message)
    {
        _settings.RandomTest = false;
        LogError(message);
        return false;
    }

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
