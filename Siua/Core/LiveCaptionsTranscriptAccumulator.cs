using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Siua.Core;

/// <summary>
/// 对 Windows Live Captions 滚动字幕窗口的连续快照做基线过滤与增量去重拼接。
/// </summary>
public sealed partial class LiveCaptionsTranscriptAccumulator
{
    private static readonly string[] PlaceholderTexts =
    [
        "ready to caption",
        "ready to caption.",
        "live captions",
        "downloading",
        "准备就绪",
        "可开始生成字幕",
        "正在准备实时字幕",
        "正在下载",
        "实时字幕"
    ];

    private readonly object _sync = new();
    private readonly List<string> _committedLines = [];
    private string[] _activeLines = [];
    private string[] _baselineLines = [];

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public string LatestSnapshot
    {
        get
        {
            lock (_sync)
            {
                return string.Join(" ", _activeLines);
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _committedLines.Clear();
            _activeLines = [];
            _baselineLines = [];
        }
    }

    /// <summary>
    /// 在开始新的听力片段前记录当前字幕窗口的残留内容，后续仅采集其之后新增的文本。
    /// </summary>
    public void SetBaseline(string? snapshot)
    {
        lock (_sync)
        {
            _committedLines.Clear();
            _activeLines = [];
            _baselineLines = NormalizeLines(snapshot);
        }
    }

    /// <summary>
    /// 喂入一次 Live Captions 的完整可视文本快照。返回当前累计全文是否发生变化。
    /// </summary>
    public bool Feed(string? rawSnapshot)
    {
        var currentLines = NormalizeLines(rawSnapshot);
        lock (_sync)
        {
            if (currentLines.Length == 0)
                return false;

            if (_baselineLines.Length > 0)
            {
                var trimmed = StripBaselinePrefix(currentLines, _baselineLines);
                if (trimmed.Length == 0)
                    return false;

                // 一旦字幕窗口内容已经脱离基线，清空基线以免后续误匹配。
                if (!StartsWithBaseline(currentLines, _baselineLines))
                    _baselineLines = [];

                currentLines = trimmed;
            }

            if (_activeLines.Length == 0)
            {
                _activeLines = currentLines;
                return true;
            }

            if (AreLinesEqual(_activeLines, currentLines))
                return false;

            // 先尝试在行级别寻找滑动重叠：旧窗口的后半段（允许最后一行被实时修订）匹配新窗口的前缀。
            var lineOverlap = FindLineOverlap(_activeLines, currentLines);
            if (lineOverlap > 0)
            {
                var scrolledOutCount = _activeLines.Length - lineOverlap;
                for (var i = 0; i < scrolledOutCount; i++)
                    AppendCommittedLine(_activeLines[i]);
                _activeLines = currentLines;
                return true;
            }

            // 单行/长段落模式下，Live Captions 会在同一行末尾追加单词并从顶部裁剪旧单词。
            if (_activeLines.Length == 1 && currentLines.Length == 1)
            {
                var merged = MergeSingleLine(_activeLines[0], currentLines[0]);
                if (merged is not null)
                {
                    _activeLines = [merged];
                    return true;
                }
            }

            // 整体段落级别按单词重叠（容忍末尾 1~3 个词被实时识别修正）。
            var wordMerged = TryMergeByWordOverlap(_activeLines, currentLines);
            if (wordMerged.Matched)
            {
                foreach (var line in wordMerged.CommittedPrefix)
                    AppendCommittedLine(line);
                _activeLines = currentLines;
                return true;
            }

            // 完全无重叠说明窗口滚动超过一屏或重新开始一段识别，提交旧内容再开启新一段。
            foreach (var line in _activeLines)
                AppendCommittedLine(line);
            _activeLines = currentLines;
            return true;
        }
    }

    public string GetFullTranscript()
    {
        lock (_sync)
        {
            var all = new List<string>(_committedLines.Count + _activeLines.Length);
            all.AddRange(_committedLines);
            foreach (var line in _activeLines)
            {
                if (all.Count == 0 || !string.Equals(all[^1], line, StringComparison.OrdinalIgnoreCase))
                    all.Add(line);
            }

            return string.Join(" ", all).Trim();
        }
    }

    private void AppendCommittedLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        if (_committedLines.Count > 0 &&
            string.Equals(_committedLines[^1], line, StringComparison.OrdinalIgnoreCase))
            return;
        _committedLines.Add(line);
    }

    private static string[] StripBaselinePrefix(string[] currentLines, string[] baselineLines)
    {
        // 情况 A：基线仍在当前窗口顶部（完全相同或仅最后一行继续追加）。
        var prefix = FindLineOverlap(baselineLines, currentLines);
        if (prefix > 0 && prefix <= baselineLines.Length)
        {
            // 若 baseline 的最后一行是 currentLines[prefix - 1] 的前缀，把新增尾部留下来。
            if (prefix == baselineLines.Length &&
                currentLines.Length >= prefix &&
                !string.Equals(currentLines[prefix - 1], baselineLines[^1], StringComparison.OrdinalIgnoreCase) &&
                currentLines[prefix - 1].StartsWith(baselineLines[^1], StringComparison.OrdinalIgnoreCase))
            {
                var remainder = currentLines[prefix - 1][baselineLines[^1].Length..].Trim();
                var tail = currentLines[prefix..];
                return string.IsNullOrEmpty(remainder) ? tail : [remainder, .. tail];
            }

            return currentLines[prefix..];
        }

        // 情况 B：单行残留继续在尾部追加内容。
        if (baselineLines.Length == 1 && currentLines.Length >= 1)
        {
            var baseLine = baselineLines[0];
            var first = currentLines[0];
            if (first.Equals(baseLine, StringComparison.OrdinalIgnoreCase))
                return currentLines[1..];
            if (first.StartsWith(baseLine, StringComparison.OrdinalIgnoreCase))
            {
                var diff = first[baseLine.Length..].Trim();
                return string.IsNullOrEmpty(diff) ? currentLines[1..] : [diff, .. currentLines[1..]];
            }

            var baseWords = SplitWords(baseLine);
            var curWords = SplitWords(first);
            var overlapWords = FindWordOverlap(baseWords, curWords);
            if (overlapWords >= Math.Min(3, baseWords.Length))
            {
                var diff = string.Join(" ", curWords[overlapWords..]);
                return string.IsNullOrEmpty(diff) ? currentLines[1..] : [diff, .. currentLines[1..]];
            }
        }

        return currentLines;
    }

    private static bool StartsWithBaseline(string[] currentLines, string[] baselineLines)
    {
        if (currentLines.Length < baselineLines.Length)
            return false;
        for (var i = 0; i < baselineLines.Length - 1; i++)
        {
            if (!string.Equals(currentLines[i], baselineLines[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return currentLines[baselineLines.Length - 1]
            .StartsWith(baselineLines[^1], StringComparison.OrdinalIgnoreCase);
    }

    private static int FindLineOverlap(string[] previous, string[] current)
    {
        var maxOverlap = Math.Min(previous.Length, current.Length);
        for (var overlap = maxOverlap; overlap >= 1; overlap--)
        {
            var prevStart = previous.Length - overlap;
            var matched = true;
            for (var i = 0; i < overlap; i++)
            {
                var p = previous[prevStart + i];
                var c = current[i];
                if (string.Equals(p, c, StringComparison.OrdinalIgnoreCase))
                    continue;

                // 允许旧窗口的最后一行在新窗口对应位置被细微修正或继续扩展。
                var isLastPrevLine = prevStart + i == previous.Length - 1;
                if (isLastPrevLine && (c.StartsWith(p, StringComparison.OrdinalIgnoreCase) ||
                                       HasPrefixWordSimilarity(p, c)))
                    continue;

                matched = false;
                break;
            }

            if (matched)
                return overlap;
        }

        return 0;
    }

    private static string? MergeSingleLine(string previous, string current)
    {
        if (current.StartsWith(previous, StringComparison.OrdinalIgnoreCase))
            return current;
        if (previous.StartsWith(current, StringComparison.OrdinalIgnoreCase))
            return previous;

        var prevWords = SplitWords(previous);
        var curWords = SplitWords(current);
        var overlap = FindWordOverlap(prevWords, curWords);
        if (overlap >= 2 || (prevWords.Length <= 2 && overlap >= 1))
        {
            var sb = new StringBuilder();
            for (var i = 0; i < prevWords.Length - overlap; i++)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(prevWords[i]);
            }
            for (var i = 0; i < curWords.Length; i++)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(curWords[i]);
            }
            return sb.ToString();
        }

        // 若旧句子和当前句子前半部分高度一致（仅末尾词被修正），直接采用最新修正版。
        if (HasPrefixWordSimilarity(previous, current))
            return current;

        return null;
    }

    private static (bool Matched, string[] CommittedPrefix) TryMergeByWordOverlap(string[] previous, string[] current)
    {
        var prevWords = SplitWords(string.Join(" ", previous));
        var curWords = SplitWords(string.Join(" ", current));
        if (prevWords.Length == 0 || curWords.Length == 0)
            return (false, []);

        // 尝试精确尾部重叠或容忍最后最多 2 个实时修正词的重叠。
        for (var trimTail = 0; trimTail <= Math.Min(2, prevWords.Length - 1); trimTail++)
        {
            var trimmedPrev = prevWords[..^trimTail];
            var overlap = FindWordOverlap(trimmedPrev, curWords);
            if (overlap >= Math.Min(3, trimmedPrev.Length))
            {
                var committedWordCount = trimmedPrev.Length - overlap;
                if (committedWordCount <= 0)
                    return (true, []);
                return (true, [string.Join(" ", trimmedPrev[..committedWordCount])]);
            }
        }

        // 前半部分高度重合（仅尾部几词被修正）。
        var commonPrefix = 0;
        var limit = Math.Min(prevWords.Length, curWords.Length);
        while (commonPrefix < limit &&
               string.Equals(prevWords[commonPrefix], curWords[commonPrefix], StringComparison.OrdinalIgnoreCase))
        {
            commonPrefix++;
        }

        if (commonPrefix >= Math.Max(2, prevWords.Length - 3))
            return (true, []);

        return (false, []);
    }

    private static int FindWordOverlap(string[] previous, string[] current)
    {
        var max = Math.Min(previous.Length, current.Length);
        for (var overlap = max; overlap >= 1; overlap--)
        {
            var start = previous.Length - overlap;
            var allMatch = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!NormalizeToken(previous[start + i])
                        .Equals(NormalizeToken(current[i]), StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
                return overlap;
        }
        return 0;
    }

    private static bool HasPrefixWordSimilarity(string previous, string current)
    {
        var prevWords = SplitWords(previous);
        var curWords = SplitWords(current);
        if (prevWords.Length == 0 || curWords.Length == 0)
            return false;

        var common = 0;
        var min = Math.Min(prevWords.Length, curWords.Length);
        while (common < min &&
               NormalizeToken(prevWords[common]).Equals(NormalizeToken(curWords[common]), StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        return common >= Math.Max(2, prevWords.Length - 2);
    }

    private static bool AreLinesEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string[] NormalizeLines(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => MultiSpaceRegex().Replace(line, " ").Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line) && !IsPlaceholderLine(line))
            .ToArray();
    }

    public static bool IsPlaceholderText(string? line) =>
        !string.IsNullOrWhiteSpace(line) && IsPlaceholderLine(line);

    private static bool IsPlaceholderLine(string line)
    {
        var lower = line.Trim().ToLowerInvariant();
        return PlaceholderTexts.Any(p =>
            lower == p ||
            lower.StartsWith("ready to caption", StringComparison.Ordinal) ||
            lower.Contains("downloading", StringComparison.Ordinal) ||
            lower.Contains("正在下载", StringComparison.Ordinal));
    }

    private static string[] SplitWords(string line) =>
        line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string NormalizeToken(string token) =>
        token.Trim(',', '.', '!', '?', ';', ':', '"', '\'', '(', ')');
}
