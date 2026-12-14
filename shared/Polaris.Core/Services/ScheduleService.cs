using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;

namespace SmartPCManager.Services;

/// <summary>定时动作被触发后的结果（界面可据此提示）。</summary>
public sealed record ScheduledActionTriggeredEvent(
    string ActionId, string Name, bool Success, string Message, bool Manual);

/// <summary>一条定时动作的运行快照（配置 + 下次执行时间）。</summary>
public sealed record ScheduledActionSnapshot(
    string Id, string Name, string ModuleId, string Command, string Mode, string DailyTime,
    DateTime? OnceAt, bool Enabled, string ArgsJson, DateTime? NextRun);

/// <summary>
/// 通用定时服务：按配置在进程内定时调用模块命令。
///
/// 与系统控制模块里的定时关机共用同一套思路（后台循环 + 到点执行 + 配置变更重建），
/// 区别是触发的是任意模块命令，因此只由 SchedulerModule 在校验过白名单后使用。
///
/// 两个刻意的设计：
/// 1) 分段等待：每段最多 1 分钟，醒来后按"现在"重新算剩余时间。
///    系统时间被改（夏令时、手动校时）时不会等到第二天才纠正。
/// 2) 同一个动作不并发执行：上一次还没跑完（例如清理磁盘很慢）就跳过这一次并记日志。
/// </summary>
public sealed class ScheduleService : IDisposable
{
    private const string Source = "ScheduleService";

    private static readonly TimeSpan MaxWaitStep = TimeSpan.FromMinutes(1);

    private readonly ILogSink _log;
    private readonly Func<string, string, JsonElement?, CancellationToken, Task<CommandResult>> _dispatch;
    private readonly IEventBus? _events;

    private readonly object _lock = new();
    private readonly List<Runtime> _runtimes = new();
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public ScheduleService(
        ILogSink log,
        Func<string, string, JsonElement?, CancellationToken, Task<CommandResult>> dispatch,
        IEventBus? events = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _events = events;
    }

    /// <summary>按配置重建全部定时动作（启动时与配置变更时调用）。只有启用的动作会真正开始计时。</summary>
    public void Reload(IEnumerable<ScheduledActionDefinition> actions)
    {
        CancelAll();

        var list = actions?.ToList() ?? new List<ScheduledActionDefinition>();
        var cts = new CancellationTokenSource();

        lock (_lock)
        {
            _cts = cts;
            foreach (var def in list)
            {
                var runtime = new Runtime(def);
                _runtimes.Add(runtime);

                if (def.Enabled)
                {
                    // 同步算好下次执行时间：界面立刻就能看到，不依赖后台任务抢到时间片
                    runtime.NextRun = ComputeDelay(def, out var next) == null ? null : next;
                    runtime.Runner = Task.Run(() => RunAsync(runtime, cts.Token), CancellationToken.None);
                }
            }
        }

        _log.Info(Source, $"已加载 {list.Count(a => a.Enabled)} 个定时动作（共 {list.Count} 个）");
    }

    /// <summary>停止全部定时动作。</summary>
    public void Stop() => CancelAll();

    /// <summary>全部动作的快照；停用的动作没有下次执行时间。</summary>
    public IReadOnlyList<ScheduledActionSnapshot> GetSnapshot()
    {
        lock (_lock)
        {
            return _runtimes.Select(r => r.ToSnapshot()).ToList();
        }
    }

    /// <summary>立即执行一次指定动作（停用的动作也允许手动执行）。</summary>
    public async Task<CommandResult> RunNowAsync(ScheduledActionDefinition action, CancellationToken ct)
    {
        if (action == null) return CommandResult.Fail("缺少定时动作");

        // 已经在计时的动作复用同一个运行实例，手动执行与到点执行不会并发
        Runtime? runtime;
        lock (_lock)
        {
            runtime = _runtimes.FirstOrDefault(r =>
                string.Equals(r.Definition.Id, action.Id, StringComparison.OrdinalIgnoreCase));
        }

        runtime ??= new Runtime(action);
        return await TriggerAsync(runtime, ct, manual: true).ConfigureAwait(false);
    }

    /// <summary>解析每日执行时间（HH:mm）。只接受 00:00–23:59，避免 "3" 被当成 3 天。</summary>
    public static bool TryParseDailyTime(string? text, out TimeSpan timeOfDay)
    {
        timeOfDay = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeSpan.TryParse(text.Trim(), out var parsed)) return false;
        if (parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1)) return false;

        timeOfDay = parsed;
        return true;
    }

    /// <summary>计算距离下次执行的等待时间；返回 null 表示不再执行。</summary>
    public static TimeSpan? ComputeDelay(ScheduledActionDefinition def, out DateTime? next)
    {
        next = null;
        var now = DateTime.Now;

        if (string.Equals(def.Mode, "once", StringComparison.OrdinalIgnoreCase))
        {
            if (def.OnceAt == null) return null;
            next = def.OnceAt;
            return def.OnceAt > now ? def.OnceAt.Value - now : null;
        }

        // daily（默认）
        if (!TryParseDailyTime(def.DailyTime, out var timeOfDay)) timeOfDay = TimeSpan.FromHours(3);
        var today = now.Date + timeOfDay;
        next = today > now ? today : today.AddDays(1);
        return next.Value - now;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAll();
    }

    // ---------------- 内部实现 ----------------

    private async Task RunAsync(Runtime runtime, CancellationToken ct)
    {
        var def = runtime.Definition;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = ComputeDelay(def, out var next);
                runtime.NextRun = next;

                if (delay == null || next == null)
                {
                    _log.Info(Source, $"定时动作 {def.Name} 的时间已过或无效，不再执行");
                    return;
                }

                // 分段等待：每段最多 1 分钟，醒来后按"现在"重新算剩余时间
                while (!ct.IsCancellationRequested)
                {
                    var remaining = next.Value - DateTime.Now;
                    if (remaining <= TimeSpan.Zero) break;
                    await Task.Delay(remaining < MaxWaitStep ? remaining : MaxWaitStep, ct).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested) return;

                await TriggerAsync(runtime, ct, manual: false).ConfigureAwait(false);

                // once 只执行一次；daily 继续等下一次
                if (!string.Equals(def.Mode, "daily", StringComparison.OrdinalIgnoreCase))
                {
                    runtime.NextRun = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消（配置变更、程序退出）
        }
        catch (Exception ex)
        {
            _log.Error(Source, $"定时动作 {def.Name} 调度失败", ex);
        }
    }

    private async Task<CommandResult> TriggerAsync(Runtime runtime, CancellationToken ct, bool manual)
    {
        var def = runtime.Definition;

        if (Interlocked.CompareExchange(ref runtime.Running, 1, 0) != 0)
        {
            var busy = CommandResult.Fail($"定时动作 {def.Name} 上一次执行尚未结束，已跳过");
            _log.Warn(Source, busy.Message);
            return busy;
        }

        try
        {
            _log.Info(Source, $"定时动作触发：{def.Name} → {def.ModuleId}/{def.Command}{(manual ? "（手动）" : "")}");

            var result = await _dispatch(def.ModuleId, def.Command, ParseArgs(def.ArgsJson), ct).ConfigureAwait(false);

            if (result.Success) _log.Info(Source, $"定时动作 {def.Name} 完成：{result.Message}");
            else _log.Warn(Source, $"定时动作 {def.Name} 失败：{result.Message}");

            _events?.Publish(new ScheduledActionTriggeredEvent(def.Id, def.Name, result.Success, result.Message, manual));
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(Source, $"定时动作 {def.Name} 执行异常", ex);
            _events?.Publish(new ScheduledActionTriggeredEvent(def.Id, def.Name, false, ex.Message, manual));
            return CommandResult.Fail($"执行失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref runtime.Running, 0);
        }
    }

    private JsonElement? ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            _log.Warn(Source, $"定时动作参数不是合法 JSON，已忽略：{ex.Message}");
            return null;
        }
    }

    private void CancelAll()
    {
        CancellationTokenSource? cts;

        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _runtimes.Clear();
        }

        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { /* 已释放 */ }

        cts?.Dispose();
    }

    private sealed class Runtime
    {
        public Runtime(ScheduledActionDefinition definition) => Definition = definition;

        public ScheduledActionDefinition Definition { get; }
        public DateTime? NextRun { get; set; }
        public int Running;
        public Task? Runner { get; set; }

        public ScheduledActionSnapshot ToSnapshot()
        {
            var d = Definition;
            return new ScheduledActionSnapshot(
                d.Id, d.Name, d.ModuleId, d.Command, d.Mode, d.DailyTime, d.OnceAt, d.Enabled, d.ArgsJson, NextRun);
        }
    }
}
