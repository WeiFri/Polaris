using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartPCManager.Native;

/// <summary>快路径采样得到的进程基础数据（不含窗口/启动时间等昂贵元数据）。</summary>
public sealed record ProcessSample(int Pid, string Name, long WorkingSetBytes, TimeSpan TotalProcessorTime);

/// <summary>
/// 低开销进程采样器。
/// 相比 <c>Process.GetProcesses()</c> + 逐属性读取（每个进程 6 次托管调用 + 大量对象分配），
/// 这里用 <c>EnumProcesses</c> 一次拿到 PID 列表，再用最小权限句柄读取 CPU 时间与工作集，
/// 采样开销与 GC 压力都显著更低，是"监控常驻运行时自身占用"的关键优化。
/// </summary>
public static class NativeProcess
{
    private const int MaxProcesses = 4096;

    // 复用缓冲区，避免每次扫描分配大数组。
    // 用 ThreadStatic：监控线程与"一键优化"线程可能同时采样，共享静态缓冲区会产生数据竞争。
    [ThreadStatic] private static uint[]? _pidBuffer;
    [ThreadStatic] private static StringBuilder? _nameBuffer;

    private static uint[] PidBuffer => _pidBuffer ??= new uint[MaxProcesses];
    private static StringBuilder NameBuffer => _nameBuffer ??= new StringBuilder(1024);

    public static IReadOnlyList<ProcessSample> Sample()
    {
        var list = new List<ProcessSample>(256);

        if (!NativeMethods.EnumProcesses(PidBuffer, (uint)(PidBuffer.Length * sizeof(uint)), out var bytesNeeded))
            return list;

        var count = Math.Min((int)(bytesNeeded / sizeof(uint)), PidBuffer.Length);

        for (var i = 0; i < count; i++)
        {
            var pid = PidBuffer[i];
            if (pid == 0) continue;

            // 只申请"查询 + 读内存"最小权限，失败即跳过（系统/受保护进程）
            var handle = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_VM_READ, false, (int)pid);

            if (handle == IntPtr.Zero) continue;

            try
            {
                if (!NativeMethods.GetProcessTimes(handle, out _, out _, out var kernel, out var user)) continue;

                if (!NativeMethods.GetProcessMemoryInfo(
                        handle, out var mem, (uint)Marshal.SizeOf<NativeMethods.PROCESS_MEMORY_COUNTERS>()))
                {
                    continue;
                }

                // FILETIME 单位为 100ns，与 TimeSpan.Tick 一致
                var total = TimeSpan.FromTicks((long)(kernel.ToUInt64() + user.ToUInt64()));
                list.Add(new ProcessSample((int)pid, TryGetName(handle), (long)mem.WorkingSetSize, total));
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        return list;
    }

    public static bool TryGetSessionId(int pid, out int sessionId)
    {
        if (NativeMethods.ProcessIdToSessionId((uint)pid, out var sid))
        {
            sessionId = (int)sid;
            return true;
        }

        sessionId = -1;
        return false;
    }

    /// <summary>获取进程完整映像路径（用于 QoS 策略的 AppPathName）。</summary>
    public static bool TryGetImagePath(int pid, out string path)
    {
        path = string.Empty;

        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return false;

        try
        {
            var buffer = NameBuffer;
            buffer.Clear();
            var size = (uint)buffer.Capacity;

            if (!NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size)) return false;

            path = buffer.ToString(0, (int)Math.Min(size, (uint)buffer.Length));
            return !string.IsNullOrEmpty(path);
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static string TryGetName(IntPtr handle)
    {
        NameBuffer.Clear();
        var size = (uint)NameBuffer.Capacity;

        if (!NativeMethods.QueryFullProcessImageName(handle, 0, NameBuffer, ref size))
            return "unknown";

        var path = NameBuffer.ToString(0, (int)Math.Min(size, (uint)NameBuffer.Length));
        return string.IsNullOrEmpty(path) ? "unknown" : Path.GetFileNameWithoutExtension(path);
    }
}
