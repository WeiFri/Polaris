using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace SmartPCManager.Wpf.Converters;

/// <summary>诊断结论严重程度 → 指示色（严重=橙红、警告=橙色、提示=灰蓝）。</summary>
public sealed class SeverityToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = value?.ToString() switch
        {
            "critical" => Colors.OrangeRed,
            "warning" => Colors.Orange,
            _ => Colors.SteelBlue
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
