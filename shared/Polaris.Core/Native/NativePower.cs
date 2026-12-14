using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SmartPCManager.Native;

/// <summary>
/// 电源与系统控制：关机、重启、注销、锁屏、睡眠、休眠、取消关机、以管理员身份重启。
/// 全部通过 Advapi32 / User32 / PowrProf 原生 API 实现。
/// </summary>
public static class NativePower
{
    public static bool IsAdministrator() => NativeSystem.IsAdministrator();

    /// <summary>
    /// 执行系统控制动作。
    /// timeoutSeconds &gt; 0 时使用 InitiateSystemShutdownEx（系统会弹出倒计时提示，可被 AbortShutdown 取消）；
    /// = 0 时立即执行。
    /// </summary>
    public static bool Execute(PowerAction action, int timeoutSeconds, bool force, string? message, out string error)
    {
        error = string.Empty;

        try
        {
            switch (action)
            {
                case PowerAction.Lock:
                    if (NativeMethods.LockWorkStation()) return true;
                    error = Win32Error("LockWorkStation");
                    return false;

                case PowerAction.Sleep:
                    if (NativeMethods.SetSuspendState(false, false, false)) return true;
                    error = Win32Error("SetSuspendState(睡眠)");
                    return false;

                case PowerAction.Hibernate:
                    if (NativeMethods.SetSuspendState(true, false, false)) return true;
                    error = "休眠失败：可能未启用休眠（管理员执行 powercfg /h on 可开启）";
                    return false;

                case PowerAction.Logoff:
                    NativeSystem.EnablePrivilege("SeShutdownPrivilege");
                    if (NativeMethods.ExitWindowsEx(
                            NativeMethods.EWX_LOGOFF | (force ? NativeMethods.EWX_FORCE : 0u),
                            NativeMethods.SHTDN_REASON_PLANNED_APP))
                    {
                        return true;
                    }
                    error = Win32Error("ExitWindowsEx(注销)");
                    return false;

                case PowerAction.Shutdown:
                case PowerAction.Restart:
                    return ShutdownOrRestart(action == PowerAction.Restart, timeoutSeconds, force, message, out error);

                default:
                    error = "未知操作";
                    return false;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool ShutdownOrRestart(bool restart, int timeoutSeconds, bool force, string? message, out string error)
    {
        error = string.Empty;

        if (!NativeSystem.EnablePrivilege("SeShutdownPrivilege"))
        {
            error = "无法启用关机权限（SeShutdownPrivilege），请以管理员身份运行";
            return false;
        }

        if (timeoutSeconds > 0)
        {
            if (NativeMethods.InitiateSystemShutdownEx(
                    null, message, (uint)timeoutSeconds, force, restart,
                    NativeMethods.SHTDN_REASON_PLANNED_APP))
            {
                return true;
            }

            error = Win32Error("InitiateSystemShutdownEx");
            return false;
        }

        var flags = (restart ? NativeMethods.EWX_REBOOT : NativeMethods.EWX_SHUTDOWN)
                    | (force ? NativeMethods.EWX_FORCEIFHUNG : 0u);

        if (NativeMethods.ExitWindowsEx(flags, NativeMethods.SHTDN_REASON_PLANNED_APP)) return true;

        error = Win32Error("ExitWindowsEx");
        return false;
    }

    /// <summary>取消由 InitiateSystemShutdownEx 发起的倒计时关机。</summary>
    public static bool AbortShutdown(out string error)
    {
        error = string.Empty;
        NativeSystem.EnablePrivilege("SeShutdownPrivilege");

        if (NativeMethods.AbortSystemShutdown(null)) return true;

        error = Win32Error("AbortSystemShutdown");
        return false;
    }

    /// <summary>以管理员身份重新启动本程序（UAC 提权）。</summary>
    public static bool RunAsAdministrator(string exePath, out string error)
    {
        error = string.Empty;

        var info = new NativeMethods.SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.SHELLEXECUTEINFO>(),
            fMask = 0x00000040, // SEE_MASK_NOCLOSEPROCESS
            lpVerb = "runas",
            lpFile = exePath,
            lpParameters = null,
            lpDirectory = System.IO.Path.GetDirectoryName(exePath),
            nShow = 1
        };

        if (NativeMethods.ShellExecuteEx(ref info)) return true;

        error = Win32Error("ShellExecuteEx(runas)");
        return false;
    }

    private static string Win32Error(string api)
    {
        var code = Marshal.GetLastWin32Error();
        return $"{api} 失败（错误码 {code}：{new Win32Exception(code).Message}）";
    }
}
