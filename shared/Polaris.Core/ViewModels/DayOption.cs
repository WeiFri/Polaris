using System;
using System.Collections.Generic;

namespace SmartPCManager.ViewModels;

/// <summary>
/// 每周模式的一个星期复选项。WinUI 3 版与 WPF 版共用。
/// </summary>
public sealed class DayOption : ObservableObject
{
    private bool _isSelected;

    public DayOption(int day, string label)
    {
        Day = day;
        Label = label;
    }

    /// <summary>取值与 DayOfWeek 一致：0=周日 … 6=周六。</summary>
    public int Day { get; }

    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>按周一到周日的顺序生成七个复选项，默认勾选今天。</summary>
    public static IReadOnlyList<DayOption> CreateDefault()
    {
        var today = (int)DateTime.Now.DayOfWeek;

        return new List<DayOption>
        {
            new(1, "周一") { IsSelected = today == 1 },
            new(2, "周二") { IsSelected = today == 2 },
            new(3, "周三") { IsSelected = today == 3 },
            new(4, "周四") { IsSelected = today == 4 },
            new(5, "周五") { IsSelected = today == 5 },
            new(6, "周六") { IsSelected = today == 6 },
            new(0, "周日") { IsSelected = today == 0 }
        };
    }
}
