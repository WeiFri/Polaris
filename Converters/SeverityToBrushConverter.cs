using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace SmartPCManager.Converters;

/// <summary>诊断结论严重程度 → 指示色（严重=橙红、警告=橙色、提示=灰色）。</summary>
public sealed class SeverityToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string? language)
    {
        var color = value?.ToString() switch
        {
            "critical" => Microsoft.UI.Colors.OrangeRed,
            "warning" => Microsoft.UI.Colors.Orange,
            _ => Microsoft.UI.Colors.SteelBlue
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, string? language)
        => throw new NotSupportedException();
}
