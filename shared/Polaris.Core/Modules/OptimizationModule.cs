using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.Modules;

/// <summary>
/// 模块 1：AI 智能系统优化与清理。
/// 内部由若干服务组成：资源监控（宿主提供）、规则引擎、内存释放、进程优化、垃圾清理、性能优化。
/// 对外只暴露命令，UI 与云端都通过命令调用。
/// </summary>
public sealed class OptimizationModule : ModuleBase
{
    private readonly RuleEngine _rules = new();
    private readonly SemaphoreSlim _busy = new(1, 1);

    private CleanerService? _cleaner;
    private EventHandler<ResourceSnapshot>? _snapshotHandler;

    /// <summary>自动优化评估是否正在进行（0=空闲，1=进行中）。</summary>
    private int _evaluating;

    public override string Id => "optimization";
    public override string Name => "AI 智能优化与清理";
    public override string Description => "资源监控、规则化智能决策、内存释放、进程优化、垃圾清理与性能优化";
    public override ModuleCategory Category => ModuleCategory.Optimization;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("optimize", "一键优化（内存 + 进程 + 清理）"),
        ModuleCommand.Create("release-memory", "释放物理内存"),
        ModuleCommand.Create("optimize-processes", "结束后台闲置进程", isDangerous: true),
        ModuleCommand.Create("kill-unresponsive", "结束无响应进程", isDangerous: true),
        ModuleCommand.Create("scan-junk", "扫描垃圾文件"),
        ModuleCommand.Create("clean", "清理垃圾文件", requiresAdmin: true, isDangerous: true),
        ModuleCommand.Create("set-visual-effects", "设置视觉效果精简"),
        ModuleCommand.Create("set-services-optimization", "启停后台服务", requiresAdmin: true, isDangerous: true),
        ModuleCommand.Create("set-auto-mode", "开启/关闭后台静默自动优化"),
        ModuleCommand.Create("get-status", "获取模块状态")
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        _cleaner = new CleanerService(Context.Log);
        _snapshotHandler = (_, snapshot) =>
        {
            // 自动优化没开时直接返回：快照每秒都有，不必每次都排一个后台任务
            if (!Context.Config.Optimization.AutoOptimizeEnabled) return;

            // 上一次评估还没跑完就跳过这一次：否则同一条规则会被反复触发，
            // 每次都撞上"已有优化操作正在进行"，日志里全是无意义的失败记录
            if (Interlocked.CompareExchange(ref _evaluating, 1, 0) != 0) return;

            _ = Task.Run(async () =>
            {
                try { await EvaluateRulesAsync(snapshot).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref _evaluating, 0); }
            });
        };
        Context.Monitor.SnapshotAvailable += _snapshotHandler;
        Context.Log.Info(Id, $"已加载 {_rules.Rules.Count} 条优化规则");
        return Task.CompletedTask;
    }

    protected override ValueTask OnDisposeAsync()
    {
        if (_snapshotHandler != null) Context.Monitor.SnapshotAvailable -= _snapshotHandler;
        _busy.Dispose();
        return ValueTask.CompletedTask;
    }

    protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
        => command switch
        {
            "optimize" => RunExclusiveAsync("optimize", (p, c) => OptimizeAsync(args, p, c), ct),
            "release-memory" => RunExclusiveAsync("release-memory", ReleaseMemoryAsync, ct),
            "optimize-processes" => RunExclusiveAsync("optimize-processes", (p, c) => OptimizeProcessesAsync(args, p, c), ct),
            "kill-unresponsive" => RunExclusiveAsync("kill-unresponsive", (p, c) => KillUnresponsiveAsync(p, c), ct),
            "scan-junk" => RunExclusiveAsync("scan", ScanAsync, ct),
            "clean" => RunExclusiveAsync("clean", (p, c) => CleanAsync(args, p, c), ct),
            "set-visual-effects" => Task.FromResult(SetVisualEffects(args)),
            "set-services-optimization" => Task.FromResult(SetServicesOptimization(args)),
            "set-auto-mode" => Task.FromResult(SetAutoMode(args)),
            "get-status" => Task.FromResult(CommandResult.Ok("OK", GetStatus())),
            _ => Task.FromResult(CommandResult.Fail($"未知命令：{command}"))
        };

    // ---------------- 一键优化 ----------------

    private async Task<CommandResult> OptimizeAsync(JsonElement? args, IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var opt = Context.Config.Optimization;
        var doMemory = GetBool(args, "memory", opt.ReleaseMemoryOnOptimize);
        var doProcesses = GetBool(args, "processes", opt.KillIdleProcessesOnOptimize);
        var doClean = GetBool(args, "clean", opt.CleanOnOptimize);

        var summary = new StringBuilder();
        var data = new Dictionary<string, object?>();

        if (doMemory)
        {
            progress.Report(new ProgressReport(Id, "optimize", 2, "正在释放内存"));
            var mapper = MapProgress(progress, "optimize", 2, 40);
            var mem = ReleaseMemoryCore(mapper, ct);
            data["memory"] = mem;
            summary.Append($"内存释放 {mem.FreedMb:F0}MB（整理 {mem.ProcessesTrimmed} 个进程，跳过 {mem.ProcessesSkipped} 个）；");
        }

        if (doProcesses)
        {
            progress.Report(new ProgressReport(Id, "optimize", 42, "正在优化后台进程"));
            var result = OptimizeProcessesCore(onlyIdle: true, dryRun: opt.DryRun);
            data["processes"] = result;
            summary.Append($"终止 {result.Killed} 个闲置进程，释放约 {result.FreedMb:F0}MB；");
        }

        if (doClean)
        {
            progress.Report(new ProgressReport(Id, "optimize", 60, "正在清理垃圾文件"));
            var mapper = MapProgress(progress, "optimize", 60, 100);
            var clean = await _cleaner!.CleanAsync(Context.Config, Context.Config.Cleaner.EnabledItemIds, mapper, ct)
                .ConfigureAwait(false);
            data["clean"] = clean;
            summary.Append($"清理 {clean.DeletedFiles} 个文件，释放 {clean.FreedMb:F1}MB；");
        }

        if (summary.Length == 0) summary.Append("未选择任何优化子项");

        // 记录最近一次优化时间，供仪表盘"系统状态概览"展示。
        // 只改一个时间戳，所以原地写入后直接落盘：走 Replace 会广播"配置变更"，
        // 让所有模块重载配置（定时任务重建、限速规则强制同步），代价远大于这次写入。
        Context.Config.Optimization.LastOptimizeTime = DateTime.Now;
        Context.ConfigManager.Save();

        return CommandResult.Ok(summary.ToString().TrimEnd('；'), data);
    }

    private Task<CommandResult> ReleaseMemoryAsync(IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var result = ReleaseMemoryCore(progress, ct);
        return Task.FromResult(CommandResult.Ok(
            $"释放 {result.FreedMb:F0}MB，整理 {result.ProcessesTrimmed} 个进程，跳过 {result.ProcessesSkipped} 个（{result.Note}）",
            result));
    }

    /// <summary>
    /// 内存释放：按配置跳过小进程与受保护进程，降低对系统运行的扰动。
    /// </summary>
    private MemoryReleaseResult ReleaseMemoryCore(IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var opt = Context.Config.Optimization;
        var minBytes = (long)opt.MemoryTrimMinWorkingSetMb * 1024L * 1024L;

        HashSet<string>? protectedSet = opt.MemoryTrimSkipProtected
            ? ProcessOptimizerService.BuildProtectedSet(Context.Config)
            : null;

        Func<string, bool>? skip = protectedSet == null ? null : name => protectedSet.Contains(name);

        return NativeMemory.Release(purgeStandbyList: true, minBytes, skip, progress, ct);
    }

    private Task<CommandResult> OptimizeProcessesAsync(JsonElement? args, IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var onlyIdle = GetBool(args, "onlyIdle", true);
        var dryRun = GetBool(args, "dryRun", Context.Config.Optimization.DryRun);
        var result = OptimizeProcessesCore(onlyIdle, dryRun, progress);
        return Task.FromResult(CommandResult.Ok(
            $"终止 {result.Killed} 个进程，跳过 {result.Skipped} 个，失败 {result.Failed} 个，释放约 {result.FreedMb:F0}MB",
            result));
    }

    private Task<CommandResult> KillUnresponsiveAsync(IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var result = OptimizeProcessesCore(onlyIdle: false, Context.Config.Optimization.DryRun, progress, onlyUnresponsive: true);
        return Task.FromResult(CommandResult.Ok(
            $"结束 {result.Killed} 个无响应进程，跳过 {result.Skipped} 个，失败 {result.Failed} 个", result));
    }

    private ProcessOptimizeResult OptimizeProcessesCore(
        bool onlyIdle,
        bool dryRun,
        IProgress<ProgressReport>? progress = null,
        bool onlyUnresponsive = false)
    {
        var snapshot = Context.Monitor.Latest;
        if (snapshot == null) return new ProcessOptimizeResult(0, 0, 0, 0, new[] { "监控数据尚未就绪" });

        var candidates = ProcessOptimizerService.FindCandidates(
            Context.Config, snapshot, onlyIdle && !onlyUnresponsive, includeUnresponsive: onlyUnresponsive);

        progress?.Report(new ProgressReport(Id, "optimize-processes", 50,
            $"发现 {candidates.Count(c => c.CanKill)} 个可优化进程"));

        var result = ProcessOptimizerService.Kill(candidates, dryRun);

        foreach (var line in result.Details.Take(50)) Context.Log.Info(Id, line);

        progress?.Report(new ProgressReport(Id, "optimize-processes", 100, "进程优化完成") { IsCompleted = true });
        return result;
    }

    private async Task<CommandResult> ScanAsync(IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var result = await _cleaner!.ScanAsync(Context.Config, progress, ct).ConfigureAwait(false);
        return CommandResult.Ok($"共发现 {result.TotalFiles} 个文件，约 {result.TotalMb:F1}MB", result);
    }

    private async Task<CommandResult> CleanAsync(JsonElement? args, IProgress<ProgressReport> progress, CancellationToken ct)
    {
        var ids = GetStringArray(args, "items");
        if (ids.Length == 0) ids = Context.Config.Cleaner.EnabledItemIds.ToArray();

        var result = await _cleaner!.CleanAsync(Context.Config, ids, progress, ct).ConfigureAwait(false);
        var message = $"清理 {result.DeletedFiles} 个文件，释放 {result.FreedMb:F1}MB，失败 {result.FailedFiles} 个";

        // 一个文件都没删掉、却全是失败：系统目录需要管理员权限，或者是文件正被别的程序占用。
        // 这时不能报"成功"，否则界面和远程控制端都会误以为已经清干净了。
        if (result.DeletedFiles == 0 && result.FailedFiles > 0)
        {
            var hint = NativePower.IsAdministrator()
                ? "（文件可能正被其他程序占用）"
                : "（可能是权限不足，系统目录需要以管理员身份运行）";
            return CommandResult.Fail(message + hint, result);
        }

        return CommandResult.Ok(message, result);
    }

    // ---------------- 开关型命令 ----------------

    private CommandResult SetVisualEffects(JsonElement? args)
    {
        var reduce = GetBool(args, "reduce", true);
        var result = PerformanceTweakService.SetVisualEffects(reduce);

        var edited = Context.ConfigManager.CloneCurrent();
        edited.Optimization.VisualEffectsReduced = reduce;
        Context.ConfigManager.Replace(edited, "视觉效果设置已更新");

        return result.Success
            ? CommandResult.Ok(result.Message, result)
            : CommandResult.Fail(result.Message, result);
    }

    private CommandResult SetServicesOptimization(JsonElement? args)
    {
        var enable = GetBool(args, "enable", true);
        var names = GetStringArray(args, "services");
        if (names.Length == 0) names = Context.Config.Optimization.ServicesToStop.ToArray();

        if (names.Length == 0)
            return CommandResult.Fail("没有可处理的后台服务（未指定 services，且配置里的 ServicesToStop 为空）");

        var result = PerformanceTweakService.ApplyServices(stop: enable, names);

        var edited = Context.ConfigManager.CloneCurrent();
        edited.Optimization.ServicesOptimizationEnabled = enable;
        Context.ConfigManager.Replace(edited, "后台服务优化设置已更新");

        if (result.Failed == 0)
            return CommandResult.Ok($"成功 {result.Succeeded} 项，跳过 {result.Skipped} 项", result);

        // 失败原因取第一条明细（权限不足 / 不支持停止 / 操作异常），不再一律写成"需要管理员权限"
        var reason = result.Details.FirstOrDefault() ?? "未知原因";
        return CommandResult.Fail($"成功 {result.Succeeded} 项，失败 {result.Failed} 项：{reason}", result);
    }

    private CommandResult SetAutoMode(JsonElement? args)
    {
        var enabled = GetBool(args, "enabled", true);

        var edited = Context.ConfigManager.CloneCurrent();
        edited.Optimization.AutoOptimizeEnabled = enabled;
        Context.ConfigManager.Replace(edited, "自动优化设置已更新");

        return CommandResult.Ok(enabled ? "后台静默自动优化已开启" : "后台静默自动优化已关闭");
    }

    private object GetStatus() => new
    {
        autoOptimize = Context.Config.Optimization.AutoOptimizeEnabled,
        dryRun = Context.Config.Optimization.DryRun,
        rules = _rules.Rules.Select(r => new { r.Id, r.Description }),
        builtinCleanItems = CleanerService.BuiltinItems.Count,
        customCleanItems = Context.Config.CustomCleanItems.Count
    };

    // ---------------- 自动优化（后台静默） ----------------

    private async Task EvaluateRulesAsync(ResourceSnapshot snapshot)
    {
        try
        {
            var config = Context.Config;
            if (!config.Optimization.AutoOptimizeEnabled) return;

            var decisions = _rules.Evaluate(snapshot, config);
            if (decisions.Count == 0) return;

            foreach (var decision in decisions)
            {
                Context.Log.Info(Id, $"[自动优化] 规则 {decision.RuleId} 触发：{decision.Reason}");

                if (config.Optimization.DryRun)
                {
                    Context.Log.Info(Id, $"[自动优化] 演练模式，跳过执行 {decision.Command}");
                    continue;
                }

                var result = await ExecuteAsync(decision.Command, null, Context.AppShutdownToken).ConfigureAwait(false);
                Context.Log.Info(Id, $"[自动优化] {decision.Command} → {result.Message}");
            }
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, "自动优化执行失败", ex);
        }
    }

    // ---------------- 辅助 ----------------

    /// <summary>把子任务的 0~100 进度映射到总体区间，避免进度条来回跳。</summary>
    private static IProgress<ProgressReport> MapProgress(
        IProgress<ProgressReport> target, string operation, double from, double to)
        => new InlineProgress<ProgressReport>(r =>
            target.Report(new ProgressReport(r.ModuleId, operation, from + r.Percent * (to - from) / 100.0, r.Message)
            {
                IsCompleted = r.IsCompleted,
                IsCancelled = r.IsCancelled
            }));

    private async Task<CommandResult> RunExclusiveAsync(
        string operation,
        Func<IProgress<ProgressReport>, CancellationToken, Task<CommandResult>> body,
        CancellationToken ct)
    {
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
            return CommandResult.Fail("已有优化操作正在进行，请等待其完成或取消");

        try
        {
            var progress = new InlineProgress<ProgressReport>(r => Context.Events.Publish(r));
            Report(operation, 0, "开始执行");
            var result = await body(progress, ct).ConfigureAwait(false);
            Report(operation, 100, result.Message, completed: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            Report(operation, 0, "操作已取消", cancelled: true);
            return CommandResult.Fail("操作已取消");
        }
        finally
        {
            _busy.Release();
        }
    }
}
