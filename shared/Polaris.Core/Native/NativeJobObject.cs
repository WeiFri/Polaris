using System;
using System.Runtime.InteropServices;

namespace SmartPCManager.Native;

/// <summary>
/// CPU 速率限制作业对象（Job Object）。
///
/// 关键语义（务必了解）：
/// - 作业的 CPU 硬上限对**作业内所有进程共享**，不是每个进程各享一份额度；
/// - 进程一旦加入作业就无法移出，"解除限制"的做法是把速率控制标志清零（ClearRateControl）；
/// - 作业句柄关闭后，只要还有进程在作业里，作业对象仍然存活且限制继续生效，
///   因此本程序退出前应主动调用 <see cref="ClearRateControl"/> 解除限制；
/// - Windows 8+ 支持嵌套作业，对已在其他作业中的进程也能再次加入。
/// </summary>
public sealed class CpuRateJob : IDisposable
{
    private IntPtr _handle;

    public string Name { get; }

    public bool IsValid => _handle != IntPtr.Zero;

    /// <summary>最近一次失败的原因（Win32 错误文本），成功时为 null。</summary>
    public string? LastError { get; private set; }

    public CpuRateJob(string name)
    {
        Name = name;
        _handle = NativeMethods.CreateJobObject(IntPtr.Zero, name);

        if (_handle == IntPtr.Zero)
        {
            LastError = Describe(Marshal.GetLastWin32Error());
        }
    }

    /// <summary>设置 CPU 硬上限（百分比 1-100，作业内所有进程共享）。</summary>
    public bool SetHardCapPercent(int percent)
    {
        if (!IsValid) return false;

        var clamped = Math.Clamp(percent, 1, 100);
        var info = new NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            ControlFlags = NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE
                           | NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
            CpuRate = (uint)(clamped * 100)
        };

        return SetInfo(info);
    }

    /// <summary>关闭速率控制（相当于"解除限制"，进程本身不受影响）。</summary>
    public bool ClearRateControl()
    {
        if (!IsValid) return false;

        var info = new NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            ControlFlags = 0,
            CpuRate = 0
        };

        return SetInfo(info);
    }

    /// <summary>把进程加入作业。已在作业中时返回 true。</summary>
    public bool TryAssign(int pid)
    {
        if (!IsValid) return false;

        var process = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_SET_QUOTA | NativeMethods.PROCESS_TERMINATE
            | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            false, pid);

        if (process == IntPtr.Zero)
        {
            LastError = $"无法打开进程 {pid}（权限不足或进程已退出）";
            return false;
        }

        try
        {
            if (NativeMethods.IsProcessInJob(process, _handle, out var already) && already) return true;

            if (NativeMethods.AssignProcessToJobObject(_handle, process)) return true;

            LastError = Describe(Marshal.GetLastWin32Error());
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    private bool SetInfo(NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info)
    {
        var size = (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>();
        var buffer = Marshal.AllocHGlobal((int)size);

        try
        {
            Marshal.StructureToPtr(info, buffer, false);

            if (NativeMethods.SetInformationJobObject(
                    _handle, NativeMethods.JobObjectCpuRateControlInformation, buffer, size))
            {
                LastError = null;
                return true;
            }

            LastError = Describe(Marshal.GetLastWin32Error());
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string Describe(int win32Error)
        => new System.ComponentModel.Win32Exception(win32Error).Message;

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;

        // 注意：只关闭句柄，不终止作业内进程
        NativeMethods.CloseHandle(_handle);
        _handle = IntPtr.Zero;
    }
}
