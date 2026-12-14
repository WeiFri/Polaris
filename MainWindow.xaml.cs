using System;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Platform;
using SmartPCManager.Services;
using SmartPCManager.Views;
using WinRT.Interop;

namespace SmartPCManager;

/// <summary>主窗口：侧边导航 + 内容区域，主题跟随系统或配置。</summary>
public sealed partial class MainWindow : Window
{
    private bool _taskbarIconApplied;
    private DispatcherQueueTimer? _iconTimer;

    public MainWindow()
    {
        InitializeComponent();

        AppServices.UiDispatcher = new WinUiDispatcher(DispatcherQueue);

        // Windows 11 Mica 材质（Windows 10 会自动回退）
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // 旧系统不支持时忽略
        }

        ApplyWindowIcon();
        Activated += OnWindowFirstActivated;

        ApplyTheme();

        if (AppServices.Config != null)
        {
            AppServices.Config.ConfigChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplyTheme);
        }
    }

    /// <summary>
    /// 设置窗口图标（标题栏左上角 + Alt+Tab）。
    /// 非打包应用没有包清单，图标只能由程序在运行时显式设置：
    /// csproj 里的 ApplicationIcon 只影响 EXE 在资源管理器里的样子。
    /// </summary>
    private void ApplyWindowIcon()
    {
        try
        {
            var iconPath = GetIconPath();
            if (iconPath == null)
            {
                // 图标文件缺失不算错误：窗口照常启动，只是用默认图标
                AppServices.Log.Warn("MainWindow", "未找到 Assets\\Polaris.ico，使用系统默认窗口图标");
                return;
            }

            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            appWindow?.SetIcon(iconPath);
        }
        catch (Exception ex)
        {
            // 图标设置失败不应影响启动流程
            AppServices.Log.Warn("MainWindow", $"设置窗口图标失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 窗口首次激活后再显式发一次 WM_SETICON，把图标同步给任务栏按钮。
    /// 实测：只调 AppWindow.SetIcon 时标题栏有图标、任务栏仍是系统默认图标。
    /// 任务栏按钮由资源管理器在窗口显示之后异步创建，立刻发消息可能赶在按钮创建之前，
    /// 所以这里发一次、延迟再补发一次。
    /// </summary>
    private void OnWindowFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_taskbarIconApplied) return;

        _taskbarIconApplied = true;
        Activated -= OnWindowFirstActivated;

        ApplyTaskbarIcon();

        _iconTimer = DispatcherQueue.CreateTimer();
        _iconTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _iconTimer.IsRepeating = false;
        _iconTimer.Tick += (_, _) =>
        {
            _iconTimer?.Stop();
            ApplyTaskbarIcon();
        };
        _iconTimer.Start();
    }

    /// <summary>用 LoadImage 读图标文件并通过 WM_SETICON 交给窗口（标题栏 / 任务栏 / Alt+Tab 共用）。</summary>
    private void ApplyTaskbarIcon()
    {
        try
        {
            var iconPath = GetIconPath();
            if (iconPath == null) return;

            var hwnd = WindowNative.GetWindowHandle(this);

            // 大图标用系统默认尺寸（随 DPI 变化），小图标固定 16×16
            var big = NativeMethods.LoadImage(IntPtr.Zero, iconPath, NativeMethods.IMAGE_ICON, 0, 0,
                NativeMethods.LR_LOADFROMFILE | NativeMethods.LR_DEFAULTSIZE);
            var small = NativeMethods.LoadImage(IntPtr.Zero, iconPath, NativeMethods.IMAGE_ICON, 16, 16,
                NativeMethods.LR_LOADFROMFILE);

            // 图标句柄交给窗口后不能再销毁（窗口会一直引用），因此这里不调用 DestroyIcon
            if (big != IntPtr.Zero)
            {
                NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, (IntPtr)NativeMethods.ICON_BIG, big);
            }

            if (small != IntPtr.Zero)
            {
                NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, (IntPtr)NativeMethods.ICON_SMALL, small);
            }
        }
        catch (Exception ex)
        {
            AppServices.Log.Warn("MainWindow", $"设置任务栏图标失败：{ex.Message}");
        }
    }

    /// <summary>图标文件路径；不存在时返回 null。</summary>
    private static string? GetIconPath()
    {
        var path = Path.Combine(AppPaths.BaseDirectory, "Assets", "Polaris.ico");
        return File.Exists(path) ? path : null;
    }

    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        if (NavView.MenuItems.Count > 0 && NavView.SelectedItem == null)
        {
            NavView.SelectedItem = NavView.MenuItems[0];
        }

        NavigateByTag("dashboard");
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateByTag(tag);
        }
    }

    private void NavigateByTag(string tag)
    {
        var pageType = tag switch
        {
            "dashboard" => typeof(DashboardPage),
            "optimize" => typeof(OptimizePage),
            "ai" => typeof(AiPage),
            "limiter" => typeof(LimiterPage),
            "control" => typeof(SystemControlPage),
            "cloud" => typeof(CloudPage),
            "plugins" => typeof(PluginsPage),
            "settings" => typeof(SettingsPage),
            "about" => typeof(AboutPage),
            _ => null
        };

        if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
        {
            // 页面切换带进入动画，交互更连贯
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
        }
    }

    /// <summary>应用主题：system 时跟随系统亮/暗模式。</summary>
    private void ApplyTheme()
    {
        if (Content is not FrameworkElement root) return;

        var theme = AppServices.Config?.Current.General.Theme ?? "system";
        root.RequestedTheme = theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }
}
