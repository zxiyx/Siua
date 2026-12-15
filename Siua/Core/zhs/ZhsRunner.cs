using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;
using Siua.Services;

namespace Siua.Core.Zhs;

/// <summary>组织智慧树课程任务的完整执行流程。</summary>
public sealed class ZhsRunner
{
    private const string LogSource = "Zhs";

    private readonly IPage _page;
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly Pix2TextService _ocrService;
    private readonly AiControlService _aiControlService;
    private readonly OverlayInterceptor _overlayInterceptor;

    public ZhsRunner(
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
        _overlayInterceptor = new OverlayInterceptor(settings, logService, LearningPlatformCatalog.ZhiHuiShu);
    }

    public async Task<bool> RunAsync(CancellationToken cancellationToken = default)
    {
        var resolver = new ZhsPageResolver(_page, LogInfo, _overlayInterceptor, _settings);
        if (!await resolver.WaitLoadingAsync(cancellationToken))
        {
            await LogErrorWithPageAsync("智慧树课程页面加载失败", cancellationToken: cancellationToken);
            return false;
        }

        var chapters = await resolver.ResolveChaptersAsync(cancellationToken);
        if (chapters.Count == 0)
        {
            await LogErrorWithPageAsync("未识别到智慧树课程章节", cancellationToken: cancellationToken);
            return false;
        }

        LogInfo("智慧树课程目录解析完成");
        if (resolver.IsStudyVideo)
            LogInfo("当前为累计时长课程，使用正常倍速播放，以目录完成图标为准");
        foreach (var chapter in chapters)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogInfo("开始处理章节");
                await CreateStudyVideoPage().RunWithPopupHandlingAsync(
                    () => chapter.ExpandAsync(cancellationToken), cancellationToken);

                foreach (var section in chapter.Sections)
                {
                    try
                    {
                        await ProcessSectionAsync(
                            resolver,
                            chapter,
                            section,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception) when (
                        exception is PlaywrightException or InvalidOperationException or TimeoutException &&
                        !_page.IsClosed)
                    {
                        await LogErrorWithPageAsync(
                            $"智慧树小节处理失败，{(resolver.IsStudyVideo ? "已停止" : "已跳过")}：{exception}",
                            exception,
                            cancellationToken: cancellationToken);
                        if (resolver.IsStudyVideo) return false;
                    }
                }

                if (chapter.HasTest)
                {
                    if (!_settings.AutoTest && !_settings.RandomTest)
                    {
                        LogInfo("跳过章节测试");
                        continue;
                    }

                    await CreateStudyVideoPage().RunWithPopupHandlingAsync(
                        () => chapter.ExpandAsync(cancellationToken), cancellationToken);
                    if (!await ProcessChapterTestAsync(
                            chapter.ChapterTest!,
                            cancellationToken))
                    {
                        return false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is PlaywrightException or InvalidOperationException or TimeoutException &&
                !_page.IsClosed)
            {
                await LogErrorWithPageAsync(
                    $"智慧树章节处理失败，{(resolver.IsStudyVideo ? "已停止" : "已跳过")}：{exception}",
                    exception,
                    cancellationToken: cancellationToken);
                if (resolver.IsStudyVideo) return false;
            }
        }

        LogInfo("智慧树课程处理完成");
        return true;
    }

    private ZhsStudyVideoPage CreateStudyVideoPage() =>
        new(_page, LogInfo, overlayInterceptor: _overlayInterceptor, settings: _settings);

    private async Task ProcessSectionAsync(
        ZhsPageResolver resolver,
        ZhsChapter chapter,
        ZhsSection section,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var popups = CreateStudyVideoPage();
        await popups.RunWithPopupHandlingAsync(() => chapter.ExpandAsync(cancellationToken), cancellationToken);
        if (_settings.JumpCompleted && await section.IsCompletedAsync(cancellationToken))
        {
            LogInfo("跳过已完成小节");
            return;
        }

        LogInfo("进入小节");
        if (resolver.IsStudyVideo)
        {
            LogInfo($"正常播放：{await section.GetNameAsync()}");
            await CreateStudyVideoPage().PlaySectionAsync(section, _settings.IsMuted, cancellationToken);
            LogInfo("目录已显示小节完成，继续后续任务");
            await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
            return;
        }
        await popups.RunWithPopupHandlingAsync(() => section.ClickAsync(cancellationToken), cancellationToken);
        if (!await resolver.WaitForContentLoadAsync(cancellationToken))
        {
            await LogErrorWithPageAsync("小节内容加载超时，已跳过当前小节", cancellationToken: cancellationToken);
            return;
        }

        var video = await resolver.ResolveCurrentVideoAsync(cancellationToken);
        if (video is null)
        {
            LogInfo("当前小节没有可播放视频，已跳过");
            return;
        }

        await video.PlayAsync(
            _settings.VideoPlayRate,
            _settings.IsMuted,
            cancellationToken);
        if (_settings.TryFinishVideo)
        {
            var finished = await video.TryFinishAsync(cancellationToken);
            LogInfo(finished
                ? "已快进至视频末尾，等待完成"
                : "操控视频进度失败，继续正常播放");
        }

        if (!await video.WaitForEndAsync(
                _settings.VideoPlayRate,
                _settings.IsMuted,
                cancellationToken: cancellationToken,
                handlePopups: () => popups.CloseStudyPopupsAsync(cancellationToken),
                onPlaybackStalled: () => _overlayInterceptor.TryDiscoverAndDismissAsync(_page, "智慧树视频停滞", cancellationToken)))
        {
            await LogErrorWithPageAsync("视频结束检测超时，已继续处理后续小节", cancellationToken: cancellationToken);
            return;
        }

        LogInfo("视频播放完毕");
        await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
    }

    private async Task<bool> ProcessChapterTestAsync(
        ZhsChapterTest chapterTest,
        CancellationToken cancellationToken)
    {
        var originalCourseUrl = _page.Url;
        IPage? examPage = null;
        var succeeded = false;
        try
        {
            if (_settings.JumpCompleted && await chapterTest.IsCompletedAsync(cancellationToken))
            {
                LogInfo("该平时测试已完成，跳过测试");
                return true;
            }
            LogInfo("进入智慧树章节测试...");
            var popups = CreateStudyVideoPage();
            await popups.CloseStudyPopupsAsync(cancellationToken);
            await popups.PauseAsync();
            await popups.RunWithPopupHandlingAsync(async () =>
                examPage = await chapterTest.OpenAsync(_page, cancellationToken), cancellationToken);
            if (examPage is null) throw new InvalidOperationException("测试页面未打开");
            if (chapterTest.IsWisdomMooc && await chapterTest.IsWisdomTestCompletedAsync(examPage, cancellationToken))
            {
                LogInfo("该章节测试已完成，返回课程");
                succeeded = true;
                return true;
            }
            var questionCount = await chapterTest.GetQuestionCountAsync(
                examPage,
                cancellationToken);
            if (questionCount <= 0)
                return DisableAutoTest("未识别到智慧树章节测试题目，已关闭自动答题");

            LogInfo($"检测到 {questionCount} 道智慧树章节测试题");
            IReadOnlyDictionary<string, IReadOnlyList<ZhsAnswerOption>>? chapterAnswers = null;
            if (_settings.RegionScreenshot && !_settings.RandomTest)
            {
                chapterAnswers = await AnswerChapterAsync(chapterTest, examPage, questionCount, cancellationToken);
                if (chapterAnswers is null)
                    return false;
                await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
            }
            var processedCount = 0;
            var previousQuestionKey = string.Empty;
            var processedKeys = new HashSet<string>(StringComparer.Ordinal);
            var savedAnswers = new Dictionary<string, IReadOnlyDictionary<string, bool>>(StringComparer.Ordinal);
            for (var index = 0; index < questionCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var question = await chapterTest.LoadCurrentQuestionAsync(
                    examPage,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(question.Key) ||
                    string.Equals(
                        question.Key,
                        previousQuestionKey,
                        StringComparison.Ordinal) || !processedKeys.Add(question.Key))
                {
                    return DisableAutoTest("智慧树章节测试未能切换到下一题，已关闭自动答题");
                }

                previousQuestionKey = question.Key;
                if (chapterAnswers is not null)
                {
                    if (!chapterAnswers.TryGetValue(question.Key, out var answers))
                        return DisableAutoTest("区域截图后的题目发生变化，已停止答题");
                    // 新版按选项控件 ID 重映射；旧版保留正文匹配。
                    var selected = question.Answers.Where(option => answers.Any(answer =>
                        string.IsNullOrEmpty(answer.Value)
                            ? (chapterTest.UsesModernExam ? option.Marker == answer.Marker : option.Text == answer.Text)
                            : option.Value == answer.Value && option.Text == answer.Text)).ToArray();
                    if (selected.Length != answers.Count)
                        return DisableAutoTest("区域截图后的选项发生变化，已停止答题");
                    LogInfo(AnswerLogFormatter.Format(question.Number, index + 1, selected.Select(option => option.Marker).ToArray()));
                    await question.ApplyAnswersAsync(selected, cancellationToken);
                }
                else if (!await AnswerQuestionAsync(question, index + 1, cancellationToken))
                    return false;

                if (!chapterTest.UsesModernExam)
                    savedAnswers.Add(question.Key, await question.ReadAnswerStateAsync());
                processedCount++;
                if (chapterAnswers is null && !_settings.RandomTest)
                    await Task.Delay(_settings.AiAnsweringInterval, cancellationToken);
                var hasNextQuestion = await chapterTest.MoveNextOrSaveAsync(
                    examPage,
                    question.Key,
                    cancellationToken,
                    isLastQuestion: processedCount == questionCount);
                if (!hasNextQuestion)
                    break;
            }

            if (processedCount != questionCount)
            {
                return DisableAutoTest(
                    $"智慧树章节测试题目数量异常：应处理 {questionCount} 题，实际处理 {processedCount} 题");
            }

            if (!chapterTest.UsesModernExam)
                await chapterTest.VerifySavedAnswersAsync(examPage, savedAnswers, cancellationToken);
            await chapterTest.SubmitAsync(
                examPage,
                _settings.PopupTimeout,
                cancellationToken);
            if (chapterTest.UsesModernExam)
            {
                var score = await chapterTest.WaitForScoreAsync(examPage, cancellationToken);
                LogInfo(chapterTest.IsWisdomMooc ? $"智慧树章节测试提交成功（{score}）" : $"智慧树章节测试提交成功，成绩：{score}");
                await chapterTest.ReturnFromScoreAsync(examPage, cancellationToken);
            }
            else LogInfo("智慧树章节测试提交成功");
            succeeded = true;
            await Task.Delay(_settings.ChapterJumpInterval, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ZhsExamPageUnavailableException ||
            exception is PlaywrightException playwrightException &&
            (ZhsExamPageOpening.IsTargetClosed(playwrightException) || ZhsExamPageOpening.IsNavigationInterrupted(playwrightException)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogError($"智慧树章节测试页面关闭或跳转未完成，已停止本次课程任务；保留答题设置，请检查浏览器后重试。{exception.Message}");
            return false;
        }
        catch (Exception exception)
        {
            await LogErrorWithPageAsync(
                $"智慧树章节测试处理失败，已关闭自动答题：{exception}",
                exception,
                examPage ?? _page,
                cancellationToken);
            if (_settings.RandomTest)
                _settings.RandomTest = false;
            else
                _settings.AutoTest = false;
            return false;
        }
        finally
        {
            if (examPage is not null && succeeded)
            {
                try
                {
                    await ZhsChapterTest.CloseAndReturnAsync(
                        _page,
                        examPage,
                        originalCourseUrl);
                }
                catch (PlaywrightException exception)
                {
                    await LogErrorWithPageAsync($"返回智慧树课程页面失败：{exception}", exception, examPage, cancellationToken);
                }
            }
        }
    }

    private async Task<bool> AnswerQuestionAsync(
        ZhsQuestion question,
        int questionIndex,
        CancellationToken cancellationToken)
    {
        if (_settings.RandomTest)
            return await SelectRandomAnswersAsync(question, cancellationToken);

        await question.LoadAsync(cancellationToken);
        var image = await question.CaptureImageAsync(cancellationToken);
        if (image is null)
            return DisableAutoTest("智慧树题目截图失败，已关闭自动答题");

        var questionText = await _ocrService.RecognizeAsync(image, cancellationToken);
        if (questionText is null)
        {
            return DisableAutoTest("智慧树题目 OCR 识别异常，已关闭自动答题并结束刷课");
        }

        // 与学习通同一约束：把网页真实选项交给 AI，越界答案在点击前拒绝。
        var answer = await _aiControlService.GetAnswer(
            questionText,
            question.Answers.Select(option => (option.Marker, option.Text)).ToArray(),
            question.AllowsMultipleAnswers);
        if (string.IsNullOrWhiteSpace(answer))
            return DisableAutoTest("AI 配置或回答异常，已关闭智慧树自动答题");
        if (!AnswerMatcher.IsAnswerWithinOptions(
                answer,
                question.Answers.Select(option => option.Marker).ToArray(),
                question.AllowsMultipleAnswers))
            return DisableAutoTest("AI 返回的答案包含不存在的选项或不符合题型，已关闭自动答题");

        LogInfo(AnswerLogFormatter.Format(question.Number, questionIndex, answer));
        var selected = new List<ZhsAnswerOption>();
        foreach (var option in question.Answers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AnswerMatcher.SelectsOption(answer, option.Marker, option.Text))
                continue;

            selected.Add(option);
            if (!question.AllowsMultipleAnswers)
                break;
        }

        if (selected.Count == 0)
            return DisableAutoTest("AI 返回的答案无法匹配智慧树题目选项，已关闭自动答题");
        await question.ApplyAnswersAsync(selected, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<ZhsAnswerOption>>?> AnswerChapterAsync(
        ZhsChapterTest chapterTest, IPage examPage, int questionCount, CancellationToken cancellationToken)
    {
        var questions = await chapterTest.LoadAllQuestionsAsync(examPage, cancellationToken);
        if (questions.Count != questionCount || questions.Any(question =>
                string.IsNullOrWhiteSpace(question.Key) || question.Answers.Count == 0) ||
            questions.Select(question => question.Key).Distinct().Count() != questionCount)
        {
            DisableAutoTest("智慧树整份试卷尚未完整加载或含不支持的题型，已停止区域截图答题");
            return null;
        }
        var specs = questions.Select((question, index) => new ChapterQuestionSpec(
            index + 1, question.Number, 0, question.AllowsMultipleAnswers,
            question.Answers.Select(option => option.Marker).ToArray())).ToArray();
        LogInfo($"区域截图：一次识别并回答 {questionCount} 道智慧树章节测试题");
        var image = await chapterTest.CaptureRegionAsync(examPage, questionCount, cancellationToken);
        var text = await _ocrService.RecognizeAsync(image, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            DisableAutoTest("智慧树章节测试区域 OCR 识别失败，已停止答题");
            return null;
        }
        var response = await _aiControlService.GetChapterAnswers(text, specs);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(response))
        {
            DisableAutoTest("AI 配置或请求异常，未获取到答案（请检查 API Key、接口地址和模型名），已关闭智慧树自动答题");
            return null;
        }
        if (!ChapterAnswerParser.TryParse(response, specs, out var answers))
        {
            DisableAutoTest("智慧树整份试卷答案的题号或选项不匹配，未填写或提交，已停止答题");
            return null;
        }
        return questions.Select((question, index) => (question.Key, Answers:
                (IReadOnlyList<ZhsAnswerOption>)question.Answers.Where(option => answers[index + 1].Contains(option.Marker)).ToArray()))
            .ToDictionary(item => item.Key, item => item.Answers, StringComparer.Ordinal);
    }

    private async Task<bool> SelectRandomAnswersAsync(
        ZhsQuestion question,
        CancellationToken cancellationToken)
    {
        var selectedIndexes = RandomAnswerSelector.Select(
            question.Answers.Count,
            question.AllowsMultipleAnswers);
        if (selectedIndexes.Count == 0)
            return DisableRandomTest("未识别到智慧树题目选项，已关闭随机答题");

        await question.ApplyAnswersAsync(selectedIndexes.Select(index => question.Answers[index]).ToArray(), cancellationToken);

        LogInfo($"已随机选择 {selectedIndexes.Count} 个答案");
        return true;
    }

    private bool DisableAutoTest(string message)
    {
        // 章节加载、切题、提交等共用流程也可能由随机答题触发。
        if (_settings.RandomTest)
            return DisableRandomTest(message.Replace("自动答题", "随机答题", StringComparison.Ordinal));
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
        IPage? targetPage = null,
        CancellationToken cancellationToken = default) =>
        PageErrorDiagnostics.ReportErrorAsync(
            targetPage ?? _page,
            _settings,
            _logService,
            LogSource,
            message,
            exception,
            LearningPlatformCatalog.ZhiHuiShu,
            cancellationToken);

}
