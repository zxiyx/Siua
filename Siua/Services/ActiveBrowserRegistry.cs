using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Playwright;

namespace Siua.Services;

/// <summary>描述当前正在运行中的课程浏览器页面会话。</summary>
public sealed record ActiveBrowserPageEntry(
    string SessionId,
    string Platform,
    string CourseUrl,
    string TaskLabel,
    IPage Page,
    GlobalSettings Settings)
{
    public string DisplayTitle
    {
        get
        {
            var prefix = string.IsNullOrWhiteSpace(TaskLabel)
                ? $"[{Platform}]"
                : $"[{TaskLabel}]";
            if (string.IsNullOrWhiteSpace(CourseUrl))
                return prefix;

            var compactUrl = CourseUrl.Length > 52 ? CourseUrl[..52] + "…" : CourseUrl;
            return $"{prefix} {compactUrl}";
        }
    }
}

/// <summary>跟踪运行中的 Playwright 浏览器页面，供遮罩扫描与浏览器内点击拾取使用。</summary>
public sealed class ActiveBrowserRegistry
{
    public static ActiveBrowserRegistry Default { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, ActiveBrowserPageEntry> _entries = new(StringComparer.Ordinal);

    public event Action? ActivePagesChanged;

    public void Register(
        string sessionId,
        string platform,
        string courseUrl,
        string taskLabel,
        IPage page,
        GlobalSettings settings)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || page.IsClosed)
            return;

        lock (_lock)
        {
            _entries[sessionId] = new ActiveBrowserPageEntry(
                sessionId,
                platform,
                courseUrl,
                taskLabel ?? string.Empty,
                page,
                settings);
        }

        ActivePagesChanged?.Invoke();
    }

    public void Unregister(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;

        bool removed;
        lock (_lock)
        {
            removed = _entries.Remove(sessionId);
        }

        if (removed)
            ActivePagesChanged?.Invoke();
    }

    public IReadOnlyList<ActiveBrowserPageEntry> GetActivePages()
    {
        var pruned = false;
        ActiveBrowserPageEntry[] result;
        lock (_lock)
        {
            foreach (var closedKey in _entries
                         .Where(kv => kv.Value.Page.IsClosed)
                         .Select(kv => kv.Key)
                         .ToArray())
            {
                _entries.Remove(closedKey);
                pruned = true;
            }

            result = _entries.Values.ToArray();
        }

        if (pruned)
            ActivePagesChanged?.Invoke();

        return result;
    }
}
