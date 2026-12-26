using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SmartPCManager.Core;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>「关于」页：品牌、开发者、运行环境与已加载模块清单。</summary>
public sealed partial class AboutPage : UserControl
{
    private readonly AboutViewModel _viewModel = new();

    public AboutPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyIcon();

        // 插件可能在运行期间被启用/禁用，每次进入页面都重新读一次模块清单
        _viewModel.Reload();
    }

    /// <summary>图标按文件绝对路径加载；失败时留空，不影响页面其余内容。</summary>
    private void ApplyIcon()
    {
        if (AppIcon.Source != null) return;

        try
        {
            var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "Polaris.png");
            if (!File.Exists(path)) return;

            AppIcon.Source = new BitmapImage(new Uri(path, UriKind.Absolute));
        }
        catch
        {
            // 忽略：图标缺失只影响观感
        }
    }

    /// <summary>用系统默认浏览器打开按钮 Tag 里的网址。</summary>
    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string url } || string.IsNullOrWhiteSpace(url)) return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _viewModel.ReportStatus($"打开链接失败：{ex.Message}");
        }
    }
}
