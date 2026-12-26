using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

public sealed class ModuleStateItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string StateText { get; set; } = string.Empty;
}

/// <summary>
/// 仪表盘首页视图模型：实时资源占用 + 一键优化 + 系统状态概览 + 模块状态 + 最近日志。
///
/// 自身开销优化：属性更新做量化处理（变化不足 0.5% 不触发 PropertyChanged），
/// 避免每秒多次刷新绑定、引起布局重算。
/// </summary>
public sealed class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly IDisposable _progressSub;
    private readonly IDisposable _stateSub;
    private readonly EventHandler<LogEntry> _logHandler;
    private readonly EventHandler<ResourceSnapshot> _snapshotHandler;
    private CancellationTokenSource? _cts;

    private double _cpuPercent;
    private double _memoryPercent;
    private double _diskPercent;
    private string _cpuText = "--";
    private string _memoryText = "--";
    private string _memoryFreeText = "--";
    private string _diskText = "--";
    private string _diskBusyText = "--";
    private int _processCount;
    private bool _isBusy;
    private bool _isIndeterminate;
    private double _progressPercent;
    private string _statusMessage = "就绪";
    private bool _autoOptimize;

    private int _healthScore = 100;
    private string _healthText = "优秀";
    private string _uptimeText = "--";
    private string _sampleCostText = "--";
    private string _lastOptimizeText = "尚未执行";
    private int _logFilterIndex;

    // 上一次写入界面的原始值：用于跳过"数值没变"的文本格式化与绑定刷新
    private double _lastCpuRaw = -1;
    private double _lastMemUsedGb = -1;
    private double _lastMemPercent = -1;
    private ulong _lastDiskUsedBytes = ulong.MaxValue;
    // 注意：初值必须与任何真实取值都不同，否则第一次快照会被"值没变"逻辑跳过。
    // double? 用 NaN 作哨兵：null != NaN 为真，且 NaN 与任何数值都不相等。
    private double? _lastDiskBusy = double.NaN;
    private int _lastProcessCount = -1;
    private long _lastSlowTextTick;
    private long _lastApplyTick;

    public ObservableCollection<ModuleStateItem> ModuleStates { get; } = new();

    /// <summary>全部最近日志（未过滤）。</summary>
    public ObservableCollection<LogEntry> RecentLogs { get; } = new();

    /// <summary>按级别过滤后的日志（界面绑定这个集合）。</summary>
    public ObservableCollection<LogEntry> FilteredLogs { get; } = new();

    /// <summary>快照已应用到界面属性后触发，供页面把数据推入迷你曲线。</summary>
    public event EventHandler<ResourceSnapshot>? SnapshotApplied;

    public double CpuPercent { get => _cpuPercent; private set => SetProperty(ref _cpuPercent, value); }
    public double MemoryPercent { get => _memoryPercent; private set => SetProperty(ref _memoryPercent, value); }
    public double DiskPercent { get => _diskPercent; private set => SetProperty(ref _diskPercent, value); }

    public string CpuText { get => _cpuText; private set => SetProperty(ref _cpuText, value); }
    public string MemoryText { get => _memoryText; private set => SetProperty(ref _memoryText, value); }

    /// <summary>可用内存提示（内存卡片底部）。</summary>
    public string MemoryFreeText { get => _memoryFreeText; private set => SetProperty(ref _memoryFreeText, value); }
    public string DiskText { get => _diskText; private set => SetProperty(ref _diskText, value); }
    public string DiskBusyText { get => _diskBusyText; private set => SetProperty(ref _diskBusyText, value); }

    public int ProcessCount { get => _processCount; private set => SetProperty(ref _processCount, value); }

    /// <summary>综合健康评分（0-100）。</summary>
    public int HealthScore { get => _healthScore; private set => SetProperty(ref _healthScore, value); }
    public string HealthText { get => _healthText; private set => SetProperty(ref _healthText, value); }

    public string UptimeText { get => _uptimeText; private set => SetProperty(ref _uptimeText, value); }
    public string SampleCostText { get => _sampleCostText; private set => SetProperty(ref _sampleCostText, value); }
    public string LastOptimizeText { get => _lastOptimizeText; private set => SetProperty(ref _lastOptimizeText, value); }

    public string OsVersionText { get; } = SystemInfo.OsDescription;
    public string PrivilegeText { get; } = NativeSystem.IsAdministrator() ? "管理员" : "标准用户";
    public string ModuleCountText { get; } = $"{AppServices.Modules?.Modules.Count ?? 0} 个";

    public bool HasLogs => FilteredLogs.Count > 0;

    /// <summary>日志级别过滤：0=全部 1=信息 2=警告 3=错误。</summary>
    public int SelectedLogFilterIndex
    {
        get => _logFilterIndex;
        set
        {
            if (SetProperty(ref _logFilterIndex, value)) RebuildFilteredLogs();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OptimizeCommand.RaiseCanExecuteChanged();
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (SetProperty(ref _progressPercent, value)) OnPropertyChanged(nameof(ProgressPercentText));
        }
    }

    /// <summary>进度百分比文本（进度条右侧显示）。</summary>
    public string ProgressPercentText => $"{_progressPercent:F0}%";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public bool AutoOptimize
    {
        get => _autoOptimize;
        set
        {
            if (!SetProperty(ref _autoOptimize, value)) return;
            _ = SetAutoModeAsync(value);
        }
    }

    public RelayCommand OptimizeCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public DashboardViewModel()
    {
        OptimizeCommand = new RelayCommand(async () => await OptimizeAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        ClearLogsCommand = new RelayCommand(ClearLogs);

        _autoOptimize = AppServices.Config?.Current.Optimization.AutoOptimizeEnabled ?? false;
        _lastOptimizeText = FormatLastOptimize(AppServices.Config?.Current.Optimization.LastOptimizeTime);

        // 实时资源快照（后台线程 → UI 线程）
        _snapshotHandler = (_, snapshot) => AppServices.RunOnUi(() => ApplySnapshot(snapshot));
        if (AppServices.Monitor != null)
        {
            AppServices.Monitor.SnapshotAvailable += _snapshotHandler;
            if (AppServices.Monitor.Latest != null) ApplySnapshot(AppServices.Monitor.Latest);
        }

        // 进度与模块状态
        _progressSub = AppServices.Events.Subscribe<ProgressReport>(r =>
        {
            // 只认优化模块的进度：别的模块（AI 修复等）的进度不该改写仪表盘的状态文字
            if (r.ModuleId != "optimization") return;

            AppServices.RunOnUi(() =>
            {
                ProgressPercent = r.Percent;
                StatusMessage = r.Message;
                IsIndeterminate = false;
            });
        });

        _stateSub = AppServices.Events.Subscribe<ModuleStateChangedEvent>(e => AppServices.RunOnUi(() =>
        {
            var item = ModuleStates.FirstOrDefault(m => m.Id == e.ModuleId);
            if (item != null) item.StateText = e.State.ToText();
        }));

        // 最近日志
        _logHandler = (_, entry) => AppServices.RunOnUi(() => AddLog(entry));
        AppServices.Log.EntryAdded += _logHandler;

        foreach (var entry in AppServices.Log.GetEntries().Reverse()) RecentLogs.Add(entry);
        RebuildFilteredLogs();
        RefreshModuleStates();
    }

    private void ApplySnapshot(ResourceSnapshot snapshot)
    {
        // 界面刷新节流：后台采样照常进行（云端状态、优化规则依赖它），
        // 但界面最多按 Monitor.UiRefreshIntervalMs 刷新一次。
        // 实测界面刷新（绑定更新 + 布局 + 渲染）是本程序最大的 CPU 开销来源。
        var nowTick = Environment.TickCount64;
        var uiInterval = AppServices.Config?.Current.Monitor.UiRefreshIntervalMs ?? 2000;
        if (_lastApplyTick != 0 && nowTick - _lastApplyTick < uiInterval) return;
        _lastApplyTick = nowTick;

        // 量化：变化不足 0.5% 时不触发属性通知，降低界面刷新开销
        SetQuantized(snapshot.CpuPercent, ref _cpuPercent, nameof(CpuPercent));
        SetQuantized(snapshot.Memory.UsedPercent, ref _memoryPercent, nameof(MemoryPercent));

        // 文本只在数值真的变了时才重新格式化：避免每秒分配字符串、触发绑定刷新与重排。
        // 判定阈值与显示精度（F1）一致，保证"跳过"时显示内容不会滞后。
        if (Math.Abs(snapshot.CpuPercent - _lastCpuRaw) >= 0.05)
        {
            _lastCpuRaw = snapshot.CpuPercent;
            CpuText = $"{snapshot.CpuPercent:F1}%";
        }

        if (Math.Abs(snapshot.Memory.UsedGb - _lastMemUsedGb) >= 0.05
            || Math.Abs(snapshot.Memory.UsedPercent - _lastMemPercent) >= 0.05)
        {
            _lastMemUsedGb = snapshot.Memory.UsedGb;
            _lastMemPercent = snapshot.Memory.UsedPercent;
            MemoryText = $"{snapshot.Memory.UsedGb:F1} / {snapshot.Memory.TotalGb:F1} GB（{snapshot.Memory.UsedPercent:F1}%）";
            MemoryFreeText = $"可用 {snapshot.Memory.AvailableGb:F1} GB";
        }

        var disk = snapshot.SystemDisk;
        if (disk != null)
        {
            SetQuantized(disk.UsedPercent, ref _diskPercent, nameof(DiskPercent));

            // 磁盘占用变化很慢，绝大多数 tick 都能跳过
            if (disk.UsedBytes != _lastDiskUsedBytes)
            {
                _lastDiskUsedBytes = disk.UsedBytes;
                DiskText = $"{disk.UsedBytes / 1073741824.0:F1} / {disk.TotalGb:F1} GB（{disk.UsedPercent:F1}%）";
            }
        }

        if (snapshot.DiskBusyPercent != _lastDiskBusy)
        {
            _lastDiskBusy = snapshot.DiskBusyPercent;
            DiskBusyText = snapshot.DiskBusyPercent is null
                ? "活动率：未知（无权限）"
                : $"活动率：{snapshot.DiskBusyPercent:F1}%";
        }

        if (snapshot.ProcessCount != _lastProcessCount)
        {
            _lastProcessCount = snapshot.ProcessCount;
            ProcessCount = snapshot.ProcessCount;
        }

        var score = ComputeHealth(snapshot.CpuPercent, snapshot.Memory.UsedPercent, _diskPercent);
        if (score != HealthScore)
        {
            HealthScore = score;
            HealthText = score >= 90 ? "优秀" : score >= 75 ? "良好" : score >= 60 ? "一般" : "较差";
        }

        // 开机时长每 10 秒刷新一次即可；采样耗时属于诊断信息，每 5 秒刷新一次
        if (nowTick - _lastSlowTextTick >= 5000)
        {
            _lastSlowTextTick = nowTick;
            UptimeText = FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));
            SampleCostText = $"{snapshot.SampleCostMs:F1} ms";
            LastOptimizeText = FormatLastOptimize(AppServices.Config?.Current.Optimization.LastOptimizeTime);
        }

        SnapshotApplied?.Invoke(this, snapshot);
    }

    private void SetQuantized(double value, ref double field, string propertyName)
    {
        if (Math.Abs(value - field) < 0.5) return;
        field = value;
        OnPropertyChanged(propertyName);
    }

    private static int ComputeHealth(double cpu, double memory, double disk)
    {
        var score = 100.0;
        score -= Math.Max(0, cpu - 50) * 0.4;
        score -= Math.Max(0, memory - 60) * 0.5;
        score -= Math.Max(0, disk - 75) * 0.6;
        return (int)Math.Clamp(score, 0, 100);
    }

    private static string FormatUptime(TimeSpan up)
    {
        if (up.TotalDays >= 1) return $"{(int)up.TotalDays} 天 {up.Hours} 小时";
        if (up.TotalHours >= 1) return $"{(int)up.TotalHours} 小时 {up.Minutes} 分钟";
        return $"{up.Minutes} 分钟";
    }

    private static string FormatLastOptimize(DateTime? time)
        => time == null ? "尚未执行" : time.Value.ToString("yyyy-MM-dd HH:mm:ss");

    private void AddLog(LogEntry entry)
    {
        RecentLogs.Insert(0, entry);
        while (RecentLogs.Count > 200) RecentLogs.RemoveAt(RecentLogs.Count - 1);

        if (!Matches(entry)) return;

        FilteredLogs.Insert(0, entry);
        while (FilteredLogs.Count > 50)
        {
            FilteredLogs.RemoveAt(FilteredLogs.Count - 1);
        }

        OnPropertyChanged(nameof(HasLogs));
    }

    private bool Matches(LogEntry entry) => _logFilterIndex switch
    {
        1 => entry.Level == LogLevel.Info,
        2 => entry.Level == LogLevel.Warn,
        3 => entry.Level == LogLevel.Error,
        _ => true
    };

    private void RebuildFilteredLogs()
    {
        FilteredLogs.Clear();
        foreach (var entry in RecentLogs.Where(Matches).Take(50)) FilteredLogs.Add(entry);
        OnPropertyChanged(nameof(HasLogs));
    }

    private void ClearLogs()
    {
        RecentLogs.Clear();
        FilteredLogs.Clear();
        AppServices.Log.Clear();
        OnPropertyChanged(nameof(HasLogs));
    }

    private void RefreshModuleStates()
    {
        ModuleStates.Clear();
        if (AppServices.Modules == null) return;

        foreach (var module in AppServices.Modules.Modules)
        {
            ModuleStates.Add(new ModuleStateItem
            {
                Id = module.Id,
                Name = module.Name,
                StateText = module.State.ToText()
            });
        }
    }

    private async Task OptimizeAsync()
    {
        if (AppServices.Modules == null) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        StatusMessage = "正在执行一键优化…";

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("optimization", "optimize", null, _cts.Token)
                .ConfigureAwait(true);

            // 用户主动取消不算失败：模块会把取消转成一条"操作已取消"的失败回执。
            // 如果取消请求发出时操作其实已经跑完（回执成功），仍然按完成显示。
            if (!result.Success && _cts?.IsCancellationRequested == true)
            {
                StatusMessage = "已取消优化";
            }
            else
            {
                StatusMessage = result.Success ? $"优化完成：{result.Message}" : $"优化失败：{result.Message}";
            }

            LastOptimizeText = FormatLastOptimize(AppServices.Config?.Current.Optimization.LastOptimizeTime);
        }
        catch (Exception ex)
        {
            StatusMessage = $"优化失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            IsIndeterminate = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Cancel()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        StatusMessage = "正在取消…";
    }

    private async Task SetAutoModeAsync(bool enabled)
    {
        if (AppServices.Modules == null) return;

        var args = JsonSerializer.SerializeToElement(new { enabled });
        var result = await AppServices.Modules
            .DispatchAsync("optimization", "set-auto-mode", args, CancellationToken.None)
            .ConfigureAwait(true);

        AppServices.RunOnUi(() =>
        {
            StatusMessage = result.Message;

            // 失败时把开关恢复原状，否则界面显示的和实际生效的不一致
            if (!result.Success && _autoOptimize != enabled)
            {
                _autoOptimize = !enabled;
                OnPropertyChanged(nameof(AutoOptimize));
            }
        });
    }

    public void Dispose()
    {
        if (AppServices.Monitor != null) AppServices.Monitor.SnapshotAvailable -= _snapshotHandler;
        AppServices.Log.EntryAdded -= _logHandler;
        _progressSub.Dispose();
        _stateSub.Dispose();
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
    }
}
