using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

namespace Siua.Common;

/// <summary>遮罩规则类型。</summary>
public enum OverlayRuleKind
{
    /// <summary>普通关闭或确认遮罩。</summary>
    Close = 0,

    /// <summary>需要先作答选项再提交/关闭的答题遮罩。</summary>
    Quiz = 1
}

/// <summary>遮罩规则来源。</summary>
public enum OverlayRuleSource
{
    BuiltIn = 0,
    Manual = 1,
    AutoError = 2,
    ManualRecorded = 3,
    BrowserPicked = 4
}

/// <summary>遮罩规则适用的平台常量。</summary>
public static class OverlayPlatforms
{
    public const string All = "全部";
}

/// <summary>描述一条可持久化的遮罩拦截与处理规则。</summary>
public sealed class OverlayRule : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _platform = OverlayPlatforms.All;
    private OverlayRuleKind _kind = OverlayRuleKind.Close;
    private string _containerSelector = string.Empty;
    private string _closeSelector = string.Empty;
    private string _closeButtonText = string.Empty;
    private string _questionSelector = string.Empty;
    private string _optionSelector = string.Empty;
    private string _submitSelector = string.Empty;
    private string _matchKeywords = string.Empty;
    private bool _isEnabled = true;
    private OverlayRuleSource _source = OverlayRuleSource.Manual;
    private string _createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
    private string _sampleSnippet = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value ?? string.Empty);
    }

    public string Platform
    {
        get => _platform;
        set => SetField(ref _platform, string.IsNullOrWhiteSpace(value) ? OverlayPlatforms.All : value);
    }

    public OverlayRuleKind Kind
    {
        get => _kind;
        set
        {
            if (SetField(ref _kind, value))
            {
                OnPropertyChanged(nameof(KindLabel));
                OnPropertyChanged(nameof(IsQuizKind));
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string ContainerSelector
    {
        get => _containerSelector;
        set
        {
            if (SetField(ref _containerSelector, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string CloseSelector
    {
        get => _closeSelector;
        set
        {
            if (SetField(ref _closeSelector, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string CloseButtonText
    {
        get => _closeButtonText;
        set
        {
            if (SetField(ref _closeButtonText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string QuestionSelector
    {
        get => _questionSelector;
        set
        {
            if (SetField(ref _questionSelector, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string OptionSelector
    {
        get => _optionSelector;
        set
        {
            if (SetField(ref _optionSelector, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string SubmitSelector
    {
        get => _submitSelector;
        set
        {
            if (SetField(ref _submitSelector, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(SelectorSummary));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string MatchKeywords
    {
        get => _matchKeywords;
        set
        {
            if (SetField(ref _matchKeywords, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetField(ref _isEnabled, value);
    }

    public OverlayRuleSource Source
    {
        get => _source;
        set
        {
            if (SetField(ref _source, value))
            {
                OnPropertyChanged(nameof(SourceLabel));
                OnPropertyChanged(nameof(IsAutoLearned));
                OnPropertyChanged(nameof(CanDelete));
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string CreatedAt
    {
        get => _createdAt;
        set
        {
            if (SetField(ref _createdAt, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    public string SampleSnippet
    {
        get => _sampleSnippet;
        set
        {
            if (SetField(ref _sampleSnippet, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DetailTooltip));
            }
        }
    }

    // 以下展示属性供 UI 绑定使用，通过 ShouldSerialize* 避免写入 JSON 配置。
    public string KindLabel => Kind == OverlayRuleKind.Quiz ? "答题遮罩" : "普通关闭";
    public bool IsQuizKind => Kind == OverlayRuleKind.Quiz;
    public string SourceLabel => Source switch
    {
        OverlayRuleSource.BuiltIn => "内置",
        OverlayRuleSource.AutoError => "自动识别",
        OverlayRuleSource.ManualRecorded => "手动记住",
        OverlayRuleSource.BrowserPicked => "页面拾取",
        _ => "手动添加"
    };
    public bool IsAutoLearned => Source is OverlayRuleSource.AutoError or OverlayRuleSource.ManualRecorded or OverlayRuleSource.BrowserPicked;
    public bool CanDelete => Source != OverlayRuleSource.BuiltIn;

    public string SelectorSummary
    {
        get
        {
            if (Kind == OverlayRuleKind.Quiz)
            {
                var sb = new StringBuilder();
                sb.Append($"容器: {ContainerSelector}");
                if (!string.IsNullOrWhiteSpace(OptionSelector))
                    sb.Append($"  →  选项: {OptionSelector}");
                if (!string.IsNullOrWhiteSpace(SubmitSelector))
                    sb.Append($"  →  提交: {SubmitSelector}");
                if (!string.IsNullOrWhiteSpace(CloseSelector))
                    sb.Append($"  →  关闭: {CloseSelector}");
                return sb.ToString();
            }

            var closeDisplay = string.IsNullOrWhiteSpace(CloseButtonText)
                ? CloseSelector
                : $"{CloseSelector} ({CloseButtonText})";
            return $"容器: {ContainerSelector}  →  关闭: {closeDisplay}";
        }
    }

    public string DetailTooltip
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"规则名称：{Name}");
            sb.AppendLine($"适用平台：{Platform} | 类型：{KindLabel} | 来源：{SourceLabel}");
            sb.AppendLine($"容器选择器：{ContainerSelector}");
            if (!string.IsNullOrWhiteSpace(QuestionSelector))
                sb.AppendLine($"题目选择器：{QuestionSelector}");
            if (!string.IsNullOrWhiteSpace(OptionSelector))
                sb.AppendLine($"选项选择器：{OptionSelector}");
            if (!string.IsNullOrWhiteSpace(SubmitSelector))
                sb.AppendLine($"提交选择器：{SubmitSelector}");
            if (!string.IsNullOrWhiteSpace(CloseSelector))
                sb.AppendLine($"关闭选择器：{CloseSelector}");
            if (!string.IsNullOrWhiteSpace(CloseButtonText))
                sb.AppendLine($"按钮文本：{CloseButtonText}");
            if (!string.IsNullOrWhiteSpace(MatchKeywords))
                sb.AppendLine($"关键词约束：{MatchKeywords}");
            if (!string.IsNullOrWhiteSpace(CreatedAt))
                sb.AppendLine($"添加时间：{CreatedAt}");
            if (!string.IsNullOrWhiteSpace(SampleSnippet))
                sb.Append($"片段预览：{SampleSnippet}");
            return sb.ToString().TrimEnd();
        }
    }

    public bool ShouldSerializeKindLabel() => false;
    public bool ShouldSerializeIsQuizKind() => false;
    public bool ShouldSerializeSourceLabel() => false;
    public bool ShouldSerializeIsAutoLearned() => false;
    public bool ShouldSerializeCanDelete() => false;
    public bool ShouldSerializeSelectorSummary() => false;
    public bool ShouldSerializeDetailTooltip() => false;

    public OverlayRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Platform = Platform,
        Kind = Kind,
        ContainerSelector = ContainerSelector,
        CloseSelector = CloseSelector,
        CloseButtonText = CloseButtonText,
        QuestionSelector = QuestionSelector,
        OptionSelector = OptionSelector,
        SubmitSelector = SubmitSelector,
        MatchKeywords = MatchKeywords,
        IsEnabled = IsEnabled,
        Source = Source,
        CreatedAt = CreatedAt,
        SampleSnippet = SampleSnippet
    };

    public bool MatchesContainer(string? containerSelector, string? platform)
    {
        if (string.IsNullOrWhiteSpace(containerSelector))
            return false;

        if (!string.Equals(NormalizeSelector(ContainerSelector), NormalizeSelector(containerSelector), StringComparison.OrdinalIgnoreCase))
            return false;

        var targetPlatform = string.IsNullOrWhiteSpace(platform) ? OverlayPlatforms.All : platform;
        return string.Equals(Platform, targetPlatform, StringComparison.Ordinal) ||
               string.Equals(Platform, OverlayPlatforms.All, StringComparison.Ordinal) ||
               string.Equals(targetPlatform, OverlayPlatforms.All, StringComparison.Ordinal);
    }

    public bool MatchesSignature(OverlayRule? other)
    {
        if (other is null) return false;
        if (!MatchesContainer(other.ContainerSelector, other.Platform))
            return false;

        // 任一方为内置规则时，只要同容器且平台兼容即视为同一遮罩，避免自学习生成重复规则抢占内置处理。
        if (Source == OverlayRuleSource.BuiltIn || other.Source == OverlayRuleSource.BuiltIn)
            return true;

        if (Kind != other.Kind) return false;

        if (!string.Equals(NormalizeSelector(MatchKeywords), NormalizeSelector(other.MatchKeywords), StringComparison.OrdinalIgnoreCase))
            return false;

        return Kind == OverlayRuleKind.Quiz
            ? true
            : string.Equals(NormalizeSelector(CloseSelector), NormalizeSelector(other.CloseSelector), StringComparison.OrdinalIgnoreCase) &&
              string.Equals(CloseButtonText.Trim(), other.CloseButtonText.Trim(), StringComparison.Ordinal);
    }

    private static string NormalizeSelector(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>提供 Siua 内置的智慧树普通关闭与答题遮罩规则定义。</summary>
public static class OverlayRuleDefaults
{
    public const string ZhsWarnId = "builtin-zhs-warn";
    public const string ZhsReadId = "builtin-zhs-read";
    public const string ZhsVideoQuizId = "builtin-zhs-video-quiz";
    public const string ZhsAiExerciseId = "builtin-zhs-ai-exercise";
    public const string XxtChapterNoticeId = "builtin-xxt-chapter-notice";

    public static IReadOnlyList<OverlayRule> CreateBuiltInRules() =>
    [
        new OverlayRule
        {
            Id = ZhsWarnId,
            Name = "智慧树课程提醒",
            Platform = LearningPlatformCatalog.ZhiHuiShu,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = ".dialog-warn",
            CloseSelector = ".talk-later-btn",
            Source = OverlayRuleSource.BuiltIn,
            IsEnabled = true,
            CreatedAt = "系统内置"
        },
        new OverlayRule
        {
            Id = ZhsReadId,
            Name = "智慧树学前必读",
            Platform = LearningPlatformCatalog.ZhiHuiShu,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = ".dialog-read",
            CloseSelector = ".iconguanbi",
            Source = OverlayRuleSource.BuiltIn,
            IsEnabled = true,
            CreatedAt = "系统内置"
        },
        new OverlayRule
        {
            Id = ZhsVideoQuizId,
            Name = "智慧树视频弹题",
            Platform = LearningPlatformCatalog.ZhiHuiShu,
            Kind = OverlayRuleKind.Quiz,
            ContainerSelector = "#playTopic-dialog",
            QuestionSelector = ".topic",
            OptionSelector = ".topic-list .topic-item",
            CloseSelector = ".dialog-footer .btn, button[aria-label='Close']",
            Source = OverlayRuleSource.BuiltIn,
            IsEnabled = true,
            CreatedAt = "系统内置"
        },
        new OverlayRule
        {
            Id = ZhsAiExerciseId,
            Name = "智慧树随堂练习",
            Platform = LearningPlatformCatalog.ZhiHuiShu,
            Kind = OverlayRuleKind.Quiz,
            ContainerSelector = ".ai-class-exercise-dialog",
            QuestionSelector = ".ques-list .item",
            OptionSelector = ".option",
            SubmitSelector = ".el-dialog__footer button.btn",
            CloseSelector = ".ai-class-exercise-dialog-header .header-icon",
            Source = OverlayRuleSource.BuiltIn,
            IsEnabled = true,
            CreatedAt = "系统内置"
        },
        new OverlayRule
        {
            Id = XxtChapterNoticeId,
            Name = "学习通章节提示弹窗",
            Platform = LearningPlatformCatalog.XueXiTong,
            Kind = OverlayRuleKind.Close,
            ContainerSelector = "div.popHead > #popHeadFocus",
            CloseSelector = "div.popBottom > a.jb_btn.nextChapter",
            Source = OverlayRuleSource.BuiltIn,
            IsEnabled = true,
            CreatedAt = "系统内置"
        }
    ];
}
