using System;
using System.Collections.Generic;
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

    private readonly IPage _page;
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly Pix2TextService _ocrService;
    private readonly AiControlService _aiControlService;
    private readonly OverlayInterceptor _overlayInterceptor;
    public bool CompletedSuccessfully { get; private set; }

    public XxtRunner(
        IPage page,
        GlobalSettings settings,
        ILogService logService,
        Pix2TextService ocrService,
        AiControlService aiControlService)
    {
        _page = page;
        _settings = settings;
        _logService = logService;
        _ocrService = ocrService;
        _aiControlService = aiControlService;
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
                        ? "操控视频进度成功，视频播放完毕"
                        : "操控视频进度失败，正常播放视频");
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

    private async Task ProcessDocumentsAsync(
        IReadOnlyList<XxtDocument> documents,
        CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
            return;

        LogInfo("检测到文档...");
        foreach (var document in documents)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_settings.JumpCompleted && await document.IsCompletedAsync())
                    continue;

                LogInfo("完成文档中...");
                await _overlayInterceptor.TryDismissVisibleOverlaysAsync(_page, cancellationToken);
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
                await LogErrorWithPageAsync($"文档处理失败，已跳过当前任务点：{exception}", exception, cancellationToken);
            }
        }
    }

    private async Task<bool> ProcessTestsAsync(
        XxtPageResolver resolver,
        CancellationToken cancellationToken)
    {
        foreach (var chapterTest in resolver.Tests)
        {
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
                        LogInfo("已确认提交，正在检查提交结果...");
                        submitted = await chapterTest.WaitForSubmissionAsync(cancellationToken);
                    }
                    if (!submitted)
                    {
                        if (!_settings.RandomTest || retries >= 5)
                        {
                            LogError(_settings.RandomTest
                                ? "随机答题重做 5 次后仍未达到及格线，已停止，请手动检查测试"
                                : "章节测试未达到及格线，已停止，请手动检查测试");
                            return false;
                        }
                        await chapterTest.ConfirmRetryAsync(cancellationToken);
                        LogInfo($"未达到及格线，正在重新随机答题（第 {++retries}/5 次重做）");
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

        return true;
    }

    private async Task<bool> AnswerQuestionAsync(
        XxtQuestion question,
        int questionIndex,
        CancellationToken cancellationToken)
    {
        if (_settings.RandomTest)
            return await FillRandomQuestionAsync(question, questionIndex, cancellationToken, prepare: true);
        await question.LoadAnswersAsync(cancellationToken);

        if (question.IsFillInBlank && question.BlankCount == 0)
            return DisableAutoTest("已识别为填空题，但未找到可填写的答题框，已关闭自动答题");

        if (!question.IsFillInBlank && !question.IsTextAnswer && question.Answers.Count == 0)
            return DisableAutoTest($"题型 {question.QuestionType ?? "未知"} 未识别到支持的答题控件，请手动处理，已关闭自动答题");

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

        var selectedCount = 0;
        foreach (var option in question.Answers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AnswerMatcher.SelectsOption(answer, option.Marker, option.Text))
                continue;

            await option.Target.ClickAsync();
            selectedCount++;
        }

        return selectedCount > 0 ||
               DisableAutoTest("AI 返回的答案无法匹配任何选项，已关闭自动答题");
    }

    private async Task<bool> AnswerChapterAsync(XxtChapterTest chapterTest, CancellationToken cancellationToken)
    {
        var specs = new List<ChapterQuestionSpec>();
        foreach (var question in chapterTest.Questions)
        {
            await question.LoadAnswersAsync(cancellationToken);
            if ((question.IsFillInBlank && question.BlankCount == 0) ||
                (question.IsTextAnswer && question.TextAnswerInputCount != 1) ||
                (!question.IsFillInBlank && !question.IsTextAnswer && question.Answers.Count == 0))
                return DisableAutoTest($"区域截图发现第 {specs.Count + 1} 题的题型或答题控件不受支持，已停止答题");
            specs.Add(new ChapterQuestionSpec(specs.Count + 1, question.Number, question.BlankCount,
                question.AllowsMultipleAnswers, question.Answers.Select(option => option.Marker).ToArray(), question.IsTextAnswer));
        }

        LogInfo($"区域截图：一次识别并回答 {specs.Count} 道学习通章节测试题");
        var image = await chapterTest.CaptureRegionAsync(cancellationToken);
        var text = await _ocrService.RecognizeAsync(image, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
            return DisableAutoTest("章节测试区域 OCR 识别失败，已关闭自动答题");
        var response = await _aiControlService.GetChapterAnswers(text, specs);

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
            await LogErrorWithPageAsync($"第 {questionIndex} 题随机答题{(prepare ? "填写" : "提交前复核")}失败，已停止提交：{exception}", exception, cancellationToken);
            return false;
        }
    }

    private bool DisableAutoTest(string message)
    {
        _settings.AutoTest = false;
        LogError(message);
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
