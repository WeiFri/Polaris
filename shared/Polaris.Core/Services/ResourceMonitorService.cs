using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

public sealed record DiskStatus(string Name, string RootPath, ulong TotalBytes, ulong FreeBytes)
{
    public ulong UsedBytes => TotalBytes - FreeBytes;
    public double UsedPercent => TotalBytes == 0 ? 0 : UsedBytes * 100.0 / TotalBytes;
    public double TotalGb => TotalBytes / 1073741824.0;
    public double FreeGb => FreeBytes / 1073741824.0;
}

public sealed record ProcessSnapshot(
    int Pid,
    string Name,
    long WorkingSetBytes,
    double CpuPercent,
    bool Responding,
    DateTime? StartTime,
    int SessionId,
    bool HasWindow)
{
    public double WorkingSetMb => WorkingSetBytes / 1048576.0;
}

public sealed record ResourceSnapshot(
    DateTime Timestamp,
    double CpuPercent,
    MemoryStatus Memory,
    IReadOnlyList<DiskStatus> Disks,
    double? DiskBusyPercent,
    int ProcessCount,
    IReadOnlyList<ProcessSnapshot> Processes)
{
    /// <summary>系统盘（第一个固定磁盘）。</summary>
    public DiskStatus? SystemDisk => Disks.Count > 0 ? Disks[0] : null;

    /// <summary>本次采样自身耗时（毫秒），用于观察监控开销。</summary>
    public double SampleCostMs { get; init; }
}

/// <summary>
/// 资源监控服务。
///
/// 自身资源占用优化要点：
/// 1. 进程扫描走原生快路径（EnumProcesses + 最小权限句柄），不创建全量 Process 对象；
/// 2. 昂贵的元数据（启动时间、是否有窗口、是否无响应）按 PID 缓存，30 秒才刷新一次，
///    并且由后台线程采集——采样循环只读缓存，不会因为元数据刷新而卡顿；
/// 3. 磁盘列表缓存 30 秒，每 tick 只更新容量数值；
/// 4. 磁盘活动率优先 IOCTL，失败后由后台线程初始化 PDH（首次初始化实测约 5 秒），
///    采样循环不会因此阻塞，首帧数据可以立即上屏；
/// 5. 显式事件 + 订阅者计数：没有任何订阅者（界面未打开）时自动降频到 IdleSampleIntervalMs。
/// </summary>
public sealed class ResourceMonitorService : IDisposable
{
    private readonly ConfigManager _config;
    private readonly ILogSink _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly DiskPerformanceProbe _diskProbe = new();

    // 进程 CPU 采样基准（每次快路径扫描更新）
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> _procPrev = new();

    // 进程元数据缓存（慢路径，由后台线程写入，采样循环只读）
    private readonly ConcurrentDictionary<int, ProcessMeta> _meta = new();

    // 待采集元数据的 PID 队列：把慢路径彻底移出采样循环。
    // 有界 + 丢弃最旧：元数据线程卡在某个无响应窗口上时，队列不会无限增长；
    // 被丢掉的 PID 下一次扫描会重新排队（缓存里没有就会再写一次）。
    private readonly Channel<int> _metaChannel = Channel.CreateBounded<int>(
        new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;
    private DateTime _lastProcessScan = DateTime.MinValue;
    private DateTime _lastMetaRefresh = DateTime.MinValue;
    private DateTime _lastDriveRefresh = DateTime.MinValue;
    private IReadOnlyList<string> _driveRoots = Array.Empty<string>();
    private IReadOnlyList<ProcessSnapshot> _processes = Array.Empty<ProcessSnapshot>();
    private Task? _loop;
    private Task? _metaWorker;

    // 显式事件：用于统计订阅者数量，实现"无人订阅时降频"
    private EventHandler<ResourceSnapshot>? _snapshotHandler;
    private int _subscriberCount;

    public ResourceSnapshot? Latest { get; private set; }

    public event EventHandler<ResourceSnapshot> SnapshotAvailable
    {
        add
        {
            _snapshotHandler += value;
            Interlocked.Increment(ref _subscriberCount);
        }
        remove
        {
            _snapshotHandler -= value;
            Interlocked.Decrement(ref _subscriberCount);
        }
    }

    public ResourceMonitorService(ConfigManager config, ILogSink log)
    {
        _config = config;
        _log = log;
    }

    public void Start()
    {
        if (_loop != null) return;
        _diskProbe.TryOpen(0); // 无权限时保持关闭，磁盘活动率显示为"未知"
        _metaWorker = Task.Run(() => RunMetaWorkerAsync(_cts.Token));
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>
    /// 元数据后台采集线程：读取启动时间、窗口句柄、响应状态。
    /// 这些调用对每个进程都要开句柄、枚举窗口，首帧会阻塞数秒，因此不放在采样循环里。
    /// </summary>
    private async Task RunMetaWorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var pid in _metaChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    _meta[pid] = BuildMeta(pid);
                }
                catch
                {
                    // 进程可能已退出，忽略
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snapshot = Sample();
                Latest = snapshot;
                _snapshotHandler?.Invoke(this, snapshot);
            }
            catch (Exception ex)
            {
                _log.Error("Monitor", "资源采样失败", ex);
            }

            var monitor = _config.Current.Monitor;
            var hasSubscribers = Volatile.Read(ref _subscriberCount) > 0;
            var interval = hasSubscribers ? monitor.SampleIntervalMs : monitor.IdleSampleIntervalMs;

            try
            {
                await Task.Delay(Math.Max(250, interval), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private ResourceSnapshot Sample()
    {
        var sw = Stopwatch.StartNew();
        var now = DateTime.UtcNow;

        var cpu = SampleCpu();
        var memory = NativeMemory.GetStatus();
        var disks = SampleDisks(now);
        var busy = _diskProbe.SampleBusyPercent();

        var monitor = _config.Current.Monitor;
        if ((now - _lastProcessScan).TotalMilliseconds >= monitor.ProcessScanIntervalMs)
        {
            _processes = ScanProcesses(now);
            _lastProcessScan = now;
        }

        sw.Stop();
        return new ResourceSnapshot(now, cpu, memory, disks, busy, _processes.Count, _processes)
        {
            SampleCostMs = sw.Elapsed.TotalMilliseconds
        };
    }

    /// <summary>CPU 占用率 = 1 - idle / (kernel + user)，其中 kernel 含 idle。</summary>
    private double SampleCpu()
    {
        var (idle, kernel, user) = NativeSystem.GetSystemTimes();

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        var idleDelta = idle - _prevIdle;
        var kernelDelta = kernel - _prevKernel;
        var userDelta = user - _prevUser;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = kernelDelta + userDelta;
        if (total == 0) return 0;

        var busy = total - idleDelta;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    /// <summary>磁盘：根目录列表缓存，容量数值每 tick 刷新。</summary>
    private IReadOnlyList<DiskStatus> SampleDisks(DateTime now)
    {
        if ((now - _lastDriveRefresh).TotalSeconds >= Math.Max(5, _config.Current.Monitor.DriveRefreshSeconds)
            || _driveRoots.Count == 0)
        {
            _driveRoots = EnumerateFixedDriveRoots();
            _lastDriveRefresh = now;
        }

        var list = new List<DiskStatus>(_driveRoots.Count);
        foreach (var root in _driveRoots)
        {
            try
            {
                if (NativeSystem.TryGetDiskSpace(root, out _, out var total, out var totalFree))
                {
                    list.Add(new DiskStatus(root, root, total, totalFree));
                }
            }
            catch
            {
                // 跳过无法访问的磁盘
            }
        }

        return list;
    }

    private static IReadOnlyList<string> EnumerateFixedDriveRoots()
    {
        var roots = new List<string>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady) roots.Add(drive.RootDirectory.FullName);
                }
                catch
                {
                    // 忽略
                }
            }
        }
        catch
        {
            return roots;
        }

        // 保证系统盘排在第一位
        var sysRoot = NativeSystem.GetSystemDriveRoot();
        roots.Sort((a, b) =>
        {
            var aSys = a.Equals(sysRoot, StringComparison.OrdinalIgnoreCase);
            var bSys = b.Equals(sysRoot, StringComparison.OrdinalIgnoreCase);
            return aSys == bSys ? 0 : (aSys ? -1 : 1);
        });

        return roots;
    }

    /// <summary>
    /// 进程扫描：快路径（原生）拿 CPU/内存；元数据仅在刷新周期或遇到新 PID 时走慢路径。
    /// </summary>
    private IReadOnlyList<ProcessSnapshot> ScanProcesses(DateTime now)
    {
        var samples = NativeProcess.Sample();
        var logicalCores = Environment.ProcessorCount;
        var refreshMeta = (now - _lastMetaRefresh).TotalSeconds >= Math.Max(5, _config.Current.Monitor.MetadataRefreshSeconds);

        var list = new List<ProcessSnapshot>(samples.Count);
        var next = new Dictionary<int, (TimeSpan, DateTime)>(samples.Count);

        foreach (var s in samples)
        {
            var cpuPercent = 0d;

            if (_procPrev.TryGetValue(s.Pid, out var prev))
            {
                var elapsedMs = (now - prev.At).TotalMilliseconds;
                if (elapsedMs > 0)
                {
                    cpuPercent = (s.TotalProcessorTime - prev.Cpu).TotalMilliseconds
                                  / (elapsedMs * logicalCores) * 100.0;
                }
            }

            next[s.Pid] = (s.TotalProcessorTime, now);

            // 元数据走后台线程采集：这里只读缓存，缺失时先用保守默认值并排队。
            if (refreshMeta || !_meta.ContainsKey(s.Pid))
            {
                _metaChannel.Writer.TryWrite(s.Pid);
            }

            var meta = _meta.TryGetValue(s.Pid, out var cached) ? cached : ProcessMeta.Unknown;

            list.Add(new ProcessSnapshot(
                s.Pid,
                s.Name,
                s.WorkingSetBytes,
                Math.Clamp(cpuPercent, 0, 100),
                meta.Responding,
                meta.StartTime,
                meta.SessionId,
                meta.HasWindow));
        }

        // 清理已退出进程的缓存，避免字典无限增长
        if (refreshMeta)
        {
            var alive = new HashSet<int>(next.Keys);
            var dead = new List<int>();
            foreach (var key in _meta.Keys)
            {
                if (!alive.Contains(key)) dead.Add(key);
            }
            foreach (var key in dead) _meta.TryRemove(key, out _);
            _lastMetaRefresh = now;
        }

        _procPrev.Clear();
        foreach (var kv in next) _procPrev[kv.Key] = kv.Value;

        return list;
    }

    /// <summary>慢路径：读取启动时间、窗口句柄、响应状态（仅刷新周期调用）。</summary>
    private static ProcessMeta BuildMeta(int pid)
    {
        NativeProcess.TryGetSessionId(pid, out var sessionId);

        DateTime? startTime = null;
        var hasWindow = false;
        var responding = true;

        try
        {
            using var p = Process.GetProcessById(pid);

            try { startTime = p.StartTime; } catch { /* 无权限 */ }

            try { hasWindow = p.MainWindowHandle != IntPtr.Zero; } catch { /* 无权限 */ }

            // Responding 会向窗口发送消息，只对有窗口的进程查询，避免无谓开销
            if (hasWindow)
            {
                try { responding = p.Responding; } catch { responding = true; }
            }
        }
        catch
        {
            // 进程已退出或无权限
        }

        return new ProcessMeta(startTime, sessionId, hasWindow, responding);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _cts.Dispose();
        _diskProbe.Dispose();
    }

    private readonly record struct ProcessMeta(DateTime? StartTime, int SessionId, bool HasWindow, bool Responding)
    {
        /// <summary>
        /// 元数据尚未采集完成时的保守默认值。
        /// 假定"有窗口且在响应"，这样优化引擎既不会把它当成无响应进程，
        /// 也不会当成无窗口的后台闲置进程——未知的进程一律不作为终止候选。
        /// </summary>
        public static ProcessMeta Unknown => new(null, -1, true, true);
    }
}
