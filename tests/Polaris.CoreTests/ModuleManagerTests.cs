using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 模块管理器与插件链路：只读扫描（不执行插件代码）、发现与实例化、注册去重、初始化与命令分发。
/// 用的是仓库里的示例插件 docs\samples\StartupPlugin（编译产物由测试工程复制到输出目录）。
/// </summary>
public sealed class ModuleManagerTests : IDisposable
{
    private const string PluginDllName = "SmartPCManager.Plugin.Startup.dll";
    private const string PluginTypeName = "SmartPCManager.Plugin.Startup.StartupMonitorModule";

    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static string PluginDllPath => Path.Combine(AppContext.BaseDirectory, PluginDllName);

    /// <summary>准备一个只含示例插件 DLL 的独立目录（模拟用户的 plugins 目录）。</summary>
    private string CreatePluginDirectory()
    {
        Assert.True(
            File.Exists(PluginDllPath),
            $"找不到示例插件 {PluginDllPath}。请先编译：dotnet build docs\\samples\\StartupPlugin\\StartupPlugin.csproj -c Release");

        var dir = _workspace.Directory_("plugins");
        File.Copy(PluginDllPath, Path.Combine(dir, PluginDllName), overwrite: true);
        return dir;
    }

    // ---------------- 只读扫描 ----------------

    [Fact]
    public void ScanPluginFiles_MissingDirectory_ReturnsEmpty()
        => Assert.Empty(ModuleManager.ScanPluginFiles(_workspace.File("does-not-exist")));

    [Fact]
    public void ScanPluginFiles_ListsModuleTypesWithFileMetadata()
    {
        var dir = CreatePluginDirectory();

        var item = Assert.Single(ModuleManager.ScanPluginFiles(dir));

        Assert.Equal(PluginDllName, item.FileName);
        Assert.Equal(Path.Combine(dir, PluginDllName), item.FullPath);
        Assert.True(item.SizeBytes > 0);
        Assert.False(item.IsHostAssembly);
        Assert.Null(item.Error);
        Assert.Equal(new[] { PluginTypeName }, item.ModuleTypeNames);
    }

    [Fact]
    public void ScanPluginFiles_FlagsHostNamedFile_WithoutScanningIt()
    {
        var dir = _workspace.Directory_("host-lookalike");
        var hostName = (Assembly.GetEntryAssembly() ?? typeof(ModuleManager).Assembly).GetName().Name!;
        File.WriteAllBytes(Path.Combine(dir, hostName + ".dll"), new byte[] { 1, 2, 3 });

        var item = Assert.Single(ModuleManager.ScanPluginFiles(dir));

        Assert.True(item.IsHostAssembly);
        Assert.Empty(item.ModuleTypeNames);
        Assert.Null(item.Error);
    }

    [Fact]
    public void ScanPluginFiles_NamespaceStylePluginName_IsNotMistakenForHost()
    {
        // 曾经的缺陷：按前缀识别宿主，把 SmartPCManager.Plugin.* 一起误杀
        var dir = CreatePluginDirectory();

        var item = Assert.Single(ModuleManager.ScanPluginFiles(dir));

        Assert.False(item.IsHostAssembly);
        Assert.NotEmpty(item.ModuleTypeNames);
    }

    [Fact]
    public void ScanPluginFiles_BrokenDll_ReportsErrorInsteadOfThrowing()
    {
        var dir = _workspace.Directory_("broken");
        File.WriteAllBytes(Path.Combine(dir, "Garbage.dll"), new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFF });

        var item = Assert.Single(ModuleManager.ScanPluginFiles(dir));

        Assert.False(item.IsHostAssembly);
        Assert.Empty(item.ModuleTypeNames);
        Assert.False(string.IsNullOrWhiteSpace(item.Error));
    }

    [Fact]
    public void ScanPluginFiles_IgnoresNonDllFiles()
    {
        var dir = CreatePluginDirectory();
        File.WriteAllText(Path.Combine(dir, "README.md"), "说明");

        var items = ModuleManager.ScanPluginFiles(dir);

        Assert.Single(items);
        Assert.Equal(PluginDllName, items[0].FileName);
    }

    // ---------------- 发现与实例化 ----------------

    [Fact]
    public void DiscoverPluginModules_MissingDirectory_ReturnsEmpty()
    {
        var log = new TestLogSink();

        Assert.Empty(ModuleManager.DiscoverPluginModules(_workspace.File("does-not-exist"), log));
    }

    [Fact]
    public void DiscoverPluginModules_InstantiatesPluginAndTagsSourceFile()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();

        var found = ModuleManager.DiscoverPluginModules(dir, log);

        var discovered = Assert.Single(found);
        Assert.True(discovered.IsPlugin);
        Assert.Equal(PluginDllName, discovered.SourceFile);
        Assert.Equal("startup", discovered.Module.Id);
        Assert.Equal("启动项管理（示例插件）", discovered.Module.Name);
        Assert.Equal(ModuleCategory.Extension, discovered.Module.Category);
        Assert.Equal(
            new[] { "list-startup", "open-startup-folder" },
            discovered.Module.GetCommands().Select(c => c.Name));

        Assert.True(log.Contains($"发现插件模块：startup ({PluginDllName})"));
    }

    [Fact]
    public void DiscoverPluginModules_BrokenDll_IsSkippedWithWarning()
    {
        var dir = CreatePluginDirectory();
        File.WriteAllBytes(Path.Combine(dir, "Garbage.dll"), new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFF });
        var log = new TestLogSink();

        var found = ModuleManager.DiscoverPluginModules(dir, log);

        Assert.Single(found);
        Assert.Equal("startup", found[0].Module.Id);
        Assert.True(log.Contains("加载插件 Garbage.dll 失败"));
    }

    [Fact]
    public void DiscoverModules_CombinesBuiltinAndPluginModules()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();

        var builtin = ModuleManager.DiscoverBuiltinModules(log);
        var plugin = ModuleManager.DiscoverPluginModules(dir, log);
        var all = ModuleManager.DiscoverModules(dir, log);

        // 内置模块数量取决于入口程序集（测试宿主里为 0），但两路结果必须完整合并
        Assert.Equal(builtin.Count + plugin.Count, all.Count);
        Assert.Contains(all, d => d.IsPlugin && d.Module.Id == "startup");
        Assert.DoesNotContain(all, d => d.IsPlugin && d.Module.Id != "startup");
    }

    // ---------------- 注册、初始化、分发 ----------------

    [Fact]
    public async Task PluginModule_IsRegisteredInitializedAndDispatchable()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();
        var found = ModuleManager.DiscoverPluginModules(dir, log);

        await using var manager = new ModuleManager(log);
        manager.Register(found[0]);

        Assert.True(manager.IsPluginModule("startup"));
        Assert.Equal(PluginDllName, manager.GetPluginSource("startup"));
        Assert.Single(manager.PluginModules);
        Assert.NotNull(manager.GetModule("STARTUP")); // 模块 Id 不区分大小写

        var config = new ConfigManager(_workspace.File("config.json"));
        config.Load();
        var context = manager.CreateContext(config, new EventBus(), null!, CancellationToken.None);

        await manager.InitializeAllAsync(context, CancellationToken.None);
        await manager.StartAllAsync(CancellationToken.None);

        Assert.True(log.Contains("示例插件已初始化"));
        Assert.True(log.Contains("模块已初始化：startup"));

        var result = await manager.DispatchAsync("startup", "list-startup", null, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("启动项", result.Message);

        var unknown = await manager.DispatchAsync("startup", "no-such-command", null, CancellationToken.None);
        Assert.False(unknown.Success);
        Assert.Contains("不支持命令", unknown.Message);

        var missing = await manager.DispatchAsync("no-such-module", "list-startup", null, CancellationToken.None);
        Assert.False(missing.Success);
        Assert.Contains("未找到模块", missing.Message);

        // 插件只在本地可用：远程授权一律拒绝
        Assert.False(RemotePolicy.TryAuthorize("startup", "list-startup", null, config.Current, out var reason));
        Assert.Contains("不在远程白名单内", reason);
    }

    [Fact]
    public async Task Dispatch_BeforeInitialization_IsRefused()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();
        var found = ModuleManager.DiscoverPluginModules(dir, log);

        await using var manager = new ModuleManager(log);
        manager.Register(found[0]);

        var result = await manager.DispatchAsync("startup", "list-startup", null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("不可执行命令", result.Message);
    }

    [Fact]
    public async Task Register_IgnoresDuplicateModuleIds()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();
        var found = ModuleManager.DiscoverPluginModules(dir, log);

        await using var manager = new ModuleManager(log);
        manager.Register(found[0]);
        manager.Register(found[0]);

        Assert.Single(manager.Modules);
        Assert.Single(manager.PluginModules);
        Assert.True(log.Contains("模块 Id 重复"));
    }

    [Fact]
    public async Task DisposeAsync_StopsModulesAndClearsRegistry()
    {
        var dir = CreatePluginDirectory();
        var log = new TestLogSink();
        var found = ModuleManager.DiscoverPluginModules(dir, log);

        var manager = new ModuleManager(log);
        manager.Register(found[0]);

        var config = new ConfigManager(_workspace.File("config.json"));
        config.Load();
        await manager.InitializeAllAsync(
            manager.CreateContext(config, new EventBus(), null!, CancellationToken.None),
            CancellationToken.None);
        await manager.StartAllAsync(CancellationToken.None);

        await manager.DisposeAsync();

        Assert.Empty(manager.Modules);
        Assert.Empty(manager.PluginModules);
        Assert.False(manager.IsPluginModule("startup"));

        // 重复释放不应抛异常
        await manager.DisposeAsync();
    }
}
