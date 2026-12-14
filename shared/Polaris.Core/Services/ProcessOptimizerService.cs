using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SmartPCManager.Config;

namespace SmartPCManager.Services;

public sealed record ProcessCandidate(ProcessSnapshot Snapshot, string Reason, bool CanKill, string? BlockReason);

public sealed record ProcessOptimizeResult(
    int Killed,
    int Skipped,
    int Failed,
    long FreedBytes,
    IReadOnlyList<string> Details)
{
    public double FreedMb => FreedBytes / 1048576.0;
}

/// <summary>
/// 进程优化服务：识别"后台闲置 / 无响应"进程并安全终止。
/// 安全约束：系统关键进程、配置白名单、其他用户会话进程默认一律不动。
/// </summary>
public static class ProcessOptimizerService
{
    /// <summary>永远不允许终止的系统关键进程（白名单之外的硬性保护）。</summary>
    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "MemCompression", "Secure System", "csrss", "wininit",
        "winlogon", "services", "lsass", "smss", "svchost", "dwm", "fontdrvhost", "conhost",
        "ntoskrnl", "spoolsv", "sihost", "taskhostw", "RuntimeBroker", "audiodg", "wlanext",
        "SearchIndexer", "SecurityHealthHost", "MsMpEng", "NisSrv"
    };

    /// <summary>构建"受保护进程名"集合（系统关键进程 + 配置白名单），供多处复用。</summary>
    public static HashSet<string> BuildProtectedSet(AppConfig config)
    {
        var set = new HashSet<string>(CriticalProcesses, StringComparer.OrdinalIgnoreCase);
        foreach (var name in config.ProcessWhitelist) set.Add(name);
        return set;
    }

    public static bool IsProtected(string processName, HashSet<string> protectedSet)
        => protectedSet.Contains(processName);

    public static IReadOnlyList<ProcessCandidate> FindCandidates(
        AppConfig config,
        ResourceSnapshot snapshot,
        bool onlyIdle = true,
        bool includeUnresponsive = true)
    {
        var opt = config.Optimization;
        var protectedSet = BuildProtectedSet(config);
        var currentSession = GetCurrentSessionId();
        var now = DateTime.UtcNow;
        var result = new List<ProcessCandidate>();

        foreach (var p in snapshot.Processes)
        {
            string? reason = null;

            // 1) 无响应（有窗口、无响应）
            if (includeUnresponsive && opt.KillNotResponding && !p.Responding && p.HasWindow)
            {
                reason = "无响应";
            }
            // 2) 后台闲置：无窗口、CPU 极低、运行足够久、占用内存超过阈值
            else if (onlyIdle
                     && !p.HasWindow
                     && p.CpuPercent <= opt.IdleProcessCpuPercent
                     && p.WorkingSetMb >= opt.IdleProcessMinWorkingSetMb
                     && p.StartTime.HasValue
                     && (now - p.StartTime.Value.ToUniversalTime()).TotalMinutes >= opt.IdleProcessMinutes)
            {
                reason = $"后台闲置（CPU {p.CpuPercent:F2}%，内存 {p.WorkingSetMb:F0}MB）";
            }

            if (reason == null) continue;

            // ---- 安全校验 ----
            string? block = null;

            if (p.Pid <= 4) block = "系统进程";
            else if (protectedSet.Contains(p.Name)) block = CriticalProcesses.Contains(p.Name) ? "系统关键进程" : "白名单";
            else if (p.SessionId != currentSession && !opt.AllowKillOtherUsers) block = "其他用户会话";
            else if (p.Pid == Environment.ProcessId) block = "本程序自身";

            result.Add(new ProcessCandidate(p, reason, block == null, block));
        }

        return result.OrderByDescending(c => c.Snapshot.WorkingSetBytes).ToList();
    }

    /// <summary>终止候选进程。dryRun 为 true 时只统计不执行。</summary>
    public static ProcessOptimizeResult Kill(IEnumerable<ProcessCandidate> candidates, bool dryRun)
    {
        var killed = 0;
        var skipped = 0;
        var failed = 0;
        long freed = 0;
        var details = new List<string>();

        foreach (var candidate in candidates)
        {
            var p = candidate.Snapshot;

            if (!candidate.CanKill)
            {
                skipped++;
                details.Add($"跳过 {p.Name}({p.Pid})：{candidate.BlockReason}");
                continue;
            }

            if (dryRun)
            {
                details.Add($"[演练] 将终止 {p.Name}({p.Pid})：{candidate.Reason}");
                continue;
            }

            try
            {
                using var process = Process.GetProcessById(p.Pid);

                // PID 可能已被新进程复用：确认进程名与启动时间仍然一致，否则宁可跳过也不误杀
                if (!string.Equals(process.ProcessName, p.Name, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    details.Add($"跳过 {p.Name}({p.Pid})：PID 已被其他进程复用");
                    continue;
                }

                if (p.StartTime.HasValue && !IsSameStartTime(process, p.StartTime.Value))
                {
                    skipped++;
                    details.Add($"跳过 {p.Name}({p.Pid})：已不是快照时的进程实例");
                    continue;
                }

                var before = process.WorkingSet64;
                process.Kill(entireProcessTree: false);
                process.WaitForExit(3000);
                freed += before;
                killed++;
                details.Add($"已终止 {p.Name}({p.Pid})：{candidate.Reason}，释放约 {before / 1048576.0:F0}MB");
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"终止 {p.Name}({p.Pid}) 失败：{ex.Message}");
            }
        }

        return new ProcessOptimizeResult(killed, skipped, failed, freed, details);
    }

    private static bool IsSameStartTime(Process process, DateTime snapshotStartTime)
    {
        try
        {
            // 允许 1 秒误差：快照与复核之间的时间戳精度可能不同
            var diff = (process.StartTime.ToUniversalTime() - snapshotStartTime.ToUniversalTime()).TotalSeconds;
            return Math.Abs(diff) < 1;
        }
        catch
        {
            // 取不到启动时间（权限不足）时不阻断，但也不再做时间校验
            return true;
        }
    }

    private static int GetCurrentSessionId()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return current.SessionId;
        }
        catch
        {
            return -1;
        }
    }
}
