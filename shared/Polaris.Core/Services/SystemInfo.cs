using System;

namespace SmartPCManager.Services;

/// <summary>
/// 系统信息的展示文本。仪表盘与「关于」页共用，保证两处显示的版本号写法一致。
/// </summary>
public static class SystemInfo
{
    /// <summary>友好的系统版本，例如「Windows 11（10.0.26300）」。</summary>
    public static string OsDescription
    {
        get
        {
            var v = Environment.OSVersion.Version;

            // 10.0.22000 起为 Windows 11，之前为 Windows 10
            var name = v.Major == 10
                ? (v.Build >= 22000 ? "Windows 11" : "Windows 10")
                : "Windows";

            return $"{name}（{v.Major}.{v.Minor}.{v.Build}）";
        }
    }
}
