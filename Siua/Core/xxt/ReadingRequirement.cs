using System;
using System.Text.RegularExpressions;

namespace Siua.Core.Xxt;

internal static partial class ReadingRequirement
{
    public static TimeSpan? GetMinimumStay(string text)
    {
        var match = StayPattern().Match(text);
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups["value"].Value, out var value) || value <= 0 || value > 86_400)
            return null;
        return match.Groups["unit"].Value switch
        {
            "小时" => TimeSpan.FromHours(value),
            "分钟" or "分" => TimeSpan.FromMinutes(value),
            _ => TimeSpan.FromSeconds(value)
        };
    }

    [GeneratedRegex(@"(?:停留时间|停留|学习时长|学习|阅读时长|阅读|浏览时长|浏览|观看时长|观看)[^。；;\n]{0,20}?(?:至少|最少|不少于|不低于|超过|大于|满|达到|需要|需|须|应为|为)?\s*(?<value>\d+(?:\.\d+)?)\s*(?<unit>小时|分钟|秒钟|分|秒)")]
    private static partial Regex StayPattern();
}
