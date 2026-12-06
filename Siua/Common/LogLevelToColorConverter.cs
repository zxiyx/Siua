using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Siua.Common;

/// <summary>将日志等级转换为界面显示颜色。</summary>
public class LogLevelToColorConverter : IValueConverter
{
    private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#B91C1C"));
    private static readonly IBrush BrowserBrush = new SolidColorBrush(Color.Parse("#6D28D9"));

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is LogLevel level)
        {
            return level switch
            {
                LogLevel.Info => InfoBrush,
                LogLevel.Error => ErrorBrush,
                LogLevel.Browser => BrowserBrush,
                _ => InfoBrush
            };
        }
        return InfoBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
