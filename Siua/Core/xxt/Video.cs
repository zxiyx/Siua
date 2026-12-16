using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Siua.Core.Xxt;

/// <summary>封装学习通视频任务的播放与完成检测。</summary>
public sealed class XxtVideo
{
    private const string IncompleteIconSelector =
        "div.ans-job-icon.ans-job-icon-clear[aria-label='任务点未完成']";
    private const string EndedClass = "vjs-ended";
    private const string PausedClass = "vjs-paused";
    private const string StartedClass = "vjs-has-started";
    private const int PlayClickTimeout = 1500;

    private readonly ILocator _container;
    private readonly GlobalSettings _settings;
    private ILocator? _player;
    private ILocator? _videoElement;
    private ILocator? _bigPlayButton;

    public XxtVideo(ILocator container, GlobalSettings settings)
    {
        _container = container;
        _settings = settings;
    }

    public async Task<bool> IsCompletedAsync()
    {
        return await _container.Locator(IncompleteIconSelector).CountAsync() == 0;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var iframeLocator = _container.Locator("iframe").First;
        await iframeLocator.WaitForAsync().WaitAsync(cancellationToken);
        var iframeElement = await iframeLocator.ElementHandleAsync()
            ?? throw new PlaywrightException("无法获取视频 iframe 元素。");
        IFrame frame;
        try
        {
            frame = await iframeElement.ContentFrameAsync()
                ?? throw new PlaywrightException("无法进入视频 iframe。");
        }
        finally { await iframeElement.DisposeAsync(); }
        cancellationToken.ThrowIfCancellationRequested();
        _player = frame.Locator("#video").First;
        _videoElement = frame.Locator("#reader video.vjs-tech").First;
        _bigPlayButton = frame.Locator(".vjs-big-play-button").First;

        await _player.WaitForAsync().WaitAsync(cancellationToken);
        await _videoElement.WaitForAsync().WaitAsync(cancellationToken);
    }

    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var playerClass = await GetPlayerClassAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (HasClass(playerClass, EndedClass))
            return;

        // 在首次播放前应用静音设置，避免 API 后备播放受到自动播放策略限制。
        await ApplyPlaybackSettingsAsync();

        if (!HasClass(playerClass, StartedClass) &&
            await IsUsableAsync(GetBigPlayButton()))
        {
            await ClickPlayOrUseApiAsync(GetBigPlayButton(), cancellationToken);
        }

        if (HasClass(await GetPlayerClassAsync(), PausedClass))
        {
            await ResumeAsync(cancellationToken);
        }
    }

    public async Task<bool> TryFinishAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var video = GetVideoElement();
        var duration = await WaitForDurationAsync(video, cancellationToken);
        if (duration is null)
        {
            return false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        await video.EvaluateAsync("(element, time) => element.currentTime = time", duration.Value * 0.999);
        await ApplyPlaybackSettingsAsync();
        await ResumeAsync(cancellationToken);
        await Task.Delay(500, cancellationToken);

        var currentTime = await video.EvaluateAsync<double>("element => element.currentTime");
        return currentTime / duration.Value >= 0.99;
    }

    public async Task<bool> WaitForEndAsync(
        int timeout = 3_600_000,
        CancellationToken cancellationToken = default,
        Func<Task>? handlePopups = null,
        Func<Task<bool>>? onPlaybackStalled = null,
        int stallThresholdMilliseconds = 12_000)
    {
        var timer = Stopwatch.StartNew();
        var lastTime = -1d;
        var lastProgress = 0L;
        var lastStallProbe = -Math.Max(15_000L, stallThresholdMilliseconds);
        while (timer.ElapsedMilliseconds < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (handlePopups is not null)
                await handlePopups();
            var playerClass = await GetPlayerClassAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (HasClass(playerClass, EndedClass))
            {
                return true;
            }

            var currentTime = await GetVideoElement().EvaluateAsync<double>("element => element.currentTime || 0");
            if (Math.Abs(currentTime - lastTime) > 0.1)
            {
                lastTime = currentTime;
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

            await ApplyPlaybackSettingsAsync();
            try
            {
                await ResumeAsync(cancellationToken);
            }
            catch (InvalidOperationException) when (
                onPlaybackStalled is not null &&
                timer.ElapsedMilliseconds - lastStallProbe >= Math.Max(15_000L, stallThresholdMilliseconds))
            {
                lastStallProbe = timer.ElapsedMilliseconds;
                if (await onPlaybackStalled())
                {
                    lastProgress = timer.ElapsedMilliseconds;
                    if (HasClass(await GetPlayerClassAsync(), EndedClass))
                        return true;
                    await ResumeAsync(cancellationToken);
                }
                else
                {
                    throw;
                }
            }

            await Task.Delay(1000, cancellationToken);
        }

        return HasClass(await GetPlayerClassAsync(), EndedClass);
    }

    /// <summary>读取本视频独立字幕，供章节测验作为答题上下文。</summary>
    public async Task<string?> GetTranscriptAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var iframe = _container.Locator("iframe").First;
            var mid = await iframe.GetAttributeAsync("mid");
            var objectId = await iframe.GetAttributeAsync("objectid");
            if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(objectId))
                return null;

            var courseId = Regex.Match(_container.Page.Url, @"courseId=(\d+)").Groups[1].Value;
            if (courseId.Length == 0)
                return null;

            var subtitleListUrl = "https://mooc1.chaoxing.com/mooc-ans/richvideo/allsubtitle" +
                $"?mid={mid}&objectid={objectId}&courseid={courseId}";
            var api = _container.Page.Context.APIRequest;
            var listResponse = await api.GetAsync(subtitleListUrl);
            if (!listResponse.Ok)
                return null;

            var tracks = JsonSerializer.Deserialize<List<SubtitleTrack>>(
                await listResponse.TextAsync(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            var srtUrl = tracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.Url))?.Url
                ?? tracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.SrtUrl))?.SrtUrl;
            if (string.IsNullOrWhiteSpace(srtUrl))
                return null;

            var srtResponse = await api.GetAsync(srtUrl);
            if (!srtResponse.Ok)
                return null;

            return ParseSrt(await srtResponse.TextAsync());
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException or JsonException or UriFormatException)
        {
            return null;
        }
    }

    private static string? ParseSrt(string srt)
    {
        var text = new List<string>();
        foreach (var line in srt.TrimStart('\uFEFF').Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || int.TryParse(trimmed, out _) || trimmed.Contains("-->"))
                continue;
            text.Add(trimmed);
        }

        var transcript = string.Join(" ", text);
        return transcript.Length > 0 ? transcript : null;
    }

    private async Task ResumeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 拉进度后和播放中恢复均直接使用播放接口，以实际 paused 状态为准。
        // 不再点击控制栏按钮，避免浮层拦截或暂停样式滞后导致反向暂停。
        await PlayThroughApiAsync(cancellationToken);
    }

    private async Task ClickPlayOrUseApiAsync(ILocator button, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await button.ClickAsync(new LocatorClickOptions { Timeout = PlayClickTimeout });
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (TimeoutException)
        {
            // 视频弹题浮层可能截获鼠标事件，即使播放按钮可见也无法点击。
            // 使用原播放器的播放接口，不移除浮层或伪造任务完成状态。
            await PlayThroughApiAsync(cancellationToken);
        }
    }

    private async Task PlayThroughApiAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resumed = await GetVideoElement().EvaluateAsync<bool>("""
            async element => {
                if (element.ended || !element.paused) return true;
                const win = element.ownerDocument.defaultView;
                const root = element.closest('.video-js, #video');
                const player = root?.id && typeof win.videojs?.getPlayer === 'function'
                    ? win.videojs.getPlayer(root.id) : null;
                let timer;
                try {
                    // 复用已创建的 Video.js 实例，旧播放器则使用原生 media.play()。
                    // play() 可能长期 pending，因此只等待有限时间并核对真实播放状态。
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
        cancellationToken.ThrowIfCancellationRequested();
        if (!resumed)
            throw new InvalidOperationException("视频未能恢复播放，请检查视频弹题或浏览器播放限制。");
    }

    private async Task ApplyPlaybackSettingsAsync()
    {
        await GetVideoElement().EvaluateAsync(
            "(element, options) => { element.playbackRate = options.rate; element.muted = options.muted; }",
            new { rate = _settings.VideoPlayRate, muted = _settings.IsMuted });
    }

    private static async Task<double?> WaitForDurationAsync(
        ILocator video,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var duration = await video.EvaluateAsync<double>("element => element.duration");
            if (double.IsFinite(duration) && duration > 0)
            {
                return duration;
            }

            await Task.Delay(250, cancellationToken);
        }

        return null;
    }

    private async Task<string> GetPlayerClassAsync()
    {
        return await GetPlayer().GetAttributeAsync("class") ?? string.Empty;
    }

    private static bool HasClass(string classNames, string expected)
    {
        return classNames.Contains(expected, StringComparison.Ordinal);
    }

    private static async Task<bool> IsUsableAsync(ILocator locator)
    {
        return await locator.CountAsync() > 0 && await locator.IsVisibleAsync();
    }

    private ILocator GetPlayer() =>
        _player ?? throw new InvalidOperationException("视频尚未初始化。");

    private ILocator GetVideoElement() =>
        _videoElement ?? throw new InvalidOperationException("视频尚未初始化。");

    private ILocator GetBigPlayButton() =>
        _bigPlayButton ?? throw new InvalidOperationException("视频尚未初始化。");

    private sealed record SubtitleTrack(string? Url, string? SrtUrl);
}
