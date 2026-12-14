using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using SmartPCManager.Platform;
using SmartPCManager.Services;
using WinRT.Interop;

namespace SmartPCManager;

/// <summary>
/// 应用入口。负责：初始化宿主服务（配置、日志、监控、模块管理器）→ 创建主窗口。
/// 业务能力全部由模块提供，App 本身不含任何功能逻辑。
/// </summary>
public partial class App : Application
{
    public static Window? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 只允许一个实例：避免争抢 config.json、重复下发限速策略、云端出现两份设备会话
        if (!AppServices.EnsureSingleInstance())
        {
            AppServices.Log.Warn("App", "已有实例在运行，本次启动退出");
            Exit();
            return;
        }

        try
        {
            await AppServices.InitializeAsync();
        }
        catch (Exception ex)
        {
            // 初始化失败也要把窗口打开，由界面展示错误信息（见 MainWindow / 仪表盘）
            AppServices.StartupError = ex;
            AppServices.Log.Error("App", "启动初始化失败", ex);
        }

        MainWindow = new MainWindow();

        // 共享库需要的平台能力：剪贴板与主窗口句柄（文件选择器要绑定它）
        AppServices.Clipboard = new WinRtClipboard();
        AppServices.MainWindowHandle = WindowNative.GetWindowHandle(MainWindow);

        MainWindow.Closed += (_, _) => AppServices.Shutdown();
        MainWindow.Activate();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppServices.Log.Error("App", "未处理的 UI 异常", e.Exception);
        e.Handled = true; // 避免直接崩溃，错误已写入日志
    }
}
