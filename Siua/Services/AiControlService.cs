using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenAI;
using OpenAI.Chat;
using Siua.Common;
using Siua.Core;
using Siua.Interfaces;

namespace Siua.Services;

/// <summary>负责调用 AI 模型分析题目文字并返回答案。</summary>
public class AiControlService
{
    private const string ListeningInstruction =
        " 若输入包含 [听力音频识别文本] 段，请结合听力识别文本与题干上下文、语法及固定搭配作答，并自动修正实时字幕可能出现的轻微同音词或拼写误差。";

    private const string TranscriptEvidenceInstruction =
        "如果用户消息中提供了课程视频/听力转写，必须先在该转写中找到支持答案的原句；没有直接原句时使用转写中语义最接近的内容；不得使用转写之外的知识。";

    private readonly GlobalSettings _globalSettings;
    private readonly ILogService _logService;
    private static readonly SemaphoreSlim RequestGate = new(2, 2);
    private readonly CancellationToken _cancellationToken;
    private readonly AiUsageService? _usageService;

    public AiControlService(
        GlobalSettings globalSettings,
        ILogService logService,
        CancellationToken cancellationToken = default,
        AiUsageService? usageService = null)
    {
        _globalSettings = globalSettings;
        _logService = logService;
        _cancellationToken = cancellationToken;
        _usageService = usageService;
    }

    public Task<string?> GetAnswer(
        string question,
        IReadOnlyList<(string Marker, string Text)> options,
        bool multiple,
        string? context = null)
    {
        if (options.Count == 0)
            throw new ArgumentException("选择题至少需要一个有效选项。", nameof(options));

        var markers = string.Join("、", options.Select(option => option.Marker));
        var optionText = string.Join("；", options.Select(option => $"{option.Marker}. {option.Text}"));
        return GetAnswerAsync(
            question,
            "你是一个专业答题助手。下面是网页实际提供的选项标号：" + markers + "。" +
            "网页读取到的选项内容为：" + optionText + "。" +
            "OCR 文本可能有错漏，题干和选项内容以网页读取结果为准，不得返回清单外的字母。" +
            TranscriptEvidenceInstruction + " " +
            (multiple
                ? "本题为多选题，只返回正确选项标号，多个字母连续书写，例如 ABC。"
                : "本题为单选题，只返回一个正确选项标号，例如 A。") +
            "不要解释，不要输出标点或选项正文。" +
            ListeningInstruction,
            context);
    }

    public Task<string?> GetJudgementAnswer(string question, string? context = null) => GetAnswerAsync(
        question,
        "你是一个严谨的课程判断题答题助手。只返回一个字：对 或 错。" +
        "必须先在本章课程视频/听力转写中查找支持或反驳题干的原句，再作判断。" +
        "转写明确支持题干答“对”，明确反驳答“错”；没有直接原句时依据转写中语义最接近的段落判断。" +
        "不能凭常识、绝对化措辞或猜测；只有转写与题干完全无关时才返回空字符串。" +
        "不要解释，不要输出任何其它字符。" +
        ListeningInstruction,
        context);

    public Task<string?> GetFillInBlankAnswer(string question, int blankCount, string? context = null)
    {
        if (blankCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(blankCount));

        return GetAnswerAsync(
            question,
            $"你是一个专业答题助手。当前是填空题，共 {blankCount} 个空。" +
            "请按题目中空格的先后顺序，仅返回 JSON 字符串数组，每个元素对应一个空的答案。" +
            $"数组必须恰好包含 {blankCount} 个非空字符串。" +
            "如果用户消息中提供了课程视频/听力转写，必须优先从转写中找答案；没有逐字对应时使用转写中语义最接近的内容，不能凭外部常识补写。" +
            "每个空只填写题目要求的格式：题目要求标号时只返回标号（如 b、d、c、a），要求 Y/N/NG 时只返回 Y/N/NG，要求单词或短语时返回原文中最短且准确的片段；除非题目明确要求写完整句子，否则不要返回整段原文或解释。" +
            "例如两个空返回 [\"第一个空的答案\",\"第二个空的答案\"]。" +
            "答案中的标点、公式和换行须保留在对应字符串内，不要拆成多个元素。" +
            "返回每个空的实际答案，不要套用选择题格式，不要添加题号、解释或 Markdown 代码块。" +
            ListeningInstruction,
            context);
    }

    public Task<string?> GetChapterAnswers(string text, IReadOnlyList<ChapterQuestionSpec> questions, string? context = null) =>
        GetAnswerAsync(text, ChapterPrompt(questions), context);

    public Task<string?> GetMatchingAnswer(string question, int rowCount,
        IReadOnlyList<string> optionValues, string? context = null)
    {
        if (rowCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowCount));
        if (optionValues.Count == 0)
            throw new ArgumentException("连线题至少需要一个候选标号。", nameof(optionValues));

        return GetAnswerAsync(
            question,
            "你是一个专业答题助手。当前是连线题（匹配题）：题干给出第一组条目和第二组条目，" +
            $"请为第一组第 1 到第 {rowCount} 项各选择一个第二组标号。" +
            $"可用标号只有：{string.Join("、", optionValues)}。" +
            $"仅返回 JSON 字符串数组，恰好 {rowCount} 个元素，每个元素是一个可用标号，" +
            "按第一组条目顺序排列，通常一一对应不重复。" +
            "如果用户消息中提供了课程视频/听力转写，必须优先从转写中找匹配依据；不能凭外部常识猜测。" +
            "不要解释，不要输出题号、选项正文或 Markdown 代码块。" +
            ListeningInstruction,
            context);
    }

    public Task<string?> GetTextAnswer(string question, string? context = null) => GetAnswerAsync(
        question,
        "你是一个专业答题助手。当前是需要完整文本作答的简答题或其它主观题。请依据题干要求直接返回可填写的答案正文。" +
        "如果用户消息中提供了课程视频/听力转写，必须以转写为依据；没有直接表述时使用转写中语义最接近的内容，不能凭外部常识编造。" +
        "保留必要的说明、标点、公式和段落换行，不要套用选择题字母或填空数组格式，不要添加题号、开场白或 Markdown 代码块。" +
        ListeningInstruction,
        context);

    private static string ChapterPrompt(IReadOnlyList<ChapterQuestionSpec> questions) =>
        "你是一个专业答题助手。请回答整份章节测试，题目按截图或识别文本从上到下排列。" +
        "如果用户消息提供了课程视频/听力转写，必须以转写原文为唯一事实依据；没有直接原句时使用转写中语义最接近的段落，不得使用外部知识。" +
        "仅返回 JSON 数组，每题一个对象，例如 [{\"index\":1,\"answers\":[\"A\"]},{\"index\":2,\"answers\":[\"甲\",\"乙\"]}]。" +
        "index 必须使用下面清单中的 Index（全卷顺序），不能把可能重复的页面题号 Number 当作 index。" +
        "IsTextAnswer=true 表示简答题或其它主观文本题，answers 必须恰好包含一个非空字符串，内容为按题干要求作答的完整答案正文。" +
        "IsTextAnswer=false 且 BlankCount>0 表示填空题，每空对应 answers 中一个非空字符串，按空的顺序填写实际答案；每个空必须匹配题目要求的格式：要求标号时只填标号（如 b/d/c/a），要求 Y/N/NG 时只填 Y/N/NG，要求单词或短语时填原文中最短且准确的片段，除非明确要求写句子，否则不要填整段原文。" +
        "其余为选择题，answers 只能使用 Options 列出的标号，Multiple=false 时恰好选择一个。" +
        "不得漏题、重复题号或添加说明；答案中的逗号、公式、换行保留在同一个字符串内。" +
        ListeningInstruction +
        (questions.Any(question => question.PreviousCorrect is not null)
            ? "这是未达到及格线后的重做：PreviousCorrect=true 表示该题上次已答对，请原样返回 PreviousAnswers；" +
              "PreviousCorrect=false 表示该题上次作答被判错误（PreviousAnswers 为上次所选），请重新分析，选择题不要给出与之完全相同的答案。"
            : string.Empty) +
        "题目清单：" +
        JsonSerializer.Serialize(questions);

    private async Task<string?> GetAnswerAsync(string question, string systemPrompt, string? context = null)
    {
        await RequestGate.WaitAsync(_cancellationToken);
        try { return await GetAnswerCoreAsync(question, systemPrompt, context); }
        finally { RequestGate.Release(); }
    }

    private async Task<string?> GetAnswerCoreAsync(string question, string systemPrompt, string? context)
    {
        using var client = CreateClient();
        if (client is null)
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var userMessage = string.IsNullOrWhiteSpace(context)
                ? question
                : $"以下是本章课程视频讲稿或听力音频的本地转写。你必须先在转写中定位支持答案的原句，再作答；不能凭常识、题干语气或猜测：\n{context}\n\n题目：{question}";
            var messages = new List<Message>
            {
                new(Role.System, systemPrompt),
                new(Role.User, userMessage)
            };
            var request = new ChatRequest(messages, _globalSettings.CurrentAi.ModelName, temperature: 0.1, frequencyPenalty: 0);
            var response = await client.ChatEndpoint.GetCompletionAsync(request, cancellationToken: _cancellationToken);
            stopwatch.Stop();
            RecordUsage(response, stopwatch.ElapsedMilliseconds, isSuccess: true);

            var content = response.FirstChoice.Message.Content.ToString();
            if (!string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(context))
                return content;

            // 模型偶发按“证据不足”返回空；只针对带课程转写的题再请求一次，
            // 仍要求使用转写内容，不允许改成凭常识猜。
            _logService.AddLog(LogLevel.Info, "AI", "模型未返回答案，正在用课程转写证据重试一次");
            messages.Add(new Message(Role.User,
                "上一次没有返回答案。请只依据前面提供的课程转写，找出与题目最相关的原句或语义片段后作答；" +
                "不要使用转写之外的知识。若确实完全无关才返回空。"));
            var retryStopwatch = Stopwatch.StartNew();
            var retry = await client.ChatEndpoint.GetCompletionAsync(
                new ChatRequest(messages, _globalSettings.CurrentAi.ModelName, temperature: 0.1, frequencyPenalty:0),
                cancellationToken: _cancellationToken);
            retryStopwatch.Stop();
            RecordUsage(retry, retryStopwatch.ElapsedMilliseconds, isSuccess: true);
            return retry.FirstChoice.Message.Content.ToString();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            stopwatch.Stop();
            _usageService?.RecordCall(new AiUsageCallRecord(
                DateTimeOffset.Now, 0, 0, 0, stopwatch.ElapsedMilliseconds, IsSuccess: false));
            _logService.AddLog(LogLevel.Error, "AI", $"获取答案失败：{exception}");
            return null;
        }
    }

    private void RecordUsage(ChatResponse response, long elapsedMilliseconds, bool isSuccess)
    {
        int promptTokens = response.Usage?.PromptTokens ?? 0;
        int completionTokens = response.Usage?.CompletionTokens ?? 0;
        int totalTokens = response.Usage?.TotalTokens ?? (promptTokens + completionTokens);
        _usageService?.RecordCall(new AiUsageCallRecord(
            DateTimeOffset.Now, promptTokens, completionTokens, totalTokens, elapsedMilliseconds, isSuccess));
    }

    private OpenAIClient? CreateClient()
    {
        var ai = _globalSettings.CurrentAi;
        if (string.IsNullOrWhiteSpace(ai.Domain) ||
            string.IsNullOrWhiteSpace(ai.ApiKey) ||
            string.IsNullOrWhiteSpace(ai.ModelName))
        {
            return null;
        }

        var authentication = new OpenAIAuthentication(ai.ApiKey);
        var settings = new OpenAISettings(ai.Domain.Trim());
        return new OpenAIClient(authentication, settings);
    }
}