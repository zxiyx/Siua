using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;

namespace Siua.Core.Zhs;

/// <summary>处理智慧树学习弹窗；累计时长课程通过目录标记确认完成。</summary>
public sealed class ZhsStudyVideoPage(
    IPage page,
    Action<string>? log = null,
    string? diagnosticDirectory = null,
    OverlayInterceptor? overlayInterceptor = null,
    GlobalSettings? settings = null)
{
    private ILocator Video => page.Locator("#vjs_container_html5_api").First;
    private long _lastProactiveScanTick;
    private const string KnownDialogs = ".dialog-warn, .dialog-read, #playTopic-dialog, .ai-class-exercise-dialog";
    private const string Dialogs = KnownDialogs + ", .el-overlay, .el-dialog__wrapper, .el-message-box__wrapper, [role='dialog'], [aria-modal='true'], dialog[open], .v-modal, div[class*='dialog-']";

    public async Task RunWithPopupHandlingAsync(Func<Task> action, CancellationToken token = default)
    {
        var autoLearnAttempts = 0;
        var dialogAttempts = 0;
        while (true)
        {
            await CloseStudyPopupsAsync(token, probeCenterOverlays: false);
            try { await action().WaitAsync(token); return; }
            catch (Exception ex) when (
                (ex is TimeoutException || (ex is PlaywrightException && OverlayHtmlParser.IsOverlayBlockingError(ex, ex.Message))) &&
                !page.IsClosed)
            {
                if (overlayInterceptor is not null &&
                    await overlayInterceptor.TryDismissVisibleOverlaysAsync(page, token))
                {
                    continue;
                }

                // 启用遮罩自学习时，先尝试识别未知阻塞弹窗（如未适配的 .el-overlay / [role='dialog']），避免直接卡在手动等待。
                if (overlayInterceptor is not null &&
                    settings is { EnableOverlayInterceptor: true, AutoLearnOverlayOnError: true } &&
                    autoLearnAttempts < 2 &&
                    await page.Locator(KnownDialogs).Filter(new() { Visible = true }).CountAsync() == 0)
                {
                    autoLearnAttempts++;
                    if (await overlayInterceptor.TryAutoLearnAndDismissAsync(page, ex, "智慧树页面操作被遮罩阻挡", token))
                        continue;
                }

                if (await page.Locator(Dialogs).Filter(new() { Visible = true }).CountAsync() > 0 &&
                    dialogAttempts < 2)
                {
                    dialogAttempts++;
                    // 点击期间新出现遮罩时处理后重试原操作，不跳过当前小节。
                    await CloseStudyPopupsAsync(token, probeCenterOverlays: false);
                    continue;
                }

                throw;
            }
        }
    }

    public async Task CloseStudyPopupsAsync(CancellationToken cancellationToken = default, bool probeCenterOverlays = true)
    {
        // 弹题必须先作答才能关闭；不处理考试提交确认或成绩窗口。
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (overlayInterceptor is not null &&
                await overlayInterceptor.TryDismissVisibleOverlaysAsync(page, cancellationToken))
            {
                continue;
            }

            var unknown = page.Locator(Dialogs).Filter(new LocatorFilterOptions { Visible = true });
            // 已知弹窗内的 role=dialog 不是新窗口；独立遮罩仅在没有已知窗口时接管。
            var handledUnknownByRule = false;
            foreach (var candidate in await unknown.ElementHandlesAsync())
            {
                try
                {
                    if (!await candidate.EvaluateAsync<bool>("""
                        (node, known) => !node.closest(known) && !node.querySelector(known) &&
                            (!node.matches('.v-modal') || ![...document.querySelectorAll(known)].some(n => n.getBoundingClientRect().height > 0))
                        """, KnownDialogs)) continue;

                    if (overlayInterceptor is not null &&
                        await overlayInterceptor.HasMatchingVisibleCustomOverlayAsync(page))
                    {
                        if (await overlayInterceptor.TryDismissVisibleOverlaysAsync(page, cancellationToken))
                        {
                            handledUnknownByRule = true;
                            break;
                        }
                    }

                    if (overlayInterceptor is not null &&
                        settings is { EnableOverlayInterceptor: true, AutoLearnOverlayOnError: true } &&
                        await overlayInterceptor.TryDiscoverAndDismissAsync(page, "未知弹窗触发", cancellationToken))
                    {
                        handledUnknownByRule = true;
                        break;
                    }

                    await WaitForManualCloseAsync(candidate, cancellationToken);
                }
                finally { await candidate.DisposeAsync(); }
            }
            if (handledUnknownByRule)
                continue;

            var closed = false;
            var pending = false;
            ILocator? failedDialog = null;
            foreach (var (ruleId, selector, closeSelector) in new[]
            {
                (OverlayRuleDefaults.ZhsWarnId, ".dialog-warn", ".talk-later-btn"),
                (OverlayRuleDefaults.ZhsReadId, ".dialog-read", ".iconguanbi"),
                (OverlayRuleDefaults.ZhsVideoQuizId, "#playTopic-dialog", ".dialog-footer .btn, button[aria-label='Close']"),
                (OverlayRuleDefaults.ZhsAiExerciseId, ".ai-class-exercise-dialog", ".ai-class-exercise-dialog-header .header-icon")
            })
            {
                if (settings is not null && !settings.IsBuiltInRuleEnabled(ruleId))
                    continue;
                var dialog = page.Locator(selector).First;
                if (await dialog.CountAsync() == 0 || !await dialog.IsVisibleAsync())
                    continue;
                pending = true;
                var close = dialog.Locator(closeSelector).Last;
                // 学习提示可能叠在一起；被挡住时先尝试另一个关闭按钮。
                try
                {
                    if (selector == ".ai-class-exercise-dialog")
                    {
                        try { await AnswerAiExerciseAsync(dialog, cancellationToken); }
                        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
                        {
                            var element = await dialog.ElementHandleAsync();
                            if (element is not null)
                            {
                                try { await WaitForManualCloseAsync(element, cancellationToken); }
                                finally { await element.DisposeAsync(); }
                            }
                        }
                        closed = true;
                        continue;
                    }
                    if (selector == "#playTopic-dialog")
                        await AnswerVideoQuizAsync(dialog, cancellationToken);
                    await close.ClickAsync(new LocatorClickOptions { Timeout = 1_000 });
                    await dialog.WaitForAsync(new LocatorWaitForOptions
                    { State = WaitForSelectorState.Hidden, Timeout = 5_000 }).WaitAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
                { failedDialog = dialog; continue; }
                closed = true;
            }
            if (!pending)
            {
                if (probeCenterOverlays &&
                    overlayInterceptor is not null &&
                    settings is { EnableOverlayInterceptor: true, AutoLearnOverlayOnError: true })
                {
                    var now = Environment.TickCount64;
                    if (_lastProactiveScanTick == 0 || now - _lastProactiveScanTick >= 3_000)
                    {
                        _lastProactiveScanTick = now;
                        if (await overlayInterceptor.TryDiscoverAndDismissAsync(
                                page,
                                "中心遮罩探测",
                                cancellationToken,
                                blockingOnly: true))
                        {
                            continue;
                        }
                    }
                }
                return;
            }
            if (!closed)
            {
                var element = await failedDialog!.ElementHandleAsync();
                if (element is null) continue;
                try { await WaitForManualCloseAsync(element, cancellationToken); }
                finally { await element.DisposeAsync(); }
            }
        }
    }

    private async Task WaitForManualCloseAsync(IElementHandle dialog, CancellationToken token)
    {
        if (!await dialog.IsVisibleAsync()) return;
        ManualOverlayRecordingHandle? recording = null;
        if (overlayInterceptor is not null &&
            settings is { EnableOverlayInterceptor: true, AutoRecordManualOverlay: true })
        {
            recording = await OverlayRuntimeProbe.StartManualCloseRecordingAsync(dialog, token);
        }

        var saved = await ZhsPopupDiagnostics.SaveAsync(dialog, token, diagnosticDirectory);
        log?.Invoke("检测到未适配或无法自动处理的智慧树提示窗口，请在浏览器中手动处理并关闭；程序正在等待，关闭后自动继续。" + saved);
        while (await dialog.IsVisibleAsync())
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(500, token);
        }

        if (recording is not null && overlayInterceptor is not null)
        {
            var recordedRule = await OverlayRuntimeProbe.CompleteManualCloseRecordingAsync(
                recording,
                LearningPlatformCatalog.ZhiHuiShu,
                token);
            if (recordedRule is not null && overlayInterceptor.TrySaveRecordedRule(recordedRule))
            {
                log?.Invoke($"提示窗口已关闭，已记住本次关闭操作「{recordedRule.Name}」，下次出现将自动处理");
                return;
            }
        }

        log?.Invoke("提示窗口已关闭，继续当前任务");
    }

    private static async Task AnswerAiExerciseAsync(ILocator dialog, CancellationToken token)
    {
        var questions = dialog.Locator(".ques-list .item:visible");
        if (await questions.CountAsync() == 0) throw new InvalidOperationException("随堂练习尚未加载题目");
        foreach (var question in await questions.AllAsync())
        {
            var options = question.Locator(".option:visible");
            var count = await options.CountAsync();
            if (count == 0) throw new InvalidOperationException("随堂练习没有可选项");
            // 仅随机点击控件；不读取题干、选项正文或正确答案，不调用 AI/OCR。
            await options.Nth(Random.Shared.Next(count)).ClickAsync(new() { Timeout = 1_000 }).WaitAsync(token);
        }
        await dialog.Locator(".el-dialog__footer button.btn").First.ClickAsync(new() { Timeout = 1_000 }).WaitAsync(token);
        await Task.Delay(500, token);
        if (await dialog.IsVisibleAsync())
            await dialog.Locator(".ai-class-exercise-dialog-header .header-icon").ClickAsync(new() { Timeout = 1_000 }).WaitAsync(token);
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 5_000 }).WaitAsync(token);
    }

    private static async Task AnswerVideoQuizAsync(ILocator dialog, CancellationToken token)
    {
        var question = dialog.Locator(".topic:visible").First;
        await question.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }).WaitAsync(token);
        var options = question.Locator(".topic-list .topic-item:visible");
        if (await options.CountAsync() == 0)
            throw new InvalidOperationException("智慧树视频弹题未找到可选答案，已停止，请手动作答。");

        // 平台点击选项即作答，不调用章节测试的提交或 AI 流程。
        var selected = question.Locator(".topic-option-item.active");
        if (await selected.CountAsync() == 0)
        {
            await options.First.ClickAsync(new() { Timeout = 1_000 }).WaitAsync(token);
            await selected.First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }).WaitAsync(token);
            // 选中样式先更新、答案反馈随后到达，留出反馈时间。
            await Task.Delay(500, token);
        }

        var hint = question.Locator("p.answer:visible span").First;
        if (await hint.CountAsync() == 0) return;
        var answer = (await hint.InnerTextAsync().WaitAsync(token)).Trim().TrimEnd('.', '．', '、').ToUpperInvariant();
        if (answer.Length != 1 || answer[0] < 'A' || answer[0] > 'Z')
            return; // 当前样本为单选；其他格式仍可在已作答后关闭。
        for (var i = 0; i < await options.CountAsync(); i++)
        {
            var option = options.Nth(i);
            var marker = option.Locator(".topic-option-item");
            if ((await marker.InnerTextAsync().WaitAsync(token)).Trim().TrimEnd('.', '．', '、').ToUpperInvariant() != answer)
                continue;
            if (await option.Locator(".topic-option-item.active").CountAsync() == 0)
            {
                await option.ClickAsync(new() { Timeout = 1_000 }).WaitAsync(token);
                await option.Locator(".topic-option-item.active").WaitForAsync(
                    new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }).WaitAsync(token);
            }
            return;
        }
        throw new InvalidOperationException("智慧树视频弹题的正确答案与可选项不匹配，请手动作答。");
    }

    public async Task PauseAsync()
    {
        if (await Video.CountAsync() > 0)
            await Video.EvaluateAsync("v => v.pause()");
    }

    public async Task PlaySectionAsync(ZhsSection section, bool muted,
        CancellationToken cancellationToken = default, int timeoutMilliseconds = 7_200_000,
        int reportWaitMilliseconds = 15_000, int stallProbeMilliseconds = 12_000)
    {
        await CloseStudyPopupsAsync(cancellationToken);
        var wasCurrent = await section.IsCurrentAsync();
        var previous = await Video.CountAsync() > 0 ? await Video.ElementHandleAsync() : null;
        try
        {
            var previousSource = previous is null ? "" : await previous.EvaluateAsync<string>(
                "v => v.currentSrc || v.src || ''");
            if (!wasCurrent)
                await section.ClickAsync(cancellationToken);
            var loadTimer = Stopwatch.StartNew();
            var ready = false;
            while (loadTimer.ElapsedMilliseconds < 20_000)
            {
                cancellationToken.ThrowIfCancellationRequested();
                loadTimer.Stop();
                await CloseStudyPopupsAsync(cancellationToken);
                loadTimer.Start();
                if (await section.IsCurrentAsync() && await Video.CountAsync() > 0 &&
                    await Video.EvaluateAsync<bool>("v => v.readyState >= 1 && Number.isFinite(v.duration) && v.duration > 0"))
                {
                    var changed = wasCurrent || previous is null ||
                        await previous.EvaluateAsync<bool>("v => v !== document.querySelector('#vjs_container_html5_api')") ||
                        await Video.EvaluateAsync<string>("v => v.currentSrc || v.src || ''") != previousSource;
                    if (changed) { ready = true; break; }
                }
                await Task.Delay(250, cancellationToken);
            }
            if (!ready)
                throw new TimeoutException("智慧树小节切换后未加载对应视频，已停止以避免操作上一小节。");
        }
        finally
        {
            if (previous is not null) await previous.DisposeAsync();
        }

        var timer = Stopwatch.StartNew();
        var endedSince = -1L;
        var replayCount = 0;
        var lastProgress = 0L;
        var lastStallProbe = -Math.Max(15_000L, stallProbeMilliseconds);
        var lastTime = -1d;
        var source = await Video.EvaluateAsync<string>("v => v.currentSrc || v.src || ''");
        while (timer.ElapsedMilliseconds < timeoutMilliseconds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            timer.Stop();
            await CloseStudyPopupsAsync(cancellationToken);
            timer.Start();
            if (await section.IsCompletedAsync(cancellationToken))
            {
                // 切入测试前停止当前媒体，避免后台继续播放/自动切节。
                if (await section.IsCurrentAsync() && await Video.CountAsync() > 0)
                    await Video.EvaluateAsync("v => v.pause()");
                return;
            }
            if (!await section.IsCurrentAsync())
                throw new InvalidOperationException("播放过程中当前小节发生变化，原小节尚未完成，请在目标小节重新启动任务。");
            if (await Video.EvaluateAsync<string>("v => v.currentSrc || v.src || ''") != source)
                throw new InvalidOperationException("播放过程中视频来源发生变化，已停止以避免误判完成。");

            var currentTime = await Video.EvaluateAsync<double>("v => v.currentTime");
            if (Math.Abs(currentTime - lastTime) > 0.1)
            {
                lastTime = currentTime;
                lastProgress = timer.ElapsedMilliseconds;
            }
            var ended = await Video.EvaluateAsync<bool>("v => v.ended");
            if (ended)
            {
                if (endedSince < 0) endedSince = timer.ElapsedMilliseconds;
                if (timer.ElapsedMilliseconds - endedSince >= reportWaitMilliseconds)
                {
                    if (replayCount++ >= 1)
                        throw new TimeoutException("视频已播完并重播，但目录仍未显示完成标记，请检查学习时长是否正常累计。");
                    await Video.EvaluateAsync("v => { v.currentTime = 0; }");
                    endedSince = -1;
                    lastProgress = timer.ElapsedMilliseconds;
                }
            }
            else endedSince = -1;

            if (timer.ElapsedMilliseconds - lastProgress > 120_000)
                throw new TimeoutException("智慧树视频两分钟未推进，请检查网络、播放器提示或登录状态。");

            if (!ended &&
                overlayInterceptor is not null &&
                settings is { EnableOverlayInterceptor: true, AutoLearnOverlayOnError: true } &&
                timer.ElapsedMilliseconds - lastProgress >= stallProbeMilliseconds &&
                timer.ElapsedMilliseconds - lastStallProbe >= Math.Max(15_000L, stallProbeMilliseconds))
            {
                lastStallProbe = timer.ElapsedMilliseconds;
                timer.Stop();
                var dismissed = await overlayInterceptor.TryDiscoverAndDismissAsync(page, "视频播放停滞", cancellationToken);
                timer.Start();
                if (dismissed)
                    lastProgress = timer.ElapsedMilliseconds;
            }

            await Video.EvaluateAsync("""
                (v, muted) => {
                    v.muted = muted;
                    v.playbackRate = 1;
                    if (v.paused && !v.ended) v.play().catch(() => {});
                }
                """, muted);
            await Task.Delay(1_000, cancellationToken);
        }
        throw new TimeoutException("等待智慧树目录完成标记超时，已停止当前任务。");
    }
}
