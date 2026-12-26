using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

public sealed class CleanItemViewModel : ObservableObject
{
    private bool _isChecked;

    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool RequiresAdmin { get; init; }
    public bool IsCustom { get; init; }

    /// <summary>勾选状态变化通知（父视图模型据此刷新"已选 N 项"）。</summary>
    public event EventHandler<bool>? IsCheckedChanged;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) IsCheckedChanged?.Invoke(this, value);
        }
    }

    public string DisplayName => RequiresAdmin ? $"{Name}（需管理员权限）" : Name;
}

public sealed class ScanResultItem
{
    public string Name { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string CountText { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;
}

/// <summary>优化清理页视图模型：清理项勾选、参数设置、扫描/清理进度与结果日志。</summary>
public sealed class OptimizeViewModel : ObservableObject, IDisposable
{
    private readonly CleanerService _cleaner = new();
    private readonly IDisposable _progressSub;
    private CancellationTokenSource? _cts;

    private bool _isBusy;
    private bool _isIndeterminate;
    private double _progressPercent;
    private string _statusMessage = "就绪";
    private string _scanSummary = "尚未扫描";
    private string _searchText = string.Empty;
    private bool _hasScanned;

    // 优化参数（与配置一一对应，保存时写回）
    private bool _autoOptimize;
    private double _cpuThreshold;
    private double _memoryThreshold;
    private double _idleMinutes;
    private double _idleWorkingSetMb;
    private bool _killNotResponding;
    private bool _visualEffectsReduced;
    private bool _servicesOptimization;

    public ObservableCollection<CleanItemViewModel> CleanItems { get; } = new();

    /// <summary>按搜索关键字过滤后的清理项（界面绑定这个集合）。</summary>
    public ObservableCollection<CleanItemViewModel> FilteredCleanItems { get; } = new();

    public ObservableCollection<ScanResultItem> ScanResults { get; } = new();
    public ObservableCollection<string> OperationLogs { get; } = new();

    /// <summary>「定时任务」卡片（只显示 AI 优化相关的定时动作）。</summary>
    public SchedulePanelViewModel Schedule { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                ScanCommand.RaiseCanExecuteChanged();
                CleanCommand.RaiseCanExecuteChanged();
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

    /// <summary>进度百分比文本。</summary>
    public string ProgressPercentText => $"{_progressPercent:F0}%";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string ScanSummary { get => _scanSummary; private set => SetProperty(ref _scanSummary, value); }

    /// <summary>清理项搜索关键字。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) RebuildFilteredItems();
        }
    }

    /// <summary>已勾选数量提示。</summary>
    public string SelectedCountText
        => $"已勾选 {CleanItems.Count(i => i.IsChecked)} / {CleanItems.Count} 项";

    /// <summary>已勾选的清理项数量。</summary>
    public int SelectedCount => CleanItems.Count(i => i.IsChecked);

    /// <summary>
    /// 清理前的确认回调。视图模型不能直接弹对话框，由页面注入；
    /// 返回 false 表示用户取消。为空表示不确认。
    /// </summary>
    public Func<Task<bool>>? ConfirmCleanAsync { get; set; }

    public bool HasScanResults => ScanResults.Count > 0;
    public bool HasLogs => OperationLogs.Count > 0;

    /// <summary>是否已经完成过一次扫描（用于区分「还没扫描」与「扫描完没有可清理的文件」）。</summary>
    public bool HasScanned
    {
        get => _hasScanned;
        private set
        {
            if (SetProperty(ref _hasScanned, value))
            {
                OnPropertyChanged(nameof(ShowScanEmptyText));
                OnPropertyChanged(nameof(ShowScanCleanText));
            }
        }
    }

    /// <summary>显示「尚未扫描」提示。</summary>
    public bool ShowScanEmptyText => !HasScanResults && !_hasScanned;

    /// <summary>显示「扫描完成、没有可清理的文件」提示。</summary>
    public bool ShowScanCleanText => !HasScanResults && _hasScanned;

    public bool AutoOptimize { get => _autoOptimize; set => SetProperty(ref _autoOptimize, value); }
    public double CpuThreshold { get => _cpuThreshold; set => SetProperty(ref _cpuThreshold, value); }
    public double MemoryThreshold { get => _memoryThreshold; set => SetProperty(ref _memoryThreshold, value); }
    public double IdleMinutes { get => _idleMinutes; set => SetProperty(ref _idleMinutes, value); }
    public double IdleWorkingSetMb { get => _idleWorkingSetMb; set => SetProperty(ref _idleWorkingSetMb, value); }
    public bool KillNotResponding { get => _killNotResponding; set => SetProperty(ref _killNotResponding, value); }
    public bool VisualEffectsReduced { get => _visualEffectsReduced; set => SetProperty(ref _visualEffectsReduced, value); }
    public bool ServicesOptimization { get => _servicesOptimization; set => SetProperty(ref _servicesOptimization, value); }

    public RelayCommand ScanCommand { get; }
    public RelayCommand CleanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand ApplyVisualEffectsCommand { get; }
    public RelayCommand ApplyServicesCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public OptimizeViewModel()
    {
        ScanCommand = new RelayCommand(async () => await ScanAsync(), () => !IsBusy);
        CleanCommand = new RelayCommand(async () => await CleanAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        SaveSettingsCommand = new RelayCommand(async () => await SaveSettingsAsync());
        ApplyVisualEffectsCommand = new RelayCommand(async () => await ApplyVisualEffectsAsync());
        ApplyServicesCommand = new RelayCommand(async () => await ApplyServicesAsync());
        SelectAllCommand = new RelayCommand(() => SetAllChecked(true));
        SelectNoneCommand = new RelayCommand(() => SetAllChecked(false));
        ClearLogsCommand = new RelayCommand(() =>
        {
            OperationLogs.Clear();
            OnPropertyChanged(nameof(HasLogs));
        });

        _progressSub = AppServices.Events.Subscribe<ProgressReport>(r =>
        {
            // 只认优化模块自己的进度
            if (r.ModuleId != "optimization") return;

            AppServices.RunOnUi(() =>
            {
                ProgressPercent = r.Percent;
                StatusMessage = r.Message;
                IsIndeterminate = false;
            });
        });

        Schedule = new SchedulePanelViewModel("optimization");

        LoadFromConfig();
    }

    private void SetAllChecked(bool isChecked)
    {
        foreach (var item in CleanItems) item.IsChecked = isChecked;
        OnPropertyChanged(nameof(SelectedCountText));
    }

    private void RebuildFilteredItems()
    {
        FilteredCleanItems.Clear();

        var keyword = _searchText?.Trim() ?? string.Empty;
        foreach (var item in CleanItems)
        {
            if (keyword.Length == 0 ||
                item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCleanItems.Add(item);
            }
        }
    }

    private void LoadFromConfig()
    {
        var config = AppServices.Config?.Current;
        if (config == null) return;

        var enabledIds = new HashSet<string>(config.Cleaner.EnabledItemIds, StringComparer.OrdinalIgnoreCase);
        var builtinIds = new HashSet<string>(CleanerService.BuiltinItems.Select(i => i.Id), StringComparer.OrdinalIgnoreCase);

        CleanItems.Clear();
        foreach (var item in _cleaner.GetAllItems(config))
        {
            var vm = new CleanItemViewModel
            {
                Id = item.Id,
                Name = item.Name,
                Description = item.Description,
                RequiresAdmin = item.RequiresAdmin,
                IsCustom = !builtinIds.Contains(item.Id),
                IsChecked = builtinIds.Contains(item.Id) ? enabledIds.Contains(item.Id) : item.Enabled
            };

            vm.IsCheckedChanged += (_, _) => OnPropertyChanged(nameof(SelectedCountText));
            CleanItems.Add(vm);
        }

        RebuildFilteredItems();
        OnPropertyChanged(nameof(SelectedCountText));

        var opt = config.Optimization;
        AutoOptimize = opt.AutoOptimizeEnabled;
        CpuThreshold = opt.CpuThresholdPercent;
        MemoryThreshold = opt.MemoryThresholdPercent;
        IdleMinutes = opt.IdleProcessMinutes;
        IdleWorkingSetMb = opt.IdleProcessMinWorkingSetMb;
        KillNotResponding = opt.KillNotResponding;
        VisualEffectsReduced = opt.VisualEffectsReduced;
        ServicesOptimization = opt.ServicesOptimizationEnabled;
    }

    private async Task ScanAsync()
    {
        if (AppServices.Modules == null) return;
        BeginOperation("正在扫描垃圾文件…");

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("optimization", "scan-junk", null, _cts!.Token)
                .ConfigureAwait(true);

            ScanResults.Clear();
            OnPropertyChanged(nameof(HasScanResults));
            OnPropertyChanged(nameof(ShowScanEmptyText));
            OnPropertyChanged(nameof(ShowScanCleanText));

            var cancelled = _cts?.IsCancellationRequested == true;

            if (result.Success && result.Data is CleanScanResult scan)
            {
                foreach (var item in scan.Items.OrderByDescending(i => i.TotalBytes))
                {
                    ScanResults.Add(new ScanResultItem
                    {
                        Name = item.Name,
                        SizeText = $"{item.TotalMb:F1} MB",
                        CountText = $"{item.FileCount} 个文件",
                        Error = item.Error ?? string.Empty
                    });
                }

                OnPropertyChanged(nameof(HasScanResults));
                OnPropertyChanged(nameof(ShowScanEmptyText));
                OnPropertyChanged(nameof(ShowScanCleanText));

                HasScanned = true;
                ScanSummary = scan.TotalFiles == 0
                    ? "扫描完成，没有可清理的文件"
                    : $"共 {scan.TotalFiles} 个文件，约 {scan.TotalMb:F1} MB";

                StatusMessage = result.Message;
                AddLog($"扫描完成：{result.Message}");
            }
            else if (cancelled)
            {
                // 取消后上一轮的结果已经作废：不能留着旧数据让用户以为扫描成功了
                HasScanned = false;
                ScanSummary = "扫描已取消";
                StatusMessage = "已取消扫描";
                AddLog("扫描已取消");
            }
            else
            {
                HasScanned = false;
                ScanSummary = $"扫描未完成：{result.Message}";
                StatusMessage = result.Message;
                AddLog($"扫描失败：{result.Message}");
            }
        }
        catch (Exception ex)
        {
            HasScanned = false;
            ScanSummary = $"扫描未完成：{ex.Message}";
            StatusMessage = $"扫描失败：{ex.Message}";
            AddLog($"扫描失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task CleanAsync()
    {
        if (AppServices.Modules == null) return;

        var selected = CleanItems.Where(i => i.IsChecked).Select(i => i.Id).ToArray();
        if (selected.Length == 0)
        {
            StatusMessage = "请至少勾选一个清理项";
            return;
        }

        // 删除文件不可恢复：交给页面弹一次确认（可在「设置」里关掉）
        if (ConfirmCleanAsync != null && !await ConfirmCleanAsync())
        {
            StatusMessage = "已取消清理";
            return;
        }

        BeginOperation("正在清理…");

        try
        {
            var args = JsonSerializer.SerializeToElement(new { items = selected });
            var result = await AppServices.Modules
                .DispatchAsync("optimization", "clean", args, _cts!.Token)
                .ConfigureAwait(true);

            if (result.Data is CleanResult clean)
            {
                foreach (var item in clean.Items)
                {
                    AddLog($"{item.Name}：删除 {item.DeletedFiles} 个文件，释放 {item.FreedMb:F1} MB" +
                           (item.FailedFiles > 0 ? $"，失败 {item.FailedFiles} 个" : string.Empty) +
                           (item.Error != null ? $"（{item.Error}）" : string.Empty));
                }
            }

            var cancelled = _cts?.IsCancellationRequested == true;

            if (!result.Success && cancelled)
            {
                StatusMessage = "已取消清理";
                AddLog("清理已取消");
            }
            else if (result.Success)
            {
                StatusMessage = result.Message;
                AddLog($"清理完成：{result.Message}");

                // 清理后旧的扫描结果已经过期：留着会让用户以为这些文件还在
                ScanResults.Clear();
                HasScanned = false;
                OnPropertyChanged(nameof(HasScanResults));
                ScanSummary = "清理完成，重新扫描可查看剩余文件";
            }
            else
            {
                StatusMessage = result.Message;
                AddLog($"清理未完成：{result.Message}");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"清理失败：{ex.Message}";
            AddLog($"清理失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task SaveSettingsAsync()
    {
        if (AppServices.Config == null) return;

        // 越界的输入先收回到合法范围并写回界面：否则界面上显示的数字和实际生效的不一样
        CpuThreshold = Math.Clamp(CpuThreshold, 10, 100);
        MemoryThreshold = Math.Clamp(MemoryThreshold, 10, 100);
        IdleMinutes = Math.Clamp(IdleMinutes, 1, 1440);
        IdleWorkingSetMb = Math.Clamp(IdleWorkingSetMb, 0, 10240);

        var saved = AppServices.Config.Current.Optimization;
        var visualChanged = VisualEffectsReduced != saved.VisualEffectsReduced;
        var servicesChanged = ServicesOptimization != saved.ServicesOptimizationEnabled;

        var edited = AppServices.Config.CloneCurrent();

        edited.Cleaner.EnabledItemIds = CleanItems.Where(i => i.IsChecked && !i.IsCustom).Select(i => i.Id).ToList();
        foreach (var custom in edited.CustomCleanItems)
        {
            var vm = CleanItems.FirstOrDefault(i => i.Id == custom.Id);
            if (vm != null) custom.Enabled = vm.IsChecked;
        }

        var opt = edited.Optimization;
        opt.AutoOptimizeEnabled = AutoOptimize;
        opt.CpuThresholdPercent = (int)CpuThreshold;
        opt.MemoryThresholdPercent = (int)MemoryThreshold;
        opt.IdleProcessMinutes = (int)IdleMinutes;
        opt.IdleProcessMinWorkingSetMb = (int)IdleWorkingSetMb;
        opt.KillNotResponding = KillNotResponding;
        opt.VisualEffectsReduced = VisualEffectsReduced;
        opt.ServicesOptimizationEnabled = ServicesOptimization;

        try
        {
            AppServices.Config.Replace(edited, "优化与清理设置已保存");
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败：{ex.Message}";
            AddLog($"保存失败：{ex.Message}");
            return;
        }

        var notes = new List<string> { "设置已保存" };

        // 「精简视觉效果」「停止后台服务」这两个开关，点了保存就该生效：
        // 以前保存后还要再点一次「立即应用」，而提示文字写的却是"保存后生效"。
        // 「立即应用」按钮保留，用于不改开关直接重新套用。
        if (visualChanged && AppServices.Modules != null)
        {
            var result = await DispatchTweakAsync("set-visual-effects", new { reduce = VisualEffectsReduced })
                .ConfigureAwait(true);

            AddLog($"视觉效果：{result.Message}");
            if (!result.Success) notes.Add($"视觉效果未生效：{result.Message}");
        }

        if (servicesChanged && AppServices.Modules != null)
        {
            var result = await DispatchTweakAsync("set-services-optimization", new { enable = ServicesOptimization })
                .ConfigureAwait(true);

            AddLog($"后台服务：{result.Message}");
            if (!result.Success) notes.Add($"后台服务未生效：{result.Message}");
        }

        StatusMessage = notes.Count == 1 ? "设置已保存并立即生效" : string.Join("；", notes);
        AddLog("设置已保存");
    }

    private Task<CommandResult> DispatchTweakAsync(string command, object args)
    {
        var element = JsonSerializer.SerializeToElement(args);
        return AppServices.Modules!.DispatchAsync("optimization", command, element, CancellationToken.None);
    }

    private async Task ApplyVisualEffectsAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await DispatchTweakAsync("set-visual-effects", new { reduce = VisualEffectsReduced })
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"视觉效果：{result.Message}");
    }

    private async Task ApplyServicesAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await DispatchTweakAsync("set-services-optimization", new { enable = ServicesOptimization })
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"后台服务：{result.Message}");
    }

    private void BeginOperation(string message)
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        StatusMessage = message;
    }

    private void EndOperation()
    {
        IsBusy = false;
        IsIndeterminate = false;
        _cts?.Dispose();
        _cts = null;
    }

    private void Cancel()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        StatusMessage = "正在取消…";
    }

    private void AddLog(string message)
        => AppServices.RunOnUi(() =>
        {
            OperationLogs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            while (OperationLogs.Count > 200) OperationLogs.RemoveAt(OperationLogs.Count - 1);
            OnPropertyChanged(nameof(HasLogs));
        });

    public void Dispose()
    {
        _progressSub.Dispose();
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
    }
}
