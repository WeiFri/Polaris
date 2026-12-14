using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using SmartPCManager.Core;

namespace SmartPCManager.Native;

/// <summary>物理内存/提交内存状态快照。</summary>
public sealed record MemoryStatus(
    ulong TotalPhysical,
    ulong AvailablePhysical,
    ulong TotalPageFile,
    ulong AvailablePageFile,
    uint LoadPercent)
{
    public ulong UsedPhysical => TotalPhysical - AvailablePhysical;
    public double UsedPercent => TotalPhysical == 0 ? 0 : UsedPhysical * 100.0 / TotalPhysical;
    public double TotalGb => TotalPhysical / 1073741824.0;
    public double UsedGb => UsedPhysical / 1073741824.0;
    public double AvailableGb => AvailablePhysical / 1073741824.0;
}

public sealed record MemoryReleaseResult(
    long BeforeAvailableBytes,
    long AfterAvailableBytes,
    int ProcessesTrimmed,
    int ProcessesSkipped,
    bool StandbyListPurged,
    string Note)
{
    public long FreedBytes => AfterAvailableBytes - BeforeAvailableBytes;
    public double FreedMb => FreedBytes / 1048576.0;
}

/// <summary>内存整理：基于 GlobalMemoryStatusEx / EmptyWorkingSet / NtSetSystemInformation。</summary>
public static class NativeMemory
{
    public static MemoryStatus GetStatus()
    {
        var status = new NativeMethods.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
        };

        if (!NativeMethods.GlobalMemoryStatusEx(ref status))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalMemoryStatusEx 调用失败");

        return new MemoryStatus(
            status.ullTotalPhys,
            status.ullAvailPhys,
            status.ullTotalPageFile,
            status.ullAvailPageFile,
            status.dwMemoryLoad);
    }

    /// <summary>
    /// 清理备用内存列表（Standby List）。需要 SeIncreaseQuotaPrivilege（管理员）。
    /// 失败时返回 false，由调用方降级提示。
    /// </summary>
    public static bool PurgeStandbyList() => PurgeStandbyList(out _);

    /// <summary>
    /// 清理备用内存列表；失败时通过 status 返回 NTSTATUS（或特权错误码），供上层如实说明原因。
    /// 以管理员身份运行时也可能失败（系统拒绝授予 SeIncreaseQuotaPrivilege），
    /// 这时再说"需要管理员权限"就是误导。
    /// </summary>
    public static bool PurgeStandbyList(out int status)
    {
        const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);
        status = StatusPrivilegeNotHeld;

        if (!NativeSystem.EnablePrivilege("SeIncreaseQuotaPrivilege")) return false;

        var size = sizeof(int);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, NativeMethods.MemoryPurgeStandbyList);
            status = NativeMethods.NtSetSystemInformation(NativeMethods.SystemMemoryListInformation, buffer, size);
            return status >= 0; // NTSTATUS >= 0 表示成功
        }
        catch (Exception)
        {
            status = unchecked((int)0xC0000001); // STATUS_UNSUCCESSFUL
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 逐进程调用 EmptyWorkingSet，把闲置页面交还系统。
    ///
    /// 优化要点（降低对系统的扰动与自身开销）：
    /// - 用原生快路径枚举进程，不创建全量 Process 对象；
    /// - 跳过工作集低于 minWorkingSetBytes 的小进程（整理收益可忽略）；
    /// - skip 谓词用于跳过白名单/系统关键进程，避免把关键进程的页面换出导致卡顿。
    /// 注意：被回收的页面后续会被重新换入，属于"释放冗余占用"而非真正减少进程内存需求。
    /// </summary>
    public static (int Trimmed, int Skipped) TrimWorkingSets(
        long minWorkingSetBytes,
        Func<string, bool>? skip,
        IProgress<ProgressReport>? progress,
        CancellationToken ct)
    {
        var samples = NativeProcess.Sample();
        var trimmed = 0;
        var skipped = 0;

        for (var i = 0; i < samples.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var s = samples[i];

            if (s.WorkingSetBytes < minWorkingSetBytes || (skip != null && skip(s.Name)))
            {
                skipped++;
                continue;
            }

            var handle = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_SET_QUOTA | NativeMethods.PROCESS_VM_OPERATION, false, s.Pid);

            if (handle == IntPtr.Zero) continue; // 无权限或已退出

            try
            {
                if (NativeMethods.EmptyWorkingSet(handle)) trimmed++;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }

            if (i % 50 == 0)
            {
                progress?.Report(new ProgressReport(
                    "native", "trim-working-set",
                    i * 100.0 / samples.Count,
                    $"正在整理进程工作集 {i}/{samples.Count}"));
            }
        }

        return (trimmed, skipped);
    }

    /// <summary>内存释放总入口：整理工作集 +（可选）清理备用列表。</summary>
    public static MemoryReleaseResult Release(
        bool purgeStandbyList,
        long minWorkingSetBytes,
        Func<string, bool>? skip,
        IProgress<ProgressReport>? progress,
        CancellationToken ct)
    {
        var before = GetStatus();

        progress?.Report(new ProgressReport("native", "release-memory", 5, "开始整理物理内存"));
        var (trimmed, skipped) = TrimWorkingSets(minWorkingSetBytes, skip, progress, ct);

        var purged = false;
        var purgeStatus = 0;
        if (purgeStandbyList)
        {
            progress?.Report(new ProgressReport("native", "release-memory", 92, "正在清理备用内存列表"));
            purged = PurgeStandbyList(out purgeStatus);
        }

        var after = GetStatus();
        var note = purgeStandbyList
            ? (purged
                ? "已清理备用内存列表"
                : NativePower.IsAdministrator()
                    ? $"备用内存列表未清理（系统拒绝了请求，状态码 0x{purgeStatus:X8}）"
                    : "备用内存列表未清理（需要管理员权限）")
            : "未启用备用内存列表清理";

        progress?.Report(new ProgressReport("native", "release-memory", 100, "内存整理完成")
        {
            IsCompleted = true
        });

        return new MemoryReleaseResult(
            (long)before.AvailablePhysical,
            (long)after.AvailablePhysical,
            trimmed,
            skipped,
            purged,
            note);
    }
}
