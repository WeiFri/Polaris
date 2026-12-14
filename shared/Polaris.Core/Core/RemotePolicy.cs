using System;
using System.Collections.Generic;
using System.Text.Json;
using SmartPCManager.Config;

namespace SmartPCManager.Core;

/// <summary>
/// 云端远程指令的授权策略。
///
/// 设计原则：**默认拒绝（default-deny）**。只有显式列入白名单的 (模块, 命令) 才允许远程执行，
/// 未知模块（包括第三方插件）一律拒绝；高影响参数（服务列表、清理项、配置补丁）还要再做一层参数校验。
///
/// 这样即使云端服务端被攻破、或 API Key 泄露，攻击者能做的事也被限制在
/// "本机用户本来就允许、且本机已经配置过"的范围内。
/// </summary>
public static class RemotePolicy
{
    private static readonly HashSet<string> CloudCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "connect", "disconnect", "status", "send-status-now"
    };

    private static readonly HashSet<string> OptimizationCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "optimize", "release-memory", "optimize-processes", "kill-unresponsive", "scan-junk", "clean",
        "set-visual-effects", "set-services-optimization", "set-auto-mode", "get-status"
    };

    /// <summary>系统控制：故意不包含 run-as-admin（远程不允许触发提权）。</summary>
    private static readonly HashSet<string> SystemControlCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "shutdown", "restart", "hibernate", "sleep", "logoff", "lock", "abort",
        "schedule-add", "schedule-remove", "schedule-list"
    };

    /// <summary>配置：故意不包含 import / export（任意路径读写本地文件）。</summary>
    private static readonly HashSet<string> ConfigCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "get-config", "apply-patch", "reset"
    };

    private static readonly HashSet<string> LimiterCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "list-rules", "add-rule", "remove-rule", "toggle-rule", "apply-now", "resolve-domain",
        "set-qos-enabled", "remove-all-qos", "release-all"
    };

    /// <summary>
    /// 允许远程修改的配置节与字段白名单。
    /// 明确排除：cloud（防止劫持连接与窃取 API Key）、processWhitelist（防止绕过进程保护）、
    /// customCleanItems（任意路径删除）、scheduledTasks、scheduledActions（防止远程编排本机动作）、
    /// general、schemaVersion。
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> PatchAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        ["monitor"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sampleIntervalMs", "idleSampleIntervalMs", "processScanIntervalMs",
            "metadataRefreshSeconds", "driveRefreshSeconds"
        },
        ["optimization"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cpuThresholdPercent", "cpuSustainSeconds", "memoryThresholdPercent", "memorySustainSeconds",
            "diskFreeThresholdPercent", "idleProcessCpuPercent", "idleProcessMinutes",
            "idleProcessMinWorkingSetMb", "memoryTrimMinWorkingSetMb", "ruleCooldownSeconds",
            "autoOptimizeEnabled"
        },
        ["cleaner"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "skipRecentMinutes", "maxFilesPerItem", "deleteEmptyDirectories"
        },
        ["limiter"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "qosEnabled", "removeQosOnExit", "scanIntervalSeconds", "rules"
        }
    };

    /// <summary>判断一条远程指令是否被允许；被拒绝时返回原因。</summary>
    public static bool TryAuthorize(
        string module,
        string command,
        JsonElement? args,
        AppConfig config,
        out string denyReason)
    {
        denyReason = string.Empty;

        if (string.IsNullOrWhiteSpace(module) || string.IsNullOrWhiteSpace(command))
        {
            denyReason = "指令缺少 module 或 command";
            return false;
        }

        var cloud = config.Cloud;

        switch (module.ToLowerInvariant())
        {
            case "cloud":
                if (!CloudCommands.Contains(command))
                {
                    denyReason = $"不允许远程调用 cloud/{command}";
                    return false;
                }

                return true;

            case "optimization":
                if (!cloud.AllowRemoteOptimize)
                {
                    denyReason = "远程优化已被本机禁用（Cloud.AllowRemoteOptimize）";
                    return false;
                }

                if (!OptimizationCommands.Contains(command))
                {
                    denyReason = $"不允许远程调用 optimization/{command}";
                    return false;
                }

                return ValidateOptimizationArgs(command, args, config, out denyReason);

            case "system-control":
                if (!cloud.AllowRemoteShutdown)
                {
                    denyReason = "远程系统控制已被本机禁用（Cloud.AllowRemoteShutdown）";
                    return false;
                }

                if (!SystemControlCommands.Contains(command))
                {
                    denyReason = $"不允许远程调用 system-control/{command}";
                    return false;
                }

                return true;

            case "config":
                if (!ConfigCommands.Contains(command))
                {
                    denyReason = $"不允许远程调用 config/{command}";
                    return false;
                }

                if (IsConfigWrite(command) && !cloud.AllowRemoteConfigWrite)
                {
                    denyReason = "远程修改配置已被本机禁用（Cloud.AllowRemoteConfigWrite）";
                    return false;
                }

                if (string.Equals(command, "apply-patch", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidatePatch(args, config, out denyReason);
                }

                return true;

            case "limiter":
                if (!cloud.AllowRemoteLimiter)
                {
                    denyReason = "远程资源限制已被本机禁用（Cloud.AllowRemoteLimiter）";
                    return false;
                }

                if (!LimiterCommands.Contains(command))
                {
                    denyReason = $"不允许远程调用 limiter/{command}";
                    return false;
                }

                return true;

            default:
                // 未知模块（含第三方插件）一律拒绝。
                // scheduler（定时任务）故意不在白名单里：云端不能新增、修改或触发本机的定时动作。
                denyReason = $"模块 {module} 不在远程白名单内";
                return false;
        }
    }

    private static bool IsConfigWrite(string command)
        => string.Equals(command, "apply-patch", StringComparison.OrdinalIgnoreCase)
           || string.Equals(command, "reset", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 优化类命令的参数校验：
    /// - 远程只能启停本机配置里已经列出的服务（否则可停掉 Defender、防火墙等安全服务）；
    /// - 远程只能清理本机已启用的清理项。
    /// </summary>
    private static bool ValidateOptimizationArgs(string command, JsonElement? args, AppConfig config, out string reason)
    {
        reason = string.Empty;

        if (args is not { ValueKind: JsonValueKind.Object }) return true;

        if (string.Equals(command, "set-services-optimization", StringComparison.OrdinalIgnoreCase)
            && args.Value.TryGetProperty("services", out var services)
            && services.ValueKind == JsonValueKind.Array)
        {
            var allowed = new HashSet<string>(config.Optimization.ServicesToStop, StringComparer.OrdinalIgnoreCase);

            foreach (var item in services.EnumerateArray())
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;

                if (string.IsNullOrWhiteSpace(name))
                {
                    reason = "services 参数包含无效项";
                    return false;
                }

                if (!allowed.Contains(name))
                {
                    reason = $"服务 {name} 不在本机配置的优化列表内，拒绝远程启停";
                    return false;
                }
            }
        }

        if (string.Equals(command, "clean", StringComparison.OrdinalIgnoreCase)
            && args.Value.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            var allowed = new HashSet<string>(config.Cleaner.EnabledItemIds, StringComparer.OrdinalIgnoreCase);

            foreach (var item in items.EnumerateArray())
            {
                var id = item.ValueKind == JsonValueKind.String ? item.GetString() : null;

                if (string.IsNullOrWhiteSpace(id) || !allowed.Contains(id))
                {
                    reason = $"清理项 {id ?? "(空)"} 不在本机已启用的列表内，拒绝远程清理";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>校验远程配置补丁：只允许白名单内的配置节与字段。</summary>
    private static bool ValidatePatch(JsonElement? args, AppConfig config, out string reason)
    {
        reason = string.Empty;

        if (args is not { ValueKind: JsonValueKind.Object })
        {
            reason = "补丁必须是 JSON 对象";
            return false;
        }

        var patch = args.Value;

        // 兼容 { "patch": {...} } 与直接传补丁对象两种写法
        if (patch.TryGetProperty("patch", out var inner) && inner.ValueKind == JsonValueKind.Object)
        {
            patch = inner;
        }

        foreach (var section in patch.EnumerateObject())
        {
            if (!PatchAllowlist.TryGetValue(section.Name, out var fields))
            {
                reason = $"配置节 {section.Name} 不允许远程修改";
                return false;
            }

            if (string.Equals(section.Name, "limiter", StringComparison.OrdinalIgnoreCase)
                && !config.Cloud.AllowRemoteLimiter)
            {
                reason = "远程资源限制已被本机禁用（Cloud.AllowRemoteLimiter）";
                return false;
            }

            if (section.Value.ValueKind != JsonValueKind.Object)
            {
                reason = $"配置节 {section.Name} 必须是对象";
                return false;
            }

            foreach (var field in section.Value.EnumerateObject())
            {
                if (!fields.Contains(field.Name))
                {
                    reason = $"配置项 {section.Name}.{field.Name} 不允许远程修改";
                    return false;
                }
            }
        }

        return true;
    }
}
