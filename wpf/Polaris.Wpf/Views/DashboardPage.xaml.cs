using System;
using System.Windows;
using System.Windows.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>仪表盘首页。</summary>
public sealed partial class DashboardPage : UserControl
{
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
            if (AppServices.StartupError != null)
            {
                ErrorText.Text = AppServices.StartupError.Message;
                ErrorBar.Visibility = Visibility.Visible;
            }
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
