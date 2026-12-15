using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.Wpf;

/// <summary>
/// 应用入口。负责：初始化宿主服务（配置、日志、监控、模块管理器）→ 创建主窗口与托盘图标。
/// 业务能力全部由共享库与模块提供，App 本身不含任何功能逻辑。
/// </summary>
public partial class App : Application
{
    private static MainWindow? _window;
    private static TrayIcon? _tray;

    public App()
    {
        InitializeComponent();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 关闭主窗口不等于退出：窗口隐藏后程序继续在后台运行（定时任务照常执行），只能从托盘菜单退出
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 只允许一个实例：避免争抢 config.json、重复下发限速策略、云端出现两份设备会话。
        // 互斥量与 WinUI 3 版相同，所以两个版本同一时间只能运行一个。
        // 已有实例在运行时（可能关着窗口在后台跑），EnsureSingleInstance 内部会通知它把主窗口显示出来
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

        _window = new MainWindow();
        MainWindow = _window;

        // 重复启动时把后台运行的窗口显示出来
        AppServices.ShowWindowRequested += OnShowWindowRequested;

        // 窗口真正关闭（只有托盘菜单"退出"或程序主动退出）时才停模块、移除限速策略
        _window.Closed += (_, _) =>
        {
            AppServices.ShowWindowRequested -= OnShowWindowRequested;
            AppServices.Shutdown();
            _tray?.Dispose();
            _tray = null;
            Shutdown();
        };

        // 注销 / 关机时放行窗口关闭，避免"关窗口只隐藏"把系统注销卡住
        SessionEnding += (_, _) => _window?.AllowClose();

        TryCreateTray();

        // 有托盘才能"关窗口不退程序"；托盘创建失败时关闭窗口即退出，否则窗口再也找不回来
        _window.CloseToTray = _tray != null;

        _window.Show();
    }

    /// <summary>真正退出程序（托盘菜单、插件重启流程）。关闭主窗口只隐藏窗口，不会走到这里。</summary>
    public static void ExitApp()
    {
        if (_window != null)
        {
            _window.RequestExit();
            return;
        }

        AppServices.Shutdown();
        Current.Shutdown();
    }

    private static void OnShowWindowRequested() => AppServices.RunOnUi(() => _window?.ShowMainWindow());

    /// <summary>创建系统托盘图标：左键显示主窗口，右键菜单「显示主窗口 / 退出 Polaris」。</summary>
    private static void TryCreateTray()
    {
        try
        {
            var iconPath = Path.Combine(AppPaths.BaseDirectory, "Assets", "Polaris.ico");
            _tray = new TrayIcon("Polaris", File.Exists(iconPath) ? iconPath : null);

            _tray.ShowRequested += () => _window?.ShowMainWindow();

            // 推迟到下一轮消息循环：先让托盘菜单的窗口过程返回，再关闭窗口
            _tray.ExitRequested += () => _window?.Dispatcher.BeginInvoke(ExitApp);
        }
        catch (Exception ex)
        {
            AppServices.Log.Warn("App", $"创建托盘图标失败：{ex.Message}（关闭主窗口后程序会直接退出）");
            _tray = null;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppServices.Log.Error("App", "未处理的 UI 异常", e.Exception);
        e.Handled = true; // 避免直接崩溃，错误已写入日志
    }
}
