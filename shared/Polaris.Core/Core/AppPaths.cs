using System;
using System.IO;

namespace SmartPCManager.Core;

/// <summary>
/// 便携数据的锚点目录（EXE 真实所在目录）。
///
/// WinUI 3 的单文件发布强制 IncludeAllContentForSelfExtract=true（WindowsAppSDK 的
/// Microsoft.WindowsAppSDK.SingleFile.targets 会校验这一项），运行时全部内容会解压到
/// %TEMP%\.net\Polaris\&lt;hash&gt;\，此时 AppContext.BaseDirectory 指向的是这个临时目录。
/// 配置、日志、设备标识、插件目录如果跟着它走，用户数据就落在临时目录里，
/// 会被系统磁盘清理或临时目录回收删掉，便携版"数据在 EXE 同级"的承诺也会落空。
/// 所以这里统一改用宿主 EXE 的真实路径（Environment.ProcessPath）。
/// </summary>
public static class AppPaths
{
    /// <summary>EXE 所在目录，以目录分隔符结尾。</summary>
    public static string BaseDirectory { get; } = ResolveBaseDirectory();

    private static string ResolveBaseDirectory()
    {
        try
        {
            var processPath = Environment.ProcessPath;

            // 用 dotnet Polaris.dll 启动时宿主是 dotnet.exe，这种情况回落到默认目录
            if (!string.IsNullOrEmpty(processPath)
                && processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(processPath);
                if (!string.IsNullOrEmpty(dir)) return dir + Path.DirectorySeparatorChar;
            }
        }
        catch
        {
            // 拿不到宿主路径就退回默认行为
        }

        return AppContext.BaseDirectory;
    }
}
