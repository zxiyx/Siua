using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>表示定位到的可播放音频媒体及其显示名称。</summary>
public sealed record XxtAudioTarget(
    ILocator MediaElement,
    ILocator? PlayButton,
    string DisplayName);

/// <summary>音频播放选项；听力识别模式下强制取消静音并保持原速从头播放。</summary>
public sealed record XxtAudioPlaybackOptions(
    bool ForTranscription,
    bool IsMuted,
    double PlaybackRate,
    bool TryFinish);

/// <summary>复用型学习通音频播放工具，同时服务于独立录音任务点与听力题内嵌音频。</summary>
public static class XxtAudioPlayer
{
    private const int PlayClickTimeout = 1500;

    private const string DirectMediaSelector = "audio, audio.vjs-tech, video.vjs-tech";
    private const string PlayButtonSelector =
        ".vjs-big-play-button, .vjs-play-control, .play-btn, .audio-play, .ans-audio-play, " +
        "button[aria-label*='播放'], button[title*='播放'], [role='button'][aria-label*='播放'], [class*='playBtn']";

    public static async Task<IReadOnlyList<XxtAudioTarget>> DiscoverTargetsAsync(
        ILocator scope,
        CancellationToken cancellationToken = default,
        string? excludeAncestorSelector = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targets = new List<XxtAudioTarget>();
        var visitedMediaIds = new HashSet<string>(StringComparer.Ordinal);

        await CollectFromScopeAsync(scope, targets, visitedMediaIds, depth: 0, excludeAncestorSelector, cancellationToken);
        return targets;
    }

    private static async Task CollectFromScopeAsync(
        ILocator scope,
        List<XxtAudioTarget> targets,
        HashSet<string> visitedIds,
        int depth,
        string? excludeAncestorSelector,
        CancellationToken cancellationToken)
    {
        var mediaLocator = scope.Locator(DirectMediaSelector);
        var mediaCount = await mediaLocator.CountAsync().WaitAsync(cancellationToken);
        for (var index = 0; index < mediaCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var media = mediaLocator.Nth(index);
            var info = await media.EvaluateAsync<MediaProbeInfo?>("""
                (element, excludeSelector) => {
                    if (!element) return null;
                    if (excludeSelector && element.closest(excludeSelector))
                        return null;
                    const tag = element.tagName?.toLowerCase();
                    if (tag === 'video' && !element.closest('.ans-insertaudio, .audio-js, [module=insertaudio]'))
                        return null;
                    // 跳过页面隐藏的朗读模板（如 #auditionAudio）。
                    const style = getComputedStyle(element);
                    const hasSrc = !!(element.currentSrc || element.getAttribute('src') || element.querySelector('source[src]')?.getAttribute('src'));
                    if (element.id === 'auditionAudio' && !hasSrc)
                        return null;
                    if ((style.display === 'none' || element.hidden) && !hasSrc && !element.closest('.video-js, .audio-js'))
                        return null;
                    const key = element.id || `${tag}:${element.currentSrc || element.getAttribute('src') || element.querySelector('source[src]')?.getAttribute('src') || ''}`;
                    const host = element.closest('.ans-attach-ct, .video-js, .audio-js, .ans-audio-player, [aria-label]');
                    const name = element.getAttribute('aria-label')
                        || element.getAttribute('title')
                        || host?.getAttribute('aria-label')
                        || host?.getAttribute('name')
                        || '';
                    return { key, name, hasSrc };
                }
                """, excludeAncestorSelector).WaitAsync(cancellationToken);

            if (info is null)
                continue;

            var uniqueKey = $"{depth}:{index}:{info.Key}";
            if (!string.IsNullOrEmpty(info.Key) && !visitedIds.Add(uniqueKey))
                continue;

            var playButton = scope.Locator(PlayButtonSelector).First;
            if (await playButton.CountAsync().WaitAsync(cancellationToken) == 0)
                playButton = null;

            targets.Add(new XxtAudioTarget(media, playButton, info.Name ?? string.Empty));
        }

        if (depth >= 2)
            return;

        // 跳过 UEditor 富文本编辑器 iframe，只进入音频或通用内容 iframe。
        var iframes = scope.Locator("iframe:not([id^='ueditor_'])");
        var frameCount = await iframes.CountAsync().WaitAsync(cancellationToken);
        for (var index = 0; index < frameCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var iframe = iframes.Nth(index);
            var skip = await iframe.EvaluateAsync<bool>("""
                (el, excludeSelector) => (!!excludeSelector && !!el.closest(excludeSelector)) ||
                    (!!el.closest('.edui-editor, .edui-editor-iframeholder, .Zy_ulTk')
                    && !(el.getAttribute('module') === 'insertaudio'
                         || el.classList.contains('ans-insertaudio')
                         || (el.getAttribute('src') || '').includes('/modules/audio/')))
                """, excludeAncestorSelector).WaitAsync(cancellationToken);
            if (skip)
                continue;

            var handle = await iframe.ElementHandleAsync(new LocatorElementHandleOptions { Timeout = 1500 });
            if (handle is null)
                continue;

            IFrame? childFrame;
            try { childFrame = await handle.ContentFrameAsync(); }
            finally { await handle.DisposeAsync(); }

            if (childFrame is null || childFrame.IsDetached)
                continue;

            try
            {
                await XxtPageResolver.WaitForFrameContentAsync(childFrame, iframe);
                var frameName = await iframe.GetAttributeAsync("name")
                    ?? await iframe.GetAttributeAsync("aria-label")
                    ?? string.Empty;
                var beforeCount = targets.Count;
                await CollectFromFrameAsync(childFrame, targets, visitedIds, depth + 1, frameName, excludeAncestorSelector, cancellationToken);
                if (targets.Count == beforeCount && await IsExplicitAudioFrameAsync(iframe))
                {
                    // 某些音频播放器会在脚本初始化后异步挂载 <audio>，稍等后再探测一次。
                    await childFrame.Locator(DirectMediaSelector).First.WaitForAsync(new LocatorWaitForOptions
                    {
                        State = WaitForSelectorState.Attached,
                        Timeout = 5_000
                    }).WaitAsync(cancellationToken);
                    await CollectFromFrameAsync(childFrame, targets, visitedIds, depth + 1, frameName, excludeAncestorSelector, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private static async Task CollectFromFrameAsync(
        IFrame frame,
        List<XxtAudioTarget> targets,
        HashSet<string> visitedIds,
        int depth,
        string fallbackName,
        string? excludeAncestorSelector,
        CancellationToken cancellationToken)
    {
        var before = targets.Count;
        await CollectFromScopeAsync(frame.Locator("body"), targets, visitedIds, depth, excludeAncestorSelector, cancellationToken);
        for (var i = before; i < targets.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(targets[i].DisplayName) && !string.IsNullOrWhiteSpace(fallbackName))
                targets[i] = targets[i] with { DisplayName = fallbackName };
        }
    }

    private static async Task<bool> IsExplicitAudioFrameAsync(ILocator iframe)
    {
        var module = await iframe.GetAttributeAsync("module") ?? string.Empty;
        var cls = await iframe.GetAttributeAsync("class") ?? string.Empty;
        var src = await iframe.GetAttributeAsync("src") ?? string.Empty;
        return string.Equals(module, "insertaudio", StringComparison.OrdinalIgnoreCase) ||
               cls.Contains("ans-insertaudio", StringComparison.OrdinalIgnoreCase) ||
               src.Contains("/modules/audio/", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> PlayToEndAsync(
        XxtAudioTarget target,
        XxtAudioPlaybackOptions options,
        CancellationToken cancellationToken = default,
        Func<Task>? handlePopups = null,
        Func<Task<bool>>? onPlaybackStalled = null,
        Func<Task<bool>>? isTaskCompletedAsync = null,
        int stallThresholdMilliseconds = 12_000)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var media = target.MediaElement;
        await media.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached }).WaitAsync(cancellationToken);

        try
        {
            await media.EvaluateAsync("el => el.scrollIntoView({ block: 'center', inline: 'nearest' })")
                .WaitAsync(cancellationToken);
        }
        catch (PlaywrightException) { }

        if (options.ForTranscription)
        {
            // 听力识别必须有声、满音量、原速且从头播放。
            await media.EvaluateAsync("""
                element => {
                    element.muted = false;
                    element.volume = 1.0;
                    element.playbackRate = 1.0;
                    if (element.ended || element.currentTime > 0.5)
                        element.currentTime = 0;
                }
                """).WaitAsync(cancellationToken);
        }
        else
        {
            await ApplyNonTranscriptionOptionsAsync(media, options, cancellationToken);
        }

        await StartPlaybackAsync(target, options, cancellationToken);

        if (!options.ForTranscription && options.TryFinish)
        {
            var jumped = await TryFinishAsync(media, options, cancellationToken);
            if (jumped)
            {
                // 若任务已完成直接返回，否则继续等待短暂结束事件。
                if (isTaskCompletedAsync is not null && await isTaskCompletedAsync())
                    return true;
            }
        }

        var duration = await TryWaitForDurationAsync(media, cancellationToken, maxAttempts: 12);
        var maxWaitMs = duration.HasValue
            ? Math.Clamp((int)(duration.Value * 1500) + 60_000, 120_000, 3_600_000)
            : 1_800_000;

        var timer = Stopwatch.StartNew();
        var lastTime = -1d;
        var lastProgress = 0L;
        var lastStallProbe = -Math.Max(15_000L, stallThresholdMilliseconds);
        var hadStarted = false;

        while (timer.ElapsedMilliseconds < maxWaitMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (handlePopups is not null)
                await handlePopups();

            if (!options.ForTranscription && isTaskCompletedAsync is not null && await isTaskCompletedAsync())
                return true;

            var state = await ReadMediaStateAsync(media, cancellationToken);
            if (state.CurrentTime > 0.1 || !state.Paused)
                hadStarted = true;

            if (state.Ended || state.HasVjsEnded ||
                (hadStarted && state.Duration > 0 && state.CurrentTime >= state.Duration - 0.25 && state.Paused))
                return true;

            if (Math.Abs(state.CurrentTime - lastTime) > 0.1)
            {
                lastTime = state.CurrentTime;
                lastProgress = timer.ElapsedMilliseconds;
            }
            else if (onPlaybackStalled is not null &&
                     timer.ElapsedMilliseconds - lastProgress >= stallThresholdMilliseconds &&
                     timer.ElapsedMilliseconds - lastStallProbe >= Math.Max(15_000L, stallThresholdMilliseconds))
            {
                lastStallProbe = timer.ElapsedMilliseconds;
                if (await onPlaybackStalled())
                    lastProgress = timer.ElapsedMilliseconds;
            }

            if (options.ForTranscription)
            {
                await media.EvaluateAsync("""
                    element => {
                        if (element.muted) element.muted = false;
                        if (element.volume < 0.99) element.volume = 1.0;
                        if (Math.abs(element.playbackRate - 1.0) > 0.01) element.playbackRate = 1.0;
                    }
                    """).WaitAsync(cancellationToken);
            }
            else
            {
                await ApplyNonTranscriptionOptionsAsync(media, options, cancellationToken);
            }

            if (state.Paused && !state.Ended)
            {
                try
                {
                    await PlayThroughApiAsync(media, cancellationToken);
                }
                catch (InvalidOperationException) when (
                    onPlaybackStalled is not null &&
                    timer.ElapsedMilliseconds - lastStallProbe >= Math.Max(15_000L, stallThresholdMilliseconds))
                {
                    lastStallProbe = timer.ElapsedMilliseconds;
                    if (await onPlaybackStalled())
                    {
                        lastProgress = timer.ElapsedMilliseconds;
                        await PlayThroughApiAsync(media, cancellationToken);
                    }
                    else
                    {
                        throw;
                    }
                }
            }

            await Task.Delay(500, cancellationToken);
        }

        var finalState = await ReadMediaStateAsync(media, cancellationToken);
        return finalState.Ended || finalState.HasVjsEnded;
    }

    private static async Task StartPlaybackAsync(
        XxtAudioTarget target,
        XxtAudioPlaybackOptions options,
        CancellationToken cancellationToken)
    {
        if (target.PlayButton is not null)
        {
            try
            {
                if (await target.PlayButton.CountAsync().WaitAsync(cancellationToken) > 0 &&
                    await target.PlayButton.IsVisibleAsync().WaitAsync(cancellationToken))
                {
                    await target.PlayButton.ClickAsync(new LocatorClickOptions { Timeout = PlayClickTimeout })
                        .WaitAsync(cancellationToken);
                }
            }
            catch (TimeoutException) { }
            catch (PlaywrightException) { }
        }

        var state = await ReadMediaStateAsync(target.MediaElement, cancellationToken);
        if (!state.Paused || state.Ended)
            return;

        if (!options.ForTranscription)
            await ApplyNonTranscriptionOptionsAsync(target.MediaElement, options, cancellationToken);

        await PlayThroughApiAsync(target.MediaElement, cancellationToken);
    }

    private static async Task<bool> TryFinishAsync(
        ILocator media,
        XxtAudioPlaybackOptions options,
        CancellationToken cancellationToken)
    {
        var duration = await TryWaitForDurationAsync(media, cancellationToken, maxAttempts: 20);
        if (duration is null)
            return false;

        await media.EvaluateAsync("(element, time) => { element.currentTime = time; }", duration.Value * 0.999)
            .WaitAsync(cancellationToken);
        await ApplyNonTranscriptionOptionsAsync(media, options, cancellationToken);
        await PlayThroughApiAsync(media, cancellationToken);
        await Task.Delay(500, cancellationToken);

        var currentTime = await media.EvaluateAsync<double>("element => element.currentTime || 0")
            .WaitAsync(cancellationToken);
        return currentTime / duration.Value >= 0.99;
    }

    private static async Task ApplyNonTranscriptionOptionsAsync(
        ILocator media,
        XxtAudioPlaybackOptions options,
        CancellationToken cancellationToken)
    {
        await media.EvaluateAsync(
            "(element, opt) => { element.playbackRate = opt.rate; element.muted = opt.muted; }",
            new { rate = options.PlaybackRate, muted = options.IsMuted }).WaitAsync(cancellationToken);
    }

    private static async Task PlayThroughApiAsync(ILocator media, CancellationToken cancellationToken)
    {
        var resumed = await media.EvaluateAsync<bool>("""
            async element => {
                if (element.ended || !element.paused) return true;
                const win = element.ownerDocument.defaultView;
                const root = element.closest('.video-js, .audio-js, #video, #audio');
                const player = root?.id && typeof win?.videojs?.getPlayer === 'function'
                    ? win.videojs.getPlayer(root.id) : null;
                let timer;
                try {
                    const playback = player ? player.play() : element.play();
                    await Promise.race([
                        Promise.resolve(playback),
                        new Promise(resolve => { timer = setTimeout(resolve, 1500); })
                    ]);
                    return element.ended || !element.paused;
                } catch {
                    return false;
                } finally {
                    clearTimeout(timer);
                }
            }
            """).WaitAsync(cancellationToken);

        if (!resumed)
            throw new InvalidOperationException("音频未能开始或恢复播放，请检查页面播放限制或弹窗遮挡。");
    }

    private static async Task<double?> TryWaitForDurationAsync(
        ILocator media,
        CancellationToken cancellationToken,
        int maxAttempts)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var duration = await media.EvaluateAsync<double>("element => element.duration || 0")
                .WaitAsync(cancellationToken);
            if (double.IsFinite(duration) && duration > 0)
                return duration;
            await Task.Delay(250, cancellationToken);
        }
        return null;
    }

    private static Task<MediaStateInfo> ReadMediaStateAsync(ILocator media, CancellationToken cancellationToken) =>
        media.EvaluateAsync<MediaStateInfo>("""
            element => {
                const root = element.closest('.video-js, .audio-js, #video, #audio');
                return {
                    paused: !!element.paused,
                    ended: !!element.ended,
                    currentTime: Number.isFinite(element.currentTime) ? element.currentTime : 0,
                    duration: Number.isFinite(element.duration) ? element.duration : 0,
                    hasVjsEnded: !!root?.classList.contains('vjs-ended')
                };
            }
            """).WaitAsync(cancellationToken);

    private sealed class MediaProbeInfo
    {
        public string? Key { get; set; }
        public string? Name { get; set; }
        public bool HasSrc { get; set; }
    }

    private sealed class MediaStateInfo
    {
        public bool Paused { get; set; }
        public bool Ended { get; set; }
        public double CurrentTime { get; set; }
        public double Duration { get; set; }
        public bool HasVjsEnded { get; set; }
    }
}

/// <summary>封装学习通独立音频（仅录音）章节任务点的完成检测与播放。</summary>
public sealed class XxtAudio
{
    private readonly ILocator _container;
    private readonly GlobalSettings _settings;
    private XxtAudioTarget? _target;

    public XxtAudio(ILocator container, GlobalSettings settings, string displayName = "")
    {
        _container = container;
        _settings = settings;
        DisplayName = displayName;
    }

    public string DisplayName { get; private set; }

    public async Task<bool> IsCompletedAsync()
    {
        // 仅录音页面中图标通常为 .ans-job-icon[aria-label='任务点未完成']（不含 .ans-job-icon-clear）。
        return await _container.EvaluateAsync<bool>("""
            el => {
                if (el.classList.contains('ans-job-finished'))
                    return true;
                const icon = el.querySelector('.ans-job-icon');
                if (!icon)
                    return true;
                const label = icon.getAttribute('aria-label') || '';
                if (label.includes('已完成'))
                    return true;
                return !label.includes('未完成');
            }
            """);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targets = await XxtAudioPlayer.DiscoverTargetsAsync(_container, cancellationToken);
        if (targets.Count == 0)
            throw new PlaywrightException("未能从音频任务点容器中定位到可播放的音频元素。");

        _target = targets[0];
        if (string.IsNullOrWhiteSpace(DisplayName))
            DisplayName = _target.DisplayName;
    }

    public Task<bool> PlayToEndAsync(
        CancellationToken cancellationToken = default,
        Func<Task>? handlePopups = null,
        Func<Task<bool>>? onPlaybackStalled = null)
    {
        var target = _target ?? throw new InvalidOperationException("音频任务点尚未初始化。");
        var options = new XxtAudioPlaybackOptions(
            ForTranscription: false,
            IsMuted: _settings.IsMuted,
            PlaybackRate: _settings.VideoPlayRate,
            TryFinish: _settings.TryFinishVideo);

        return XxtAudioPlayer.PlayToEndAsync(
            target,
            options,
            cancellationToken,
            handlePopups: handlePopups,
            onPlaybackStalled: onPlaybackStalled,
            isTaskCompletedAsync: IsCompletedAsync);
    }
}
