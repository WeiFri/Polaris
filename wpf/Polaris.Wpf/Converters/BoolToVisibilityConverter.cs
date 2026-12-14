using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SmartPCManager.Wpf.Converters;

/// <summary>
/// bool → Visibility 转换器（用于空态/提示条的显示隐藏）。
/// 设置 <see cref="Invert"/> 为 true 时取反。
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is Visibility v && v == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}
