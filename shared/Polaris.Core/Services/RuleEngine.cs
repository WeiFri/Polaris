using System;
using System.Collections.Generic;
using SmartPCManager.Config;

namespace SmartPCManager.Services;

public sealed record RuleContext(ResourceSnapshot Snapshot, AppConfig Config, DateTime Now);

/// <summary>规则决策：Trigger 为 true 时建议执行 Command。</summary>
public sealed record RuleDecision(string RuleId, bool Trigger, string Reason, string Command)
{
    public static RuleDecision None(string ruleId) => new(ruleId, false, string.Empty, string.Empty);
}

/// <summary>
/// 优化规则接口。新增决策逻辑只需实现该接口并注册到 RuleEngine，
/// 无需改动模块与界面代码。
/// </summary>
public interface IOptimizationRule
{
    string Id { get; }
    string Description { get; }
    bool IsEnabled(AppConfig config);

    /// <summary>评估当前快照，返回是否触发以及建议执行的命令。</summary>
    RuleDecision Evaluate(RuleContext context);
}

/// <summary>
/// 规则化智能决策引擎：按配置阈值评估资源状态，输出可执行的优化建议。
/// 说明：这是确定性的规则引擎（非机器学习），便于审计与调参；
/// 规则本身带"持续时间"与"冷却时间"保护，避免抖动与频繁执行。
/// </summary>
public sealed class RuleEngine
{
    private readonly List<IOptimizationRule> _rules = new();
    private readonly Dictionary<string, DateTime> _cooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IOptimizationRule> Rules => _rules;

    public event EventHandler<RuleDecision>? DecisionMade;

    public RuleEngine()
    {
        Register(new HighCpuRule());
        Register(new HighMemoryRule());
        Register(new LowDiskSpaceRule());
        Register(new NotRespondingRule());
    }

    public void Register(IOptimizationRule rule)
    {
        if (rule == null) throw new ArgumentNullException(nameof(rule));
        _rules.Add(rule);
    }

    public IReadOnlyList<RuleDecision> Evaluate(ResourceSnapshot snapshot, AppConfig config)
    {
        var results = new List<RuleDecision>();
        var context = new RuleContext(snapshot, config, DateTime.UtcNow);

        foreach (var rule in _rules)
        {
            if (!rule.IsEnabled(config)) continue;

            RuleDecision decision;
            try
            {
                decision = rule.Evaluate(context);
            }
            catch
            {
                continue; // 单条规则异常不影响其他规则
            }

            if (!decision.Trigger) continue;

            // 冷却保护：同一条规则在冷却期内不重复触发
            if (_cooldownUntil.TryGetValue(rule.Id, out var until) && until > context.Now) continue;

            _cooldownUntil[rule.Id] = context.Now.AddSeconds(Math.Max(10, config.Optimization.RuleCooldownSeconds));
            results.Add(decision);
            DecisionMade?.Invoke(this, decision);
        }

        return results;
    }
}

/// <summary>CPU 持续高于阈值 → 优化后台进程。</summary>
public sealed class HighCpuRule : IOptimizationRule
{
    private DateTime? _since;

    public string Id => "high-cpu";
    public string Description => "CPU 持续高于阈值时触发进程优化";

    public bool IsEnabled(AppConfig config) => config.Optimization.AutoOptimizeEnabled;

    public RuleDecision Evaluate(RuleContext ctx)
    {
        var opt = ctx.Config.Optimization;

        if (ctx.Snapshot.CpuPercent < opt.CpuThresholdPercent)
        {
            _since = null;
            return RuleDecision.None(Id);
        }

        _since ??= ctx.Now;
        if ((ctx.Now - _since.Value).TotalSeconds < opt.CpuSustainSeconds) return RuleDecision.None(Id);

        _since = ctx.Now; // 触发后重新计时
        return new RuleDecision(Id, true,
            $"CPU {ctx.Snapshot.CpuPercent:F1}% 持续 {opt.CpuSustainSeconds}s 高于阈值 {opt.CpuThresholdPercent}%",
            "optimize-processes");
    }
}

/// <summary>内存占用持续高于阈值 → 释放内存。</summary>
public sealed class HighMemoryRule : IOptimizationRule
{
    private DateTime? _since;

    public string Id => "high-memory";
    public string Description => "内存占用持续高于阈值时触发内存释放";

    public bool IsEnabled(AppConfig config) => config.Optimization.AutoOptimizeEnabled;

    public RuleDecision Evaluate(RuleContext ctx)
    {
        var opt = ctx.Config.Optimization;
        var used = ctx.Snapshot.Memory.UsedPercent;

        if (used < opt.MemoryThresholdPercent)
        {
            _since = null;
            return RuleDecision.None(Id);
        }

        _since ??= ctx.Now;
        if ((ctx.Now - _since.Value).TotalSeconds < opt.MemorySustainSeconds) return RuleDecision.None(Id);

        _since = ctx.Now;
        return new RuleDecision(Id, true,
            $"内存占用 {used:F1}% 持续 {opt.MemorySustainSeconds}s 高于阈值 {opt.MemoryThresholdPercent}%",
            "release-memory");
    }
}

/// <summary>系统盘剩余空间低于阈值 → 触发垃圾清理。</summary>
public sealed class LowDiskSpaceRule : IOptimizationRule
{
    public string Id => "low-disk-space";
    public string Description => "系统盘剩余空间低于阈值时触发垃圾清理";

    public bool IsEnabled(AppConfig config) => config.Optimization.AutoOptimizeEnabled;

    public RuleDecision Evaluate(RuleContext ctx)
    {
        var disk = ctx.Snapshot.SystemDisk;
        if (disk == null) return RuleDecision.None(Id);

        var freePercent = 100.0 - disk.UsedPercent;
        var threshold = ctx.Config.Optimization.DiskFreeThresholdPercent;

        return freePercent < threshold
            ? new RuleDecision(Id, true,
                $"系统盘剩余空间 {freePercent:F1}% 低于阈值 {threshold}%", "clean")
            : RuleDecision.None(Id);
    }
}

/// <summary>存在无响应进程 → 结束该进程（受白名单与开关约束）。</summary>
public sealed class NotRespondingRule : IOptimizationRule
{
    public string Id => "not-responding";
    public string Description => "检测到无响应进程时结束该进程";

    public bool IsEnabled(AppConfig config)
        => config.Optimization.AutoOptimizeEnabled && config.Optimization.KillNotResponding;

    public RuleDecision Evaluate(RuleContext ctx)
    {
        foreach (var p in ctx.Snapshot.Processes)
        {
            if (!p.Responding && p.HasWindow)
            {
                return new RuleDecision(Id, true, $"进程 {p.Name}（PID {p.Pid}）无响应", "kill-unresponsive");
            }
        }

        return RuleDecision.None(Id);
    }
}
