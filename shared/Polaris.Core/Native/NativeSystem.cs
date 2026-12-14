using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SmartPCManager.Native;

/// <summary>系统控制动作。</summary>
public enum PowerAction
{
    Shutdown,
    Restart,
    Logoff,
    Hibernate,
    Sleep,
    Lock
}

/// <summary>系统级通用能力：权限、CPU 时间片、磁盘空间、卷序列号。</summary>
public static class NativeSystem
{
    /// <summary>当前进程是否以管理员身份运行（TokenElevation）。</summary>
    public static bool IsAdministrator()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_QUERY, out var token))
            return false;

        try
        {
            return NativeMethods.GetTokenInformation(
                       token, NativeMethods.TokenElevation, out var elevated, sizeof(int), out _)
                   && elevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    /// <summary>为当前进程启用指定特权（如 SeShutdownPrivilege / SeIncreaseQuotaPrivilege）。</summary>
    public static bool EnablePrivilege(string privilegeName)
    {
        if (!NativeMethods.OpenProcessToken(
                NativeMethods.GetCurrentProcess(),
                NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY,
                out var token))
        {
            return false;
        }

        try
        {
            if (!NativeMethods.LookupPrivilegeValue(null, privilegeName, out var luid)) return false;

            var tp = new NativeMethods.TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = NativeMethods.SE_PRIVILEGE_ENABLED
            };

            if (!NativeMethods.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                return false;

            // AdjustTokenPrivileges 即使返回 true，也可能未分配全部权限，需检查 GetLastError
            return Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    /// <summary>获取系统 CPU 时间片（idle / kernel / user，kernel 含 idle）。</summary>
    public static (ulong Idle, ulong Kernel, ulong User) GetSystemTimes()
    {
        if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetSystemTimes 调用失败");

        return (idle.ToUInt64(), kernel.ToUInt64(), user.ToUInt64());
    }

    /// <summary>获取磁盘空间（字节）。</summary>
    public static bool TryGetDiskSpace(string rootPath, out ulong freeToCaller, out ulong total, out ulong totalFree)
        => NativeMethods.GetDiskFreeSpaceEx(rootPath, out freeToCaller, out total, out totalFree);

    /// <summary>获取卷序列号（用于生成稳定的设备标识）。</summary>
    public static uint GetVolumeSerial(string rootPath)
    {
        return NativeMethods.GetVolumeInformation(
            rootPath, null, 0, out var serial, out _, out _, null, 0)
            ? serial
            : 0;
    }

    /// <summary>系统盘根目录，例如 C:\</summary>
    public static string GetSystemDriveRoot()
    {
        var sysDir = Environment.SystemDirectory; // C:\Windows\System32
        return Path.GetPathRoot(sysDir) ?? "C:\\";
    }
}

/// <summary>
/// 磁盘繁忙度探针，两级通道：
/// 1. IOCTL_DISK_PERFORMANCE_INFO —— 需要管理员权限，精确到单块物理盘；
/// 2. PDH 性能计数器 \PhysicalDisk(_Total)\% Disk Time —— 标准用户可读，覆盖全部磁盘。
/// 两条通道都拿不到时 TryOpen 返回 false，界面显示"未知"。
/// </summary>
public sealed class DiskPerformanceProbe : IDisposable
{
    private const string PdhCounterPath = @"\PhysicalDisk(_Total)\% Disk Time";

    private IntPtr _handle = NativeMethods.InvalidHandleValue;
    private NativeMethods.DISK_PERFORMANCE _last;
    private bool _hasLast;
    private bool _ioctlFailed;

    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhCounter = IntPtr.Zero;
    private bool _pdhTried;
    private volatile bool _pdhReady;   // 句柄写完后才置 true，供采样线程安全读取
    private int _pdhInitStarted;

    /// <summary>是否已建立可用的采样通道。</summary>
    public bool IsOpen => _handle != NativeMethods.InvalidHandleValue || _pdhReady;

    /// <summary>当前是否退化为 PDH 通道（标准用户下常见）。</summary>
    public bool IsUsingPerformanceCounter
        => _handle == NativeMethods.InvalidHandleValue && _pdhReady;

    /// <summary>
    /// 打开 IOCTL 设备句柄（需要管理员权限）。
    /// 注意：这里不再同步降级到 PDH——PDH 首次初始化实测要 5 秒左右，
    /// 放在启动路径上会卡住整个程序，改由 <see cref="SampleBusyPercent"/> 异步完成。
    /// </summary>
    public bool TryOpen(int physicalDriveIndex = 0)
    {
        if (_handle != NativeMethods.InvalidHandleValue) return true;

        var path = $@"\\.\PhysicalDrive{physicalDriveIndex}";

        // 先尝试只读，失败再尝试零权限（不同系统对 IOCTL 的访问要求不一致）
        foreach (var access in new[] { NativeMethods.GENERIC_READ, 0u })
        {
            var h = NativeMethods.CreateFile(
                path,
                access,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (h != NativeMethods.InvalidHandleValue)
            {
                _handle = h;
                return true;
            }
        }

        // IOCTL 需要管理员权限；标准用户由 SampleBusyPercent 异步降级到 PDH 性能计数器
        return false;
    }

    private bool TryOpenPdh()
    {
        if (_pdhTried) return _pdhCounter != IntPtr.Zero;
        _pdhTried = true;

        try
        {
            if (NativeMethods.PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) != 0)
            {
                _pdhQuery = IntPtr.Zero;
                return false;
            }

            // 用英文计数器名，避免中文系统上本地化名称导致找不到计数器
            if (NativeMethods.PdhAddEnglishCounter(_pdhQuery, PdhCounterPath, IntPtr.Zero, out _pdhCounter) != 0)
            {
                _pdhCounter = IntPtr.Zero;
                NativeMethods.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                return false;
            }

            NativeMethods.PdhCollectQueryData(_pdhQuery); // 首次采样，建立计数器基准
            return true;
        }
        catch (Exception)
        {
            // pdh.dll 缺失或计数器被禁用：保持关闭，界面显示"未知"
            _pdhQuery = IntPtr.Zero;
            _pdhCounter = IntPtr.Zero;
            return false;
        }
    }

    /// <summary>返回 0~100 的繁忙百分比；通道未就绪、首次采样或失败时返回 null。</summary>
    public double? SampleBusyPercent()
    {
        // 优先 IOCTL（需要管理员权限）
        if (_handle != NativeMethods.InvalidHandleValue)
        {
            var value = SampleIoctl();
            if (!_ioctlFailed) return value; // 成功，或"首次采样尚无基准"

            // 标准用户可以用零权限打开设备句柄，但 IOCTL 会被拒绝。
            // 这时必须放弃 IOCTL 通道，否则永远拿不到数据、也不会降级到 PDH。
            NativeMethods.CloseHandle(_handle);
            _handle = NativeMethods.InvalidHandleValue;
        }

        // 降级：PDH 性能计数器（标准用户可读）
        if (!_pdhReady)
        {
            // PDH 首次调用要初始化性能计数器子系统（实测 5 秒左右），
            // 放到后台线程做，采样循环绝不阻塞；就绪前界面显示"未知"。
            StartPdhInitAsync();
            return null;
        }

        return SamplePdh();
    }

    private void StartPdhInitAsync()
    {
        if (Interlocked.Exchange(ref _pdhInitStarted, 1) == 1) return;

        Task.Run(() =>
        {
            try
            {
                if (TryOpenPdh()) _pdhReady = true;
            }
            catch
            {
                // 保持未就绪，界面显示"未知"
            }
        });
    }

    private double? SampleIoctl()
    {
        if (!NativeMethods.DeviceIoControl(
                _handle,
                NativeMethods.IOCTL_DISK_PERFORMANCE_INFO,
                IntPtr.Zero, 0,
                out var current,
                (uint)Marshal.SizeOf<NativeMethods.DISK_PERFORMANCE>(),
                out _,
                IntPtr.Zero))
        {
            _ioctlFailed = true;
            return null;
        }

        if (!_hasLast)
        {
            _last = current;
            _hasLast = true;
            return null;
        }

        var read = current.ReadTime - _last.ReadTime;
        var write = current.WriteTime - _last.WriteTime;
        var idle = current.IdleTime - _last.IdleTime;
        _last = current;

        var total = read + write + idle;
        if (total == 0) return 0;

        var busy = (read + write) * 100.0 / total;
        return Math.Clamp(busy, 0, 100);
    }

    private double? SamplePdh()
    {
        try
        {
            if (NativeMethods.PdhCollectQueryData(_pdhQuery) != 0) return null;

            if (NativeMethods.PdhGetFormattedCounterValue(
                    _pdhCounter, NativeMethods.PDH_FMT_DOUBLE, out _, out var value) != 0)
            {
                return null;
            }

            // CStatus 非 0 表示计数器当前无效（例如刚启动、磁盘被移除）
            if (value.CStatus != 0) return null;

            return Math.Clamp(value.DoubleValue, 0, 100);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_handle != NativeMethods.InvalidHandleValue)
        {
            NativeMethods.CloseHandle(_handle);
            _handle = NativeMethods.InvalidHandleValue;
        }

        if (_pdhQuery != IntPtr.Zero)
        {
            try { NativeMethods.PdhCloseQuery(_pdhQuery); } catch { /* 忽略 */ }
            _pdhQuery = IntPtr.Zero;
            _pdhCounter = IntPtr.Zero;
        }
    }
}
