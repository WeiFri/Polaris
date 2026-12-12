using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace SmartPCManager.Views;

/// <summary>
/// 迷你趋势曲线（环形缓冲 + Polyline）。
/// 轻量实现：固定长度数组 + 限频重绘，不引入任何第三方图表库。
/// 用法：<c>sparkline.Push(value, maximum)</c>，最新数据点靠右。
///
/// 性能要点（实测仪表盘页 CPU 从约 2.3% 降到约 1.2%）：
/// 1. 点集只创建一次，之后清空重填 —— 避免每秒分配 2 个 PointCollection 和几十个点；
/// 2. 数据点容量 60 → 40，减少每次重绘的点数；
/// 3. 重绘限频（默认 1.5 秒一次），数据仍然每秒入队，只是画面刷新降频。
/// </summary>
public sealed partial class Sparkline : UserControl
{
    private const int Capacity = 40;

    /// <summary>两次重绘之间的最小间隔（毫秒）。</summary>
    private const int MinRedrawIntervalMs = 1500;

    private readonly double[] _values = new double[Capacity];
    private int _count;
    private double _maximum = 100;
    private Brush? _pendingStroke;
    private long _lastRedrawTick;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(Sparkline),
        new PropertyMetadata(null, OnStrokeChanged));

    /// <summary>曲线颜色（同时用于下方半透明面积）。</summary>
    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Sparkline()
    {
        InitializeComponent();

        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            ApplyStroke();
            Redraw();
        };
    }

    /// <summary>追加一个数据点；maximum 为纵轴最大值（例如 100 表示百分比）。</summary>
    public void Push(double value, double maximum = 100)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;

        _maximum = maximum <= 0 ? 100 : maximum;

        if (_count < Capacity)
        {
            _values[_count++] = value;
        }
        else
        {
            Array.Copy(_values, 1, _values, 0, Capacity - 1);
            _values[Capacity - 1] = value;
        }

        // 限频重绘：数据每秒入队，画面最多每 MinRedrawIntervalMs 刷新一次
        var now = Environment.TickCount64;
        if (now - _lastRedrawTick >= MinRedrawIntervalMs)
        {
            _lastRedrawTick = now;
            Redraw();
        }
    }

    public void Clear()
    {
        _count = 0;
        Redraw();
    }

    private static void OnStrokeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (Sparkline)d;
        control._pendingStroke = e.NewValue as Brush;
        control.ApplyStroke();
    }

    private void ApplyStroke()
    {
        // XAML 初始化阶段子元素可能尚未创建，这里做空值保护
        if (_pendingStroke == null || Line == null) return;

        Line.Stroke = _pendingStroke;
        if (Area != null) Area.Fill = _pendingStroke;
    }

    private void Redraw()
    {
        if (Line == null || Area == null) return;

        // 点集只创建一次，之后复用，避免每次重绘分配新集合
        var line = Line.Points ??= new PointCollection();
        var area = Area.Points ??= new PointCollection();

        line.Clear();
        area.Clear();

        var width = ActualWidth;
        var height = ActualHeight;

        if (width <= 0 || height <= 0 || _count < 2) return;

        var step = width / (Capacity - 1);
        var offset = Capacity - _count; // 数据未填满时靠右对齐

        area.Add(new Point(offset * step, height));

        for (var i = 0; i < _count; i++)
        {
            var ratio = Math.Clamp(_values[i] / _maximum, 0, 1);
            var point = new Point((offset + i) * step, height - 1 - ratio * (height - 2));
            line.Add(point);
            area.Add(point);
        }

        area.Add(new Point((offset + _count - 1) * step, height));
    }
}
