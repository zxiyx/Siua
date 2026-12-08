using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Siua.Common;

namespace Siua.Core;

/// <summary>遮罩 HTML 解析结果。</summary>
public sealed record OverlayParseResult(bool Success, OverlayRule? Rule, string Message);

/// <summary>解析遮罩 HTML 片段与报错完整页面 HTML，识别普通关闭遮罩与答题遮罩。</summary>
public static partial class OverlayHtmlParser
{
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr"
    };

    private static readonly HashSet<string> GenericFrameworkClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "el-overlay", "el-dialog__wrapper", "el-dialog", "el-dialog__body", "el-message-box__wrapper",
        "el-message-box", "ant-modal-wrap", "ant-modal", "ant-modal-content", "van-overlay", "van-popup",
        "modal", "modal-dialog", "modal-content", "dialog", "popup", "mask", "overlay", "v-modal",
        "active", "show", "open", "visible", "in", "fade", "flex", "block", "inline", "inline-block",
        "hidden", "clearfix", "center", "wrapper", "container", "content", "box", "inner"
    };

    private static readonly string[] ProtectedDialogTokens =
    [
        "scoreTipBox", "exam-confirm", "dialog-has-ai-training-btn", "examPaper_box", "operateBtn_box"
    ];

    private static readonly string[] OverlaySignalTokens =
    [
        "overlay", "modal", "dialog", "popup", "mask", "pop-box", "popdiv",
        "alert-box", "notice-box", "layui-layer", "playtopic", "exercise-dialog",
        "dialog-warn", "dialog-read", "maskdiv", "toast", "layer-shade"
    ];

    private static readonly string[] DismissPreferredKeywords =
    [
        "下次再说", "稍后提醒", "稍后再说", "稍后", "我知道了", "知道了", "已知晓", "我已知晓",
        "关闭", "跳过", "忽略", "暂不", "继续学习", "继续观看", "继续播放", "继续", "取消",
        "close", "dismiss", "skip", "later", "cancel", "×", "✕", "✖"
    ];

    private static readonly string[] ConfirmSecondaryKeywords =
    [
        "确定", "确认", "好的", "明白", "收到", "ok", "confirm"
    ];

    private static readonly string[] RiskyActionKeywords =
    [
        "不再提示", "已绑定", "去绑定", "立即绑定", "立即购买", "去购买", "开通",
        "练一练", "提交作业", "提交试卷", "交卷", "退出登录", "退出课程", "去认证", "人脸识别"
    ];

    private static readonly string[] QuizKeywords =
    [
        "提交作答", "提交答案", "下一题", "随堂练习", "视频弹题", "正确答案", "单选题", "多选题", "判断题"
    ];

    public static bool IsOverlayBlockingError(Exception? exception, string? message)
    {
        var combined = $"{exception?.GetType().Name} {exception?.Message} {message}".Trim();
        if (string.IsNullOrWhiteSpace(combined))
            return false;

        // 明确的页面销毁、断网、AI/OCR 或登录凭据错误不应误判为遮罩拦截。
        foreach (var nonOverlay in new[]
                 {
                     "Target page, context or browser has been closed",
                     "Browser has been closed",
                     "ERR_NAME_NOT_RESOLVED",
                     "ERR_CONNECTION_REFUSED",
                     "ERR_INTERNET_DISCONNECTED",
                     "ERR_TUNNEL",
                     "AI 配置",
                     "OCR 识图异常",
                     "OCR 识别异常",
                     "未保存密码",
                     "登录状态",
                     "地址无效",
                     "课程首页（/mycourse/stu）",
                     "未识别到支持的答题控件",
                     "题型或答题控件不受支持",
                     "未找到可填写的答题框"
                 })
        {
            if (combined.Contains(nonOverlay, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (exception is TimeoutException)
            return true;

        if (exception is not null &&
            exception.GetType().Name.Contains("PlaywrightException", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var signal in new[]
                     {
                         "Timeout", "timeout", "intercepts pointer events", "waiting for",
                         "not visible", "obscured", "pointer events"
                     })
            {
                if (combined.Contains(signal, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        foreach (var signal in new[]
                 {
                     "超时", "timeout", "intercepts pointer events", "遮罩", "弹窗",
                     "未推进", "未加载", "无法点击", "未能点击", "阻挡"
                 })
        {
            if (combined.Contains(signal, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static OverlayParseResult TryParseSnippet(
        string? html,
        string? preferredName = null,
        string? platform = null,
        OverlayRuleKind? forcedKind = null,
        OverlayRuleSource source = OverlayRuleSource.Manual)
    {
        if (string.IsNullOrWhiteSpace(html) || !html.Contains('<') || !html.Contains('>'))
            return new OverlayParseResult(false, null, "请输入有效的遮罩 HTML 代码片段");

        var root = ParseDocument(html);
        if (root.Children.Count == 0)
            return new OverlayParseResult(false, null, "未能从输入中解析出 HTML 元素，请检查标签格式");

        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform.Trim();

        // 若粘贴的是整页文档（包含 <html>/<body> 或多个顶级板块），先定位最可能的遮罩节点。
        var isFullDocument = root.Children.Any(c =>
            c.Tag is "html" or "body");
        if (isFullDocument)
        {
            var pageResult = TryParseFromParsedTree(root, html, preferredName, targetPlatform, forcedKind, source);
            if (pageResult.Success)
                return pageResult;
        }

        var containerNode = SelectPrimaryOverlayNode(root);
        if (containerNode is null)
            return new OverlayParseResult(false, null, "未识别到可用的遮罩容器元素");

        return BuildRuleFromContainer(containerNode, html, preferredName, targetPlatform, forcedKind, source);
    }

    public static OverlayParseResult TryParseFromPageHtml(
        string? fullPageHtml,
        string? errorMessage,
        string? platform = null)
    {
        if (string.IsNullOrWhiteSpace(fullPageHtml) || !fullPageHtml.Contains('<'))
            return new OverlayParseResult(false, null, "页面 HTML 为空，无法分析遮罩");

        var root = ParseDocument(fullPageHtml);
        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform.Trim();
        return TryParseFromParsedTree(root, fullPageHtml, null, targetPlatform, null, OverlayRuleSource.AutoError);
    }

    private static OverlayParseResult TryParseFromParsedTree(
        HtmlNode root,
        string rawHtml,
        string? preferredName,
        string platform,
        OverlayRuleKind? forcedKind,
        OverlayRuleSource source)
    {
        var candidates = FindVisibleOverlayCandidates(root);
        if (candidates.Count == 0)
            return new OverlayParseResult(false, null, "当前页面 HTML 中未检测到可见的遮罩元素");

        foreach (var candidate in candidates)
        {
            var outer = candidate.GetOuterHtml(rawHtml);
            var subTree = ParseDocument(outer);
            var target = SelectPrimaryOverlayNode(subTree) ?? candidate;
            var result = BuildRuleFromContainer(target, outer, preferredName, platform, forcedKind, source);
            if (result.Success)
                return result;
        }

        return new OverlayParseResult(false, null, "检测到疑似遮罩元素，但未识别到可安全操作的关闭或答题控件");
    }

    private static OverlayParseResult BuildRuleFromContainer(
        HtmlNode containerNode,
        string rawHtml,
        string? preferredName,
        string platform,
        OverlayRuleKind? forcedKind,
        OverlayRuleSource source)
    {
        if (IsProtectedDialog(containerNode))
            return new OverlayParseResult(false, null, "该元素属于成绩或交卷确认弹窗，系统已保护不予拦截");

        var resolvedContainer = UnwrapGenericContainer(containerNode);
        var (containerSelector, needsKeywordGuard) = BuildContainerSelector(resolvedContainer);
        if (string.IsNullOrWhiteSpace(containerSelector))
            return new OverlayParseResult(false, null, "未能为遮罩容器生成稳定的 CSS 选择器");

        var detectedKind = forcedKind ?? DetectKind(resolvedContainer);
        var keywords = ExtractMatchKeywords(resolvedContainer, needsKeywordGuard);
        var snippet = BuildPreviewSnippet(resolvedContainer.GetOuterHtml(rawHtml));

        if (detectedKind == OverlayRuleKind.Quiz)
        {
            var quizParsed = ExtractQuizSelectors(resolvedContainer);
            if (quizParsed is null)
            {
                // 如果强制指定为答题但没有选项结构，则提示失败；否则尝试退回普通关闭识别。
                if (forcedKind == OverlayRuleKind.Quiz)
                    return new OverlayParseResult(false, null, "未在 HTML 中识别到可点击的选项元素（如单选/多选选项），无法生成答题遮罩规则");

                detectedKind = OverlayRuleKind.Close;
            }
            else
            {
                var quizName = string.IsNullOrWhiteSpace(preferredName)
                    ? GenerateRuleName(resolvedContainer, containerSelector, OverlayRuleKind.Quiz)
                    : preferredName.Trim();

                var quizRule = new OverlayRule
                {
                    Name = quizName,
                    Platform = platform,
                    Kind = OverlayRuleKind.Quiz,
                    ContainerSelector = containerSelector,
                    QuestionSelector = quizParsed.Value.QuestionSelector,
                    OptionSelector = quizParsed.Value.OptionSelector,
                    SubmitSelector = quizParsed.Value.SubmitSelector,
                    CloseSelector = quizParsed.Value.CloseSelector,
                    CloseButtonText = quizParsed.Value.CloseButtonText,
                    MatchKeywords = keywords,
                    IsEnabled = true,
                    Source = source,
                    SampleSnippet = snippet
                };
                return new OverlayParseResult(true, quizRule, "已识别并生成答题遮罩规则");
            }
        }

        var closeCandidate = FindBestCloseControl(resolvedContainer);
        if (closeCandidate is null)
            return new OverlayParseResult(false, null, "未在 HTML 中识别到可点击的关闭或确认控件，请确认粘贴的是完整遮罩代码");

        var closeName = string.IsNullOrWhiteSpace(preferredName)
            ? GenerateRuleName(resolvedContainer, containerSelector, OverlayRuleKind.Close)
            : preferredName.Trim();

        var rule = new OverlayRule
        {
            Name = closeName,
            Platform = platform,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = containerSelector,
            CloseSelector = closeCandidate.Value.Selector,
            CloseButtonText = closeCandidate.Value.TextFallback,
            MatchKeywords = keywords,
            IsEnabled = true,
            Source = source,
            SampleSnippet = snippet
        };
        return new OverlayParseResult(true, rule, "已识别并生成普通关闭遮罩规则");
    }

    private static List<HtmlNode> FindVisibleOverlayCandidates(HtmlNode root)
    {
        var list = new List<(HtmlNode Node, int Score)>();
        VisitVisible(root, node =>
        {
            if (node.Tag is "html" or "body" or "head" or "script" or "style" or "template" or "link" or "meta")
                return;

            if (IsProtectedDialog(node))
                return;

            var score = ScoreOverlayCandidate(node);
            if (score <= 0)
                return;

            // 若当前节点是纯通用外层（如 .el-overlay），且内部仅有一个明确的对等遮罩子节点，则保留更具分辨度的容器，
            // 同时仍保留外层遮罩作为备选（得分略低于包含实际动作的特定弹窗）。
            list.Add((node, score));
        });

        // 按得分降序排列；同分时优先保留层级更紧凑且含交互控件的节点。
        return list
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Node.GetClassList().All(c => GenericFrameworkClasses.Contains(c)) ? 1 : 0)
            .Select(item => item.Node)
            .ToList();
    }

    private static int ScoreOverlayCandidate(HtmlNode node)
    {
        if (node.Tag is "button" or "a" or "input" or "span" or "i" or "img" or "svg" or "path" or "p" or "li")
            return 0;

        var classes = node.GetClassList();
        var id = node.GetAttribute("id");
        var role = node.GetAttribute("role");
        var ariaModal = node.GetAttribute("aria-modal");
        var style = node.GetAttribute("style");

        var signalScore = 0;
        if (string.Equals(node.Tag, "dialog", StringComparison.OrdinalIgnoreCase) && node.HasAttribute("open"))
            signalScore += 60;
        if (string.Equals(role, "dialog", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(role, "alertdialog", StringComparison.OrdinalIgnoreCase))
            signalScore += 50;
        if (string.Equals(ariaModal, "true", StringComparison.OrdinalIgnoreCase))
            signalScore += 45;

        var combinedIdClass = $"{id} {string.Join(' ', classes)}".ToLowerInvariant();
        foreach (var token in OverlaySignalTokens)
        {
            if (combinedIdClass.Contains(token, StringComparison.Ordinal))
            {
                signalScore += 40;
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(style) &&
            PositionFixedRegex().IsMatch(style) &&
            (ZIndexHighRegex().IsMatch(style) || style.Contains("inset", StringComparison.OrdinalIgnoreCase) ||
             style.Contains("100%", StringComparison.OrdinalIgnoreCase)))
        {
            signalScore += 45;
        }

        if (signalScore == 0)
            return 0;

        // 必须包含至少一个潜在交互控件，排除空遮罩背景层（如 .v-modal）。
        var interactiveCount = CountInteractiveDescendants(node);
        if (interactiveCount == 0)
            return 0;

        var specificCount = classes.Count(c => !GenericFrameworkClasses.Contains(c));
        if (specificCount > 0 || IsStableId(id))
            signalScore += 25;

        // 更偏爱直系包含实际内容/按钮的模态容器，而不是整套多层外包最外侧。
        signalScore += Math.Min(interactiveCount, 6) * 4;
        return signalScore;
    }

    private static HtmlNode? SelectPrimaryOverlayNode(HtmlNode root)
    {
        var elementChildren = root.Children.Where(c => !c.IsText && c.Tag is not ("style" or "script")).ToList();
        if (elementChildren.Count == 0)
            return null;

        // 当并列出现多个顶级元素时（例如 backdrop + dialog），挑选可交互得分最高的那个。
        var candidates = new List<(HtmlNode Node, int Score)>();
        foreach (var child in elementChildren)
        {
            var score = ScoreOverlayCandidate(child);
            if (score > 0)
                candidates.Add((child, score));
            else if (CountInteractiveDescendants(child) > 0)
                candidates.Add((child, 10 + CountInteractiveDescendants(child)));
        }

        if (candidates.Count > 0)
            return candidates.OrderByDescending(c => c.Score).First().Node;

        return elementChildren[0];
    }

    private static HtmlNode UnwrapGenericContainer(HtmlNode container)
    {
        var current = container;
        for (var depth = 0; depth < 4; depth++)
        {
            var currentClasses = current.GetClassList();
            var isGenericWrapper = currentClasses.Count == 0 ||
                                   currentClasses.All(c => GenericFrameworkClasses.Contains(c));
            var hasStableId = IsStableId(current.GetAttribute("id"));
            if (!isGenericWrapper && hasStableId)
                break;

            var elementChildren = current.Children.Where(c => !c.IsText && !IsHiddenNode(c)).ToList();
            if (elementChildren.Count != 1)
                break;

            var child = elementChildren[0];
            var childClasses = child.GetClassList();
            var childIsMoreSpecific = IsStableId(child.GetAttribute("id")) ||
                                      childClasses.Any(c => !GenericFrameworkClasses.Contains(c));
            if (isGenericWrapper && childIsMoreSpecific && CountInteractiveDescendants(child) > 0)
            {
                current = child;
                continue;
            }

            // 特例：<div class='el-overlay'><div role='dialog'><div class='ai-class-exercise-dialog'>...
            if (isGenericWrapper && child.Children.Count(c => !c.IsText && !IsHiddenNode(c)) == 1)
            {
                var grandChild = child.Children.First(c => !c.IsText && !IsHiddenNode(c));
                if ((IsStableId(grandChild.GetAttribute("id")) ||
                     grandChild.GetClassList().Any(c => !GenericFrameworkClasses.Contains(c))) &&
                    CountInteractiveDescendants(grandChild) > 0)
                {
                    current = grandChild;
                    continue;
                }
            }

            break;
        }

        return current;
    }

    private static OverlayRuleKind DetectKind(HtmlNode container)
    {
        var optionMatches = FindOptionCandidates(container);
        if (optionMatches.Count >= 2)
            return OverlayRuleKind.Quiz;

        var radioOrCheckCount = Descendants(container).Count(n =>
            string.Equals(n.Tag, "input", StringComparison.OrdinalIgnoreCase) &&
            n.GetAttribute("type")?.ToLowerInvariant() is "radio" or "checkbox");
        if (radioOrCheckCount >= 2)
            return OverlayRuleKind.Quiz;

        var rawText = container.GetInnerText();
        var classAndId = $"{container.GetAttribute("id")} {container.GetAttribute("class")}".ToLowerInvariant();
        if ((classAndId.Contains("topic", StringComparison.Ordinal) ||
             classAndId.Contains("exercise", StringComparison.Ordinal) ||
             classAndId.Contains("quiz", StringComparison.Ordinal)) &&
            QuizKeywords.Any(k => rawText.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return OverlayRuleKind.Quiz;
        }

        return OverlayRuleKind.Close;
    }

    private static (string Selector, bool NeedsKeywordGuard) BuildContainerSelector(HtmlNode node)
    {
        var id = node.GetAttribute("id");
        if (IsStableId(id))
            return ($"#{EscapeCssIdent(id!)}", false);

        var classes = node.GetClassList();
        var specificClasses = classes.Where(c => !GenericFrameworkClasses.Contains(c)).ToList();
        if (specificClasses.Count > 0)
        {
            // 优先选包含弹窗/遮罩语义的特定 class，避免带上状态或修饰 class。
            var best = specificClasses
                .OrderByDescending(ScoreClassSpecificity)
                .First();
            return ($".{EscapeCssIdent(best)}", false);
        }

        var ariaLabel = node.GetAttribute("aria-label");
        if (!string.IsNullOrWhiteSpace(ariaLabel))
        {
            var basePart = classes.Count > 0 ? $".{EscapeCssIdent(classes[0])}" : node.Tag.ToLowerInvariant();
            return ($"{basePart}[aria-label='{EscapeAttrValue(ariaLabel.Trim())}']", false);
        }

        if (classes.Count > 0)
        {
            var chosen = classes.OrderByDescending(c => c.Length).First();
            return ($".{EscapeCssIdent(chosen)}", true);
        }

        var role = node.GetAttribute("role");
        if (!string.IsNullOrWhiteSpace(role))
            return ($"[role='{EscapeAttrValue(role.Trim())}']", true);

        if (string.Equals(node.GetAttribute("aria-modal"), "true", StringComparison.OrdinalIgnoreCase))
            return ("[aria-modal='true']", true);

        if (string.Equals(node.Tag, "dialog", StringComparison.OrdinalIgnoreCase))
            return ("dialog[open]", true);

        return (string.Empty, false);
    }

    private static string ExtractMatchKeywords(HtmlNode container, bool needsKeywordGuard)
    {
        if (!needsKeywordGuard)
            return string.Empty;

        // 先尝试读取弹窗标题节点文本，退回整块可见文本首句。
        var headerNode = Descendants(container).FirstOrDefault(n =>
            n.Tag is "h1" or "h2" or "h3" or "h4" ||
            n.GetClassList().Any(c => c.Contains("title", StringComparison.OrdinalIgnoreCase) ||
                                      c.Contains("header", StringComparison.OrdinalIgnoreCase)));
        var candidateText = NormalizeWhitespace(headerNode?.GetInnerText());
        if (string.IsNullOrWhiteSpace(candidateText))
            candidateText = NormalizeWhitespace(container.GetInnerText());

        if (string.IsNullOrWhiteSpace(candidateText))
            return string.Empty;

        // 截断过长正文，取最核心的前 24 个字符作为关键字守卫。
        var parts = candidateText.Split(['\r', '\n', '。', '！', '!', '；', ';'], StringSplitOptions.RemoveEmptyEntries);
        var core = parts.FirstOrDefault(p => p.Trim().Length >= 2)?.Trim() ?? candidateText;
        if (core.Length > 24)
            core = core[..24].Trim();
        return core;
    }

    private readonly record struct CloseControlMatch(string Selector, string TextFallback, int Score);

    private static CloseControlMatch? FindBestCloseControl(HtmlNode container)
    {
        var scored = new List<CloseControlMatch>();
        foreach (var node in Descendants(container))
        {
            if (IsHiddenNode(node))
                continue;
            if (!IsPotentialClickable(node))
                continue;

            var text = NormalizeWhitespace(node.GetInnerText());
            var ariaLabel = NormalizeWhitespace(node.GetAttribute("aria-label"));
            var title = NormalizeWhitespace(node.GetAttribute("title"));
            var combinedText = $"{text} {ariaLabel} {title}".Trim();
            var classes = string.Join(' ', node.GetClassList()).ToLowerInvariant();
            var id = (node.GetAttribute("id") ?? string.Empty).ToLowerInvariant();

            if (RiskyActionKeywords.Any(k => combinedText.Contains(k, StringComparison.OrdinalIgnoreCase)))
                continue;

            var score = 0;
            if (node.Tag is "button" or "a" || string.Equals(node.GetAttribute("role"), "button", StringComparison.OrdinalIgnoreCase))
                score += 15;

            if (DismissPreferredKeywords.Any(k => text.Equals(k, StringComparison.OrdinalIgnoreCase) ||
                                                  ariaLabel.Equals(k, StringComparison.OrdinalIgnoreCase) ||
                                                  title.Equals(k, StringComparison.OrdinalIgnoreCase)))
                score += 85;
            else if (DismissPreferredKeywords.Any(k => combinedText.Contains(k, StringComparison.OrdinalIgnoreCase)))
                score += 65;

            if (ConfirmSecondaryKeywords.Any(k => text.Equals(k, StringComparison.OrdinalIgnoreCase)))
                score += 45;
            else if (ConfirmSecondaryKeywords.Any(k => combinedText.Contains(k, StringComparison.OrdinalIgnoreCase)))
                score += 30;

            if (classes.Contains("talk-later", StringComparison.Ordinal) ||
                classes.Contains("iconguanbi", StringComparison.Ordinal) ||
                classes.Contains("headerbtn", StringComparison.Ordinal) ||
                classes.Contains("close", StringComparison.Ordinal) ||
                classes.Contains("guanbi", StringComparison.Ordinal) ||
                classes.Contains("header-icon", StringComparison.Ordinal) ||
                id.Contains("close", StringComparison.Ordinal))
                score += 60;

            if (node.HasAttribute("aria-label") &&
                (ariaLabel.Contains("close", StringComparison.OrdinalIgnoreCase) ||
                 ariaLabel.Contains("关闭", StringComparison.OrdinalIgnoreCase)))
                score += 65;

            // 如果没有任何关闭语义，至少是个可见按钮（如 <button>请手动处理</button> 或 <button>知道了</button>）
            if (score == 15 && text.Length is > 0 and <= 16)
                score += 20;

            if (score <= 15)
                continue;

            var (selector, needsTextFallback) = BuildControlSelector(node);
            if (string.IsNullOrWhiteSpace(selector))
                continue;

            var textFallback = needsTextFallback && !string.IsNullOrWhiteSpace(text) && text.Length <= 20
                ? text
                : string.Empty;

            scored.Add(new CloseControlMatch(selector, textFallback, score));
        }

        return scored.OrderByDescending(s => s.Score).FirstOrDefault() is { Score: > 0 } best
            ? best
            : null;
    }

    private readonly record struct QuizSelectors(
        string QuestionSelector,
        string OptionSelector,
        string SubmitSelector,
        string CloseSelector,
        string CloseButtonText);

    private static QuizSelectors? ExtractQuizSelectors(HtmlNode container)
    {
        var optionNodes = FindOptionCandidates(container);
        if (optionNodes.Count < 2)
        {
            var inputs = Descendants(container)
                .Where(n => !IsHiddenNode(n) &&
                            string.Equals(n.Tag, "input", StringComparison.OrdinalIgnoreCase) &&
                            n.GetAttribute("type")?.ToLowerInvariant() is "radio" or "checkbox")
                .ToList();
            if (inputs.Count < 2)
                return null;
            optionNodes = inputs;
        }

        var optionSelector = BuildRepeatingSelector(optionNodes);
        if (string.IsNullOrWhiteSpace(optionSelector))
            return null;

        // 识别题块选择器（若存在多个题目项，或明确 .topic / .item / .ques-list 容器）。
        var questionSelector = string.Empty;
        var questionNodes = Descendants(container)
            .Where(n => !IsHiddenNode(n) &&
                        !ReferenceEquals(n, container) &&
                        n.GetClassList().Any(c =>
                            c.Equals("topic", StringComparison.OrdinalIgnoreCase) ||
                            c.Equals("item", StringComparison.OrdinalIgnoreCase) ||
                            c.Contains("ques", StringComparison.OrdinalIgnoreCase) ||
                            c.Contains("subject", StringComparison.OrdinalIgnoreCase)) &&
                        optionNodes.Any(o => IsDescendantOf(o, n)))
            .ToList();
        if (questionNodes.Count > 0)
        {
            // 优先选包含所有或分组选项的直属题块（例如 .ques-list .item 或 .topic）。
            var bestQuestionNode = questionNodes
                .Where(q => q.GetClassList().Any(c => c.Equals("item", StringComparison.OrdinalIgnoreCase) ||
                                                      c.Equals("topic", StringComparison.OrdinalIgnoreCase) ||
                                                      c.Contains("question", StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault() ?? questionNodes[0];
            var (qSel, _) = BuildControlSelector(bestQuestionNode);
            if (!string.IsNullOrWhiteSpace(qSel) && !string.Equals(qSel, optionSelector, StringComparison.Ordinal))
                questionSelector = qSel;
        }

        // 识别提交按钮（例如 "提交作答" / "提交" / "确定"）。
        var submitSelector = string.Empty;
        var submitCandidate = Descendants(container)
            .Where(n => !IsHiddenNode(n) && IsPotentialClickable(n) && !optionNodes.Contains(n))
            .Select(n =>
            {
                var txt = NormalizeWhitespace(n.GetInnerText());
                var score = 0;
                if (txt.Contains("提交作答", StringComparison.OrdinalIgnoreCase) ||
                    txt.Contains("提交答案", StringComparison.OrdinalIgnoreCase) ||
                    txt.Equals("提交", StringComparison.OrdinalIgnoreCase))
                    score = 90;
                else if (txt.Contains("提交", StringComparison.OrdinalIgnoreCase) ||
                         txt.Equals("确定", StringComparison.OrdinalIgnoreCase) ||
                         txt.Equals("确认", StringComparison.OrdinalIgnoreCase))
                    score = 70;
                else if (n.Tag == "button" && HasAncestorClass(n, "footer"))
                    score = 50;
                return (Node: n, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (submitCandidate.Node is not null)
        {
            var (sel, _) = BuildControlSelector(submitCandidate.Node);
            submitSelector = sel;
        }

        // 识别关闭按钮（跳过已被识别为提交按钮的元素，优先选 header 关闭图标或关闭文案按钮）。
        var closeSelector = string.Empty;
        var closeButtonText = string.Empty;
        var closeMatch = Descendants(container)
            .Where(n => !IsHiddenNode(n) && IsPotentialClickable(n) &&
                        !optionNodes.Contains(n) &&
                        !ReferenceEquals(n, submitCandidate.Node))
            .Select(n =>
            {
                var txt = NormalizeWhitespace(n.GetInnerText());
                var aria = NormalizeWhitespace(n.GetAttribute("aria-label"));
                var cls = string.Join(' ', n.GetClassList()).ToLowerInvariant();
                if (RiskyActionKeywords.Any(k => txt.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    return (Node: n, Score: -1, Txt: txt);

                var score = 0;
                if (cls.Contains("close", StringComparison.Ordinal) ||
                    cls.Contains("guanbi", StringComparison.Ordinal) ||
                    cls.Contains("header-icon", StringComparison.Ordinal) ||
                    cls.Contains("headerbtn", StringComparison.Ordinal) ||
                    aria.Contains("close", StringComparison.OrdinalIgnoreCase) ||
                    aria.Contains("关闭", StringComparison.OrdinalIgnoreCase))
                    score += 80;
                if (txt is "关闭" or "完成" or "×" or "✕")
                    score += 75;
                else if (cls.Contains("btn", StringComparison.Ordinal) && HasAncestorClass(n, "footer"))
                    score += 55;
                return (Node: n, Score: score, Txt: txt);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (closeMatch.Node is not null)
        {
            var (sel, needsTxt) = BuildControlSelector(closeMatch.Node);
            closeSelector = sel;
            if (needsTxt && !string.IsNullOrWhiteSpace(closeMatch.Txt) && closeMatch.Txt.Length <= 20)
                closeButtonText = closeMatch.Txt;
        }

        return new QuizSelectors(questionSelector, optionSelector, submitSelector, closeSelector, closeButtonText);
    }

    private static List<HtmlNode> FindOptionCandidates(HtmlNode container)
    {
        var all = Descendants(container).Where(n => !IsHiddenNode(n)).ToList();

        // 按常见选项类名聚类，选出出现 >= 2 次且最贴近选项的集合。
        string[] preferredOptionClassTokens =
        [
            "topic-item", "answer-item", "option-item", "el-radio", "el-checkbox", "choice", "option"
        ];

        foreach (var token in preferredOptionClassTokens)
        {
            var matched = all.Where(n => n.GetClassList().Any(c =>
                c.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                c.Contains(token, StringComparison.OrdinalIgnoreCase))).ToList();

            // 过滤掉内部子元素（例如 option 内层的 option-text），只保留选项根项。
            var roots = matched.Where(n => !matched.Any(other => !ReferenceEquals(other, n) && IsDescendantOf(n, other))).ToList();
            if (roots.Count >= 2)
                return roots;
        }

        // 支持简写分段 opt 类名（例如 quiz-opt、ans-opt、opt-item），避免误匹配 adopt/laptop。
        var optSegmentMatched = all.Where(n => n.GetClassList().Any(IsShortOptClass)).ToList();
        var optRoots = optSegmentMatched
            .Where(n => !optSegmentMatched.Any(other => !ReferenceEquals(other, n) && IsDescendantOf(n, other)))
            .ToList();
        if (optRoots.Count >= 2)
            return optRoots;

        // 回退：查找同容器下重复出现的 <label>（包含 radio/checkbox）。
        var labelOptions = all.Where(n =>
            string.Equals(n.Tag, "label", StringComparison.OrdinalIgnoreCase) &&
            Descendants(n).Any(d => string.Equals(d.Tag, "input", StringComparison.OrdinalIgnoreCase))).ToList();
        if (labelOptions.Count >= 2)
            return labelOptions;

        // 回退：识别同父级下以 A./B./C. 等选项编号开头的同标签兄弟元素。
        var letterPrefixedGroup = all
            .Where(n => n.Parent is not null &&
                        n.Tag is "div" or "li" or "label" or "p" or "span" &&
                        OptionPrefixRegex().IsMatch(NormalizeWhitespace(n.GetInnerText())))
            .GroupBy(n => (n.Parent, n.Tag))
            .Where(g => g.Count() >= 2)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        if (letterPrefixedGroup is not null)
            return letterPrefixedGroup.ToList();

        return [];
    }

    private static bool IsShortOptClass(string cls)
    {
        return cls.Equals("opt", StringComparison.OrdinalIgnoreCase) ||
               cls.EndsWith("-opt", StringComparison.OrdinalIgnoreCase) ||
               cls.EndsWith("_opt", StringComparison.OrdinalIgnoreCase) ||
               cls.StartsWith("opt-", StringComparison.OrdinalIgnoreCase) ||
               cls.StartsWith("opt_", StringComparison.OrdinalIgnoreCase) ||
               cls.Contains("-opt-", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildRepeatingSelector(List<HtmlNode> nodes)
    {
        if (nodes.Count == 0)
            return string.Empty;

        // 寻找所有选项节点共享的具体 class。
        var sharedClasses = nodes
            .Select(n => n.GetClassList().Where(c => !GenericFrameworkClasses.Contains(c) &&
                                                     !c.Equals("active", StringComparison.OrdinalIgnoreCase) &&
                                                     !c.Equals("checked", StringComparison.OrdinalIgnoreCase) &&
                                                     !c.Equals("selected", StringComparison.OrdinalIgnoreCase))
                .ToList())
            .Aggregate((acc, cur) => acc.Intersect(cur, StringComparer.OrdinalIgnoreCase).ToList());

        if (sharedClasses.Count > 0)
        {
            var bestClass = sharedClasses.OrderByDescending(ScoreClassSpecificity).First();
            return $".{EscapeCssIdent(bestClass)}";
        }

        var first = nodes[0];
        if (string.Equals(first.Tag, "input", StringComparison.OrdinalIgnoreCase))
        {
            var inputType = first.GetAttribute("type");
            if (!string.IsNullOrWhiteSpace(inputType))
                return $"input[type='{EscapeAttrValue(inputType)}']";
        }

        return first.Tag.ToLowerInvariant();
    }

    private static (string Selector, bool NeedsTextFallback) BuildControlSelector(HtmlNode node)
    {
        var id = node.GetAttribute("id");
        if (IsStableId(id))
            return ($"#{EscapeCssIdent(id!)}", false);

        var classes = node.GetClassList()
            .Where(c => !c.Equals("active", StringComparison.OrdinalIgnoreCase) &&
                        !c.Equals("focus", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var specificClasses = classes.Where(c => !GenericFrameworkClasses.Contains(c)).ToList();
        if (specificClasses.Count > 0)
        {
            var best = specificClasses.OrderByDescending(ScoreClassSpecificity).First();
            return ($".{EscapeCssIdent(best)}", false);
        }

        var ariaLabel = node.GetAttribute("aria-label");
        if (!string.IsNullOrWhiteSpace(ariaLabel))
            return ($"{node.Tag.ToLowerInvariant()}[aria-label='{EscapeAttrValue(ariaLabel.Trim())}']", false);

        if (classes.Count > 0)
            return ($".{EscapeCssIdent(classes[0])}", true);

        return (node.Tag.ToLowerInvariant(), true);
    }

    private static int ScoreClassSpecificity(string cls)
    {
        var lower = cls.ToLowerInvariant();
        var score = cls.Length;
        if (lower.Contains("close", StringComparison.Ordinal) ||
            lower.Contains("guanbi", StringComparison.Ordinal) ||
            lower.Contains("later", StringComparison.Ordinal) ||
            lower.Contains("dialog", StringComparison.Ordinal) ||
            lower.Contains("topic", StringComparison.Ordinal) ||
            lower.Contains("option", StringComparison.Ordinal) ||
            lower.Contains("choice", StringComparison.Ordinal) ||
            IsShortOptClass(cls) ||
            lower.Contains("exercise", StringComparison.Ordinal) ||
            lower.Contains("popup", StringComparison.Ordinal) ||
            lower.Contains("modal", StringComparison.Ordinal) ||
            lower.Contains("warn", StringComparison.Ordinal))
        {
            score += 40;
        }

        if (lower.StartsWith("is-", StringComparison.Ordinal) ||
            lower.StartsWith("el-button--", StringComparison.Ordinal) ||
            lower is "btn" or "button" or "icon")
        {
            score -= 12;
        }

        return score;
    }

    private static string GenerateRuleName(HtmlNode container, string containerSelector, OverlayRuleKind kind)
    {
        var ariaLabel = NormalizeWhitespace(container.GetAttribute("aria-label"));
        if (!string.IsNullOrWhiteSpace(ariaLabel) && ariaLabel.Length <= 20)
            return ariaLabel;

        var titleNode = Descendants(container).FirstOrDefault(n =>
            n.Tag is "h1" or "h2" or "h3" or "h4" ||
            n.GetClassList().Any(c => c.Contains("title", StringComparison.OrdinalIgnoreCase)));
        var titleText = NormalizeWhitespace(titleNode?.GetInnerText());
        if (!string.IsNullOrWhiteSpace(titleText))
        {
            if (titleText.Length > 18) titleText = titleText[..18].Trim();
            return titleText;
        }

        var cleanSelector = containerSelector.TrimStart('.', '#');
        var bracket = cleanSelector.IndexOf('[');
        if (bracket > 0) cleanSelector = cleanSelector[..bracket];
        if (cleanSelector.Length > 20) cleanSelector = cleanSelector[..20];
        return kind == OverlayRuleKind.Quiz ? $"答题遮罩 ({cleanSelector})" : $"关闭遮罩 ({cleanSelector})";
    }

    private static string BuildPreviewSnippet(string outerHtml)
    {
        var singleLine = NormalizeWhitespace(outerHtml);
        return singleLine.Length <= 260 ? singleLine : singleLine[..257] + "...";
    }

    private static bool IsProtectedDialog(HtmlNode node)
    {
        var combined = $"{node.GetAttribute("id")} {node.GetAttribute("class")}";
        foreach (var token in ProtectedDialogTokens)
        {
            if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsPotentialClickable(HtmlNode node)
    {
        if (node.Tag is "button" or "a")
            return true;
        if (string.Equals(node.GetAttribute("role"), "button", StringComparison.OrdinalIgnoreCase))
            return true;
        if (node.HasAttribute("onclick"))
            return true;
        if (node.Tag is "div" or "span" or "i" or "img" or "svg")
        {
            var cls = string.Join(' ', node.GetClassList()).ToLowerInvariant();
            if (cls.Contains("btn", StringComparison.Ordinal) ||
                cls.Contains("close", StringComparison.Ordinal) ||
                cls.Contains("guanbi", StringComparison.Ordinal) ||
                cls.Contains("later", StringComparison.Ordinal) ||
                cls.Contains("cancel", StringComparison.Ordinal) ||
                cls.Contains("skip", StringComparison.Ordinal) ||
                cls.Contains("confirm", StringComparison.Ordinal) ||
                cls.Contains("header-icon", StringComparison.Ordinal) ||
                cls.Contains("option", StringComparison.Ordinal) ||
                cls.Contains("topic-item", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountInteractiveDescendants(HtmlNode node) =>
        Descendants(node).Count(n => !IsHiddenNode(n) && IsPotentialClickable(n));

    private static bool IsHiddenNode(HtmlNode node)
    {
        if (node.HasAttribute("hidden"))
            return true;
        if (string.Equals(node.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase))
            return true;
        var style = node.GetAttribute("style");
        if (!string.IsNullOrWhiteSpace(style) &&
            (DisplayNoneRegex().IsMatch(style) || VisibilityHiddenRegex().IsMatch(style) || OpacityZeroRegex().IsMatch(style)))
            return true;
        return false;
    }

    private static bool IsStableId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        var trimmed = id.Trim();
        if (trimmed.StartsWith("el-id-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("radix-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("headlessui-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mui-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith(":", StringComparison.Ordinal))
            return false;
        if (PureOrLongDigitsRegex().IsMatch(trimmed) || HexUuidRegex().IsMatch(trimmed))
            return false;
        return true;
    }

    private static bool HasAncestorClass(HtmlNode node, string classToken)
    {
        for (var cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur.GetClassList().Any(c => c.Contains(classToken, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool IsDescendantOf(HtmlNode candidate, HtmlNode ancestor)
    {
        for (var cur = candidate.Parent; cur is not null; cur = cur.Parent)
        {
            if (ReferenceEquals(cur, ancestor))
                return true;
        }
        return false;
    }

    private static void VisitVisible(HtmlNode node, Action<HtmlNode> visitor)
    {
        if (node.IsText || IsHiddenNode(node))
            return;
        if (node.Tag.Length > 0)
            visitor(node);
        foreach (var child in node.Children)
            VisitVisible(child, visitor);
    }

    private static IEnumerable<HtmlNode> Descendants(HtmlNode root)
    {
        foreach (var child in root.Children)
        {
            if (child.IsText) continue;
            yield return child;
            foreach (var grand in Descendants(child))
                yield return grand;
        }
    }

    private static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var decoded = WebUtility.HtmlDecode(text);
        return string.Join(' ', decoded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string EscapeCssIdent(string ident) =>
        CssEscapeRegex().Replace(ident, @"\$1");

    private static string EscapeAttrValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    // ===== Lightweight HTML Tokenizer & DOM Builder =====

    private sealed class HtmlNode
    {
        public string Tag { get; init; } = string.Empty;
        public bool IsText { get; init; }
        public string Text { get; init; } = string.Empty;
        public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HtmlNode? Parent { get; set; }
        public List<HtmlNode> Children { get; } = [];
        public int StartIndex { get; init; }
        public int EndIndex { get; set; }

        public bool HasAttribute(string name) => Attributes.ContainsKey(name);
        public string? GetAttribute(string name) => Attributes.TryGetValue(name, out var value) ? value : null;

        public IReadOnlyList<string> GetClassList()
        {
            if (!Attributes.TryGetValue("class", out var cls) || string.IsNullOrWhiteSpace(cls))
                return [];
            return cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        }

        public string GetInnerText()
        {
            if (IsText) return Text;
            if (Tag is "script" or "style" or "template") return string.Empty;
            var sb = new StringBuilder();
            AppendInnerText(sb);
            return sb.ToString();
        }

        private void AppendInnerText(StringBuilder sb)
        {
            if (IsText)
            {
                if (!string.IsNullOrWhiteSpace(Text))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(Text.Trim());
                }
                return;
            }
            if (Tag is "script" or "style" or "template") return;
            foreach (var child in Children)
                child.AppendInnerText(sb);
        }

        public string GetOuterHtml(string source)
        {
            if (StartIndex >= 0 && EndIndex > StartIndex && EndIndex <= source.Length)
                return source[StartIndex..EndIndex];
            return string.Empty;
        }
    }

    private static HtmlNode ParseDocument(string html)
    {
        var root = new HtmlNode { Tag = string.Empty, StartIndex = 0, EndIndex = html.Length };
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        var i = 0;
        var len = html.Length;

        while (i < len)
        {
            if (html[i] != '<')
            {
                var nextTag = html.IndexOf('<', i);
                if (nextTag < 0) nextTag = len;
                var text = html[i..nextTag];
                if (!string.IsNullOrWhiteSpace(text))
                {
                    stack.Peek().Children.Add(new HtmlNode
                    {
                        IsText = true,
                        Text = text,
                        Parent = stack.Peek(),
                        StartIndex = i,
                        EndIndex = nextTag
                    });
                }
                i = nextTag;
                continue;
            }

            if (i + 3 < len && html.AsSpan(i, 4).SequenceEqual("<!--"))
            {
                var commentEnd = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = commentEnd < 0 ? len : commentEnd + 3;
                continue;
            }

            if (i + 1 < len && html[i + 1] is '!' or '?')
            {
                var declEnd = html.IndexOf('>', i + 2);
                i = declEnd < 0 ? len : declEnd + 1;
                continue;
            }

            if (i + 1 < len && html[i + 1] == '/')
            {
                var closeNameStart = i + 2;
                var closeEnd = html.IndexOf('>', closeNameStart);
                if (closeEnd < 0) break;
                var closeTagName = html[closeNameStart..closeEnd].Trim().ToLowerInvariant();
                i = closeEnd + 1;

                // 向上匹配栈中最近的同名开启标签。
                var popped = new List<HtmlNode>();
                var foundMatch = false;
                while (stack.Count > 1)
                {
                    var top = stack.Pop();
                    top.EndIndex = i;
                    popped.Add(top);
                    if (string.Equals(top.Tag, closeTagName, StringComparison.OrdinalIgnoreCase))
                    {
                        foundMatch = true;
                        break;
                    }
                }
                if (!foundMatch)
                {
                    for (var idx = popped.Count - 1; idx >= 0; idx--)
                        stack.Push(popped[idx]);
                }
                continue;
            }

            // 开启标签
            var tagStart = i;
            var pos = i + 1;
            while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] is not ('>' or '/'))
                pos++;
            var tagName = html[(i + 1)..pos].ToLowerInvariant();
            if (string.IsNullOrEmpty(tagName) || !char.IsLetter(tagName[0]))
            {
                i++;
                continue;
            }

            var node = new HtmlNode
            {
                Tag = tagName,
                Parent = stack.Peek(),
                StartIndex = tagStart
            };

            var selfClosing = false;
            while (pos < len)
            {
                while (pos < len && char.IsWhiteSpace(html[pos]))
                    pos++;
                if (pos >= len) break;
                if (html[pos] == '>')
                {
                    pos++;
                    break;
                }
                if (html[pos] == '/')
                {
                    selfClosing = true;
                    pos++;
                    if (pos < len && html[pos] == '>') pos++;
                    break;
                }

                var attrStart = pos;
                while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] is not ('=' or '>' or '/'))
                    pos++;
                var attrName = html[attrStart..pos].Trim();
                while (pos < len && char.IsWhiteSpace(html[pos]))
                    pos++;

                var attrValue = string.Empty;
                if (pos < len && html[pos] == '=')
                {
                    pos++;
                    while (pos < len && char.IsWhiteSpace(html[pos]))
                        pos++;
                    if (pos < len && html[pos] is '"' or '\'')
                    {
                        var quote = html[pos++];
                        var valStart = pos;
                        var valEnd = html.IndexOf(quote, pos);
                        if (valEnd < 0)
                        {
                            attrValue = html[valStart..];
                            pos = len;
                        }
                        else
                        {
                            attrValue = html[valStart..valEnd];
                            pos = valEnd + 1;
                        }
                    }
                    else
                    {
                        var valStart = pos;
                        while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] is not '>')
                            pos++;
                        attrValue = html[valStart..pos];
                    }
                }

                if (!string.IsNullOrEmpty(attrName))
                    node.Attributes[attrName] = WebUtility.HtmlDecode(attrValue);
            }

            i = pos;
            node.EndIndex = i;
            stack.Peek().Children.Add(node);

            if (tagName is "script" or "style" && !selfClosing)
            {
                var rawClose = html.IndexOf($"</{tagName}", i, StringComparison.OrdinalIgnoreCase);
                if (rawClose >= 0)
                {
                    var rawCloseEnd = html.IndexOf('>', rawClose);
                    i = rawCloseEnd < 0 ? len : rawCloseEnd + 1;
                    node.EndIndex = i;
                }
                else
                {
                    i = len;
                    node.EndIndex = len;
                }
                continue;
            }

            if (!selfClosing && !VoidTags.Contains(tagName))
                stack.Push(node);
        }

        while (stack.Count > 0)
        {
            var remaining = stack.Pop();
            if (remaining.EndIndex < len)
                remaining.EndIndex = len;
        }

        return root;
    }

    [GeneratedRegex(@"display\s*:\s*none", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayNoneRegex();

    [GeneratedRegex(@"visibility\s*:\s*hidden", RegexOptions.IgnoreCase)]
    private static partial Regex VisibilityHiddenRegex();

    [GeneratedRegex(@"opacity\s*:\s*0(?:\.0+)?(?:\s*;|\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex OpacityZeroRegex();

    [GeneratedRegex(@"position\s*:\s*fixed", RegexOptions.IgnoreCase)]
    private static partial Regex PositionFixedRegex();

    [GeneratedRegex(@"z-index\s*:\s*[1-9]\d{1,}", RegexOptions.IgnoreCase)]
    private static partial Regex ZIndexHighRegex();

    [GeneratedRegex(@"(?:^\d+$|\d{5,}$)", RegexOptions.Compiled)]
    private static partial Regex PureOrLongDigitsRegex();

    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}|[0-9a-f]{12,}", RegexOptions.IgnoreCase)]
    private static partial Regex HexUuidRegex();

    [GeneratedRegex(@"([!""#$%&'()*+,./:;<=>?@\[\\\]^`{|}~])")]
    private static partial Regex CssEscapeRegex();

    [GeneratedRegex(@"^[A-F]\s*[\.、．\)]", RegexOptions.IgnoreCase)]
    private static partial Regex OptionPrefixRegex();
}
