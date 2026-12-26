using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using SmartPCManager.Config;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

/// <summary>单条规则的运行状态（供界面展示）。</summary>
public sealed class LimiterRuleStatus
{
    public string RuleId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string TargetType { get; init; } = "process";
    public string Target { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public int AttachedProcesses { get; init; }
    public string QosState { get; init; } = "未启用";
    public string ResolvedIps { get; init; } = string.Empty;
    public string? Error { get; init; }

    // ---- 规则原始字段：界面「编辑」规则时回填表单用，列表展示不依赖它们 ----
    public string ProcessName { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;
    public int? CpuLimitPercent { get; init; }
    public int? Priority { get; init; }
    public long? AffinityMask { get; init; }
    public int? BandwidthKbps { get; init; }

    /// <summary>
    /// 内容指纹：页面每 5 秒轮询一次，列表只替换指纹变了的行，
    /// 否则每次都整表清空重建，按钮会闪烁、滚动位置也会跳。
    /// </summary>
    public string Signature => string.Join('\u001f',
        RuleId, Name, TargetType, Target, Detail, Enabled, AttachedProcesses, QosState, ResolvedIps, Error);

    /// <summary>启用状态文本（界面展示用）。</summary>
    public string StateText => Enabled ? "已启用" : "已停用";

    /// <summary>切换按钮上的动作词：已启用的规则按钮显示「停用」，反之显示「启用」。</summary>
    public string ToggleText => Enabled ? "停用" : "启用";

    /// <summary>已挂载进程数文本（界面展示用）。</summary>
    public string AttachedText => AttachedProcesses > 0 ? $"已限制 {AttachedProcesses} 个进程" : "当前没有匹配的进程";
}

/// <summary>
/// 资源限制服务：把配置里的规则落到正在运行的进程上。
///
/// 三类限制的落点：
/// - CPU 上限      → Job Object 硬上限（规则内所有进程共享额度）
/// - 优先级/亲和性 → SetPriorityClass / SetProcessAffinityMask（按记录的原值恢复）
/// - 出站带宽      → Windows QoS 策略（默认关闭，需管理员，会写系统 QoS 策略存储；
///                   默认存储被系统拒绝时自动改用临时存储，见 <see cref="NativeQos"/>）
///
/// 解除限制的方式：CPU 上限通过清零作业速率控制标志解除（进程无法移出作业）；
/// 优先级与亲和性按原值恢复；QoS 策略通过删除策略解除。
/// </summary>
public sealed class LimiterService : IDisposable
{
    private readonly object _lock = new();
    private readonly ILogSink _log;
    private readonly Dictionary<string, RuleRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);

    public LimiterService(ILogSink log) => _log = log;

    /// <summary>把全部规则套用到当前进程；新启动的进程由定时扫描补上。</summary>
    /// <param name="force">为 true 时忽略"创建失败后的退避等待"（用户手动应用、改配置时用）。</param>
    public void ApplyAll(AppConfig config, CancellationToken ct, bool force = false)
    {
        var rules = config.Limiter.Rules;

        // 1) 释放"已删除 / 已禁用 / 非进程类"规则占用的进程限制
        lock (_lock)
        {
            foreach (var kv in _runtimes.ToList())
            {
                var rule = rules.FirstOrDefault(r => string.Equals(r.Id, kv.Key, StringComparison.OrdinalIgnoreCase));
                var needsProcessLimits = rule is { Enabled: true, TargetType: "process" };

                if (needsProcessLimits) continue;

                ReleaseProcessLimits(kv.Value);

                if (rule == null)
                {
                    // 规则已删除：连同系统里按规则 ID 命名的遗留策略一起清掉，
                    // 旧版本或上一次运行留下的策略不在内存记录里
                    RemoveQosForRuntime(kv.Key, kv.Value, purge: true);
                    _runtimes.Remove(kv.Key);
                }
            }
        }

        // 2) 套用启用中的进程规则
        var processRules = rules
            .Where(r => r.Enabled && r.TargetType == "process" && !string.IsNullOrWhiteSpace(r.ProcessName))
            .ToList();

        if (processRules.Count > 0)
        {
            var samples = NativeProcess.Sample();
            PruneDeadProcesses(samples.Select(x => x.Pid));

            var protectedSet = ProcessOptimizerService.BuildProtectedSet(config);
            var selfPid = Environment.ProcessId;

            foreach (var rule in processRules)
            {
                ct.ThrowIfCancellationRequested();

                var wanted = NormalizeName(rule.ProcessName);

                foreach (var sample in samples)
                {
                    if (sample.Pid <= 4 || sample.Pid == selfPid) continue;
                    if (!string.Equals(NormalizeName(sample.Name), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    if (protectedSet.Contains(sample.Name)) continue;

                    ApplyToProcess(rule, sample.Pid);
                }
            }
        }

        // 3) 同步 QoS 带宽策略
        SyncQosPolicies(config, force);
    }

    private void ApplyToProcess(LimitRuleDefinition rule, int pid)
    {
        lock (_lock)
        {
            if (!_runtimes.TryGetValue(rule.Id, out var runtime))
            {
                runtime = new RuleRuntime();
                _runtimes[rule.Id] = runtime;
            }

            // 记录原始优先级/亲和性，便于解除时恢复
            if (!runtime.Originals.ContainsKey(pid))
            {
                NativeProcessLimits.TryGetPriority(pid, out var originalPriority);
                NativeProcessLimits.TryGetAffinity(pid, out var originalAffinity);
                runtime.Originals[pid] = (originalPriority, originalAffinity);
            }

            if (rule.CpuLimitPercent is > 0)
            {
                runtime.Job ??= new CpuRateJob($"SmartPCJob_{rule.Id}");

                if (!runtime.Job.IsValid)
                {
                    runtime.LastError = runtime.Job.LastError ?? "无法创建作业对象";
                }
                else
                {
                    if (!runtime.Assigned.Contains(pid))
                    {
                        if (runtime.Job.TryAssign(pid)) runtime.Assigned.Add(pid);
                        else runtime.LastError = runtime.Job.LastError;
                    }

                    // 每次都重新下发速率，规则被修改后能立即生效
                    if (!runtime.Job.SetHardCapPercent(rule.CpuLimitPercent.Value))
                    {
                        runtime.LastError = runtime.Job.LastError;
                    }
                }
            }

            if (rule.Priority is >= 0 and <= 2)
            {
                var priorityClass = rule.Priority.Value switch
                {
                    1 => NativeMethods.BELOW_NORMAL_PRIORITY_CLASS,
                    2 => NativeMethods.IDLE_PRIORITY_CLASS,
                    _ => NativeMethods.NORMAL_PRIORITY_CLASS
                };

                if (!NativeProcessLimits.TrySetPriority(pid, priorityClass, out var error))
                {
                    runtime.LastError = error;
                }
            }

            if (rule.AffinityMask is > 0 && !NativeProcessLimits.TrySetAffinity(pid, rule.AffinityMask.Value, out var affinityError))
            {
                runtime.LastError = affinityError;
            }
        }
    }

    /// <summary>同步 QoS 策略：按当前配置创建/更新/删除本程序创建的策略。</summary>
    private void SyncQosPolicies(AppConfig config, bool force)
    {
        var limiter = config.Limiter;

        lock (_lock)
        {
            foreach (var rule in limiter.Rules)
            {
                var shouldHavePolicy = limiter.QosEnabled && rule.Enabled && rule.BandwidthKbps is > 0;

                if (!_runtimes.TryGetValue(rule.Id, out var runtime))
                {
                    if (!shouldHavePolicy) continue;

                    runtime = new RuleRuntime();
                    _runtimes[rule.Id] = runtime;
                }

                if (!shouldHavePolicy)
                {
                    // 规则停用 / 没设带宽 / QoS 总开关关了：这条规则在系统里不该再有策略。
                    // 移除失败同样退避 60 秒，避免每 5 秒都为同一条规则启动一次 PowerShell。
                    if (!force && runtime.NextRemoveAttemptTime is { } removeRetryAt && DateTime.UtcNow < removeRetryAt) continue;

                    var cleanup = RemoveQosForRuntime(rule.Id, runtime, purge: !runtime.Purged);
                    runtime.NextRemoveAttemptTime = cleanup.Success ? null : DateTime.UtcNow + TimeSpan.FromSeconds(60);

                    continue;
                }

                var signature = BuildSignature(rule);

                // 上一次创建失败且规则没变：等退避时间过了再试，
                // 否则每 5 秒都会为同一条失败规则启动好几次 PowerShell（配置改动或手动应用时不受限制）
                if (!force
                    && runtime.NextAttemptTime is { } retryAt
                    && DateTime.UtcNow < retryAt
                    && runtime.FailedSignature == signature)
                {
                    continue;
                }

                // 网站规则的远端 IP 可能随 CDN 变化，每 10 分钟重新解析一次
                var needResolve = rule.TargetType == "website"
                                  && (runtime.LastResolveTime == null
                                      || DateTime.UtcNow - runtime.LastResolveTime > TimeSpan.FromMinutes(10));

                // 规则内容没变（且不需要重新解析）就不重复创建
                if (!needResolve && runtime.QosSignature == signature && runtime.QosPolicyNames.Count > 0)
                {
                    runtime.QosState = DescribeQosState(runtime.QosStore);
                    continue;
                }

                var result = CreatePolicy(rule, runtime);
                runtime.QosStore = result.Store;
                runtime.QosState = result.Success ? DescribeQosState(result.Store) : $"失败：{result.Message}";
                runtime.LastError = result.Success ? null : result.Message;

                if (result.Success)
                {
                    runtime.NextAttemptTime = null;
                    runtime.FailedSignature = null;
                }
                else
                {
                    runtime.NextAttemptTime = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                    runtime.FailedSignature = signature;
                }
            }
        }
    }

    private static string BuildSignature(LimitRuleDefinition rule)
        => $"{rule.TargetType}|{rule.ProcessName}|{rule.Domain}|{rule.BandwidthKbps}";

    private static QosResult CreatePolicy(LimitRuleDefinition rule, RuleRuntime runtime)
    {
        var bitsPerSecond = rule.BandwidthKbps!.Value * 1000L;

        return rule.TargetType == "website"
            ? CreateWebsitePolicies(rule, runtime, bitsPerSecond)
            : CreateProcessPolicy(rule, runtime, bitsPerSecond);
    }

    /// <summary>
    /// 网站规则：把域名解析成 IPv4 后，**每个地址建一条策略**
    /// （New-NetQosPolicy 的 -IPDstPrefixMatchCondition 只接受单个字符串）。
    ///
    /// 只用能作为限速目标的地址：解析到 0.0.0.0、回环、链路本地、组播地址时
    /// （被代理 / DNS 拦截 / hosts 屏蔽的域名常返回 0.0.0.0 或 127.0.0.1）跳过，
    /// 否则一条策略就会限死整机出站流量。
    /// </summary>
    private static QosResult CreateWebsitePolicies(LimitRuleDefinition rule, RuleRuntime runtime, long bitsPerSecond)
    {
        var ips = ResolveTargets(rule.Domain, out var rejected);
        runtime.LastResolveTime = DateTime.UtcNow;

        if (ips.Count == 0)
        {
            // 规则现在用不了：系统里这条规则的策略一条都不能留。
            // 旧版本或上一次运行留下的策略不在内存记录里，只按记录删会漏掉，
            // 结果就是"提示规则不可用，网站却还在被限速，而且应用内解除不掉"。
            var cleanup = RemoveQosForRuntime(rule.Id, runtime, purge: true);
            runtime.QosSignature = null;
            runtime.ResolvedIps = ips;

            var reason = rejected.Count == 0
                ? $"无法解析域名 {rule.Domain}"
                : $"域名 {rule.Domain} 只解析到不能作为限速目标的地址（{string.Join(", ", rejected)}），未创建任何策略";

            return new QosResult(false, DescribeCleanup(reason, cleanup));
        }

        // 地址集合没变、策略也都在：不必重建（避免每轮都调 PowerShell）
        if (runtime.QosSignature == BuildSignature(rule)
            && runtime.QosPolicyNames.Count == ips.Count
            && runtime.ResolvedIps.SequenceEqual(ips, StringComparer.Ordinal))
        {
            runtime.ResolvedIps = ips;
            return new QosResult(true, "策略已生效", runtime.QosStore);
        }

        // 地址变了：先清掉旧策略，再按新地址重建。
        // 每个运行期第一次重建时按规则 ID 整个清一遍：上一次运行留下的策略不在内存记录里，
        // 地址变少后多出来的序号、删不掉的旧策略，都不能留在后台继续限速。
        var leftovers = new List<string>();
        string? purgeError = null;

        if (!runtime.Purged)
        {
            var purge = NativeQos.RemovePoliciesForRule(rule.Id, runtime.QosPolicyNames, out _);

            if (purge.Success) runtime.Purged = true;
            else
            {
                purgeError = purge.Message;
                leftovers.AddRange(runtime.QosPolicyNames);
            }
        }
        else
        {
            foreach (var name in runtime.QosPolicyNames.ToList())
            {
                // 删不掉的保留在列表里，后续扫描继续重试，避免遗留策略在后台继续限速
                if (!NativeQos.RemovePolicy(name, out _).Success) leftovers.Add(name);
            }
        }

        var created = new List<string>();
        var attempted = new List<string>();
        string? error = null;
        string? store = null;

        for (var i = 0; i < ips.Count; i++)
        {
            var policyName = $"{NativeQos.PolicyPrefix}{rule.Id}_{i + 1}";
            attempted.Add(policyName);

            var result = NativeQos.CreateThrottlePolicy(policyName, null, ips[i], bitsPerSecond);

            if (result.Success)
            {
                created.Add(policyName);
                store ??= result.Store;
            }
            else
            {
                error ??= result.Message;
            }
        }

        // 一条都没建成：这些名字上可能有没删掉的旧策略，留着记录继续重试删除
        if (created.Count == 0)
        {
            foreach (var name in attempted)
            {
                if (!leftovers.Contains(name)) leftovers.Add(name);
            }
        }

        runtime.ResolvedIps = ips;
        runtime.QosPolicyNames.Clear();
        runtime.QosPolicyNames.AddRange(created);

        foreach (var name in leftovers)
        {
            if (!runtime.QosPolicyNames.Contains(name)) runtime.QosPolicyNames.Add(name);
        }

        runtime.QosSignature = created.Count > 0 ? BuildSignature(rule) : null;

        if (created.Count > 0)
        {
            var message = $"已为 {created.Count} 个地址创建限速策略";
            if (purgeError != null) message += $"（注意：旧策略清理未完全成功：{purgeError}）";

            return new QosResult(true, message, store);
        }

        var failure = error ?? "创建限速策略失败";
        return new QosResult(false, purgeError == null ? failure : $"{failure}；旧策略清理未完全成功（{purgeError}）");
    }

    /// <summary>进程规则：需要可执行文件完整路径（从正在运行的进程解析）。</summary>
    private static QosResult CreateProcessPolicy(LimitRuleDefinition rule, RuleRuntime runtime, long bitsPerSecond)
    {
        var policyName = $"{NativeQos.PolicyPrefix}{rule.Id}";
        string? appPath = null;

        if (!string.IsNullOrWhiteSpace(rule.ProcessName))
        {
            var wanted = NormalizeName(rule.ProcessName);

            foreach (var sample in NativeProcess.Sample())
            {
                if (!string.Equals(NormalizeName(sample.Name), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                if (NativeProcess.TryGetImagePath(sample.Pid, out var path)) appPath = path;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(appPath))
        {
            // 进程没在跑：这条规则现在用不了，系统里旧的策略不能留着继续限速。
            // 遗留策略每个运行期只需按规则 ID 清一次（之后本进程建的策略都在内存记录里）。
            var cleanup = RemoveQosForRuntime(rule.Id, runtime, purge: !runtime.Purged);
            runtime.QosSignature = null;
            return new QosResult(false, DescribeCleanup("进程未运行，无法解析完整路径（启动后自动重试）", cleanup));
        }

        string? purgeError = null;

        if (!runtime.Purged)
        {
            // 旧版本前缀（SmartPC_）的遗留策略不在内存记录里：按规则 ID 清一遍
            var purge = NativeQos.RemovePoliciesForRule(rule.Id, runtime.QosPolicyNames, out _);

            if (purge.Success) runtime.Purged = true;
            else purgeError = purge.Message;
        }

        var createResult = NativeQos.CreateThrottlePolicy(policyName, appPath, null, bitsPerSecond);

        if (createResult.Success)
        {
            runtime.QosPolicyNames.Clear();
            runtime.QosPolicyNames.Add(policyName);
            runtime.QosSignature = BuildSignature(rule);

            return purgeError == null
                ? createResult
                : new QosResult(true, $"{createResult.Message}（注意：旧策略清理未完全成功：{purgeError}）", createResult.Store);
        }

        // 创建失败：同名旧策略可能还在（没删掉才导致创建失败），留着记录继续重试删除
        runtime.QosSignature = null;
        if (runtime.QosPolicyNames.Count == 0) runtime.QosPolicyNames.Add(policyName);

        return new QosResult(false, purgeError == null
            ? createResult.Message
            : $"{createResult.Message}；旧策略清理未完全成功（{purgeError}）");
    }

    /// <summary>解除某条规则在系统里的全部 QoS 策略的结果。</summary>
    private readonly record struct QosCleanupResult(bool Success, int Removed, string Message);

    /// <summary>
    /// 解除某条规则在系统里的全部 QoS 策略：先删内存记录里的策略名；
    /// <paramref name="purge"/> 为 true 时再按规则 ID 把系统里属于这条规则的策略
    /// （含旧版本前缀、内存记录之外的遗留策略）一并清掉。
    /// </summary>
    private static QosCleanupResult RemoveQosForRuntime(string? ruleId, RuleRuntime runtime, bool purge)
    {
        // 没有管理员权限时读不了系统策略；内存记录里又没有策略名，就没有什么可删的。
        // 这里不能报失败，否则标准用户会话里每条没设带宽的规则都会显示"移除失败"。
        if (!NativeQos.IsAdministrator && runtime.QosPolicyNames.Count == 0)
        {
            ResetQosState(runtime);
            return new QosCleanupResult(true, 0, "没有需要移除的策略");
        }

        // 内存记录里没有策略、系统里也已按规则清过一遍：不必每次扫描都去调 PowerShell
        if (runtime.QosPolicyNames.Count == 0 && (!purge || runtime.Purged))
        {
            ResetQosState(runtime);
            return new QosCleanupResult(true, 0, "没有需要移除的策略");
        }

        var canPurge = purge && !string.IsNullOrWhiteSpace(ruleId) && NativeQos.IsValidPolicyName(ruleId!);

        var result = canPurge
            ? NativeQos.RemovePoliciesForRule(ruleId!, runtime.QosPolicyNames, out var removed)
            : NativeQos.RemovePolicies(runtime.QosPolicyNames, out removed);

        if (!result.Success)
        {
            // 保留未删除成功的策略名，下次扫描继续尝试
            runtime.QosState = $"移除失败：{result.Message}";
            return new QosCleanupResult(false, removed, result.Message);
        }

        ResetQosState(runtime);
        if (canPurge) runtime.Purged = true;

        return new QosCleanupResult(true, removed,
            removed > 0 ? $"已清除 {removed} 条限速策略" : "系统里没有这条规则的限速策略");
    }

    private static void ResetQosState(RuleRuntime runtime)
    {
        runtime.QosPolicyNames.Clear();
        runtime.QosSignature = null;
        runtime.QosStore = null;
        runtime.QosState = "未启用";
    }

    /// <summary>规则用不了时，把"为什么用不了"和"遗留策略清理结果"拼成一条状态说明。</summary>
    private static string DescribeCleanup(string reason, QosCleanupResult cleanup)
    {
        if (!cleanup.Success)
            return $"{reason}；但系统里这条规则的遗留限速策略没能清掉（{cleanup.Message}），网站可能仍在被限速";

        return cleanup.Removed > 0 ? $"{reason}；已清除这条规则遗留的 {cleanup.Removed} 条限速策略" : reason;
    }

    /// <summary>解析域名的 IPv4 地址（最多 16 个）。</summary>
    public static IReadOnlyList<string> ResolveDomain(string domain)
    {
        try
        {
            return Dns.GetHostAddresses(domain)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct()
                .Take(16)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 解析域名里能作为限速目标的 IPv4 地址；不能用的地址（未指定 / 回环 / 链路本地 / 组播）放进
    /// <paramref name="rejected"/>。
    /// </summary>
    public static IReadOnlyList<string> ResolveTargets(string domain, out IReadOnlyList<string> rejected)
    {
        var usable = new List<string>();
        var skipped = new List<string>();

        foreach (var ip in ResolveDomain(domain))
        {
            if (NativeQos.IsSafeRemoteAddress(ip)) usable.Add(ip);
            else skipped.Add(ip);
        }

        rejected = skipped;
        return usable;
    }

    public IReadOnlyList<LimiterRuleStatus> GetStatuses(AppConfig config)
    {
        lock (_lock)
        {
            var list = new List<LimiterRuleStatus>();

            foreach (var rule in config.Limiter.Rules)
            {
                _runtimes.TryGetValue(rule.Id, out var runtime);

                list.Add(new LimiterRuleStatus
                {
                    RuleId = rule.Id,
                    Name = string.IsNullOrWhiteSpace(rule.Name) ? rule.Id : rule.Name,
                    TargetType = rule.TargetType,
                    Target = rule.TargetType == "website" ? rule.Domain : rule.ProcessName,
                    Detail = Describe(rule),
                    Enabled = rule.Enabled,
                    AttachedProcesses = runtime?.Assigned.Count ?? 0,
                    QosState = rule.BandwidthKbps is > 0
                        ? (config.Limiter.QosEnabled ? runtime?.QosState ?? "待同步" : "未启用（QoS 关闭）")
                        : "未设置",
                    ResolvedIps = runtime == null || runtime.ResolvedIps.Count == 0
                        ? string.Empty
                        : string.Join(", ", runtime.ResolvedIps),
                    Error = runtime?.LastError,
                    ProcessName = rule.ProcessName,
                    Domain = rule.Domain,
                    CpuLimitPercent = rule.CpuLimitPercent,
                    Priority = rule.Priority,
                    AffinityMask = rule.AffinityMask,
                    BandwidthKbps = rule.BandwidthKbps
                });
            }

            return list;
        }
    }

    private static string Describe(LimitRuleDefinition rule)
    {
        var parts = new List<string>();

        if (rule.CpuLimitPercent is > 0) parts.Add($"CPU ≤ {rule.CpuLimitPercent}%");
        if (rule.Priority is >= 0 and <= 2)
            parts.Add($"优先级 {rule.Priority switch { 1 => "低于正常", 2 => "空闲", _ => "正常" }}");
        if (rule.AffinityMask is > 0)
        {
            // 掩码超出本机核数时会被裁剪，这里如实写出实际生效的掩码，避免"配置和实际不符"
            var effective = rule.AffinityMask.Value & NativeProcessLimits.SystemAffinityMask;
            parts.Add(effective == rule.AffinityMask.Value || effective <= 0
                ? $"亲和性 0x{rule.AffinityMask.Value:X}"
                : $"亲和性 0x{rule.AffinityMask.Value:X}（本机只有 {Environment.ProcessorCount} 核，实际按 0x{effective:X} 生效）");
        }
        if (rule.BandwidthKbps is > 0) parts.Add($"出站 ≤ {rule.BandwidthKbps} Kbps");

        return parts.Count == 0 ? "未设置任何限制" : string.Join("｜", parts);
    }

    /// <summary>解除全部限制：清零作业速率控制、恢复优先级与亲和性，并按需移除 QoS 策略。</summary>
    /// <remarks>
    /// 移除 QoS 策略按名字前缀清掉本程序（含旧版本）在两个存储里的全部策略，而不是只删内存记录里的那几个：
    /// 上一次运行、旧版本或已删除规则留下的策略不在记录里，只按记录删会漏掉，
    /// 结果就是"提示规则不可用，网站却还在被限速，而且应用内解除不掉"。
    /// </remarks>
    public QosResult ReleaseAll(bool removeQos)
    {
        lock (_lock)
        {
            foreach (var runtime in _runtimes.Values) ReleaseProcessLimits(runtime);
            _runtimes.Clear();
        }

        if (!removeQos)
        {
            var kept = new QosResult(true, "已解除全部限制（QoS 策略保留）");
            _log.Info("Limiter", kept.Message);
            return kept;
        }

        var result = NativeQos.RemoveAllPolicies(out _);

        if (result.Success)
        {
            var done = new QosResult(true, "已解除全部限制，并移除本程序创建的全部 QoS 策略");
            _log.Info("Limiter", done.Message);
            return done;
        }

        var hint = NativeQos.IsAdministrator ? "请稍后重试" : "请以管理员身份重启本程序后再点一次";
        var failed = new QosResult(false, $"已解除全部限制；但{result.Message}，网站限速可能仍在生效（{hint}）");

        _log.Warn("Limiter", failed.Message);
        return failed;
    }

    /// <summary>移除本程序创建的全部 QoS 策略。</summary>
    public QosResult RemoveAllQosPolicies()
    {
        var result = NativeQos.RemoveAllPolicies(out _);

        lock (_lock)
        {
            foreach (var runtime in _runtimes.Values)
            {
                if (!result.Success)
                {
                    // 没删掉就保留记录，等下次扫描继续尝试
                    if (runtime.QosPolicyNames.Count > 0) runtime.QosState = $"移除失败：{result.Message}";
                    continue;
                }

                ResetQosState(runtime);
                runtime.Purged = true;
            }
        }

        _log.Info("Limiter", result.Message);
        return result;
    }

    /// <summary>
    /// 清理系统里"规则已不在配置里、策略却还在"的遗留限速策略（旧版本或上一次运行留下的）。
    /// 规则还在配置里的由 <see cref="SyncQosPolicies"/> 按规则处理。
    /// </summary>
    public QosResult SweepOrphanPolicies(AppConfig config)
    {
        lock (_lock)
        {
            if (!NativeQos.IsAdministrator)
                return new QosResult(false, "没有管理员权限，无法检查并清理遗留的限速策略");

            if (!NativeQos.TryListPolicies(out var names, out var listError))
            {
                var failure = new QosResult(false, listError ?? "无法读取系统里的 QoS 策略");
                _log.Warn("Limiter", failure.Message);
                return failure;
            }

            var orphans = names.Where(name => !IsOwnedByConfiguredRule(name, config)).ToList();
            if (orphans.Count == 0) return new QosResult(true, "没有遗留的限速策略");

            var result = NativeQos.RemovePolicies(orphans, out var removed);

            _log.Info("Limiter", result.Success
                ? $"已清理 {removed} 条遗留 QoS 策略（对应规则已不在配置里）"
                : $"清理遗留 QoS 策略失败：{result.Message}");

            return result;
        }
    }

    /// <summary>策略名是否属于配置里某条规则（不管规则是否启用）。</summary>
    private static bool IsOwnedByConfiguredRule(string policyName, AppConfig config)
        => config.Limiter.Rules.Any(rule => NativeQos.IsPolicyForRule(policyName, rule.Id));

    /// <summary>规则状态里对 QoS 存储的说明：临时存储不持久，重启后要靠程序重新同步。</summary>
    private static string DescribeQosState(string? store)
        => store == NativeQos.ActiveStoreName ? "已生效（临时存储，重启后需重新同步）" : "已生效";

    /// <summary>只解除进程类限制（作业 / 优先级 / 亲和性），不动 QoS 策略。</summary>
    private static void ReleaseProcessLimits(RuleRuntime runtime)
    {
        runtime.Job?.ClearRateControl();

        foreach (var (pid, original) in runtime.Originals.ToList())
        {
            NativeProcessLimits.TrySetPriority(pid, original.Priority, out _);
            if (original.Affinity > 0) NativeProcessLimits.TrySetAffinity(pid, original.Affinity, out _);
        }

        runtime.Originals.Clear();
        runtime.Assigned.Clear();

        runtime.Job?.Dispose();
        runtime.Job = null;
    }

    /// <summary>清理已退出进程的记录，避免集合无限增长与 PID 复用导致误恢复。</summary>
    private void PruneDeadProcesses(IEnumerable<int> livePids)
    {
        var live = new HashSet<int>(livePids);

        lock (_lock)
        {
            foreach (var runtime in _runtimes.Values)
            {
                foreach (var pid in runtime.Assigned.Where(p => !live.Contains(p)).ToList())
                {
                    runtime.Assigned.Remove(pid);
                }

                foreach (var pid in runtime.Originals.Keys.Where(p => !live.Contains(p)).ToList())
                {
                    runtime.Originals.Remove(pid);
                }
            }
        }
    }

    private static string NormalizeName(string name)
    {
        var trimmed = name.Trim();

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        // 允许直接填完整路径
        var slash = trimmed.LastIndexOf('\\');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    public void Dispose() => ReleaseAll(removeQos: false);

    private sealed class RuleRuntime
    {
        public CpuRateJob? Job;
        public readonly HashSet<int> Assigned = new();
        public readonly Dictionary<int, (uint Priority, long Affinity)> Originals = new();
        /// <summary>本规则当前创建的 QoS 策略名（网站规则可能对应多条）。</summary>
        public readonly List<string> QosPolicyNames = new();
        /// <summary>系统里是否已按规则 ID 清过一遍遗留策略（避免每次扫描都重复枚举）。</summary>
        public bool Purged;
        public string? QosSignature;
        /// <summary>策略实际写入的存储；<see cref="NativeQos.ActiveStoreName"/> 表示临时存储。</summary>
        public string? QosStore;
        /// <summary>网站规则最近一次解析域名的时间（用于定期重新解析 CDN 地址）。</summary>
        public DateTime? LastResolveTime;
        /// <summary>上一次创建策略失败的时间点；在这之前不再重试同一条规则（手动应用不受限制）。</summary>
        public DateTime? NextAttemptTime;
        /// <summary>上一次移除策略失败的时间点；在这之前不再重试（手动操作不受限制）。</summary>
        public DateTime? NextRemoveAttemptTime;
        /// <summary>上一次创建失败时的规则签名；规则内容变了就立刻重试。</summary>
        public string? FailedSignature;
        public string QosState = "未启用";
        public string? LastError;
        public IReadOnlyList<string> ResolvedIps = Array.Empty<string>();
    }
}
