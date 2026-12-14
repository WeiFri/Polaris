using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace SmartPCManager.Wpf.Converters;

/// <summary>日志级别 → 前景色（错误=橙红、警告=橙色、信息=灰色）。</summary>
public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = value?.ToString() switch
        {
            "Error" => Colors.OrangeRed,
            "Warn" => Colors.Orange,
            _ => Colors.Gray
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
