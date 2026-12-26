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
/// 资源限制页视图模型：规则增删改、启停、QoS 带宽开关、状态刷新。
/// 所有能力都通过 limiter 模块的命令入口调用，界面不直接触碰系统 API。
/// </summary>
public sealed class LimiterViewModel : ObservableObject
{
    /// <summary>亲和性下拉项与对应掩码（按本机核数生成，选项与掩码一一对应）。</summary>
    private static readonly (string Label, long? Mask)[] AffinityChoices = BuildAffinityChoices();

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

    /// <summary>正在修改的规则 ID；为 null 表示表单处于"新增"状态。</summary>
    private string? _editingRuleId;

    /// <summary>编辑时规则原有的亲和性掩码（不在下拉列表里时，保存时沿用）。</summary>
    private long? _editingOriginalAffinity;

    public ObservableCollection<LimiterRuleStatus> Rules { get; } = new();

    /// <summary>「定时任务」卡片（只显示资源限制相关的定时动作）。</summary>
    public SchedulePanelViewModel Schedule { get; }

    public IReadOnlyList<string> TargetTypes { get; } = new[] { "进程", "网站" };
    public IReadOnlyList<string> PriorityOptions { get; } = new[] { "不调整", "正常", "低于正常", "空闲" };

    /// <summary>亲和性下拉项：按本机核数生成，不会出现"前 8 核"但机器只有 4 核这种选项。</summary>
    public IReadOnlyList<string> AffinityOptions { get; } = AffinityChoices.Select(c => c.Label).ToList();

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

    /// <summary>下拉索引，见 <see cref="AffinityOptions"/>。</summary>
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

    /// <summary>表单是否处于"修改规则"状态。</summary>
    public bool IsEditing => _editingRuleId != null;

    /// <summary>表单卡片标题。</summary>
    public string FormTitle => IsEditing ? "修改规则" : "新增规则";

    /// <summary>提交按钮上的文字。</summary>
    public string SubmitText => IsEditing ? "保存修改" : "添加规则";

    public bool IsAdmin { get; } = NativePower.IsAdministrator();

    public string AdminText => IsAdmin
        ? "当前为管理员权限，QoS 带宽限速可用"
        : "当前为标准用户：CPU/优先级/亲和性可用，QoS 带宽限速需要管理员权限";

    public RelayCommand SubmitRuleCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ResolveDomainCommand { get; }
    public RelayCommand RemoveAllQosCommand { get; }
    public RelayCommand ReleaseAllCommand { get; }
    public RelayCommand CancelEditCommand { get; }

    public LimiterViewModel()
    {
        SubmitRuleCommand = new RelayCommand(async () => await SubmitRuleAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
        ResolveDomainCommand = new RelayCommand(async () => await ResolveDomainAsync());
        RemoveAllQosCommand = new RelayCommand(async () => await RemoveAllQosAsync());
        ReleaseAllCommand = new RelayCommand(async () => await ReleaseAllAsync());
        CancelEditCommand = new RelayCommand(CancelEdit);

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
            SyncRules(list);
            Schedule.RefreshRules();
        }
    }

    /// <summary>
    /// 按规则 ID 就地同步列表：只替换内容变了的行。
    /// 页面每 5 秒轮询一次，整表清空重建会让按钮闪烁、滚动位置跳动。
    /// </summary>
    private void SyncRules(IReadOnlyList<LimiterRuleStatus> latest)
    {
        var incoming = new HashSet<string>(latest.Select(s => s.RuleId), StringComparer.OrdinalIgnoreCase);

        for (var i = Rules.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(Rules[i].RuleId)) Rules.RemoveAt(i);
        }

        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Rules.Count; i++) indexById[Rules[i].RuleId] = i;

        foreach (var status in latest)
        {
            if (indexById.TryGetValue(status.RuleId, out var index))
            {
                if (!string.Equals(Rules[index].Signature, status.Signature, StringComparison.Ordinal))
                {
                    Rules[index] = status;
                }
            }
            else
            {
                Rules.Add(status);
            }
        }

        OnPropertyChanged(nameof(HasRules));
    }

    /// <summary>规则有增删改后调用：刷新规则列表，并让定时任务里的规则名同步更新。</summary>
    private async Task RefreshAfterRuleChangeAsync()
    {
        await RefreshAsync().ConfigureAwait(true);
        await Schedule.RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>界面层（例如确认对话框打不开时）把原因写到状态栏。</summary>
    public void ReportStatus(string message) => StatusMessage = message;

    /// <summary>把一条规则载入表单，进入"修改规则"状态。规则 ID 保持不变，引用它的定时任务不会失效。</summary>
    public void BeginEdit(LimiterRuleStatus status)
    {
        _editingRuleId = status.RuleId;
        _editingOriginalAffinity = status.AffinityMask;

        Name = status.Name;
        TargetTypeIndex = string.Equals(status.TargetType, "website", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ProcessName = status.ProcessName;
        Domain = status.Domain;
        CpuLimit = status.CpuLimitPercent ?? 0;
        PriorityIndex = status.Priority is >= 0 and <= 2 ? status.Priority.Value + 1 : 0;
        BandwidthKbps = status.BandwidthKbps ?? 0;

        var affinityIndex = IndexOfMask(status.AffinityMask);
        AffinityIndex = affinityIndex >= 0 ? affinityIndex : 0;

        ResolvedIpsText = string.IsNullOrWhiteSpace(status.ResolvedIps)
            ? string.Empty
            : $"当前解析：{status.ResolvedIps}";

        StatusMessage = affinityIndex >= 0 || status.AffinityMask is null or <= 0
            ? $"正在修改规则「{status.Name}」，改完后点「保存修改」"
            : $"正在修改规则「{status.Name}」。它的亲和性掩码（0x{status.AffinityMask.Value:X}）不在下拉列表里，保持「不限制」则沿用原掩码";

        RaiseEditStateChanged();
    }

    /// <summary>放弃修改，回到"新增规则"状态。</summary>
    public void CancelEdit()
    {
        if (!IsEditing) return;

        _editingRuleId = null;
        _editingOriginalAffinity = null;
        ResetForm();
        StatusMessage = "已取消修改";
        RaiseEditStateChanged();
    }

    private void RaiseEditStateChanged()
    {
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(FormTitle));
        OnPropertyChanged(nameof(SubmitText));
    }

    private void ResetForm()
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

    private LimitRuleDefinition BuildRule()
    {
        var website = IsWebsiteTarget;

        // 网站规则只能限带宽：切到"网站"后表单会隐藏 CPU/优先级/亲和性，
        // 不能再把隐藏字段里的旧值带着提交（模块会拒绝）。
        var affinity = website ? null : MaskOf(AffinityIndex);

        // 编辑时若原掩码不在下拉列表里（表单停在"不限制"），沿用原掩码而不是把它丢掉
        if (!website && affinity == null && IsEditing && _editingOriginalAffinity is > 0)
        {
            affinity = _editingOriginalAffinity;
        }

        return new LimitRuleDefinition
        {
            Id = _editingRuleId ?? Guid.NewGuid().ToString("N"),
            Name = Name?.Trim() ?? string.Empty,
            TargetType = website ? "website" : "process",
            ProcessName = ProcessName?.Trim() ?? string.Empty,
            Domain = Domain?.Trim() ?? string.Empty,
            CpuLimitPercent = !website && CpuLimit > 0 ? (int)Math.Clamp(CpuLimit, 1, 100) : null,
            Priority = !website && PriorityIndex is >= 1 and <= 3 ? PriorityIndex - 1 : null,
            AffinityMask = affinity,
            BandwidthKbps = BandwidthKbps > 0 ? (int)Math.Clamp(BandwidthKbps, 8, 10_000_000) : null
        };
    }

    private async Task SubmitRuleAsync()
    {
        if (AppServices.Modules == null) return;

        var rule = BuildRule();
        var command = IsEditing ? "update-rule" : "add-rule";
        var args = JsonSerializer.SerializeToElement(rule, ConfigManager.Options);

        IsBusy = true;
        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("limiter", command, args, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = result.Message;

            if (result.Success)
            {
                // 修改成功后回到"新增"状态；失败时保留表单内容，方便改了再试
                _editingRuleId = null;
                _editingOriginalAffinity = null;
                ResetForm();
                RaiseEditStateChanged();
            }

            await RefreshAfterRuleChangeAsync().ConfigureAwait(true);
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

        // 正在修改的规则被删掉了：表单退回"新增"状态（先退，状态文字以删除结果为准）
        if (IsEditing && string.Equals(_editingRuleId, ruleId, StringComparison.OrdinalIgnoreCase)) CancelEdit();

        StatusMessage = result.Message;

        await RefreshAfterRuleChangeAsync().ConfigureAwait(true);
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

        try
        {
            var edited = AppServices.Config.CloneCurrent();
            edited.Limiter.RemoveQosOnExit = _removeQosOnExit;
            AppServices.Config.Replace(edited, "更新资源限制设置");
            StatusMessage = "设置已保存";
        }
        catch (Exception ex)
        {
            // 开关是在绑定里直接写配置的：抛异常会让界面报错，改为回弹开关并提示原因
            _removeQosOnExit = !_removeQosOnExit;
            OnPropertyChanged(nameof(RemoveQosOnExit));
            StatusMessage = $"保存失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 亲和性下拉项：按本机核数生成。
    /// 掩码超出本机核数时系统会直接拒绝套用，所以"前 8 核"这种选项在 4 核机器上根本不该出现；
    /// "前一半核心"与已有选项重复时（例如 8 核机器上等于"前 4 核"）也不再重复列出。
    /// </summary>
    private static (string Label, long? Mask)[] BuildAffinityChoices()
    {
        var cores = Math.Clamp(Environment.ProcessorCount, 1, 63);
        var list = new List<(string Label, long? Mask)> { ("不限制", null) };

        foreach (var n in new[] { 1, 2, 4, 8 })
        {
            if (n >= cores) continue;
            list.Add((n == 1 ? "仅 1 个核" : $"前 {n} 核", (1L << n) - 1));
        }

        var half = cores / 2;
        var halfMask = (1L << half) - 1;
        if (half >= 1 && list.All(c => c.Mask != halfMask))
        {
            list.Add(($"前一半核心（{half} 核）", halfMask));
        }

        return list.ToArray();
    }

    /// <summary>下拉索引 → 亲和性掩码（仅主处理器组，最多 63 核）。</summary>
    private static long? MaskOf(int index)
        => index >= 0 && index < AffinityChoices.Length ? AffinityChoices[index].Mask : null;

    /// <summary>亲和性掩码 → 下拉索引；不在列表里返回 -1。</summary>
    private static int IndexOfMask(long? mask)
    {
        for (var i = 0; i < AffinityChoices.Length; i++)
        {
            if (AffinityChoices[i].Mask == mask) return i;
        }

        return -1;
    }
}
