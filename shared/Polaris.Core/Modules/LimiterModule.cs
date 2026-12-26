using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.Modules;

/// <summary>
/// 模块 5：资源限制。
/// 对指定程序或网站限制 CPU 占用、进程优先级、CPU 亲和性与出站带宽。
///
/// 带宽限制依赖 Windows QoS 策略：需要管理员权限，且会写入系统 QoS 策略存储，
/// 因此默认关闭，需用户在界面上手动开启。默认存储被系统拒绝写入时，会自动改用
/// 临时存储（ActiveStore），规则状态里会注明"重启后需重新同步"。
/// </summary>
public sealed class LimiterModule : ModuleBase
{
    private LimiterService? _service;
    private CancellationTokenSource? _loopCts;
    private Task? _loop;

    /// <summary>上一次已同步的"资源限制"配置指纹（用于跳过与本模块无关的配置变更）。</summary>
    private string? _appliedFingerprint;

    public override string Id => "limiter";
    public override string Name => "资源限制";
    public override string Description => "限制指定程序或网站的 CPU、优先级、亲和性与出站带宽";
    public override ModuleCategory Category => ModuleCategory.Optimization;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("list-rules", "列出全部限制规则及运行状态"),
        ModuleCommand.Create("add-rule", "新增一条限制规则"),
        ModuleCommand.Create("update-rule", "修改一条已有限制规则（规则 ID 不变）"),
        ModuleCommand.Create("remove-rule", "删除一条限制规则"),
        ModuleCommand.Create("toggle-rule", "启用/停用一条限制规则"),
        ModuleCommand.Create("apply-now", "立即把规则套用到当前进程"),
        ModuleCommand.Create("resolve-domain", "解析域名对应的 IPv4 地址"),
        ModuleCommand.Create("set-qos-enabled", "开启/关闭 QoS 带宽限速", requiresAdmin: true),
        ModuleCommand.Create("remove-all-qos", "移除本程序创建的全部 QoS 策略", requiresAdmin: true, isDangerous: true),
        ModuleCommand.Create("release-all", "解除全部限制并移除本程序创建的全部 QoS 策略", isDangerous: true)
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        _service = new LimiterService(Context.Log);
        return Task.CompletedTask;
    }

    protected override Task OnStartAsync(CancellationToken ct)
    {
        _loopCts = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_loopCts.Token), _loopCts.Token);
        return Task.CompletedTask;
    }

    protected override async Task OnStopAsync(CancellationToken ct)
    {
        if (_loopCts != null)
        {
            try { _loopCts.Cancel(); } catch { /* 忽略 */ }

            if (_loop != null)
            {
                try { await _loop.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
                catch { /* 超时或取消都忽略 */ }
            }

            _loopCts.Dispose();
            _loopCts = null;
            _loop = null;
        }

        // 退出前解除限制，避免限制在程序关闭后"隐形残留"
        _service?.ReleaseAll(Context.Config.Limiter.RemoveQosOnExit);
    }

    protected override Task OnReloadConfigAsync(AppConfig config, CancellationToken ct)
    {
        // 只有"资源限制"这一段真的变了才立即同步。
        // 任何配置改动（换主题、改清理阈值、记一次优化时间……）都会走到这里，
        // 每次都强制同步会让失败的规则反复重试 PowerShell，白白拖慢界面。
        var fingerprint = JsonSerializer.Serialize(config.Limiter, ConfigManager.Options);
        if (fingerprint == _appliedFingerprint) return Task.CompletedTask;
        _appliedFingerprint = fingerprint;

        // 规则或开关变化后立即同步一次，不必等下一个扫描周期。
        // 放到后台线程：QoS 同步要调用 PowerShell，不能卡住触发配置变更的调用方（可能是 UI 线程）。
        return Task.Run(() =>
        {
            try
            {
                _service?.ApplyAll(config, ct, force: true);
            }
            catch (OperationCanceledException)
            {
                /* 程序正在退出 */
            }
            catch (Exception ex)
            {
                Context.Log.Error(Id, "配置变更后同步限制规则失败", ex);
            }
        }, ct);
    }

    protected override ValueTask OnDisposeAsync()
    {
        _service?.Dispose();
        _service = null;
        return ValueTask.CompletedTask;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // 启动时清一次"规则已不在配置里、策略却还在"的遗留策略（旧版本或上一次运行留下的）
        try
        {
            _service?.SweepOrphanPolicies(Context.Config);
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, "清理遗留限速策略失败", ex);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                _service?.ApplyAll(Context.Config, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Context.Log.Error(Id, "套用限制规则失败", ex);
            }

            try
            {
                var seconds = Math.Max(2, Context.Config.Limiter.ScanIntervalSeconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    protected override async Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        if (_service == null) return CommandResult.Fail("限速服务未初始化");

        var service = _service;

        // 所有会触碰系统（进程枚举 / 作业对象 / PowerShell QoS）的操作都放到后台线程：
        // 1) 不阻塞 UI；
        // 2) 服务内部用同一把锁保护运行状态，PowerShell 执行期间持锁，
        //    若在 UI 线程直接调用会把界面卡住。
        return command switch
        {
            "list-rules" => await RunAsync(() => CommandResult.Ok("OK", service.GetStatuses(Context.Config)), ct).ConfigureAwait(false),
            "add-rule" => await RunAsync(() => AddRule(args), ct).ConfigureAwait(false),
            "update-rule" => await RunAsync(() => UpdateRule(args), ct).ConfigureAwait(false),
            "remove-rule" => await RunAsync(() => RemoveRule(args), ct).ConfigureAwait(false),
            "toggle-rule" => await RunAsync(() => ToggleRule(args), ct).ConfigureAwait(false),
            "apply-now" => await RunAsync(() =>
            {
                service.ApplyAll(Context.Config, ct, force: true);
                var sweep = service.SweepOrphanPolicies(Context.Config);
                return sweep.Success
                    ? CommandResult.Ok("已立即套用规则")
                    : CommandResult.Ok($"已立即套用规则（但{sweep.Message}）");
            }, ct).ConfigureAwait(false),
            "resolve-domain" => await RunAsync(() => ResolveDomainCommand(args), ct).ConfigureAwait(false),
            "set-qos-enabled" => await RunAsync(() => SetQosEnabled(args), ct).ConfigureAwait(false),
            "remove-all-qos" => await RunAsync(() =>
            {
                var result = service.RemoveAllQosPolicies();
                return result.Success ? CommandResult.Ok(result.Message) : CommandResult.Fail(result.Message);
            }, ct).ConfigureAwait(false),
            "release-all" => await RunAsync(() =>
            {
                // 按名字前缀清掉本程序（含旧版本）在系统里的全部策略；
                // 只删内存记录里的那几个会漏掉上一次运行、已删除规则留下的策略
                var result = service.ReleaseAll(removeQos: true);
                return result.Success ? CommandResult.Ok(result.Message) : CommandResult.Fail(result.Message);
            }, ct).ConfigureAwait(false),
            _ => CommandResult.Fail($"不支持的命令：{command}")
        };
    }

    /// <summary>在后台线程执行命令体，并统一兜底异常，避免把异常抛给调用方（尤其是 UI）。</summary>
    private async Task<CommandResult> RunAsync(Func<CommandResult> work, CancellationToken ct)
    {
        try
        {
            return await Task.Run(work, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult.Fail("操作已取消");
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, "执行限速命令失败", ex);
            return CommandResult.Fail($"执行失败：{ex.Message}");
        }
    }

    private CommandResult ResolveDomainCommand(JsonElement? args)
    {
        var domain = GetString(args, "domain");
        if (string.IsNullOrWhiteSpace(domain)) return CommandResult.Fail("需要 domain 参数");

        var ips = LimiterService.ResolveTargets(domain.Trim(), out var rejected);

        if (ips.Count == 0)
        {
            return CommandResult.Fail(rejected.Count == 0
                ? $"无法解析域名 {domain}"
                : $"域名 {domain} 只解析到不能作为限速目标的地址（{string.Join(", ", rejected)}）");
        }

        var note = rejected.Count == 0
            ? $"解析到 {ips.Count} 个地址"
            : $"解析到 {ips.Count} 个地址（另有 {rejected.Count} 个不能作为限速目标，已剔除：{string.Join(", ", rejected)}）";

        return CommandResult.Ok(note, ips);
    }

    private CommandResult AddRule(JsonElement? args)
    {
        if (!TryReadRule(args, requireId: false, out var rule, out var error, out var affinityTrimmed))
            return CommandResult.Fail(error!);

        var edited = Context.ConfigManager.CloneCurrent();

        if (edited.Limiter.Rules.Any(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase)))
            return CommandResult.Fail("已存在同 ID 的规则，请改用「修改规则」");

        var duplicate = edited.Limiter.Rules.FirstOrDefault(r => IsSameTarget(r, rule));
        if (duplicate != null) return CommandResult.Fail(DuplicateMessage(rule, duplicate));

        edited.Limiter.Rules.Add(rule);
        Context.ConfigManager.Replace(edited, "新增资源限制规则");

        _service!.ApplyAll(Context.Config, CancellationToken.None, force: true);

        // 规则已保存，但带宽限制可能没真正生效（QoS 没开 / 没有管理员权限 / 系统拒绝写入策略）
        var qosNote = DescribeQosOutcome(Context.Config, rule);
        return CommandResult.Ok(
            $"已添加规则：{rule.Name}{BuildNote(qosNote, affinityTrimmed)}",
            rule);
    }

    /// <summary>
    /// 修改一条已存在的规则：规则 ID 保持不变，所以引用它的定时任务（到点启用/停用）不会失效。
    /// 启用状态仍由「启用/停用」按钮管理，这里不改。
    /// </summary>
    private CommandResult UpdateRule(JsonElement? args)
    {
        if (!TryReadRule(args, requireId: true, out var rule, out var error, out var affinityTrimmed))
            return CommandResult.Fail(error!);

        var edited = Context.ConfigManager.CloneCurrent();
        var index = edited.Limiter.Rules.FindIndex(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));

        if (index < 0) return CommandResult.Fail("未找到要修改的规则（可能已被删除）");

        var duplicate = edited.Limiter.Rules
            .FirstOrDefault(r => !string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase) && IsSameTarget(r, rule));
        if (duplicate != null) return CommandResult.Fail(DuplicateMessage(rule, duplicate));

        rule.Enabled = edited.Limiter.Rules[index].Enabled;
        edited.Limiter.Rules[index] = rule;
        Context.ConfigManager.Replace(edited, "修改资源限制规则");

        _service!.ApplyAll(Context.Config, CancellationToken.None, force: true);

        var qosNote = DescribeQosOutcome(Context.Config, rule);
        return CommandResult.Ok(
            $"已保存规则：{rule.Name}{BuildNote(qosNote, affinityTrimmed)}",
            rule);
    }

    /// <summary>解析并校验规则对象；失败时返回原因。</summary>
    private static bool TryReadRule(
        JsonElement? args,
        bool requireId,
        out LimitRuleDefinition rule,
        out string? error,
        out bool affinityTrimmed)
    {
        rule = null!;
        error = null;
        affinityTrimmed = false;

        if (args is not { ValueKind: JsonValueKind.Object })
        {
            error = "需要规则对象";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<LimitRuleDefinition>(args.Value.GetRawText(), ConfigManager.Options);
            if (parsed == null)
            {
                error = "规则为空";
                return false;
            }

            rule = parsed;
        }
        catch (Exception ex)
        {
            error = $"规则解析失败：{ex.Message}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rule.Id))
        {
            if (requireId)
            {
                error = "需要规则 ID";
                return false;
            }

            rule.Id = Guid.NewGuid().ToString("N");
        }

        if (rule.TargetType == "website")
        {
            rule.Domain = rule.Domain?.Trim() ?? string.Empty;
            rule.ProcessName = string.Empty;

            if (rule.Domain.Length == 0)
            {
                error = "网站规则需要填写域名";
                return false;
            }

            if (rule.CpuLimitPercent is > 0 || rule.Priority is >= 0 || rule.AffinityMask is > 0)
            {
                error = "网站规则只能限制带宽，CPU/优先级/亲和性请用进程规则";
                return false;
            }
        }
        else
        {
            rule.TargetType = "process";
            rule.ProcessName = rule.ProcessName?.Trim() ?? string.Empty;
            rule.Domain = string.Empty;

            if (rule.ProcessName.Length == 0)
            {
                error = "进程规则需要填写进程名";
                return false;
            }
        }

        if (rule.CpuLimitPercent is <= 0) rule.CpuLimitPercent = null;
        if (rule.BandwidthKbps is <= 0) rule.BandwidthKbps = null;
        if (rule.AffinityMask is <= 0) rule.AffinityMask = null;
        if (rule.Priority is < 0 or > 2) rule.Priority = null;

        if (rule.CpuLimitPercent == null && rule.BandwidthKbps == null
            && rule.Priority == null && rule.AffinityMask == null)
        {
            error = "至少需要设置一项限制";
            return false;
        }

        if (rule.AffinityMask is > 0)
        {
            // 掩码里出现本机没有的核时，系统会拒绝套用。这里裁剪到本机可用范围，
            // 裁剪后一位都不剩才报错（旧配置、导入的配置、云端下发的规则都可能带这种掩码）。
            var usable = rule.AffinityMask.Value & NativeProcessLimits.SystemAffinityMask;

            if (usable <= 0)
            {
                error = $"亲和性掩码 0x{rule.AffinityMask.Value:X} 超出了本机处理器数量（{Environment.ProcessorCount} 核），请重新选择";
                return false;
            }

            if (usable != rule.AffinityMask.Value)
            {
                rule.AffinityMask = usable;
                affinityTrimmed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(rule.Name))
            rule.Name = rule.TargetType == "website" ? rule.Domain : rule.ProcessName;

        return true;
    }

    /// <summary>两条规则是否针对同一个对象（同类型且进程名/域名相同）。</summary>
    private static bool IsSameTarget(LimitRuleDefinition a, LimitRuleDefinition b)
        => string.Equals(a.TargetType, b.TargetType, StringComparison.OrdinalIgnoreCase)
           && string.Equals(TargetOf(a), TargetOf(b), StringComparison.OrdinalIgnoreCase);

    private static string TargetOf(LimitRuleDefinition rule)
        => rule.TargetType == "website" ? rule.Domain : rule.ProcessName;

    private static string DuplicateMessage(LimitRuleDefinition rule, LimitRuleDefinition duplicate)
        => $"已存在针对「{TargetOf(rule)}」的规则（{duplicate.Name}），请直接修改那条规则，或先删除它";

    private static string BuildNote(string? qosNote, bool affinityTrimmed)
    {
        var parts = new List<string>();

        if (qosNote != null) parts.Add(qosNote);
        if (affinityTrimmed) parts.Add($"亲和性掩码已按本机 {Environment.ProcessorCount} 核裁剪");

        return parts.Count == 0 ? string.Empty : $"（{string.Join("；", parts)}）";
    }

    private CommandResult RemoveRule(JsonElement? args)
    {
        var id = GetString(args, "id");
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("需要 id 参数");

        var edited = Context.ConfigManager.CloneCurrent();
        var removed = edited.Limiter.Rules.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

        if (removed == 0) return CommandResult.Fail("未找到对应规则");

        Context.ConfigManager.Replace(edited, "删除资源限制规则");
        _service!.ApplyAll(Context.Config, CancellationToken.None, force: true);

        // 规则已不在配置里：系统里按规则 ID 命名的遗留策略再按名字清一遍，没清掉要如实说明
        var sweep = _service.SweepOrphanPolicies(Context.Config);

        return CommandResult.Ok(sweep.Success
            ? "已删除规则并解除其限制"
            : $"已删除规则并解除其限制；但{sweep.Message}，这条规则可能仍在限速");
    }

    private CommandResult ToggleRule(JsonElement? args)
    {
        var id = GetString(args, "id");
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("需要 id 参数");

        var enabled = GetBool(args, "enabled", true);

        var edited = Context.ConfigManager.CloneCurrent();
        var rule = edited.Limiter.Rules.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

        if (rule == null) return CommandResult.Fail("未找到对应规则");

        rule.Enabled = enabled;
        Context.ConfigManager.Replace(edited, enabled ? "启用资源限制规则" : "停用资源限制规则");
        _service!.ApplyAll(Context.Config, CancellationToken.None, force: true);

        if (enabled) return CommandResult.Ok($"已启用规则：{rule.Name}");

        // 停用后系统里不该再有这条规则的策略；没清掉要如实说明
        var sweep = _service.SweepOrphanPolicies(Context.Config);

        return CommandResult.Ok(sweep.Success
            ? $"已停用规则：{rule.Name}"
            : $"已停用规则：{rule.Name}（但{sweep.Message}，这条规则可能仍在限速）");
    }

    private CommandResult SetQosEnabled(JsonElement? args)
    {
        var enabled = GetBool(args, "enabled", false);

        if (enabled && !NativePower.IsAdministrator())
            return CommandResult.Fail("开启 QoS 带宽限速需要管理员权限，请先以管理员身份重启本程序");

        var edited = Context.ConfigManager.CloneCurrent();
        edited.Limiter.QosEnabled = enabled;
        Context.ConfigManager.Replace(edited, enabled ? "已开启 QoS 带宽限速" : "已关闭 QoS 带宽限速");

        if (!enabled)
        {
            // 关掉开关后，系统里本程序的策略一条都不能留：按名字前缀全清
            // （覆盖旧版本与已删除规则留下的策略），而不是只删内存记录里的那几个。
            // 开关已经保存为关闭，所以这里返回成功并把清理结果如实写进回执。
            var cleanup = _service!.RemoveAllQosPolicies();

            return CommandResult.Ok(cleanup.Success
                ? $"已关闭 QoS 带宽限速，{cleanup.Message}"
                : $"已关闭 QoS 带宽限速，但{cleanup.Message}，网站限速可能仍在生效");
        }

        _service!.ApplyAll(Context.Config, CancellationToken.None, force: true);

        // 开关已打开，但策略不一定写得进去：如实告诉调用方有多少条规则没生效
        var failed = _service.GetStatuses(Context.Config)
            .Where(s => !string.IsNullOrWhiteSpace(s.Error))
            .ToList();

        return CommandResult.Ok(failed.Count == 0
            ? "已开启 QoS 带宽限速"
            : $"已开启 QoS 带宽限速，但 {failed.Count} 条规则未能写入系统策略：{failed[0].Error}");
    }

    /// <summary>
    /// 带宽限制没真正生效时返回说明文字；没设带宽限制或已生效时返回 null。
    /// 规则保存成功不等于限速在跑：QoS 没开、没有管理员权限、系统拒绝写入策略都会让策略建不出来。
    /// 这时不能只报"已添加/已开启"，否则界面和远程控制端都以为限速已经在跑。
    /// </summary>
    private string? DescribeQosOutcome(AppConfig config, LimitRuleDefinition rule)
    {
        if (rule.BandwidthKbps is not > 0) return null;
        if (!config.Limiter.QosEnabled) return "带宽限制未生效：QoS 带宽限速尚未开启";
        if (!NativePower.IsAdministrator()) return "带宽限制未生效：需要管理员权限";

        var status = _service!.GetStatuses(config)
            .FirstOrDefault(s => string.Equals(s.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase));

        if (status == null) return "带宽限制未生效：规则状态未知";
        return string.IsNullOrWhiteSpace(status.Error) ? null : $"带宽限制未生效：{status.Error}";
    }
}
