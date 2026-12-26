using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using SmartPCManager.Services;

namespace SmartPCManager.Converters;

/// <summary>
/// 云端连接状态 → 状态圆点颜色（已连接=绿、连接中/重连中=橙、失败=红、未连接=灰）。
/// 按枚举判断，不去比界面上的中文文字。
/// </summary>
public sealed class CloudStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string? language)
    {
        var color = value switch
        {
            CloudConnectionState.Connected => Microsoft.UI.Colors.LimeGreen,
            CloudConnectionState.Connecting => Microsoft.UI.Colors.Orange,
            CloudConnectionState.Reconnecting => Microsoft.UI.Colors.Orange,
            CloudConnectionState.Faulted => Microsoft.UI.Colors.OrangeRed,
            _ => Microsoft.UI.Colors.Gray
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, string? language)
        => throw new NotSupportedException();
}
