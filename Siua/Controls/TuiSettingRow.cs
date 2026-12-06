using System;
using Avalonia;
using Avalonia.Controls;

namespace Siua.Controls;

/// <summary>左侧标题/说明、右侧控件的标准设置行。</summary>
public class TuiSettingRow : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<TuiSettingRow, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<TuiSettingRow, string?>(nameof(Description));

    public static readonly DirectProperty<TuiSettingRow, bool> HasDescriptionProperty =
        AvaloniaProperty.RegisterDirect<TuiSettingRow, bool>(
            nameof(HasDescription),
            o => o.HasDescription);

    private bool _hasDescription;

    protected override Type StyleKeyOverride => typeof(TuiSettingRow);

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public bool HasDescription
    {
        get => _hasDescription;
        private set => SetAndRaise(HasDescriptionProperty, ref _hasDescription, value);
    }

    static TuiSettingRow()
    {
        DescriptionProperty.Changed.AddClassHandler<TuiSettingRow>((row, _) =>
            row.HasDescription = !string.IsNullOrWhiteSpace(row.Description));
    }
}
