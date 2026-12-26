using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>
/// 「关于」页视图模型：品牌信息、开发者署名、运行环境与已加载模块清单。
/// 这里只做只读展示，不改动任何配置。
/// </summary>
public sealed class AboutViewModel : ObservableObject
{
    private string _statusMessage = string.Empty;

    public string AppName => "Polaris";

    public string Tagline => "智能电脑管理工具";

    /// <summary>版本号，取自程序集信息版本（跟随 csproj 的 &lt;Version&gt;）。</summary>
    public string Version { get; } = GetVersion();

    public string VersionLine => $"版本 {Version}";

    public string Developers => "微周WeiChow · MiniMax";

    /// <summary>「关于」页「作者的话」里展示的开发声明。</summary>
    public string AuthorNote => "本项目由 MiniMax 开发";

    public string BaseDirectory { get; } = AppPaths.BaseDirectory;

    public string RuntimeVersion => RuntimeInformation.FrameworkDescription;

    public string Architecture => RuntimeInformation.ProcessArchitecture.ToString();

    public string OsVersion => SystemInfo.OsDescription;

    /// <summary>设备唯一标识：云端控制用它区分设备，报修时也用它定位日志。</summary>
    public string DeviceId { get; } = SafeGetDeviceId();

    public ObservableCollection<string> ModuleDescriptions { get; } = new();

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    /// <summary>界面层（例如打开链接失败时）把原因写到状态栏。</summary>
    public void ReportStatus(string message) => StatusMessage = message;

    public RelayCommand CopyInfoCommand { get; }
    public RelayCommand OpenDirectoryCommand { get; }

    public AboutViewModel()
    {
        CopyInfoCommand = new RelayCommand(CopyInfo);
        OpenDirectoryCommand = new RelayCommand(OpenDirectory);
        Reload();
    }

    /// <summary>重新读取模块清单（插件加载/卸载后页面再次进入时调用）。</summary>
    public void Reload()
    {
        ModuleDescriptions.Clear();

        var modules = AppServices.Modules;
        if (modules == null)
        {
            ModuleDescriptions.Add("模块尚未加载");
            return;
        }

        foreach (var m in modules.Modules)
        {
            var kind = modules.IsPluginModule(m.Id) ? "插件" : "内置";
            ModuleDescriptions.Add($"{m.Name}（{m.Id}｜{kind}）：{m.Description}｜命令 {m.GetCommands().Count} 个");
        }
    }

    /// <summary>把版本与运行环境整理成一段文本，复制到剪贴板，方便反馈问题时直接粘贴。</summary>
    private void CopyInfo()
    {
        try
        {
            var clipboard = AppServices.Clipboard;
            if (clipboard == null)
            {
                StatusMessage = "复制失败：剪贴板不可用";
                return;
            }

            clipboard.SetText(BuildInfoText());

            StatusMessage = "版本信息已复制到剪贴板";
        }
        catch (Exception ex)
        {
            StatusMessage = $"复制失败：{ex.Message}";
        }
    }

    private string BuildInfoText()
    {
        var lines = new[]
        {
            $"{AppName} v{Version}",
            $"开发者：{Developers}",
            $"作者的话：{AuthorNote}",
            $"系统：{OsVersion}",
            $"架构：{Architecture}",
            $"运行时：{RuntimeVersion}",
            $"设备标识：{DeviceId}",
            $"运行目录：{BaseDirectory}",
            $"已加载模块：{ModuleDescriptions.Count} 个"
        };

        return string.Join(Environment.NewLine, lines);
    }

    private void OpenDirectory()
    {
        try
        {
            if (!Directory.Exists(BaseDirectory))
            {
                StatusMessage = "运行目录不存在";
                return;
            }

            // 交给 Shell 打开目录，不拼命令行参数，避免路径中的引号被当成参数边界
            Process.Start(new ProcessStartInfo
            {
                FileName = BaseDirectory,
                UseShellExecute = true
            });

            StatusMessage = $"已打开运行目录：{BaseDirectory}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开运行目录失败：{ex.Message}";
        }
    }

    private static string GetVersion()
    {
        var asm = Assembly.GetExecutingAssembly();

        // 信息版本形如 "1.4.0+<源码哈希>"，展示时去掉哈希后缀
        var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        return asm.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    private static string SafeGetDeviceId()
    {
        try
        {
            return DeviceIdentity.GetDeviceId(AppServices.Config);
        }
        catch
        {
            // 设备标识读取失败不影响「关于」页展示
            return "未生成";
        }
    }
}
