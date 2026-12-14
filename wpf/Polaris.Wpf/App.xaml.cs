using System;
using System.Windows;
using System.Windows.Threading;
using SmartPCManager.Services;

namespace SmartPCManager.Wpf;

/// <summary>
/// 应用入口。负责：初始化宿主服务（配置、日志、监控、模块管理器）→ 创建主窗口。
/// 业务能力全部由共享库与模块提供，App 本身不含任何功能逻辑。
/// </summary>
public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 只允许一个实例：避免争抢 config.json、重复下发限速策略、云端出现两份设备会话。
        // 互斥量与 WinUI 3 版相同，所以两个版本同一时间只能运行一个。
        if (!AppServices.EnsureSingleInstance())
        {
            AppServices.Log.Warn("App", "已有实例在运行，本次启动退出");
            Shutdown();
            return;
        }

        try
        {
            await AppServices.InitializeAsync();
        }
        catch (Exception ex)
        {
            // 初始化失败也要把窗口打开，由界面展示错误信息（见仪表盘）
            AppServices.StartupError = ex;
            AppServices.Log.Error("App", "启动初始化失败", ex);
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppServices.Log.Error("App", "未处理的 UI 异常", e.Exception);
        e.Handled = true; // 避免直接崩溃，错误已写入日志
    }
}
