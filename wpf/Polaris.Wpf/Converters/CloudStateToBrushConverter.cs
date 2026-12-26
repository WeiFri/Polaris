using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SmartPCManager.Services;

namespace SmartPCManager.Wpf.Converters;

/// <summary>
/// 云端连接状态 → 状态圆点颜色（已连接=绿、连接中/重连中=橙、失败=红、未连接=灰）。
/// 按枚举判断，不去比界面上的中文文字。
/// </summary>
public sealed class CloudStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = value switch
        {
            CloudConnectionState.Connected => Colors.LimeGreen,
            CloudConnectionState.Connecting => Colors.Orange,
            CloudConnectionState.Reconnecting => Colors.Orange,
            CloudConnectionState.Faulted => Colors.OrangeRed,
            _ => Colors.Gray
        };

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
