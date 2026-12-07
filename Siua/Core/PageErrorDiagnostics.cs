using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Core;

/// <summary>报错时的页面快照与遮罩诊断结果。</summary>
public sealed record ErrorDiagnosticResult(
    string? HtmlFilePath,
    string? PageUrl,
    OverlayRule? LearnedRule,
    bool OverlayAlreadyKnown);

internal sealed record CapturedPageHtml(
    string MainHtml,
    string CombinedHtml,
    IReadOnlyList<string> FrameHtmls,
    string? PageUrl);

/// <summary>在发生浏览器/课程任务报错时捕获完整页面 HTML，保存至文本文件并触发遮罩自动解析学习。</summary>
public static class PageErrorDiagnostics
{
    public static string ResolveErrorHtmlDirectory(string? storageDirectory = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(storageDirectory)
            ? AppContext.BaseDirectory
            : storageDirectory;
        return Path.Combine(baseDir, "Log", "Html");
    }

    public static async Task<string?> CapturePageHtmlAsync(
        IPage? page,
        CancellationToken cancellationToken = default)
    {
        var captured = await CaptureDetailedAsync(page, cancellationToken);
        return captured?.CombinedHtml;
    }

    internal static async Task<CapturedPageHtml?> CaptureDetailedAsync(
        IPage? page,
        CancellationToken cancellationToken = default)
    {
        if (page is null || page.IsClosed)
            return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        string mainHtml;
        string? pageUrl = null;
        try
        {
            pageUrl = page.Url;
            mainHtml = await page.ContentAsync().WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(mainHtml))
            return null;

        var frameHtmls = new List<string>();
        var combinedBuilder = new StringBuilder(mainHtml);

        try
        {
            foreach (var frame in page.Frames)
            {
                if (ReferenceEquals(frame, page.MainFrame) || frame.IsDetached)
                    continue;
                timeoutCts.Token.ThrowIfCancellationRequested();
                try
                {
                    var frameHtml = await frame.ContentAsync().WaitAsync(timeoutCts.Token);
                    if (string.IsNullOrWhiteSpace(frameHtml) ||
                        string.Equals(frameHtml, mainHtml, StringComparison.Ordinal))
                        continue;

                    frameHtmls.Add(frameHtml);
                    combinedBuilder.AppendLine();
                    combinedBuilder.AppendLine($"<!-- ===== CHILD FRAME: {frame.Url} ===== -->");
                    combinedBuilder.AppendLine(frameHtml);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 跨域或已销毁的子框架忽略即可，不影响主页面 HTML 保存。
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 子框架采集超时时保留已采集的主页面 HTML。
        }

        return new CapturedPageHtml(mainHtml, combinedBuilder.ToString(), frameHtmls, pageUrl);
    }

    public static async Task<string?> SaveHtmlSnapshotAsync(
        string html,
        string source,
        string? storageDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var safeSource = SanitizeFileToken(source);
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var fileName = $"Error-{safeSource}-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{shortId}.html.txt";

        var candidates = new[]
        {
            ResolveErrorHtmlDirectory(storageDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Siua", "Log", "Html")
        }.Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var fullPath = Path.Combine(dir, fileName);
                await File.WriteAllTextAsync(fullPath, html, new UTF8Encoding(false), cancellationToken);
                return fullPath;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    public static async Task<ErrorDiagnosticResult> ReportErrorAsync(
        IPage? page,
        GlobalSettings? settings,
        ILogService logService,
        string source,
        string message,
        Exception? exception = null,
        string? platform = null,
        CancellationToken cancellationToken = default,
        bool skipAutoLearn = false)
    {
        var shouldCaptureHtml = page is { IsClosed: false } &&
                                ((settings?.SaveErrorHtml ?? true) || (settings?.AutoLearnOverlayOnError ?? false));

        CapturedPageHtml? captured = null;
        if (shouldCaptureHtml)
        {
            try
            {
                captured = await CaptureDetailedAsync(page, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                captured = null;
            }
        }

        string? savedHtmlPath = null;
        if (captured is not null && (settings?.SaveErrorHtml ?? true))
        {
            savedHtmlPath = await SaveHtmlSnapshotAsync(
                captured.CombinedHtml,
                source,
                settings?.StorageDirectory,
                cancellationToken);
        }

        var detailBuilder = new StringBuilder(message);
        if (!string.IsNullOrWhiteSpace(captured?.PageUrl))
        {
            detailBuilder.AppendLine();
            detailBuilder.Append($"页面地址：{captured.PageUrl}");
        }
        if (!string.IsNullOrWhiteSpace(savedHtmlPath))
        {
            detailBuilder.AppendLine();
            detailBuilder.Append($"页面完整 HTML 已保存：{savedHtmlPath}");
        }

        logService.AddLog(LogLevel.Error, source, detailBuilder.ToString());

        if (!string.IsNullOrWhiteSpace(savedHtmlPath))
            logService.AddLog(LogLevel.Info, source, $"报错页面完整 HTML 已保存：{savedHtmlPath}");

        OverlayRule? learnedRule = null;
        var alreadyKnown = false;

        if (!skipAutoLearn &&
            settings is { AutoLearnOverlayOnError: true } &&
            captured is not null &&
            OverlayHtmlParser.IsOverlayBlockingError(exception, message))
        {
            var htmlCandidates = new List<string> { captured.MainHtml };
            htmlCandidates.AddRange(captured.FrameHtmls);

            foreach (var candidateHtml in htmlCandidates)
            {
                var parseResult = OverlayHtmlParser.TryParseFromPageHtml(
                    candidateHtml,
                    exception?.Message ?? message,
                    platform ?? OverlayPlatforms.All);

                if (!parseResult.Success || parseResult.Rule is null)
                    continue;

                if (settings.HasBuiltInContainer(parseResult.Rule.ContainerSelector, platform))
                {
                    alreadyKnown = true;
                    break;
                }

                if (settings.TryAddOverlayRule(parseResult.Rule, out var existing))
                {
                    learnedRule = parseResult.Rule;
                    logService.AddLog(
                        LogLevel.Info,
                        "Overlay",
                        $"检测到遮罩拦截报错，已自动解析并添加遮罩规则「{learnedRule.Name}」（{learnedRule.KindLabel}：{learnedRule.SelectorSummary}）");
                }
                else
                {
                    alreadyKnown = true;
                    logService.AddLog(
                        LogLevel.Info,
                        "Overlay",
                        $"检测到已知遮罩「{existing?.Name ?? parseResult.Rule.Name}」可能影响了当前操作");
                }
                break;
            }
        }

        return new ErrorDiagnosticResult(savedHtmlPath, captured?.PageUrl, learnedRule, alreadyKnown);
    }

    private static string SanitizeFileToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "App";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim()
            .Select(ch => invalid.Contains(ch) || char.IsWhiteSpace(ch) ? '_' : ch)
            .ToArray();
        var cleaned = new string(chars);
        return cleaned.Length > 20 ? cleaned[..20] : cleaned;
    }
}
