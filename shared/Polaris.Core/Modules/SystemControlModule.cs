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
/// 模块 2：系统控制。
/// 通过原生 API 实现关机/重启/休眠/睡眠/注销/锁屏，并支持倒计时与定时任务。
/// 新增控制能力只需扩展 PowerAction 与命令表。
/// </summary>
public sealed class SystemControlModule : ModuleBase
{
    private readonly List<ScheduledTaskRuntime> _tasks = new();
    private readonly object _lock = new();
    private EventHandler<ConfigChangedEventArgs>? _configHandler;

    /// <summary>上一次已装载的定时任务指纹（用于跳过与定时任务无关的配置变更）。</summary>
    private string? _appliedFingerprint;

    public override string Id => "system-control";
    public override string Name => "系统控制";
    public override string Description => "关机、重启、休眠、睡眠、注销、锁屏与定时任务";
    public override ModuleCategory Category => ModuleCategory.SystemControl;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("shutdown", "关机", isDangerous: true),
        ModuleCommand.Create("restart", "重启", isDangerous: true),
        ModuleCommand.Create("hibernate", "休眠"),
        ModuleCommand.Create("sleep", "睡眠"),
        ModuleCommand.Create("logoff", "注销当前用户", isDangerous: true),
        ModuleCommand.Create("lock", "锁定工作站"),
        ModuleCommand.Create("abort", "取消已发起的关机倒计时"),
        ModuleCommand.Create("schedule-add", "新增定时任务"),
        ModuleCommand.Create("schedule-remove", "删除定时任务"),
        ModuleCommand.Create("schedule-list", "查看定时任务"),
        ModuleCommand.Create("run-as-admin", "以管理员身份重新启动本程序", requiresAdmin: false)
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        // 仅在模块运行期间才重建定时任务，避免停止后又被配置变更"复活"
        _configHandler = (_, e) =>
        {
            if (State != ModuleState.Running) return;

            // 只有定时任务这一段真的变了才重建：任何配置改动（换主题、改清理阈值……）都会走到这里，
            // 每次都取消并重建全部计时任务没有意义，还会多刷一行日志
            if (Fingerprint(e.Config) == _appliedFingerprint) return;

            ReloadTasks(e.Config);
        };
        Context.ConfigManager.ConfigChanged += _configHandler;
        return Task.CompletedTask;
    }

    protected override Task OnStartAsync(CancellationToken ct)
    {
        ReloadTasks(Context.Config);
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync(CancellationToken ct)
    {
        CancelAllTasks();
        return Task.CompletedTask;
    }

    protected override ValueTask OnDisposeAsync()
    {
        if (_configHandler != null) Context.ConfigManager.ConfigChanged -= _configHandler;
        CancelAllTasks();
        return ValueTask.CompletedTask;
    }

    protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        switch (command)
        {
            case "shutdown":
            case "restart":
            case "hibernate":
            case "sleep":
            case "logoff":
            case "lock":
                return Task.FromResult(ExecutePowerCommand(command, args));

            case "abort":
            {
                var ok = NativePower.AbortShutdown(out var error);
                return Task.FromResult(ok
                    ? CommandResult.Ok("已取消关机倒计时")
                    : CommandResult.Fail($"取消失败：{error}"));
            }

            case "run-as-admin":
            {
                // 单文件发布时程序集 Location 为空，所以只用 ProcessPath（它就是 EXE 的完整路径）
                var exe = Environment.ProcessPath ?? string.Empty;
                var ok = NativePower.RunAsAdministrator(exe, out var error);
                return Task.FromResult(ok
                    ? CommandResult.Ok("已请求以管理员身份重新启动，请确认 UAC 提示")
                    : CommandResult.Fail($"提权失败：{error}"));
            }

            case "schedule-add":
                return Task.FromResult(AddScheduledTask(args));

            case "schedule-remove":
                return Task.FromResult(RemoveScheduledTask(GetString(args, "id")));

            case "schedule-list":
                return Task.FromResult(CommandResult.Ok("OK", GetTaskSnapshot()));

            default:
                return Task.FromResult(CommandResult.Fail($"未知命令：{command}"));
        }
    }

    // ---------------- 电源控制 ----------------

    private CommandResult ExecutePowerCommand(string command, JsonElement? args, int? timeoutOverride = null)
    {
        if (!TryParseAction(command, out var action))
            return CommandResult.Fail($"不支持的动作：{command}");

        var settings = Context.Config.SystemControl;
        var requestedTimeout = Math.Max(0, timeoutOverride ?? GetInt(args, "timeout", settings.DefaultCountdownSeconds));
        var force = GetBool(args, "force", settings.ForceCloseApps);
        var message = GetString(args, "message") ?? settings.ShutdownMessage;

        // 倒计时只对关机/重启有效：Windows 的 InitiateSystemShutdown 只支持这两种动作，
        // 注销/睡眠/休眠/锁屏在 NativePower 里是立即执行的。
        // 以前不管什么动作都按"timeout 秒后执行，可用 abort 取消"回复，与实际行为不符。
        var supportsCountdown = action is PowerAction.Shutdown or PowerAction.Restart;
        var timeout = supportsCountdown ? requestedTimeout : 0;

        var ok = NativePower.Execute(action, timeout, force, message, out var error);
        if (!ok) return CommandResult.Fail(error);

        Context.Log.Info(Id, $"已执行 {action}（倒计时 {timeout}s，强制关闭：{force}）");

        if (supportsCountdown && timeout > 0)
            return CommandResult.Ok($"系统将在 {timeout} 秒后{Describe(action)}，可用 abort 命令取消");

        return CommandResult.Ok(requestedTimeout > 0
            ? $"已执行{Describe(action)}（该动作不支持倒计时，已立即执行）"
            : $"已执行{Describe(action)}");
    }

    private static bool TryParseAction(string name, out PowerAction action)
    {
        switch (name.ToLowerInvariant())
        {
            case "shutdown": action = PowerAction.Shutdown; return true;
            case "restart": action = PowerAction.Restart; return true;
            case "hibernate": action = PowerAction.Hibernate; return true;
            case "sleep": action = PowerAction.Sleep; return true;
            case "logoff": action = PowerAction.Logoff; return true;
            case "lock": action = PowerAction.Lock; return true;
            default: action = PowerAction.Shutdown; return false;
        }
    }

    private static string Describe(PowerAction action) => action switch
    {
        PowerAction.Shutdown => "关机",
        PowerAction.Restart => "重启",
        PowerAction.Hibernate => "休眠",
        PowerAction.Sleep => "睡眠",
        PowerAction.Logoff => "注销",
        PowerAction.Lock => "锁屏",
        _ => "操作"
    };

    // ---------------- 定时任务 ----------------

    private CommandResult AddScheduledTask(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object })
            return CommandResult.Fail("任务参数必须是 JSON 对象");

        var task = args.Value.Deserialize<ScheduledTaskDefinition>(ConfigManager.Options);
        if (task == null || string.IsNullOrWhiteSpace(task.Name))
            return CommandResult.Fail("任务名称不能为空");

        if (string.IsNullOrWhiteSpace(task.Id)) task.Id = Guid.NewGuid().ToString("N");
        if (!TryParseAction(task.Action, out _))
            return CommandResult.Fail($"不支持的动作：{task.Action}");

        task.Mode = (task.Mode ?? string.Empty).Trim().ToLowerInvariant();

        // 倒计时从"现在"开始计时，并立刻落成绝对截止时间：
        // 之后重启程序或改别的配置都不会让它重新计时，更不会在下次开机时突然开始倒计时。
        if (task.Mode == "countdown")
        {
            task.DelaySeconds = Math.Clamp(task.DelaySeconds, 1, 604800);
            task.OnceAt = DateTime.Now.AddSeconds(task.DelaySeconds);
        }

        if (!TryValidateSchedule(task, out var reason))
            return CommandResult.Fail(reason);

        if (task.Mode == "once" && task.OnceAt <= DateTime.Now)
            return CommandResult.Fail("指定时间必须晚于当前时间");

        task.DaysOfWeek = ScheduleTime.NormalizeDays(task.DaysOfWeek);

        var edited = Context.ConfigManager.CloneCurrent();
        edited.ScheduledTasks.RemoveAll(t => t.Id == task.Id);
        edited.ScheduledTasks.Add(task);
        Context.ConfigManager.Replace(edited, $"已新增定时任务：{task.Name}");

        return CommandResult.Ok($"已新增定时任务：{task.Name}", task);
    }

    private CommandResult RemoveScheduledTask(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("缺少任务 Id");

        var edited = Context.ConfigManager.CloneCurrent();
        var target = edited.ScheduledTasks.FirstOrDefault(t => t.Id == id);
        if (target == null) return CommandResult.Fail("未找到该定时任务（可能已被删除）");

        edited.ScheduledTasks.RemoveAll(t => t.Id == id);
        Context.ConfigManager.Replace(edited, "已删除定时任务");
        return CommandResult.Ok($"已删除定时任务：{target.Name}");
    }

    private static string Fingerprint(AppConfig config)
        => JsonSerializer.Serialize(config.ScheduledTasks, ConfigManager.Options);

    private IReadOnlyList<object> GetTaskSnapshot()
    {
        var nextRuns = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var t in _tasks) nextRuns[t.Definition.Id] = t.NextRun;
        }

        // 以配置为准：没在运行的任务（已停用、时间无效）也列出来，界面才能看到并删除
        return Context.Config.ScheduledTasks
            .Select(def => (object)new
            {
                def.Id,
                def.Name,
                def.Action,
                def.Mode,
                def.DelaySeconds,
                def.DailyTime,
                def.DaysOfWeek,
                def.OnceAt,
                def.Enabled,
                nextRun = nextRuns.TryGetValue(def.Id, out var next) ? next : null
            })
            .ToList();
    }

    /// <summary>
    /// 校验定时任务的模式与时间。无效的任务不会执行：电源动作一旦误触发就是关机，
    /// 所以这里宁可拒绝，也不做"猜一个默认值"之类的回落。
    /// </summary>
    internal static bool TryValidateSchedule(ScheduledTaskDefinition task, out string reason)
    {
        reason = string.Empty;
        if (task == null)
        {
            reason = "缺少定时任务";
            return false;
        }

        switch (task.Mode)
        {
            case "countdown":
                if (task.OnceAt == null)
                {
                    reason = "倒计时任务缺少截止时间（旧版本遗留），请删除后重新创建";
                    return false;
                }
                return true;

            case "once":
                if (task.OnceAt == null)
                {
                    reason = "指定时间模式必须提供执行时间";
                    return false;
                }
                return true;

            case "daily":
                if (!ScheduleTime.TryParseTimeOfDay(task.DailyTime, out _))
                {
                    reason = "执行时间格式应为 HH:mm";
                    return false;
                }
                return true;

            case "weekly":
                if (!ScheduleTime.TryParseTimeOfDay(task.DailyTime, out _))
                {
                    reason = "执行时间格式应为 HH:mm";
                    return false;
                }
                if (ScheduleTime.NormalizeDays(task.DaysOfWeek).Count == 0)
                {
                    reason = "每周模式必须至少选择一个星期";
                    return false;
                }
                return true;

            default:
                reason = $"不支持的模式：{task.Mode}";
                return false;
        }
    }

    /// <summary>按当前配置重建全部定时任务（配置变更时调用）。</summary>
    private void ReloadTasks(AppConfig config)
    {
        _appliedFingerprint = Fingerprint(config);

        CancelAllTasks();
        var count = 0;

        lock (_lock)
        {
            foreach (var def in config.ScheduledTasks.Where(t => t.Enabled))
            {
                if (!TryParseAction(def.Action, out _))
                {
                    Context.Log.Warn(Id, $"定时任务 {def.Name} 的动作无效，已忽略：{def.Action}");
                    continue;
                }

                if (!TryValidateSchedule(def, out var reason))
                {
                    Context.Log.Warn(Id, $"定时任务 {def.Name} 无效，已忽略：{reason}");
                    continue;
                }

                var runtime = new ScheduledTaskRuntime { Definition = def };
                _tasks.Add(runtime);
                // 同步算好下次执行时间：界面立刻就能看到，不依赖后台任务抢到时间片
                runtime.NextRun = ScheduleTime.NextRun(
                    def.Mode, def.DailyTime, def.OnceAt, def.DaysOfWeek, DateTime.Now);
                runtime.Runner = Task.Run(() => RunTaskAsync(runtime, runtime.Cts.Token));
                count++;
            }
        }

        Context.Log.Info(Id, $"已加载 {count} 个定时任务");
    }

    private async Task RunTaskAsync(ScheduledTaskRuntime runtime, CancellationToken ct)
    {
        var def = runtime.Definition;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var next = ScheduleTime.NextRun(def.Mode, def.DailyTime, def.OnceAt, def.DaysOfWeek, DateTime.Now);
                runtime.NextRun = next;

                if (next == null)
                {
                    Context.Log.Info(Id, $"定时任务 {def.Name} 已过期或时间无效，不再执行");
                    return;
                }

                // 分段等待到点；到点时电脑在休眠或程序被挂起，视为错过，不补执行（避免刚唤醒就关机）
                if (!await ScheduleTime.WaitUntilAsync(next.Value, ct).ConfigureAwait(false))
                {
                    Context.Log.Warn(Id,
                        $"定时任务 {def.Name} 错过了 {next.Value:yyyy-MM-dd HH:mm}（到点时程序未运行或电脑在休眠），本次不执行");
                    continue;
                }

                Context.Log.Info(Id, $"定时任务触发：{def.Name} → {def.Action}");
                // 定时任务到点立即执行，不再叠加倒计时
                var result = ExecutePowerCommand(def.Action, null, timeoutOverride: 0);
                if (!result.Success) Context.Log.Warn(Id, $"定时任务 {def.Name} 执行失败：{result.Message}");

                // countdown / once 只执行一次；daily / weekly 继续循环等待下一次
                if (!ScheduleTime.IsRepeating(def.Mode))
                {
                    runtime.NextRun = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, $"定时任务 {def.Name} 执行失败", ex);
        }
    }

    private void CancelAllTasks()
    {
        lock (_lock)
        {
            foreach (var t in _tasks)
            {
                try { t.Cts.Cancel(); } catch { /* 忽略 */ }
                t.Cts.Dispose();
            }
            _tasks.Clear();
        }
    }

    private sealed class ScheduledTaskRuntime
    {
        public ScheduledTaskDefinition Definition { get; init; } = null!;
        public CancellationTokenSource Cts { get; } = new();
        public Task? Runner { get; set; }
        public DateTime? NextRun { get; set; }
    }
}
