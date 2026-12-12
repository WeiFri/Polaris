using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace SmartPCManager.Converters;

/// <summary>日志级别 → 前景色（错误=橙红、警告=橙色、信息=灰色）。</summary>
public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string? language)
    {
        var color = value?.ToString() switch
        {
            "Error" => Microsoft.UI.Colors.OrangeRed,
            "Warn" => Microsoft.UI.Colors.Orange,
            _ => Microsoft.UI.Colors.Gray
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, string? language)
        => throw new NotSupportedException();
}
