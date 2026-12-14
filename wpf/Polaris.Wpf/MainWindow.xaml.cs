using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using SmartPCManager.Core;
using SmartPCManager.Services;
using SmartPCManager.Wpf.Platform;
using SmartPCManager.Wpf.Views;

namespace SmartPCManager.Wpf;

/// <summary>
/// 主窗口：左侧导航 + 右侧页面容器。
/// 业务能力全部来自共享库与模块，这里只负责注入平台适配（调度器 / 剪贴板 / 窗口句柄）和切换页面。
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        AppServices.UiDispatcher = new WpfDispatcher(Dispatcher);
        AppServices.Clipboard = new WpfClipboard();

        Closed += (_, _) => AppServices.Shutdown();

        TryApplyIcon();

        // 选中第一项触发 SelectionChanged → 打开仪表盘。
        // 不能在 XAML 里写 IsSelected="True"：那时页面容器还没创建，事件会先于它触发。
        NavList.SelectedIndex = 0;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 窗口句柄在窗口创建后才有；文件选择器（配置导入/导出）需要它做父窗口
        AppServices.MainWindowHandle = new WindowInteropHelper(this).Handle;
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // XAML 解析阶段（容器尚未创建）触发的选择变更直接忽略
        if (ContentHost == null) return;

        if (NavList.SelectedItem is ListBoxItem { Tag: string tag })
        {
            NavigateByTag(tag);
        }
    }

    private void NavigateByTag(string tag)
    {
        UserControl page = tag switch
        {
            "dashboard" => new DashboardPage(),
            "optimize" => new OptimizePage(),
            "ai" => new AiPage(),
            "limiter" => new LimiterPage(),
            "control" => new SystemControlPage(),
            "cloud" => new CloudPage(),
            "plugins" => new PluginsPage(),
            "settings" => new SettingsPage(),
            "about" => new AboutPage(),
            _ => new DashboardPage()
        };

        ContentHost.Content = page;
    }

    private void TryApplyIcon()
    {
        try
        {
            var iconPath = Path.Combine(AppPaths.BaseDirectory, "Assets", "Polaris.ico");
            if (File.Exists(iconPath))
            {
                Icon = new BitmapImage(new Uri(iconPath, UriKind.Absolute));
            }
        }
        catch (Exception ex)
        {
            AppServices.Log.Warn("MainWindow", $"设置窗口图标失败：{ex.Message}");
        }
    }
}
