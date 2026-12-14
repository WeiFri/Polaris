using System;
using System.Globalization;
using System.Windows.Data;

namespace SmartPCManager.Wpf.Converters;

/// <summary>
/// TimeSpan ↔ "HH:mm" 文本（WPF 没有 TimePicker，用文本框输入时间）。
/// 输入不合法时返回 Binding.DoNothing：源属性保持原值，失焦后文本框会回填成有效时间。
/// </summary>
public sealed class TimeSpanTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is TimeSpan time ? time.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = value as string;

        if (TimeSpan.TryParseExact(text?.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var time)
            && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
        {
            return time;
        }

        return Binding.DoNothing;
    }
}
