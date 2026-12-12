using System;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPCManager.Core;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>「关于」页：品牌、开发者、运行环境与已加载模块清单。</summary>
public sealed partial class AboutPage : Page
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

    /// <summary>
    /// 图标用文件绝对路径而不是 ms-appx URI：非打包应用没有包资源索引，文件路径最直接。
    /// 失败时留空，不影响页面其余内容。
    /// </summary>
    private void ApplyIcon()
    {
        if (AppIcon.Source != null) return;

        try
        {
            var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "Polaris.png");
            if (!File.Exists(path)) return;

            AppIcon.Source = new BitmapImage(new Uri(path));
        }
        catch
        {
            // 忽略：图标缺失只影响观感
        }
    }
}
