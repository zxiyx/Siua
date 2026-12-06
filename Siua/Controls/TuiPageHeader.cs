using System;
using Avalonia;
using Avalonia.Controls;

namespace Siua.Controls;

/// <summary>统一页面头部：主标题、状态徽标、副标题与右侧操作区。</summary>
public class TuiPageHeader : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<TuiPageHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<TuiPageHeader, string?>(nameof(Subtitle));

    public static readonly StyledProperty<string?> BadgeTextProperty =
        AvaloniaProperty.Register<TuiPageHeader, string?>(nameof(BadgeText));

    public static readonly DirectProperty<TuiPageHeader, bool> HasSubtitleProperty =
        AvaloniaProperty.RegisterDirect<TuiPageHeader, bool>(
            nameof(HasSubtitle),
            o => o.HasSubtitle);

    public static readonly DirectProperty<TuiPageHeader, bool> HasBadgeProperty =
        AvaloniaProperty.RegisterDirect<TuiPageHeader, bool>(
            nameof(HasBadge),
            o => o.HasBadge);

    private bool _hasSubtitle;
    private bool _hasBadge;

    protected override Type StyleKeyOverride => typeof(TuiPageHeader);

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string? BadgeText
    {
        get => GetValue(BadgeTextProperty);
        set => SetValue(BadgeTextProperty, value);
    }

    public bool HasSubtitle
    {
        get => _hasSubtitle;
        private set => SetAndRaise(HasSubtitleProperty, ref _hasSubtitle, value);
    }

    public bool HasBadge
    {
        get => _hasBadge;
        private set => SetAndRaise(HasBadgeProperty, ref _hasBadge, value);
    }

    static TuiPageHeader()
    {
        SubtitleProperty.Changed.AddClassHandler<TuiPageHeader>((header, _) =>
            header.HasSubtitle = !string.IsNullOrWhiteSpace(header.Subtitle));
        BadgeTextProperty.Changed.AddClassHandler<TuiPageHeader>((header, _) =>
            header.HasBadge = !string.IsNullOrWhiteSpace(header.BadgeText));
    }
}
