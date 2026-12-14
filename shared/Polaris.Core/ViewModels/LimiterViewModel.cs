using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>
/// 资源限制页视图模型：规则增删启停、QoS 带宽开关、状态刷新。
/// 所有能力都通过 limiter 模块的命令入口调用，界面不直接触碰系统 API。
/// </summary>
public sealed class LimiterViewModel : ObservableObject
{
    private string _name = string.Empty;
    private int _targetTypeIndex;
    private string _processName = string.Empty;
    private string _domain = string.Empty;
    private double _cpuLimit;
    private int _priorityIndex;
    private int _affinityIndex;
    private double _bandwidthKbps;
    private bool _qosEnabled;
    private bool _removeQosOnExit = true;
    private string _statusMessage = "就绪";
    private string _resolvedIpsText = string.Empty;
    private bool _isBusy;

    public ObservableCollection<LimiterRuleStatus> Rules { get; } = new();

    /// <summary>「定时任务」卡片（只显示资源限制相关的定时动作）。</summary>
    public SchedulePanelViewModel Schedule { get; }

    public IReadOnlyList<string> TargetTypes { get; } = new[] { "进程", "网站" };
    public IReadOnlyList<string> PriorityOptions { get; } = new[] { "不调整", "正常", "低于正常", "空闲" };
    public IReadOnlyList<string> AffinityOptions { get; } =
        new[] { "不限制", "仅 1 个核", "前 2 核", "前 4 核", "前 8 核", "前一半核心" };

    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>0=进程 1=网站</summary>
    public int TargetTypeIndex
    {
        get => _targetTypeIndex;
        set
        {
            if (!SetProperty(ref _targetTypeIndex, value)) return;
            OnPropertyChanged(nameof(IsProcessTarget));
            OnPropertyChanged(nameof(IsWebsiteTarget));
        }
    }

    public bool IsProcessTarget => _targetTypeIndex == 0;
    public bool IsWebsiteTarget => _targetTypeIndex == 1;

    public string ProcessName { get => _processName; set => SetProperty(ref _processName, value); }
    public string Domain { get => _domain; set => SetProperty(ref _domain, value); }

    /// <summary>CPU 上限百分比，0 表示不限制。</summary>
    public double CpuLimit
    {
        get => _cpuLimit;
        set
        {
            if (!SetProperty(ref _cpuLimit, value)) return;
            OnPropertyChanged(nameof(CpuLimitHint));
        }
    }

    /// <summary>
    /// CPU 上限对应的核数提示。上限百分比按"整机总 CPU"计算（Windows 作业对象的原生语义），
    /// 4 逻辑核机器上 25% 才等于 1 个核；不写清楚很容易误以为"设 50%，单线程程序就只占半个核"。
    /// </summary>
    public string CpuLimitHint
    {
        get
        {
            var cores = Environment.ProcessorCount;

            if (_cpuLimit <= 0) return $"不限制（整机 {cores} 逻辑核）";

            var equivalent = _cpuLimit * cores / 100.0;
            return $"≈ {equivalent.ToString("0.#", CultureInfo.InvariantCulture)} 核（整机 {cores} 逻辑核）";
        }
    }

    /// <summary>0=不调整 1=正常 2=低于正常 3=空闲。</summary>
    public int PriorityIndex { get => _priorityIndex; set => SetProperty(ref _priorityIndex, value); }

    /// <summary>0=不限制，其余见 AffinityOptions。</summary>
    public int AffinityIndex { get => _affinityIndex; set => SetProperty(ref _affinityIndex, value); }

    /// <summary>出站带宽上限（Kbps），0 表示不限制。</summary>
    public double BandwidthKbps { get => _bandwidthKbps; set => SetProperty(ref _bandwidthKbps, value); }

    public bool QosEnabled
    {
        get => _qosEnabled;
        set
        {
            if (!SetProperty(ref _qosEnabled, value)) return;
            _ = SetQosEnabledAsync(value);
        }
    }

    public bool RemoveQosOnExit
    {
        get => _removeQosOnExit;
        set
        {
            if (!SetProperty(ref _removeQosOnExit, value)) return;
            SaveLimiterSettings();
        }
    }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string ResolvedIpsText { get => _resolvedIpsText; private set => SetProperty(ref _resolvedIpsText, value); }

    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

    public bool HasRules => Rules.Count > 0;

    public bool IsAdmin { get; } = NativePower.IsAdministrator();

    public string AdminText => IsAdmin
        ? "当前为管理员权限，QoS 带宽限速可用"
        : "当前为标准用户：CPU/优先级/亲和性可用，QoS 带宽限速需要管理员权限";

    public RelayCommand AddRuleCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ResolveDomainCommand { get; }
    public RelayCommand RemoveAllQosCommand { get; }
    public RelayCommand ReleaseAllCommand { get; }

    public LimiterViewModel()
    {
        AddRuleCommand = new RelayCommand(async () => await AddRuleAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
        ResolveDomainCommand = new RelayCommand(async () => await ResolveDomainAsync());
        RemoveAllQosCommand = new RelayCommand(async () => await RemoveAllQosAsync());
        ReleaseAllCommand = new RelayCommand(async () => await ReleaseAllAsync());

        Schedule = new SchedulePanelViewModel("limiter",
            () => Rules.Select(r => new RuleOption(r.RuleId, r.Name)).ToList());

        var config = AppServices.Config?.Current;
        if (config != null)
        {
            _qosEnabled = config.Limiter.QosEnabled;
            _removeQosOnExit = config.Limiter.RemoveQosOnExit;
        }
    }

    public async Task RefreshAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "list-rules", null, CancellationToken.None)
            .ConfigureAwait(true);

        if (result.Data is IReadOnlyList<LimiterRuleStatus> list)
        {
            Rules.Clear();
            foreach (var status in list) Rules.Add(status);
            OnPropertyChanged(nameof(HasRules));
            Schedule.RefreshRules();
        }
    }

    private async Task AddRuleAsync()
    {
        if (AppServices.Modules == null) return;

        var rule = new LimitRuleDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = Name?.Trim() ?? string.Empty,
            TargetType = IsWebsiteTarget ? "website" : "process",
            ProcessName = ProcessName?.Trim() ?? string.Empty,
            Domain = Domain?.Trim() ?? string.Empty,
            CpuLimitPercent = CpuLimit > 0 ? (int)Math.Clamp(CpuLimit, 1, 100) : null,
            Priority = PriorityIndex is >= 1 and <= 3 ? PriorityIndex - 1 : null,
            AffinityMask = BuildAffinityMask(AffinityIndex),
            BandwidthKbps = BandwidthKbps > 0 ? (int)Math.Clamp(BandwidthKbps, 8, 10_000_000) : null
        };

        var args = JsonSerializer.SerializeToElement(rule, ConfigManager.Options);

        IsBusy = true;
        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("limiter", "add-rule", args, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = result.Message;

            if (result.Success)
            {
                Name = string.Empty;
                ProcessName = string.Empty;
                Domain = string.Empty;
                CpuLimit = 0;
                BandwidthKbps = 0;
                PriorityIndex = 0;
                AffinityIndex = 0;
                ResolvedIpsText = string.Empty;
            }

            await RefreshAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RemoveRuleAsync(string? ruleId)
    {
        if (AppServices.Modules == null || string.IsNullOrWhiteSpace(ruleId)) return;

        var args = JsonSerializer.SerializeToElement(new { id = ruleId });

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "remove-rule", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    public async Task ToggleRuleAsync(string? ruleId)
    {
        if (AppServices.Modules == null || string.IsNullOrWhiteSpace(ruleId)) return;

        var current = FindStatus(ruleId);
        if (current == null) return;

        var args = JsonSerializer.SerializeToElement(new { id = ruleId, enabled = !current.Enabled });

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "toggle-rule", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task ResolveDomainAsync()
    {
        if (AppServices.Modules == null) return;

        if (string.IsNullOrWhiteSpace(Domain))
        {
            StatusMessage = "请先填写域名";
            return;
        }

        var args = JsonSerializer.SerializeToElement(new { domain = Domain.Trim() });

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "resolve-domain", args, CancellationToken.None)
            .ConfigureAwait(true);

        if (result.Success && result.Data is IReadOnlyList<string> ips)
        {
            ResolvedIpsText = $"解析结果：{string.Join(", ", ips)}";
        }
        else
        {
            ResolvedIpsText = string.Empty;
        }

        StatusMessage = result.Message;
    }

    private async Task SetQosEnabledAsync(bool enabled)
    {
        if (AppServices.Modules == null) return;

        var args = JsonSerializer.SerializeToElement(new { enabled });

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "set-qos-enabled", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;

        // 开启失败（例如没有管理员权限）时把开关恢复原状
        if (!result.Success && _qosEnabled != enabled)
        {
            _qosEnabled = !enabled;
            OnPropertyChanged(nameof(QosEnabled));
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    public async Task RemoveAllQosAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "remove-all-qos", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    public async Task ReleaseAllAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("limiter", "release-all", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    private LimiterRuleStatus? FindStatus(string ruleId)
    {
        foreach (var status in Rules)
        {
            if (string.Equals(status.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)) return status;
        }

        return null;
    }

    private void SaveLimiterSettings()
    {
        if (AppServices.Config == null) return;

        var edited = AppServices.Config.CloneCurrent();
        edited.Limiter.RemoveQosOnExit = _removeQosOnExit;
        AppServices.Config.Replace(edited, "更新资源限制设置");
        StatusMessage = "设置已保存";
    }

    /// <summary>把界面选项映射成亲和性掩码（仅主处理器组，最多 63 核）。</summary>
    private static long? BuildAffinityMask(int index)
    {
        var cores = Math.Clamp(Environment.ProcessorCount, 1, 63);

        return index switch
        {
            1 => 0b1,
            2 => 0b11,
            3 => 0b1111,
            4 => 0b1111_1111,
            5 => (1L << Math.Max(1, cores / 2)) - 1,
            _ => null
        };
    }
}
