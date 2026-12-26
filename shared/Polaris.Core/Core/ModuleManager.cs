using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Services;

namespace SmartPCManager.Core;

/// <summary>模块发现结果：模块实例 + 来源（内置 / 插件文件名）。</summary>
public sealed record DiscoveredModule(IModule Module, bool IsPlugin, string? SourceFile);

/// <summary>
/// plugins 目录里一个 DLL 的静态扫描结果。
/// 扫描只读取元数据（类型列表），不实例化任何类型，因此不会执行插件代码。
/// </summary>
public sealed class PluginFileInfo
{
    public string FileName { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public DateTime LastWriteTime { get; init; }

    /// <summary>该 DLL 中实现了 IModule 的类型全名。</summary>
    public IReadOnlyList<string> ModuleTypeNames { get; set; } = Array.Empty<string>();

    /// <summary>扫描失败原因（成功时为 null）。</summary>
    public string? Error { get; set; }

    /// <summary>是否属于宿主程序集（宿主 DLL 不应作为插件加载）。</summary>
    public bool IsHostAssembly { get; init; }
}

/// <summary>
/// 模块管理器：负责模块的发现（内置 + 插件目录）、注册、生命周期调度与命令分发。
/// 主程序只与它交互，不直接引用任何具体模块。
/// </summary>
public sealed class ModuleManager : IAsyncDisposable
{
    private readonly List<IModule> _modules = new();
    private readonly Dictionary<string, IModule> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pluginSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogSink _log;
    private bool _disposed;

    public IReadOnlyList<IModule> Modules => _modules;

    /// <summary>已加载的插件模块（按注册顺序）。</summary>
    public IReadOnlyList<IModule> PluginModules
        => _modules.Where(m => _pluginSources.ContainsKey(m.Id)).ToList();

    public event EventHandler<ModuleStateChangedEvent>? StateChanged;

    public ModuleManager(ILogSink log) => _log = log;

    /// <summary>
    /// 扫描模块：① 主程序程序集中实现 IModule 的类型；② plugins 目录下的外部 DLL。
    /// 约定：模块必须有无参构造函数。
    /// </summary>
    public static IReadOnlyList<DiscoveredModule> DiscoverModules(string pluginDirectory, ILogSink log)
    {
        var result = new List<DiscoveredModule>(DiscoverBuiltinModules(log));
        result.AddRange(DiscoverPluginModules(pluginDirectory, log));
        return result;
    }

    /// <summary>只发现主程序内置模块（安全：不会执行任何外部代码）。</summary>
    public static IReadOnlyList<DiscoveredModule> DiscoverBuiltinModules(ILogSink log)
    {
        var result = new List<DiscoveredModule>();

        // 内置模块都在共享库里；入口程序集（界面工程）里如果也定义了模块，一并发现
        var assemblies = new List<Assembly> { typeof(ModuleManager).Assembly };
        var entryAsm = Assembly.GetEntryAssembly();
        if (entryAsm != null && entryAsm != assemblies[0]) assemblies.Add(entryAsm);

        foreach (var asm in assemblies)
        foreach (var type in SafeGetTypes(asm).Where(IsModuleType))
        {
            try
            {
                if (Activator.CreateInstance(type) is IModule module)
                {
                    result.Add(new DiscoveredModule(module, IsPlugin: false, SourceFile: null));
                    log.Info("ModuleManager", $"发现内置模块：{module.Id} ({type.FullName})");
                }
            }
            catch (Exception ex)
            {
                log.Error("ModuleManager", $"实例化模块 {type.FullName} 失败", ex);
            }
        }

        return result;
    }

    /// <summary>
    /// 加载 plugins 目录下的外部 DLL。
    /// 注意：加载并实例化插件等同于"以本程序权限执行任意代码"，
    /// 因此必须由调用方确认用户已显式开启（General.EnablePlugins）。
    /// </summary>
    public static IReadOnlyList<DiscoveredModule> DiscoverPluginModules(string pluginDirectory, ILogSink log)
    {
        var result = new List<DiscoveredModule>();

        if (Directory.Exists(pluginDirectory))
        {
            foreach (var dll in Directory.EnumerateFiles(pluginDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(dll);

                // 宿主程序集本身不作为插件加载，避免类型重复（插件应引用宿主而不复制宿主 DLL）
                if (IsHostAssemblyFile(fileName)) continue;

                try
                {
                    var alc = new PluginLoadContext(dll);
                    var asm = alc.LoadFromAssemblyPath(dll);
                    foreach (var type in SafeGetTypes(asm).Where(IsModuleType))
                    {
                        if (Activator.CreateInstance(type) is IModule module)
                        {
                            result.Add(new DiscoveredModule(module, IsPlugin: true, SourceFile: fileName));
                            log.Info("ModuleManager", $"发现插件模块：{module.Id} ({fileName})");
                        }
                    }
                }
                catch (Exception ex)
                {
                    log.Warn("ModuleManager", $"加载插件 {fileName} 失败：{ex.Message}");
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 只读扫描 plugins 目录，列出每个 DLL 里有哪些模块类型。
    /// 与 DiscoverPluginModules 的区别：**不实例化任何类型**，因此即使插件加载开关是关闭的，
    /// 插件管理页也能安全地展示目录内容，不会执行插件代码。
    /// 扫描用的程序集上下文是可回收的，扫完立即 Unload，不常驻内存。
    /// </summary>
    public static IReadOnlyList<PluginFileInfo> ScanPluginFiles(string pluginDirectory)
    {
        var result = new List<PluginFileInfo>();

        if (!Directory.Exists(pluginDirectory)) return result;

        foreach (var dll in Directory.EnumerateFiles(pluginDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(dll);
            var fileInfo = new FileInfo(dll);

            var item = new PluginFileInfo
            {
                FileName = fileName,
                FullPath = dll,
                SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
                LastWriteTime = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.MinValue,
                IsHostAssembly = IsHostAssemblyFile(fileName)
            };

            if (!item.IsHostAssembly)
            {
                try
                {
                    var alc = new PluginLoadContext(dll);
                    try
                    {
                        var asm = alc.LoadFromAssemblyPath(dll);
                        var names = new List<string>();

                        foreach (var type in SafeGetTypes(asm))
                        {
                            try
                            {
                                if (IsModuleType(type)) names.Add(type.FullName ?? type.Name);
                            }
                            catch
                            {
                                // 单个类型解析失败不影响其余类型的展示
                            }
                        }

                        item.ModuleTypeNames = names;
                    }
                    finally
                    {
                        alc.Unload();
                    }
                }
                catch (Exception ex)
                {
                    item.Error = ex.Message;
                }
            }

            result.Add(item);
        }

        return result;
    }

    public void Register(DiscoveredModule discovered)
    {
        var module = discovered.Module;

        if (_byId.ContainsKey(module.Id))
        {
            _log.Warn("ModuleManager", $"模块 Id 重复，已忽略：{module.Id}");
            return;
        }

        _modules.Add(module);
        _byId[module.Id] = module;
        if (discovered.IsPlugin && !string.IsNullOrEmpty(discovered.SourceFile))
        {
            _pluginSources[module.Id] = discovered.SourceFile;
        }

        _modules.Sort((a, b) =>
        {
            var c = ((int)a.Category).CompareTo((int)b.Category);
            return c != 0 ? c : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });
    }

    public IModule? GetModule(string id) => _byId.TryGetValue(id, out var m) ? m : null;

    /// <summary>模块是否来自插件目录。</summary>
    public bool IsPluginModule(string moduleId) => _pluginSources.ContainsKey(moduleId);

    /// <summary>插件模块所在的 DLL 文件名（内置模块返回 null）。</summary>
    public string? GetPluginSource(string moduleId)
        => _pluginSources.TryGetValue(moduleId, out var file) ? file : null;

    /// <summary>创建模块上下文并绑定跨模块调度委托。</summary>
    public ModuleContext CreateContext(
        Config.ConfigManager configManager,
        IEventBus events,
        ResourceMonitorService monitor,
        CancellationToken appShutdownToken)
    {
        var context = new ModuleContext
        {
            ConfigManager = configManager,
            Events = events,
            Log = _log,
            Monitor = monitor,
            AppShutdownToken = appShutdownToken,
            BaseDirectory = AppPaths.BaseDirectory
        };

        context.Dispatch = DispatchAsync;

        // 把模块状态变化转发给 UI
        events.Subscribe<ModuleStateChangedEvent>(e => StateChanged?.Invoke(this, e));
        return context;
    }

    public async Task InitializeAllAsync(ModuleContext context, CancellationToken ct)
    {
        foreach (var module in _modules)
        {
            try
            {
                await module.InitializeAsync(context, ct).ConfigureAwait(false);
                _log.Info("ModuleManager", $"模块已初始化：{module.Id}");
            }
            catch (Exception ex)
            {
                // 单个模块失败不影响整体启动
                _log.Error("ModuleManager", $"模块 {module.Id} 初始化失败", ex);
            }
        }
    }

    public async Task StartAllAsync(CancellationToken ct)
    {
        foreach (var module in _modules)
        {
            try
            {
                await module.StartAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("ModuleManager", $"模块 {module.Id} 启动失败", ex);
            }
        }
    }

    public async Task StopAllAsync(CancellationToken ct)
    {
        // 逆序停止：先停云端，再停业务模块
        foreach (var module in Enumerable.Reverse(_modules).ToList())
        {
            try
            {
                await module.StopAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("ModuleManager", $"模块 {module.Id} 停止失败", ex);
            }
        }
    }

    public async Task ReloadAllConfigsAsync(Config.AppConfig config, CancellationToken ct)
    {
        foreach (var module in _modules)
        {
            try
            {
                await module.ReloadConfigAsync(config, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("ModuleManager", $"模块 {module.Id} 重载配置失败", ex);
            }
        }
    }

    /// <summary>
    /// 只读查询命令：界面会高频轮询（例如资源限制页每 5 秒读一次规则状态），
    /// 成功时不写日志，只在失败时记一条警告。
    /// 否则每条查询两行日志，一天下来一万多行，会把仪表盘「最近日志」和日志文件里真正有用的记录挤掉。
    /// </summary>
    private static readonly HashSet<string> QuietCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "list-rules", "list", "list-actions", "schedule-list", "status"
    };

    /// <summary>该命令是否为只读查询（成功时不记日志）。</summary>
    public static bool IsQuietCommand(string command) => QuietCommands.Contains(command);

    /// <summary>统一命令入口：UI 与云端都走这里。</summary>
    public async Task<CommandResult> DispatchAsync(string moduleId, string command, JsonElement? args, CancellationToken ct)
    {
        if (!_byId.TryGetValue(moduleId, out var module))
            return CommandResult.Fail($"未找到模块：{moduleId}");

        if (module.State is ModuleState.NotInitialized or ModuleState.Faulted)
            return CommandResult.Fail($"模块 {moduleId} 当前状态为 {module.State}，不可执行命令");

        var quiet = IsQuietCommand(command);
        if (!quiet) _log.Info("ModuleManager", $"执行命令 {moduleId}/{command}");

        try
        {
            var result = await module.ExecuteAsync(command, args, ct).ConfigureAwait(false);

            if (!quiet)
            {
                _log.Info("ModuleManager", $"命令 {moduleId}/{command} 结果：{(result.Success ? "成功" : "失败")} {result.Message}");
            }
            else if (!result.Success)
            {
                _log.Warn("ModuleManager", $"命令 {moduleId}/{command} 失败：{result.Message}");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            // 取消照常往上抛
            throw;
        }
        catch (Exception ex)
        {
            // 内置模块都走 ModuleBase，异常已经在那里转成失败回执；
            // 这里是给直接实现 IModule 的插件兜底：插件抛出的异常不能让界面按钮（async void）
            // 只写进日志、用户看不到任何反馈。
            _log.Error("ModuleManager", $"命令 {moduleId}/{command} 执行异常", ex);
            return CommandResult.Fail($"命令执行异常：{ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAllAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var module in _modules)
        {
            try { await module.DisposeAsync().ConfigureAwait(false); } catch { /* 忽略 */ }
        }
        _modules.Clear();
        _byId.Clear();
        _pluginSources.Clear();
    }

    private static bool IsModuleType(Type t)
        => typeof(IModule).IsAssignableFrom(t)
           && !t.IsAbstract
           && !t.IsInterface
           && t.GetConstructor(Type.EmptyTypes) != null;

    /// <summary>
    /// 是否为宿主程序集本身（界面程序集或共享库）。
    /// 注意只能精确匹配文件名：按前缀匹配会把 SmartPCManager.Plugin.* 这类
    /// 命名空间风格的插件 DLL 一起误杀（示例插件就曾经因此永远加载不了）。
    /// 宿主程序集名取自当前入口程序集与共享库，而不是写死字符串——改了 AssemblyName 也不会漏掉。
    /// </summary>
    private static bool IsHostAssemblyFile(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);

        if (string.Equals(name, typeof(ModuleManager).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
            return true;

        var entryName = Assembly.GetEntryAssembly()?.GetName().Name;
        return entryName != null && string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<Type> SafeGetTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null)!;
        }
    }

    /// <summary>
    /// 插件程序集加载上下文：优先从插件目录解析依赖，
    /// 找不到时回落到默认上下文（从而复用宿主的 IModule 等契约类型）。
    /// </summary>
    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver? _resolver;
        private readonly string _pluginDirectory;

        public PluginLoadContext(string pluginPath) : base(isCollectible: true)
        {
            _pluginDirectory = Path.GetDirectoryName(pluginPath) ?? AppPaths.BaseDirectory;

            // 插件目录里只有 DLL、没有 .deps.json 时，AssemblyDependencyResolver 会在构造阶段
            // 直接抛异常（Hostpolicy must be initialized…）。这里吞掉异常，退化为按文件名探测，
            // 这样"只丢一个 DLL 进 plugins 目录"的插件也能正常加载。
            try
            {
                _resolver = new AssemblyDependencyResolver(pluginPath);
            }
            catch
            {
                _resolver = null;
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 1) 插件自带的依赖（存在 .deps.json 时最准确）
            var path = _resolver?.ResolveAssemblyToPath(assemblyName);
            if (path != null) return LoadFromAssemblyPath(path);

            // 2) 没有 .deps.json 时，按文件名在插件目录里探测。
            //    宿主程序集必须排除在外：它只能来自默认上下文，
            //    否则 IModule 会出现两份类型，宿主与插件互相认不出对方。
            if (!IsHostAssemblyFile(assemblyName.Name + ".dll"))
            {
                var candidate = Path.Combine(_pluginDirectory, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                {
                    try { return LoadFromAssemblyPath(candidate); }
                    catch { return null; }
                }
            }

            // 3) 回落到默认上下文（框架程序集、宿主程序集）
            return null;
        }
    }
}
