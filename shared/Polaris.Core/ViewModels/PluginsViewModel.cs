using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>plugins 目录里的一个 DLL（静态扫描结果，未执行插件代码）。</summary>
public sealed class PluginFileItem
{
    public string FileName { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string ModifiedText { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
}

/// <summary>已加载的插件模块。</summary>
public sealed class LoadedPluginItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public string StateText { get; init; } = string.Empty;
    public string CommandsText { get; init; } = string.Empty;
}

/// <summary>
/// 插件管理页视图模型。
///
/// 安全边界：
/// - 文件列表来自 ModuleManager.ScanPluginFiles，它只读元数据、不实例化类型，
///   所以即使插件加载开关是关闭的，列表也可以放心展示；
/// - 真正加载插件仍然需要 General.EnablePlugins，并且要重启程序；
/// - 插件模块不在云端远程白名单内，云端无法调用任何插件命令。
/// </summary>
public sealed class PluginsViewModel : ObservableObject
{
    private bool _enablePlugins;
    private bool _restartPending;
    private string _statusMessage = "就绪";
    private bool _hasNoFiles = true;
    private bool _hasLoaded;
    private bool _suppressSave;

    public ObservableCollection<PluginFileItem> Files { get; } = new();
    public ObservableCollection<LoadedPluginItem> Loaded { get; } = new();

    public string PluginDirectory => AppServices.PluginDirectory;

    /// <summary>插件加载开关（改动立即写入配置，但重启程序后才生效）。</summary>
    public bool EnablePlugins
    {
        get => _enablePlugins;
        set
        {
            if (!SetProperty(ref _enablePlugins, value)) return;
            if (_suppressSave) return;
            SaveEnablePlugins(value);
        }
    }

    /// <summary>开关改动后尚未重启。</summary>
    public bool RestartPending { get => _restartPending; private set => SetProperty(ref _restartPending, value); }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public bool HasNoFiles { get => _hasNoFiles; private set => SetProperty(ref _hasNoFiles, value); }

    /// <summary>是否有已加载的插件模块（用于切换列表与空状态提示）。</summary>
    public bool HasLoaded { get => _hasLoaded; private set => SetProperty(ref _hasLoaded, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RestartCommand { get; }

    /// <summary>已成功拉起新进程，由页面负责退出当前进程。</summary>
    public event Action? RestartRequested;

    public PluginsViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        RestartCommand = new RelayCommand(Restart);

        _suppressSave = true;
        _enablePlugins = AppServices.Config?.Current.General.EnablePlugins ?? false;
        _suppressSave = false;

        Refresh();
    }

    /// <summary>重新扫描 plugins 目录并刷新已加载模块列表。</summary>
    public void Refresh()
    {
        Files.Clear();
        Loaded.Clear();

        var manager = AppServices.Modules;

        var loadedByFile = new Dictionary<string, List<IModule>>(StringComparer.OrdinalIgnoreCase);
        if (manager != null)
        {
            foreach (var module in manager.PluginModules)
            {
                var source = manager.GetPluginSource(module.Id) ?? "(未知来源)";
                if (!loadedByFile.TryGetValue(source, out var list))
                {
                    list = new List<IModule>();
                    loadedByFile[source] = list;
                }
                list.Add(module);
            }
        }

        List<PluginFileInfo> scanned;
        try
        {
            scanned = ModuleManager.ScanPluginFiles(AppServices.PluginDirectory).ToList();
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描插件目录失败：{ex.Message}";
            HasNoFiles = true;
            HasLoaded = false;
            return;
        }

        foreach (var info in scanned)
        {
            loadedByFile.TryGetValue(info.FileName, out var loadedInFile);
            var loadedCount = loadedInFile?.Count ?? 0;

            Files.Add(new PluginFileItem
            {
                FileName = info.FileName,
                SizeText = FormatSize(info.SizeBytes),
                ModifiedText = info.LastWriteTime == DateTime.MinValue
                    ? "-"
                    : info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                StatusText = DescribeFileStatus(info, loadedCount),
                Detail = DescribeFileDetail(info)
            });
        }

        if (manager != null)
        {
            foreach (var module in manager.PluginModules)
            {
                string commands;
                try
                {
                    // 显示"人能看懂的说明（命令名）"，而不是只有内部命令 Id
                    commands = string.Join("、", module.GetCommands().Select(c =>
                        string.IsNullOrWhiteSpace(c.Description) ? c.Name : $"{c.Description}（{c.Name}）"));
                }
                catch (Exception ex)
                {
                    commands = $"（读取命令列表失败：{ex.Message}）";
                }

                Loaded.Add(new LoadedPluginItem
                {
                    Id = module.Id,
                    Name = module.Name,
                    Description = module.Description,
                    SourceFile = manager.GetPluginSource(module.Id) ?? "(未知来源)",
                    StateText = module.State.ToText(),
                    CommandsText = string.IsNullOrEmpty(commands) ? "（无命令）" : commands
                });
            }
        }

        HasNoFiles = Files.Count == 0;
        HasLoaded = Loaded.Count > 0;

        StatusMessage = Loaded.Count == 0
            ? $"plugins 目录中有 {Files.Count} 个 DLL，当前没有已加载的插件模块。"
            : $"已加载 {Loaded.Count} 个插件模块。";
    }

    private string DescribeFileStatus(PluginFileInfo info, int loadedCount)
    {
        if (info.IsHostAssembly) return "宿主程序集（不作为插件加载）";
        if (info.Error != null) return "扫描失败";
        if (loadedCount > 0) return $"已加载 {loadedCount} 个模块";

        if (info.ModuleTypeNames.Count == 0) return "未包含模块";
        return _enablePlugins ? "未加载（重启程序后生效）" : "未加载（插件加载已关闭）";
    }

    private static string DescribeFileDetail(PluginFileInfo info)
    {
        if (info.Error != null) return $"扫描出错：{info.Error}";
        if (info.IsHostAssembly) return "插件应引用宿主程序集，而不是把它复制到 plugins 目录。";
        if (info.ModuleTypeNames.Count == 0) return "没有找到实现 IModule 且带无参构造函数的类型。";
        return string.Join("、", info.ModuleTypeNames);
    }

    private void SaveEnablePlugins(bool value)
    {
        var config = AppServices.Config;
        if (config == null)
        {
            StatusMessage = "配置管理器未就绪";
            return;
        }

        if (config.Current.General.EnablePlugins == value)
        {
            RestartPending = false;
            return;
        }

        var edited = config.CloneCurrent();
        edited.General.EnablePlugins = value;

        try
        {
            config.Replace(edited, value ? "已开启插件加载" : "已关闭插件加载");
        }
        catch (Exception ex)
        {
            // 开关是在绑定里直接写配置的：抛异常会让界面报错，改为回弹开关并提示原因
            _enablePlugins = !value;
            OnPropertyChanged(nameof(EnablePlugins));
            StatusMessage = $"保存失败：{ex.Message}";
            return;
        }

        RestartPending = true;
        StatusMessage = value
            ? "已开启插件加载。重启程序后，plugins 目录里的 DLL 才会真正加载。"
            : "已关闭插件加载。重启程序后生效。";
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(AppServices.PluginDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = AppServices.PluginDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开目录失败：{ex.Message}";
        }
    }

    private void Restart()
    {
        if (AppServices.PrepareRestart(out var error))
        {
            RestartRequested?.Invoke();
            return;
        }

        StatusMessage = $"重启失败：{error}（请手动关闭并重新打开程序）";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }
}
