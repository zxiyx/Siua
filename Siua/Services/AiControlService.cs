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

    private const string ListeningInstruction =
        " 若输入包含 [听力音频识别文本] 段，请结合听力识别文本与题干上下文、语法及固定搭配作答，并自动修正实时字幕可能出现的轻微同音词或拼写误差。";

    public Task<string?> GetAnswer(string question) => GetAnswerAsync(
        question,
        "你是一个专业答题助手，无论是单选题还是多选题，只告诉我答案即可，比如 ABC、A 等，不要解释。" + ListeningInstruction);

    public Task<string?> GetFillInBlankAnswer(string question, int blankCount)
    {
        if (blankCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(blankCount));

        return GetAnswerAsync(
            question,
            $"你是一个专业答题助手。当前是填空题，共 {blankCount} 个空。" +
            "请按题目中空格的先后顺序，仅返回 JSON 字符串数组，每个元素对应一个空的答案。" +
            $"数组必须恰好包含 {blankCount} 个非空字符串。" +
            "例如两个空返回 [\"第一个空的答案\",\"第二个空的答案\"]。" +
            "答案中的标点、公式和换行须保留在对应字符串内，不要拆成多个元素。" +
            "返回每个空的实际答案，不要套用选择题格式，不要添加题号、解释或 Markdown 代码块。" +
            ListeningInstruction);
    }

    public Task<string?> GetChapterAnswers(string text, IReadOnlyList<ChapterQuestionSpec> questions) =>
        GetAnswerAsync(text, ChapterPrompt(questions));

    public Task<string?> GetTextAnswer(string question) => GetAnswerAsync(
        question,
        "你是一个专业答题助手。当前是需要完整文本作答的简答题或其它主观题。请依据题干要求直接返回可填写的答案正文。" +
        "保留必要的说明、标点、公式和段落换行，不要套用选择题字母或填空数组格式，不要添加题号、开场白或 Markdown 代码块。" +
        ListeningInstruction);

    private static string ChapterPrompt(IReadOnlyList<ChapterQuestionSpec> questions) =>
        "你是一个专业答题助手。请回答整份章节测试，题目按截图或识别文本从上到下排列。" +
        "仅返回 JSON 数组，每题一个对象，例如 [{\"index\":1,\"answers\":[\"A\"]},{\"index\":2,\"answers\":[\"甲\",\"乙\"]}]。" +
        "index 必须使用下面清单中的 Index（全卷顺序），不能把可能重复的页面题号 Number 当作 index。" +
        "IsTextAnswer=true 表示简答题或其它主观文本题，answers 必须恰好包含一个非空字符串，内容为按题干要求作答的完整答案正文。" +
        "IsTextAnswer=false 且 BlankCount>0 表示填空题，每空对应 answers 中一个非空字符串，按空的顺序填写实际答案。" +
        "其余为选择题，answers 只能使用 Options 列出的标号，Multiple=false 时恰好选择一个。" +
        "不得漏题、重复题号或添加说明；答案中的逗号、公式、换行保留在同一个字符串内。" +
        ListeningInstruction +
        (questions.Any(question => question.PreviousCorrect is not null)
            ? "这是未达到及格线后的重做：PreviousCorrect=true 表示该题上次已答对，请原样返回 PreviousAnswers；" +
              "PreviousCorrect=false 表示该题上次作答被判错误（PreviousAnswers 为上次所选），请重新分析，选择题不要给出与之完全相同的答案。"
            : string.Empty) +
        "题目清单：" +
        JsonSerializer.Serialize(questions);

    private async Task<string?> GetAnswerAsync(string question, string systemPrompt)
    {
        await RequestGate.WaitAsync(_cancellationToken);
        try { return await GetAnswerCoreAsync(question, systemPrompt); }
        finally { RequestGate.Release(); }
    }

    private async Task<string?> GetAnswerCoreAsync(string question, string systemPrompt)
    {
        using var client = CreateClient();
        if (client is null)
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var messages = new List<Message>
            {
                new(Role.System, systemPrompt),
                new(Role.User, question)
            };
            var request = new ChatRequest(messages, _globalSettings.CurrentAi.ModelName, temperature: 0.1, frequencyPenalty: 0);
            var response = await client.ChatEndpoint.GetCompletionAsync(request, cancellationToken: _cancellationToken);
            stopwatch.Stop();

            int promptTokens = response.Usage?.PromptTokens ?? 0;
            int completionTokens = response.Usage?.CompletionTokens ?? 0;
            int totalTokens = response.Usage?.TotalTokens ?? (promptTokens + completionTokens);
            _usageService?.RecordCall(new AiUsageCallRecord(
                DateTimeOffset.Now,
                promptTokens,
                completionTokens,
                totalTokens,
                stopwatch.ElapsedMilliseconds,
                IsSuccess: true));

            return response.FirstChoice.Message.Content.ToString();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            stopwatch.Stop();
            _usageService?.RecordCall(new AiUsageCallRecord(
                DateTimeOffset.Now,
                0,
                0,
                0,
                stopwatch.ElapsedMilliseconds,
                IsSuccess: false));
            _logService.AddLog(LogLevel.Error, "AI", $"获取答案失败：{exception}");
            return null;
        }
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
