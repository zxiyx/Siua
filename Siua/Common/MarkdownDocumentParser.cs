using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Siua.Common;

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(int Level, IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownListItem(
    int IndentLevel,
    string Marker,
    bool? IsChecked,
    IReadOnlyList<MarkdownInline> Inlines);

public sealed record MarkdownListBlock(bool IsOrdered, IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;

public sealed record MarkdownCodeBlock(string? Language, string Code) : MarkdownBlock;

public sealed record MarkdownQuoteBlock(IReadOnlyList<MarkdownBlock> Blocks) : MarkdownBlock;

public sealed record MarkdownDividerBlock : MarkdownBlock
{
    public static MarkdownDividerBlock Instance { get; } = new();
}

public sealed record MarkdownTableBlock(
    IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows) : MarkdownBlock;

public abstract record MarkdownInline;

public sealed record MarkdownTextInline(string Text) : MarkdownInline;

public sealed record MarkdownBoldInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownItalicInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownStrikethroughInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownCodeInline(string Code) : MarkdownInline;

public sealed record MarkdownLinkInline(string Label, string Url) : MarkdownInline;

public sealed record MarkdownLineBreakInline : MarkdownInline
{
    public static MarkdownLineBreakInline Instance { get; } = new();
}

/// <summary>无外部依赖的轻量 GFM Markdown 解析器，用于渲染 GitHub Release 更新说明。</summary>
public static partial class MarkdownDocumentParser
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return Array.Empty<MarkdownBlock>();

        string normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        return ParseBlocks(lines);
    }

    private static IReadOnlyList<MarkdownBlock> ParseBlocks(string[] lines)
    {
        var blocks = new List<MarkdownBlock>();
        int i = 0;

        while (i < lines.Length)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            if (TryParseCodeFence(lines, ref i, out MarkdownCodeBlock? codeBlock))
            {
                blocks.Add(codeBlock!);
                continue;
            }

            if (TryParseHeading(line, out MarkdownHeadingBlock? heading))
            {
                blocks.Add(heading!);
                i++;
                continue;
            }

            if (IsDividerLine(line))
            {
                blocks.Add(MarkdownDividerBlock.Instance);
                i++;
                continue;
            }

            if (IsQuoteLine(line))
            {
                blocks.Add(ParseQuoteBlock(lines, ref i));
                continue;
            }

            if (TryParseTable(lines, ref i, out MarkdownTableBlock? table))
            {
                blocks.Add(table!);
                continue;
            }

            if (TryMatchListLine(line, out _, out _, out _, out _))
            {
                blocks.Add(ParseListBlock(lines, ref i));
                continue;
            }

            blocks.Add(ParseParagraph(lines, ref i));
        }

        return blocks;
    }

    private static bool TryParseCodeFence(string[] lines, ref int index, out MarkdownCodeBlock? block)
    {
        string trimmed = lines[index].TrimStart();
        char fenceChar;
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
            fenceChar = '`';
        else if (trimmed.StartsWith("~~~", StringComparison.Ordinal))
            fenceChar = '~';
        else
        {
            block = null;
            return false;
        }

        int fenceLength = 0;
        while (fenceLength < trimmed.Length && trimmed[fenceLength] == fenceChar)
            fenceLength++;

        string info = trimmed[fenceLength..].Trim();
        string? language = string.IsNullOrEmpty(info) ? null : info.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

        var codeLines = new List<string>();
        index++;
        while (index < lines.Length)
        {
            string current = lines[index];
            string currentTrimmed = current.Trim();
            if (currentTrimmed.Length >= fenceLength && IsAllChar(currentTrimmed, fenceChar))
            {
                index++;
                break;
            }

            codeLines.Add(current);
            index++;
        }

        block = new MarkdownCodeBlock(language, string.Join('\n', codeLines));
        return true;
    }

    private static bool IsAllChar(string value, char target)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != target)
                return false;
        }
        return value.Length > 0;
    }

    private static bool TryParseHeading(string line, out MarkdownHeadingBlock? heading)
    {
        string trimmed = line.TrimStart();
        int level = 0;
        while (level < trimmed.Length && level < 6 && trimmed[level] == '#')
            level++;

        if (level == 0 || level >= trimmed.Length || trimmed[level] != ' ')
        {
            heading = null;
            return false;
        }

        string text = trimmed[(level + 1)..].Trim();
        text = TrailingHeadingHashesRegex().Replace(text, string.Empty).Trim();
        heading = new MarkdownHeadingBlock(level, ParseInlines(text));
        return true;
    }

    private static bool IsDividerLine(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length < 3)
            return false;

        char marker = '\0';
        int count = 0;
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            if (ch is '-' or '*' or '_')
            {
                if (marker == '\0')
                    marker = ch;
                else if (marker != ch)
                    return false;
                count++;
            }
            else
            {
                return false;
            }
        }

        return count >= 3;
    }

    private static bool IsQuoteLine(string line) =>
        line.TrimStart().StartsWith('>');

    private static MarkdownQuoteBlock ParseQuoteBlock(string[] lines, ref int index)
    {
        var innerLines = new List<string>();
        while (index < lines.Length && IsQuoteLine(lines[index]))
        {
            string trimmed = lines[index].TrimStart();
            string content = trimmed.Length > 1 && trimmed[1] == ' '
                ? trimmed[2..]
                : trimmed[1..];
            innerLines.Add(content);
            index++;
        }

        return new MarkdownQuoteBlock(ParseBlocks(innerLines.ToArray()));
    }

    private static bool TryParseTable(string[] lines, ref int index, out MarkdownTableBlock? table)
    {
        table = null;
        if (index + 1 >= lines.Length)
            return false;

        string headerLine = lines[index];
        string separatorLine = lines[index + 1];
        if (!headerLine.Contains('|') || !IsTableSeparatorLine(separatorLine))
            return false;

        string[] headerCells = SplitTableCells(headerLine);
        string[] sepCells = SplitTableCells(separatorLine);
        if (headerCells.Length == 0 || headerCells.Length != sepCells.Length)
            return false;

        var headers = new List<IReadOnlyList<MarkdownInline>>(headerCells.Length);
        foreach (string cell in headerCells)
            headers.Add(ParseInlines(cell));

        index += 2;
        var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInline>>>();
        while (index < lines.Length)
        {
            string rowLine = lines[index];
            if (string.IsNullOrWhiteSpace(rowLine) || !rowLine.Contains('|'))
                break;

            string[] rawCells = SplitTableCells(rowLine);
            var row = new List<IReadOnlyList<MarkdownInline>>(headerCells.Length);
            for (int c = 0; c < headerCells.Length; c++)
            {
                string value = c < rawCells.Length ? rawCells[c] : string.Empty;
                row.Add(ParseInlines(value));
            }
            rows.Add(row);
            index++;
        }

        table = new MarkdownTableBlock(headers, rows);
        return true;
    }

    private static bool IsTableSeparatorLine(string line)
    {
        if (!line.Contains('|'))
            return false;
        string[] cells = SplitTableCells(line);
        if (cells.Length == 0)
            return false;

        foreach (string cell in cells)
        {
            string trimmed = cell.Trim();
            if (trimmed.Length < 1)
                return false;

            int dashes = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c == '-')
                    dashes++;
                else if (c == ':' && (i == 0 || i == trimmed.Length - 1))
                    continue;
                else
                    return false;
            }
            if (dashes < 1)
                return false;
        }
        return true;
    }

    private static string[] SplitTableCells(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
            trimmed = trimmed[..^1];

        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (c == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        cells.Add(current.ToString().Trim());
        return cells.ToArray();
    }

    private static MarkdownListBlock ParseListBlock(string[] lines, ref int index)
    {
        var items = new List<MarkdownListItem>();
        bool firstIsOrdered = false;
        bool initialized = false;

        while (index < lines.Length)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                // Keep list going across a single blank line only if next line continues the list.
                if (index + 1 < lines.Length && TryMatchListLine(lines[index + 1], out _, out _, out _, out _))
                {
                    index++;
                    continue;
                }
                break;
            }

            if (!TryMatchListLine(lines[index], out int indent, out bool isOrdered, out string marker, out string body))
                break;

            if (!initialized)
            {
                firstIsOrdered = isOrdered;
                initialized = true;
            }
            else if (indent == 0 && isOrdered != firstIsOrdered)
            {
                break;
            }

            bool? isChecked = null;
            if (!isOrdered && body.Length >= 3 && body[0] == '[' && body[2] == ']')
            {
                char flag = body[1];
                if (flag == ' ')
                {
                    isChecked = false;
                    body = body.Length > 3 && body[3] == ' ' ? body[4..] : body[3..];
                }
                else if (flag is 'x' or 'X')
                {
                    isChecked = true;
                    body = body.Length > 3 && body[3] == ' ' ? body[4..] : body[3..];
                }
            }

            var itemText = new StringBuilder(body);
            index++;

            // Collect indented continuation lines belonging to this list item.
            while (index < lines.Length)
            {
                string next = lines[index];
                if (string.IsNullOrWhiteSpace(next) ||
                    TryMatchListLine(next, out _, out _, out _, out _) ||
                    TryParseCodeFenceHeader(next) ||
                    TryParseHeading(next, out _) ||
                    IsDividerLine(next) ||
                    IsQuoteLine(next))
                {
                    break;
                }

                if (char.IsWhiteSpace(next[0]))
                {
                    itemText.Append('\n').Append(next.Trim());
                    index++;
                }
                else
                {
                    break;
                }
            }

            items.Add(new MarkdownListItem(indent / 2, marker, isChecked, ParseInlines(itemText.ToString())));
        }

        return new MarkdownListBlock(firstIsOrdered, items);
    }

    private static bool TryParseCodeFenceHeader(string line)
    {
        string trimmed = line.TrimStart();
        return trimmed.StartsWith("```", StringComparison.Ordinal) ||
               trimmed.StartsWith("~~~", StringComparison.Ordinal);
    }

    private static bool TryMatchListLine(
        string line,
        out int indent,
        out bool isOrdered,
        out string marker,
        out string body)
    {
        indent = 0;
        isOrdered = false;
        marker = string.Empty;
        body = string.Empty;

        while (indent < line.Length && line[indent] == ' ')
            indent++;
        if (indent < line.Length && line[indent] == '\t')
        {
            indent += 2;
        }

        if (indent >= line.Length)
            return false;

        string rest = line.TrimStart();
        if (rest.Length >= 2 && rest[0] is '-' or '*' or '+' && rest[1] == ' ')
        {
            isOrdered = false;
            marker = "•";
            body = rest[2..].TrimStart();
            return true;
        }

        int digits = 0;
        while (digits < rest.Length && char.IsDigit(rest[digits]))
            digits++;

        if (digits > 0 && digits + 1 < rest.Length && rest[digits] is '.' or ')' && rest[digits + 1] == ' ')
        {
            isOrdered = true;
            marker = rest[..(digits + 1)];
            body = rest[(digits + 2)..].TrimStart();
            return true;
        }

        return false;
    }

    private static MarkdownParagraphBlock ParseParagraph(string[] lines, ref int index)
    {
        var sb = new StringBuilder();
        while (index < lines.Length)
        {
            string line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
                break;
            if (sb.Length > 0 && (
                TryParseCodeFenceHeader(line) ||
                TryParseHeading(line, out _) ||
                IsDividerLine(line) ||
                IsQuoteLine(line) ||
                TryMatchListLine(line, out _, out _, out _, out _)))
            {
                break;
            }

            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(line.TrimEnd());
            index++;
        }

        return new MarkdownParagraphBlock(ParseInlines(sb.ToString()));
    }

    public static IReadOnlyList<MarkdownInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<MarkdownInline>();

        var result = new List<MarkdownInline>();
        var textBuffer = new StringBuilder();
        int i = 0;

        void FlushText()
        {
            if (textBuffer.Length > 0)
            {
                result.Add(new MarkdownTextInline(textBuffer.ToString()));
                textBuffer.Clear();
            }
        }

        while (i < text.Length)
        {
            char c = text[i];

            // Line breaks inside paragraph
            if (c == '\n')
            {
                // Strip trailing two-space hard break if present
                if (textBuffer.Length >= 2 && textBuffer[^1] == ' ' && textBuffer[^2] == ' ')
                    textBuffer.Length -= 2;
                FlushText();
                result.Add(MarkdownLineBreakInline.Instance);
                i++;
                continue;
            }

            // Backslash escape
            if (c == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
            {
                textBuffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Inline code `...`
            if (c == '`')
            {
                int tickCount = 1;
                while (i + tickCount < text.Length && text[i + tickCount] == '`')
                    tickCount++;

                string closing = new string('`', tickCount);
                int closeIdx = text.IndexOf(closing, i + tickCount, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    FlushText();
                    string code = text[(i + tickCount)..closeIdx].Trim();
                    result.Add(new MarkdownCodeInline(code));
                    i = closeIdx + tickCount;
                    continue;
                }
            }

            // Image syntax ![alt](url) -> treat as link with alt label
            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[' &&
                TryParseLink(text, i + 1, out string imgLabel, out string imgUrl, out int imgNext))
            {
                FlushText();
                result.Add(new MarkdownLinkInline(string.IsNullOrWhiteSpace(imgLabel) ? imgUrl : imgLabel, imgUrl));
                i = imgNext;
                continue;
            }

            // Link syntax [label](url)
            if (c == '[' && TryParseLink(text, i, out string label, out string url, out int nextIndex))
            {
                FlushText();
                result.Add(new MarkdownLinkInline(label, url));
                i = nextIndex;
                continue;
            }

            // Bold **...** or __...__
            if (i + 1 < text.Length && ((c == '*' && text[i + 1] == '*') || (c == '_' && text[i + 1] == '_')))
            {
                string delimiter = c == '*' ? "**" : "__";
                if (TryFindClosingDelimiter(text, i + 2, delimiter, out int closeIdx) && closeIdx > i + 2)
                {
                    FlushText();
                    string inner = text[(i + 2)..closeIdx];
                    result.Add(new MarkdownBoldInline(ParseInlines(inner)));
                    i = closeIdx + 2;
                    continue;
                }
            }

            // Strikethrough ~~...~~
            if (i + 1 < text.Length && c == '~' && text[i + 1] == '~')
            {
                if (TryFindClosingDelimiter(text, i + 2, "~~", out int closeIdx) && closeIdx > i + 2)
                {
                    FlushText();
                    string inner = text[(i + 2)..closeIdx];
                    result.Add(new MarkdownStrikethroughInline(ParseInlines(inner)));
                    i = closeIdx + 2;
                    continue;
                }
            }

            // Italic *...* or _..._ (avoid mid-word underscores like foo_bar_baz)
            if (c == '*' || (c == '_' && (i == 0 || !char.IsLetterOrDigit(text[i - 1]))))
            {
                if (TryFindClosingSingleItalic(text, i + 1, c, out int closeIdx) && closeIdx > i + 1)
                {
                    FlushText();
                    string inner = text[(i + 1)..closeIdx];
                    result.Add(new MarkdownItalicInline(ParseInlines(inner)));
                    i = closeIdx + 1;
                    continue;
                }
            }

            // Bare autolink http:// or https://
            if ((c == 'h' || c == 'H') && TryParseAutoLink(text, i, out string autoUrl, out int autoNext))
            {
                bool validBoundary = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                if (validBoundary)
                {
                    FlushText();
                    result.Add(new MarkdownLinkInline(autoUrl, autoUrl));
                    i = autoNext;
                    continue;
                }
            }

            textBuffer.Append(c);
            i++;
        }

        FlushText();
        return result;
    }

    private static bool IsEscapable(char ch) =>
        ch is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '.' or '!' or '~' or '|';

    private static bool TryParseLink(string text, int startBracket, out string label, out string url, out int nextIndex)
    {
        label = string.Empty;
        url = string.Empty;
        nextIndex = startBracket;

        int closeBracket = -1;
        int depth = 0;
        for (int i = startBracket; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == '[')
                depth++;
            else if (text[i] == ']')
            {
                depth--;
                if (depth == 0)
                {
                    closeBracket = i;
                    break;
                }
            }
        }

        if (closeBracket < 0 || closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(')
            return false;

        int parenStart = closeBracket + 2;
        int parenDepth = 1;
        int closeParen = -1;
        for (int i = parenStart; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == '(')
                parenDepth++;
            else if (text[i] == ')')
            {
                parenDepth--;
                if (parenDepth == 0)
                {
                    closeParen = i;
                    break;
                }
            }
        }

        if (closeParen < 0)
            return false;

        label = text[(startBracket + 1)..closeBracket].Trim();
        string rawTarget = text[parenStart..closeParen].Trim();
        if (rawTarget.StartsWith('<') && rawTarget.EndsWith('>') && rawTarget.Length > 2)
            rawTarget = rawTarget[1..^1].Trim();
        else
        {
            int titleSpace = rawTarget.IndexOf(' ');
            if (titleSpace > 0)
                rawTarget = rawTarget[..titleSpace].Trim();
        }

        if (string.IsNullOrWhiteSpace(rawTarget))
            return false;

        url = rawTarget;
        nextIndex = closeParen + 1;
        return true;
    }

    private static bool TryFindClosingDelimiter(string text, int startIndex, string delimiter, out int closeIndex)
    {
        closeIndex = -1;
        for (int i = startIndex; i <= text.Length - delimiter.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text.AsSpan(i, delimiter.Length).SequenceEqual(delimiter))
            {
                closeIndex = i;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindClosingSingleItalic(string text, int startIndex, char marker, out int closeIndex)
    {
        closeIndex = -1;
        if (startIndex >= text.Length || char.IsWhiteSpace(text[startIndex]))
            return false;

        for (int i = startIndex; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == '\n')
                return false;
            if (text[i] == marker)
            {
                // Avoid treating double marker as single italic
                if (i + 1 < text.Length && text[i + 1] == marker)
                    continue;
                if (char.IsWhiteSpace(text[i - 1]))
                    continue;
                if (marker == '_' && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]))
                    continue;

                closeIndex = i;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseAutoLink(string text, int startIndex, out string url, out int nextIndex)
    {
        url = string.Empty;
        nextIndex = startIndex;

        ReadOnlySpan<char> slice = text.AsSpan(startIndex);
        if (!slice.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !slice.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int end = startIndex;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not '<' and not '>' and not '"' and not '\'')
            end++;

        while (end > startIndex && text[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']')
        {
            if (text[end - 1] == ')' && CountChar(text, startIndex, end, '(') >= CountChar(text, startIndex, end, ')'))
                break;
            end--;
        }

        if (end <= startIndex + 8)
            return false;

        url = text[startIndex..end];
        nextIndex = end;
        return true;
    }

    private static int CountChar(string text, int start, int end, char ch)
    {
        int count = 0;
        for (int i = start; i < end; i++)
        {
            if (text[i] == ch)
                count++;
        }
        return count;
    }

    [GeneratedRegex(@"\s+#+\s*$")]
    private static partial Regex TrailingHeadingHashesRegex();
}
