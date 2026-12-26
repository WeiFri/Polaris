using System;
using System.Windows;
using System.Windows.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>仪表盘首页。</summary>
public sealed partial class DashboardPage : UserControl
{
    /// <summary>
    /// 启动异常提示只在第一次进入仪表盘时弹出一次。
    /// 导航会重建页面，不加标记的话用户关掉提示后每次切回来都会再弹一遍。
    /// </summary>
    private static bool _startupErrorShown;

    private readonly DashboardViewModel _viewModel = new();
    private readonly EventHandler<ResourceSnapshot> _snapshotHandler;

    public DashboardPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        // 把每次快照推入三张迷你趋势图
        _snapshotHandler = (_, snapshot) =>
        {
            CpuSparkline.Push(snapshot.CpuPercent, 100);
            MemorySparkline.Push(snapshot.Memory.UsedPercent, 100);
            DiskSparkline.Push(snapshot.SystemDisk?.UsedPercent ?? 0, 100);
        };

        _viewModel.SnapshotApplied += _snapshotHandler;

        Loaded += (_, _) =>
        {
            if (_startupErrorShown || AppServices.StartupError == null) return;

            _startupErrorShown = true;
            ErrorText.Text = AppServices.StartupError.Message;
            ErrorBar.Visibility = Visibility.Visible;
        };

        // 页面离开时释放订阅，避免重复订阅导致内存泄漏
        Unloaded += (_, _) =>
        {
            _viewModel.SnapshotApplied -= _snapshotHandler;
            _viewModel.Dispose();
        };
    }

    private void ErrorBarClose_Click(object sender, RoutedEventArgs e)
        => ErrorBar.Visibility = Visibility.Collapsed;
}
