using System.Windows;
using System.Windows.Controls;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>插件管理页：加载开关、目录扫描结果、已加载模块。</summary>
public sealed partial class PluginsPage : UserControl
{
    private readonly PluginsViewModel _viewModel = new();

    public PluginsPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        _viewModel.RestartRequested += OnRestartRequested;
        Unloaded += (_, _) => _viewModel.RestartRequested -= OnRestartRequested;
    }

    /// <summary>
    /// 新进程已由视图模型拉起，这里退出当前进程。
    /// 新进程靠 .restarting 标记文件得知"旧实例正在退出"，会等待几秒再判定单实例冲突。
    /// </summary>
    private void OnRestartRequested() => Application.Current.Shutdown();
}
