using System;

namespace Siua.Core;

/// <summary>统一两个平台的本轮答题开关，不修改用户持久化设置。</summary>
public sealed class AnsweringPolicy
{
    private readonly GlobalSettings _settings;
    private bool _autoTestDisabled;
    private bool _randomTestDisabled;

    public AnsweringPolicy(GlobalSettings settings)
    {
        _settings = settings;
    }

    public bool RandomTestActive => _settings.RandomTest && !_randomTestDisabled;

    public bool AnsweringEnabled =>
        (_settings.AutoTest && !_autoTestDisabled) || RandomTestActive;

    public bool Disable(string message, Action<string> logError)
    {
        if (RandomTestActive)
        {
            _randomTestDisabled = true;
            logError(message.Replace("自动答题", "随机答题", StringComparison.Ordinal));
            return false;
        }

        _autoTestDisabled = true;
        logError(message);
        return false;
    }
}
