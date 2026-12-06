using System;
using System.Globalization;
using Avalonia.Controls.Notifications;
using Avalonia.Data.Converters;
using Material.Icons;

namespace Siua.Common;

/// <summary>将通知等级转换为状态图标类型。</summary>
public sealed class NotificationSeverityToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is NotificationType severity
            ? severity switch
            {
                NotificationType.Success => MaterialIconKind.CheckCircleOutline,
                NotificationType.Warning => MaterialIconKind.AlertOutline,
                NotificationType.Error => MaterialIconKind.AlertCircleOutline,
                _ => MaterialIconKind.InformationOutline
            }
            : MaterialIconKind.InformationOutline;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
