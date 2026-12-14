using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceProcess;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

public sealed record ServiceOptimizeResult(
    int Succeeded,
    int Skipped,
    int Failed,
    IReadOnlyList<string> Details);

public sealed record VisualEffectsResult(bool Success, string Message);

/// <summary>
/// 性能优化服务：视觉效果精简 + 后台服务启停。
/// 说明：两者都只影响"当前运行状态"，不改注册表、不改服务启动类型，
/// 重启后恢复系统原状，属于可逆的安全优化。
/// </summary>
public static class PerformanceTweakService
{
    /// <summary>
    /// 永远不允许启停的服务（安全防护、审计、核心系统、更新）。
    /// 即使调用方（本地配置或远程指令）点名，也一律跳过——避免把系统防护关掉。
    /// </summary>
    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        // 安全防护
        "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "MpsSvc", "BFE", "SharedAccess",
        // 审计与加密
        "EventLog", "CryptSvc", "KeyIso",
        // RPC / DCOM / 核心系统
        "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay", "Power", "ProfSvc", "SamSs", "Lsa", "Netlogon",
        "gpsvc", "Winmgmt", "nsi", "Schedule", "TimeBrokerSvc", "CoreMessagingRegistrar",
        "SystemEventsBroker", "UserManager", "BrokerInfrastructure",
        // 更新与网络基础
        "wuauserv", "UsoSvc", "WaaSMedicSvc", "BITS", "Dnscache", "msiserver"
    };

    /// <summary>精简/恢复系统视觉效果（动画、UI 特效）。</summary>
    public static VisualEffectsResult SetVisualEffects(bool reduce)
    {
        var ok = NativeVisualEffects.SetReduced(reduce, out var error);
        return new VisualEffectsResult(ok,
            ok
                ? (reduce ? "已关闭动画与 UI 特效（当前会话生效）" : "已恢复动画与 UI 特效")
                : error);
    }

    /// <summary>
    /// 停止/启动指定后台服务（需要管理员权限）。
    /// 仅改变运行状态，不修改服务启动类型。
    /// </summary>
    public static ServiceOptimizeResult ApplyServices(bool stop, IEnumerable<string> serviceNames)
    {
        var details = new List<string>();
        var succeeded = 0;
        var skipped = 0;
        var failed = 0;

        var names = serviceNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!NativePower.IsAdministrator())
        {
            // 没有管理员权限时一项都做不了：全部计入"失败"，而不是返回 0/0/0 让上层误判成"成功"。
            return new ServiceOptimizeResult(0, 0, names.Count,
                new[] { "需要管理员权限才能启停服务，请以管理员身份重新运行本程序" });
        }

        foreach (var name in names)
        {
            if (ProtectedServices.Contains(name))
            {
                skipped++;
                details.Add($"{name}：受保护的系统/安全服务，不允许操作");
                continue;
            }

            try
            {
                using var sc = new ServiceController(name);

                if (stop)
                {
                    if (sc.Status == ServiceControllerStatus.Stopped)
                    {
                        skipped++;
                        details.Add($"{name}：已处于停止状态");
                        continue;
                    }

                    if (!sc.CanStop)
                    {
                        skipped++;
                        details.Add($"{name}：不支持停止");
                        continue;
                    }

                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                    succeeded++;
                    details.Add($"{name}：已停止");
                }
                else
                {
                    if (sc.Status == ServiceControllerStatus.Running)
                    {
                        skipped++;
                        details.Add($"{name}：已处于运行状态");
                        continue;
                    }

                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    succeeded++;
                    details.Add($"{name}：已启动");
                }
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"{name}：操作失败（{ex.Message}）");
            }
        }

        return new ServiceOptimizeResult(succeeded, skipped, failed, details);
    }
}
