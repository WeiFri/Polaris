using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

/// <summary>
/// 设备唯一标识：优先使用配置中的覆盖值；其次使用同目录 device.id；
/// 首次运行时用"机器名 + 系统卷序列号 + 用户名"的 SHA-256 生成稳定指纹。
/// </summary>
public static class DeviceIdentity
{
    public static string GetDeviceId(ConfigManager? config = null, ILogSink? log = null)
    {
        var overrideId = config?.Current.Cloud.DeviceIdOverride;

        if (!string.IsNullOrWhiteSpace(overrideId))
        {
            var trimmed = overrideId.Trim();

            if (IsValidDeviceId(trimmed)) return trimmed;

            // 设备标识会被拼进 URL 路径，必须严格校验，否则可能造成路径穿越或超长请求
            log?.Warn("DeviceIdentity", "Cloud.DeviceIdOverride 非法（只允许 8-64 位字母、数字、-、_），已忽略并改用自动生成的标识");
        }

        var file = Path.Combine(AppPaths.BaseDirectory, "device.id");

        try
        {
            if (File.Exists(file))
            {
                var cached = File.ReadAllText(file).Trim();
                if (cached.Length >= 16) return cached;
            }
        }
        catch
        {
            // 读取失败继续走生成逻辑
        }

        // 指纹生成可能失败（例如取不到卷序列号），降级为"机器名 + 用户名"，绝不能因此让程序启动失败
        string raw;
        try
        {
            raw = $"{Environment.MachineName}|{NativeSystem.GetVolumeSerial(NativeSystem.GetSystemDriveRoot())}|{Environment.UserName}";
        }
        catch
        {
            raw = $"{Environment.MachineName}|{Environment.UserName}";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        var id = Convert.ToHexString(hash).ToLowerInvariant()[..32];

        try
        {
            File.WriteAllText(file, id);
        }
        catch
        {
            // 便携目录只读时仅在内存中使用
        }

        return id;
    }

    /// <summary>设备标识只允许 8-64 位字母、数字、连字符与下划线。</summary>
    private static bool IsValidDeviceId(string id)
    {
        if (id.Length is < 8 or > 64) return false;

        foreach (var c in id)
        {
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
        }

        return true;
    }

    public static string GetDeviceName(ConfigManager? config = null)
    {
        var name = config?.Current.Cloud.DeviceName;
        return string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name;
    }
}
