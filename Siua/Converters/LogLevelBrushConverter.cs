using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Siua.Common;

namespace Siua.Converters;

/// <summary>在深色日志终端中按日志等级返回语义高亮画刷。</summary>
public sealed class LogLevelBrushConverter : IValueConverter
{
    public static readonly LogLevelBrushConverter Instance = new();

    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush BrowserBrush = new SolidColorBrush(Color.Parse("#A78BFA"));
    private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#60A5FA"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is LogLevel level
            ? level switch
            {
                LogLevel.Error => ErrorBrush,
                LogLevel.Browser => BrowserBrush,
                _ => InfoBrush
            }
            : InfoBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
