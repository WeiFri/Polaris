using System;
using System.Runtime.InteropServices;

namespace SmartPCManager.Native;

/// <summary>
/// 进程优先级与 CPU 亲和性设置（软性资源限制）。
/// 全部为即时生效、可原样恢复的操作，不写注册表。
/// </summary>
public static class NativeProcessLimits
{
    /// <summary>把进程优先级设为指定等级。</summary>
    public static bool TrySetPriority(int pid, uint priorityClass, out string? error)
    {
        var handle = Open(pid);
        if (handle == IntPtr.Zero)
        {
            error = $"无法打开进程 {pid}（权限不足或进程已退出）";
            return false;
        }

        try
        {
            if (NativeMethods.SetPriorityClass(handle, priorityClass))
            {
                error = null;
                return true;
            }

            error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    public static bool TryGetPriority(int pid, out uint priorityClass)
    {
        priorityClass = NativeMethods.NORMAL_PRIORITY_CLASS;

        var handle = Open(pid);
        if (handle == IntPtr.Zero) return false;

        try
        {
            return NativeMethods.GetPriorityClass(handle, out priorityClass);
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    /// <summary>
    /// 设置 CPU 亲和性掩码（仅作用于主处理器组，最多 64 核）。
    /// 超多核机器上只影响 group 0，这是 Win32 单掩码接口的固有限制。
    /// </summary>
    public static bool TrySetAffinity(int pid, long mask, out string? error)
    {
        if (mask <= 0)
        {
            error = "亲和性掩码必须大于 0";
            return false;
        }

        var handle = Open(pid);
        if (handle == IntPtr.Zero)
        {
            error = $"无法打开进程 {pid}（权限不足或进程已退出）";
            return false;
        }

        try
        {
            if (NativeMethods.SetProcessAffinityMask(handle, new IntPtr(mask)))
            {
                error = null;
                return true;
            }

            error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    public static bool TryGetAffinity(int pid, out long mask)
    {
        mask = 0;

        var handle = Open(pid);
        if (handle == IntPtr.Zero) return false;

        try
        {
            if (!NativeMethods.GetProcessAffinityMask(handle, out var processMask, out _)) return false;
            mask = processMask.ToInt64();
            return true;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static IntPtr Open(int pid)
        => NativeMethods.OpenProcess(
            NativeMethods.PROCESS_SET_INFORMATION | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            false, pid);
}
