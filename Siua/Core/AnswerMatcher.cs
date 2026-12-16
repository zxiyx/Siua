using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Siua.Core;

/// <summary>提供学习平台共用的 AI 答案匹配规则。</summary>
internal static class AnswerMatcher
{
    private static readonly Regex MarkerPattern = new(
        @"^\s*(?:(?:(?:正确)?答案|选项)\s*(?:是|为)?\s*[:：]?\s*)?" +
        @"(?<markers>[A-H](?:\s*[,，、/和及与]?\s*[A-H])*)\s*[。.］\]]?\s*$",
        RegexOptions.Compiled);

    public static bool IsAnswerWithinOptions(
        string answer,
        IReadOnlyCollection<string> markers,
        bool allowsMultiple)
    {
        var answerMarkers = ExtractMarkers(answer);
        // 选择题只认标号：提取不到标号一律拒绝，宽松放行会把无法解析的输出当有效答案。
        // 判断题选项是“对/错”等文字而非 A-H 标号，仍交给 SelectsOption 的正文匹配。
        if (answerMarkers.Count == 0)
            return markers.All(marker => !marker.Trim().ToUpperInvariant()
                .Any(character => character is >= 'A' and <= 'H'));

        var availableMarkers = markers
            .Select(marker => marker.Trim().ToUpperInvariant().FirstOrDefault(character => character is >= 'A' and <= 'H'))
            .Where(marker => marker != default)
            .ToHashSet();
        return (allowsMultiple || answerMarkers.Count == 1) && answerMarkers.All(availableMarkers.Contains);
    }

    public static bool SelectsOption(
        string answer,
        string marker,
        string optionText)
    {
        var answerMarkers = ExtractMarkers(answer);
        var markerCharacter = marker
            .Trim()
            .ToUpperInvariant()
            .FirstOrDefault(character => character is >= 'A' and <= 'H');
        if (answerMarkers.Count > 0)
            return markerCharacter != default && answerMarkers.Contains(markerCharacter);

        var option = optionText.Trim();
        if (option.Length == 0) return false;
        var answerText = answer.Trim();
        if (answerText.Length == 0) return false;
        // 判断题 AI 返回对/错，选项可能渲染成正确/错误，先归一再比较。
        var answerJudgement = NormalizeJudgement(answerText);
        var optionJudgement = NormalizeJudgement(option);
        if (answerJudgement != answerText || optionJudgement != option)
        {
            if (answerJudgement != optionJudgement) return false;
            // 听力等题组常把判断题显示成 A.对 / B.错，不能因此拒绝有效判断答案。
            return true;
        }
        // AI 偶尔返回选项内容而非字母：仅精确相等或答案完整包含选项正文才匹配。
        // 不做模糊/首字兜底——宁可停下人工处理，也不点错选项。
        return string.Equals(answerText, option, StringComparison.OrdinalIgnoreCase) ||
               answerText.Contains(option, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlySet<char> ExtractMarkers(string answer)
    {
        var normalized = answer.Replace("**", string.Empty).Replace("`", string.Empty);
        var match = MarkerPattern.Match(normalized);
        return match.Success
            ? match.Groups["markers"].Value
                .Where(character => character is >= 'A' and <= 'H')
                .ToHashSet()
            : new HashSet<char>();
    }

    private static string NormalizeJudgement(string value) => value switch
    {
        "对" or "正确" or "√" or "是" => "正确",
        "错" or "错误" or "×" or "否" => "错误",
        _ => value
    };
}
