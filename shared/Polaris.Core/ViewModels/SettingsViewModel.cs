using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>设置页视图模型：配置导入/导出/恢复默认与通用设置。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private string _theme = "system";
    private bool _writeLogToFile = true;
    private bool _startMonitor = true;
    private bool _showConfirm = true;
    private string _statusMessage = "就绪";

    /// <summary>主题下拉项：Value 写进配置，Display 是界面上的中文。</summary>
    public IReadOnlyList<OptionItem> Themes { get; } = new[]
    {
        new OptionItem("system", "跟随系统"),
        new OptionItem("light", "浅色"),
        new OptionItem("dark", "深色")
    };

    public string Theme { get => _theme; set => SetProperty(ref _theme, value); }
    public bool WriteLogToFile { get => _writeLogToFile; set => SetProperty(ref _writeLogToFile, value); }
    public bool StartMonitor { get => _startMonitor; set => SetProperty(ref _startMonitor, value); }
    public bool ShowConfirm { get => _showConfirm; set => SetProperty(ref _showConfirm, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public string ConfigPath { get; private set; } = string.Empty;
    public string LogDirectory => AppServices.Log.LogDirectory;
    public bool IsPortableWritable { get; private set; } = true;

    /// <summary>配置文件大小。</summary>
    public string ConfigSizeText { get; private set; } = "--";

    /// <summary>日志目录占用。</summary>
    public string LogSizeText { get; private set; } = "--";

    /// <summary>便携目录是否可写（只读时配置会回落到用户目录）。</summary>
    public string PortableStateText => IsPortableWritable ? "便携目录可写" : "便携目录只读（已回落到用户目录）";

    public RelayCommand SaveCommand { get; }
    public RelayCommand OpenConfigDirectoryCommand { get; }
    public RelayCommand OpenLogDirectoryCommand { get; }
    public RelayCommand PurgeLogsCommand { get; }

    public SettingsViewModel()
    {
        SaveCommand = new RelayCommand(Save);
        OpenConfigDirectoryCommand = new RelayCommand(() => OpenDirectory(ConfigPath, "配置目录"));
        OpenLogDirectoryCommand = new RelayCommand(() => OpenDirectory(LogDirectory, "日志目录"));
        PurgeLogsCommand = new RelayCommand(PurgeLogs);
        Reload();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1048576) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / 1048576.0:F1} MB";
    }

    private void RefreshSizes()
    {
        try
        {
            var file = new FileInfo(ConfigPath);
            ConfigSizeText = file.Exists ? FormatSize(file.Length) : "尚未生成";
        }
        catch
        {
            ConfigSizeText = "--";
        }

        LogSizeText = FormatSize(AppServices.Log.GetTotalSizeBytes());

        OnPropertyChanged(nameof(ConfigSizeText));
        OnPropertyChanged(nameof(LogSizeText));
    }

    private void OpenDirectory(string path, string title)
    {
        try
        {
            var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir))
            {
                StatusMessage = $"{title}不可用";
                return;
            }

            Directory.CreateDirectory(dir);

            // 直接用 Shell 打开目录，避免把路径拼进命令行参数（路径里出现引号时可能逃逸）
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });

            StatusMessage = $"已打开{title}：{dir}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开{title}失败：{ex.Message}";
        }
    }

    private void PurgeLogs()
    {
        try
        {
            var days = AppServices.Config?.Current.General.LogRetentionDays ?? 7;
            AppServices.Log.PurgeOldFiles(days);
            RefreshSizes();
            StatusMessage = $"已清理 {days} 天前的日志文件";
        }
        catch (Exception ex)
        {
            StatusMessage = $"清理日志失败：{ex.Message}";
        }
    }

    public void Reload()
    {
        var config = AppServices.Config;
        if (config == null) return;

        var general = config.Current.General;
        Theme = general.Theme;
        WriteLogToFile = general.WriteLogToFile;
        StartMonitor = general.StartMonitorOnLaunch;
        ShowConfirm = general.ShowConfirmForDangerous;

        ConfigPath = config.ConfigPath;
        IsPortableWritable = config.IsPortablePathWritable;

        OnPropertyChanged(nameof(ConfigPath));
        OnPropertyChanged(nameof(IsPortableWritable));
        OnPropertyChanged(nameof(PortableStateText));
        RefreshSizes();
    }

    /// <summary>界面层（例如确认对话框打不开时）把原因写到状态栏。</summary>
    public void ReportStatus(string message) => StatusMessage = message;

    public void Save()
    {
        if (AppServices.Config == null) return;

        try
        {
            var edited = AppServices.Config.CloneCurrent();
            edited.General.Theme = Theme;
            edited.General.WriteLogToFile = WriteLogToFile;
            edited.General.StartMonitorOnLaunch = StartMonitor;
            edited.General.ShowConfirmForDangerous = ShowConfirm;

            AppServices.Config.Replace(edited, "通用设置已保存");
            StatusMessage = "设置已保存";
        }
        catch (Exception ex)
        {
            // 写配置失败（磁盘满、文件被占用等）不能直接抛出去：按钮事件里抛异常等于让程序崩掉
            StatusMessage = $"保存失败：{ex.Message}";
        }
    }

    public async Task ImportAsync()
    {
        if (AppServices.Config == null) return;

        try
        {
            var path = await FilePickerHelper.PickOpenJsonAsync();
            if (string.IsNullOrEmpty(path))
            {
                StatusMessage = "已取消导入";
                return;
            }

            AppServices.Config.Import(path);
            Reload();
            StatusMessage = $"已导入配置：{Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导入失败：{ex.Message}";
        }
    }

    public async Task ExportAsync()
    {
        if (AppServices.Config == null) return;

        try
        {
            var path = await FilePickerHelper.PickSaveJsonAsync("polaris-config.json");
            if (string.IsNullOrEmpty(path))
            {
                StatusMessage = "已取消导出";
                return;
            }

            AppServices.Config.Export(path);
            StatusMessage = $"已导出配置：{path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败：{ex.Message}";
        }
    }

    public void ResetToDefault()
    {
        if (AppServices.Config == null) return;

        try
        {
            AppServices.Config.ResetToDefault();
            Reload();
            StatusMessage = "已恢复默认配置";
        }
        catch (Exception ex)
        {
            StatusMessage = $"恢复默认失败：{ex.Message}";
        }
    }
}
