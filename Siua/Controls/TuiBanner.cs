using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Material.Icons;

namespace Siua.Controls;

/// <summary>Travelto 风格内联状态提示横幅。</summary>
[PseudoClasses(":success", ":warning", ":error")]
public class TuiBanner : TemplatedControl
{
    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<TuiBanner, string?>(nameof(Message));

    public static readonly StyledProperty<NotificationType> SeverityProperty =
        AvaloniaProperty.Register<TuiBanner, NotificationType>(nameof(Severity), NotificationType.Information);

    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<TuiBanner, ICommand?>(nameof(DismissCommand));

    public static readonly DirectProperty<TuiBanner, MaterialIconKind> IconKindProperty =
        AvaloniaProperty.RegisterDirect<TuiBanner, MaterialIconKind>(
            nameof(IconKind),
            o => o.IconKind);

    private MaterialIconKind _iconKind = MaterialIconKind.InformationOutline;

    protected override Type StyleKeyOverride => typeof(TuiBanner);

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public NotificationType Severity
    {
        get => GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public ICommand? DismissCommand
    {
        get => GetValue(DismissCommandProperty);
        set => SetValue(DismissCommandProperty, value);
    }

    public MaterialIconKind IconKind
    {
        get => _iconKind;
        private set => SetAndRaise(IconKindProperty, ref _iconKind, value);
    }

    static TuiBanner()
    {
        SeverityProperty.Changed.AddClassHandler<TuiBanner>((banner, _) => banner.UpdateSeverityState());
    }

    public TuiBanner()
    {
        UpdateSeverityState();
    }

    private void UpdateSeverityState()
    {
        PseudoClasses.Set(":success", Severity == NotificationType.Success);
        PseudoClasses.Set(":warning", Severity == NotificationType.Warning);
        PseudoClasses.Set(":error", Severity == NotificationType.Error);
        IconKind = Severity switch
        {
            NotificationType.Success => MaterialIconKind.CheckCircleOutline,
            NotificationType.Warning => MaterialIconKind.AlertOutline,
            NotificationType.Error => MaterialIconKind.AlertCircleOutline,
            _ => MaterialIconKind.InformationOutline
        };
    }
}
