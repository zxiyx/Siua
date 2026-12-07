using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Playwright;
using Siua.Core;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>供遮罩扫描与拾取下拉框绑定的运行中浏览器页面选项。</summary>
public sealed class ActiveBrowserPageOption(ActiveBrowserPageEntry entry)
{
    public ActiveBrowserPageEntry Entry { get; } = entry;
    public string SessionId => Entry.SessionId;
    public string Platform => Entry.Platform;
    public string DisplayTitle => Entry.DisplayTitle;
    public IPage Page => Entry.Page;
}

/// <summary>扫描到的遮罩动作控件下拉选项。</summary>
public sealed class ScannedOverlayActionOption(DetectedOverlayAction action)
{
    public DetectedOverlayAction Action { get; } = action;
    public string DisplayLabel => Action.DisplayLabel;
}

/// <summary>扫描到的可见遮罩条目（用于在遮罩拦截页展示、选按钮及测试添加）。</summary>
public partial class ScannedOverlayItem : ObservableObject
{
    public ScannedOverlayItem(DetectedOverlayCandidate candidate)
    {
        Candidate = candidate;
        _ruleName = candidate.Title;
        Actions = candidate.Actions.Select(a => new ScannedOverlayActionOption(a)).ToArray();
        _selectedAction = Actions.FirstOrDefault();
    }

    public DetectedOverlayCandidate Candidate { get; }
    public string Title => Candidate.Title;
    public string PreviewText => Candidate.PreviewText;
    public string ContainerSelector => Candidate.ContainerSelector;
    public bool IsHitAtCenter => Candidate.IsHitAtCenter;
    public bool IsQuizLike => Candidate.IsQuizLike;
    public string ZIndexLabel => $"z-index {Candidate.ZIndex:0}";
    public string FrameHint => Candidate.IsMainFrame ? "主页面" : "子框架";
    public IReadOnlyList<ScannedOverlayActionOption> Actions { get; }
    public bool HasActions => Actions.Count > 0;

    [ObservableProperty] private string _ruleName;
    [ObservableProperty] private ScannedOverlayActionOption? _selectedAction;
}
