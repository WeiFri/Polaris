using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.Services;

/// <summary>
/// 宿主服务定位器：集中创建并持有核心单例（配置、日志、事件总线、监控、模块管理器）。
/// 作用是避免引入 DI 容器，同时让 UI 与模块都能拿到同一套实例。
/// </summary>
public static class AppServices
{
    public static LogService Log { get; } = new();
    public static EventBus Events { get; } = new();

    public static ConfigManager Config { get; private set; } = null!;
    public static ResourceMonitorService Monitor { get; private set; } = null!;
    public static ModuleManager Modules { get; private set; } = null!;

    /// <summary>界面线程调度器，由界面工程在创建主窗口时赋值（WinUI / WPF 各自实现）。</summary>
    public static IUiDispatcher? UiDispatcher { get; set; }

    /// <summary>剪贴板，由界面工程注入实现。</summary>
    public static IUiClipboard? Clipboard { get; set; }

    /// <summary>主窗口句柄：文件选择器等 WinRT 组件必须绑定它，否则非打包应用会抛 COM 异常。</summary>
    public static IntPtr MainWindowHandle { get; set; }

    public static Exception? StartupError { get; set; }
    public static bool IsInitialized { get; private set; }

    /// <summary>插件目录（EXE 同级 plugins\）。</summary>
    public static string PluginDirectory => Path.Combine(AppPaths.BaseDirectory, "plugins");

    private static CancellationTokenSource? _shutdownCts;
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _showWindowEvent;
    private static int _shutdownStarted;

    /// <summary>已有实例收到"显示主窗口"请求时触发（在后台线程上，界面层负责切回界面线程）。</summary>
    public static event Action? ShowWindowRequested;

    /// <summary>通知已有实例显示主窗口用的命名事件（与单实例互斥量同在 Local\ 命名空间）。</summary>
    private const string ShowWindowEventName = @"Local\Polaris.ShowWindow";

    /// <summary>
    /// 重启标记文件：旧进程在拉起新进程前写入，新进程据此得知"旧实例正在退出"，
    /// 从而愿意多等几秒再判定单实例冲突。没有这个标记时，重复双击 EXE 仍然立刻退出。
    /// </summary>
    private static string RestartMarkerPath => Path.Combine(AppPaths.BaseDirectory, ".restarting");

    /// <summary>
    /// 确保只有一个实例在运行：两个实例会争抢 config.json、重复下发 QoS 限速策略，
    /// 也会让云端出现两份设备会话。检查失败时放行，不阻塞启动。
    ///
    /// 已有实例在运行时，重复双击 EXE 不会弹第二个窗口，而是通知已有实例把主窗口显示出来
    /// （窗口可能关着、程序仍在后台运行）。
    /// </summary>
    public static bool EnsureSingleInstance()
    {
        const string mutexName = @"Local\Polaris.SingleInstance";

        try
        {
            // 存在重启标记时最多等 8 秒：旧进程退出需要一点时间（停模块、释放限速策略）
            var deadline = DateTime.UtcNow.AddSeconds(File.Exists(RestartMarkerPath) ? 8 : 0);

            while (true)
            {
                // 不能用"是否新建成功"来判断：命名互斥量已存在但当前没人持有时
                // （上一个实例正在退出、线程已结束但进程还没完全结束），created 也是 false，
                // 会被误判成"已有实例"，结果是程序再也起不来。
                // 改为先建互斥量、再尝试立即获取：拿到就是唯一实例，拿不到才说明别人在跑。
                var mutex = new Mutex(false, mutexName);

                bool owned;
                try
                {
                    owned = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // 持有者线程异常退出：互斥量已归当前线程所有，按拿到处理
                    owned = true;
                }

                if (owned)
                {
                    _instanceMutex = mutex;
                    TryDeleteRestartMarker();
                    StartShowWindowListener();
                    return true;
                }

                mutex.Dispose();

                if (DateTime.UtcNow >= deadline)
                {
                    // 标记无论如何都要清掉，否则以后每次启动都会白等 8 秒
                    TryDeleteRestartMarker();
                    SignalRunningInstance();
                    return false;
                }

                Thread.Sleep(200);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"单实例检查失败（{ex.Message}），继续启动");
            return true;
        }
    }

    /// <summary>创建命名事件并启动后台线程：收到信号就通知界面层显示主窗口。</summary>
    private static void StartShowWindowListener()
    {
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);

            var waiter = new Thread(() =>
            {
                try
                {
                    while (_showWindowEvent != null && _showWindowEvent.WaitOne())
                    {
                        try
                        {
                            ShowWindowRequested?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            Log.Error("App", "显示主窗口失败", ex);
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    // 程序正在退出
                }
                catch (Exception ex)
                {
                    Log.Warn("App", $"等待显示窗口请求失败：{ex.Message}");
                }
            })
            {
                IsBackground = true,
                Name = "Polaris.ShowWindow"
            };

            waiter.Start();
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"无法创建窗口唤醒事件（{ex.Message}），重复启动时不会唤醒已有窗口");
        }
    }

    /// <summary>通知已在运行的实例显示主窗口（重复双击 EXE 时调用）。</summary>
    public static void SignalRunningInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var handle))
            {
                using (handle)
                {
                    handle.Set();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"无法通知已有实例显示窗口：{ex.Message}");
        }
    }

    /// <summary>
    /// 准备重启：写入标记并拉起新进程。调用方随后应退出当前进程
    /// （WinUI / WPF 界面工程的 App.ExitApp()）。
    /// </summary>
    public static bool PrepareRestart(out string error)
    {
        error = string.Empty;

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                error = "无法定位当前可执行文件路径";
                return false;
            }

            File.WriteAllText(RestartMarkerPath, DateTime.Now.ToString("O"));

            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true
            });

            Log.Info("App", "已拉起新进程，当前进程即将退出");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDeleteRestartMarker();
            Log.Error("App", "准备重启失败", ex);
            return false;
        }
    }

    private static void TryDeleteRestartMarker()
    {
        try
        {
            if (File.Exists(RestartMarkerPath)) File.Delete(RestartMarkerPath);
        }
        catch
        {
            // 标记删不掉不影响启动，最多让下一次启动多等几秒
        }
    }

    public static async Task InitializeAsync()
    {
        if (IsInitialized) return;

        // 1) 配置
        Config = new ConfigManager();
        Config.Load();
        Log.WriteToFile = Config.Current.General.WriteLogToFile;
        Log.PurgeOldFiles(Config.Current.General.LogRetentionDays);
        Config.ConfigChanged += OnConfigChanged;

        // Load() 发生在订阅之前，启动阶段的迁移提示要在这里补记一条日志
        if (Config.CloudApiKeyMigratedOnLoad)
        {
            Log.Info("App", "检测到旧版明文云端 API Key，已迁移为 DPAPI 加密并写回配置文件");
        }

        // 2) 监控
        Monitor = new ResourceMonitorService(Config, Log);

        // 3) 模块：发现 → 注册 → 初始化 → 启动
        Modules = new ModuleManager(Log);
        _shutdownCts = new CancellationTokenSource();

        var pluginDir = PluginDirectory;
        IReadOnlyList<DiscoveredModule> discovered;

        if (Config.Current.General.EnablePlugins)
        {
            Log.Warn("App", "已启用插件加载：plugins 目录下的 DLL 将以本程序权限执行，请确保来源可信");
            discovered = ModuleManager.DiscoverModules(pluginDir, Log);
        }
        else
        {
            // 默认不加载外部插件：便携目录常常可写，插件等同于任意代码执行
            discovered = ModuleManager.DiscoverBuiltinModules(Log);

            if (Directory.Exists(pluginDir))
            {
                Log.Warn("App", "检测到 plugins 目录，但插件加载默认关闭（General.EnablePlugins=false），已跳过");
            }
        }

        foreach (var module in discovered)
        {
            Modules.Register(module);
        }

        var context = Modules.CreateContext(Config, Events, Monitor, _shutdownCts.Token);
        await Modules.InitializeAllAsync(context, _shutdownCts.Token).ConfigureAwait(false);

        if (Config.Current.General.StartMonitorOnLaunch) Monitor.Start();

        await Modules.StartAllAsync(_shutdownCts.Token).ConfigureAwait(false);

        IsInitialized = true;
        Log.Info("App", $"启动完成：{Modules.Modules.Count} 个模块，配置路径 {Config.ConfigPath}");
    }

    public static void EnsureMonitorStarted() => Monitor?.Start();

    /// <summary>在 UI 线程执行操作（后台线程回调刷新界面时必须使用）。</summary>
    public static void RunOnUi(Action action)
    {
        var dispatcher = UiDispatcher;
        if (dispatcher == null || dispatcher.HasThreadAccess)
        {
            action();
            return;
        }

        dispatcher.TryEnqueue(() => action());
    }

    /// <summary>停止全部模块并释放资源；可重复调用（窗口关闭与退出命令可能都会触发）。</summary>
    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;

        try { _shutdownCts?.Cancel(); } catch { /* 忽略 */ }

        try
        {
            Modules?.StopAllAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error("App", "停止模块失败", ex);
        }

        try { Monitor?.Dispose(); } catch { /* 忽略 */ }

        try
        {
            _showWindowEvent?.Dispose();
        }
        catch
        {
            // 忽略
        }

        _showWindowEvent = null;

        Log.Info("App", "程序已退出");
    }

    private static void OnConfigChanged(object? sender, ConfigChangedEventArgs e)
    {
        Log.WriteToFile = e.Config.General.WriteLogToFile;
        Log.Info("App", $"配置变更：{e.Reason}");

        // 通知所有模块重载配置（失败由模块管理器内部记录）
        _ = Modules?.ReloadAllConfigsAsync(e.Config, CancellationToken.None);
    }
}
