using System;
using System.Globalization;
using System.Windows.Data;

namespace SmartPCManager.Wpf.Converters;

/// <summary>
/// DateTimeOffset ↔ DateTime?（WPF DatePicker.SelectedDate 的类型）。
/// 保留用户选中的"墙上时间"，不做时区换算——与 WinUI 3 版 DatePicker 的语义一致。
/// </summary>
public sealed class DateTimeOffsetToDateTimeConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is DateTimeOffset offset ? offset.DateTime : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is DateTime date ? new DateTimeOffset(date) : Binding.DoNothing;
}
