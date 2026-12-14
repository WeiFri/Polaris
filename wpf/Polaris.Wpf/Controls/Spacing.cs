using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace SmartPCManager.Wpf.Controls;

/// <summary>
/// 给 StackPanel 补上 WinUI 的 Spacing 语义（相邻子元素之间等距）。
/// 页面 XAML 从 WinUI 3 版移植过来时只需要把 Spacing="12" 换成 controls:Spacing.Value="12"，
/// 不必给每个子元素手写 Margin。
///
/// 触发时机：
/// - Initialized：XAML 解析到结束标签时（子元素已全部就位），一次性处理静态子元素；
/// - Loaded：兜底非 XAML 创建、或被重新加载的面板；
/// - LayoutUpdated：处理加载之后才出现或才变为可见的子元素。
///
/// 规则与 WinUI 一致：折叠（Collapsed）的元素不占间距；已经加过间距的子元素会被标记，不会重复累加。
/// </summary>
public static class Spacing
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached(
        "Value", typeof(double), typeof(Spacing), new PropertyMetadata(0.0, OnValueChanged));

    private static readonly DependencyProperty AppliedProperty = DependencyProperty.RegisterAttached(
        "Applied", typeof(bool), typeof(Spacing), new PropertyMetadata(false));

    public static double GetValue(DependencyObject element) => (double)element.GetValue(ValueProperty);

    public static void SetValue(DependencyObject element, double value) => element.SetValue(ValueProperty, value);

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not StackPanel panel) return;

        // 附加属性是在 XAML 解析到起始标签时设置的，那时子元素还没加进来，
        // 所以不能只靠 LayoutUpdated：内层面板如果布局不再变化，它的事件不会再触发。
        panel.Initialized += OnInitialized;
        panel.Loaded += OnLoaded;
        panel.LayoutUpdated += OnLayoutUpdated;

        Apply(panel);
    }

    private static void OnInitialized(object? sender, EventArgs e)
    {
        if (sender is StackPanel panel) Apply(panel);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel) Apply(panel);
    }

    private static void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (sender is StackPanel panel) Apply(panel);
    }

    private static void Apply(StackPanel panel)
    {
        var spacing = GetValue(panel);
        if (spacing <= 0) return;

        var horizontal = panel.Orientation == Orientation.Horizontal;
        var index = 0;

        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            // 折叠的元素不占间距；它之后变为可见时，LayoutUpdated 会再跑一遍这里
            if (child.Visibility == Visibility.Collapsed) continue;

            var isFirst = index == 0;
            index++;

            if (isFirst || child.ReadLocalValue(AppliedProperty) is true) continue;

            child.SetValue(AppliedProperty, true);

            var margin = child.Margin;
            child.Margin = horizontal
                ? new Thickness(margin.Left + spacing, margin.Top, margin.Right, margin.Bottom)
                : new Thickness(margin.Left, margin.Top + spacing, margin.Right, margin.Bottom);
        }
    }
}
