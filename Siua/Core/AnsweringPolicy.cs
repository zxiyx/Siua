using System;

namespace Siua.Core;

/// <summary>统一两个平台的本轮答题开关，不修改用户持久化设置。</summary>
public sealed class AnsweringPolicy
{
    private readonly GlobalSettings _settings;
    private bool _autoTestDisabled;
    private bool _randomTestDisabled;
    private string? _disabledReason;

    public AnsweringPolicy(GlobalSettings settings)
    {
        _settings = settings;
    }

    public bool RandomTestActive => _settings.RandomTest && !_randomTestDisabled;

    public bool AnsweringEnabled =>
        (_settings.AutoTest && !_autoTestDisabled) || RandomTestActive;

    public string GetUnavailableReason()
    {
        if (_autoTestDisabled || _randomTestDisabled)
            return $"本轮答题已因前序错误停用：{_disabledReason ?? "请检查前序日志"}";
        return $"自动答题与随机答题均未启用，请在开始页开启后重新启动任务" +
               $"（AutoTest={_settings.AutoTest}, RandomTest={_settings.RandomTest}）";
    }

    public bool Disable(string message, Action<string> logError)
    {
        if (RandomTestActive)
        {
            _randomTestDisabled = true;
            _disabledReason = message;
            logError(message.Replace("自动答题", "随机答题", StringComparison.Ordinal));
            return false;
        }

        _autoTestDisabled = true;
        _disabledReason = message;
        logError(message);
        return false;
    }

    /// <summary>章节推进后重新读取用户开关；同一章节内的停用仍然有效。</summary>
    public void ResetForNextChapter()
    {
        _autoTestDisabled = false;
        _randomTestDisabled = false;
        _disabledReason = null;
    }
}
