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
            if (State == ModuleState.Running) ReloadTasks(e.Config);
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
        var timeout = timeoutOverride ?? GetInt(args, "timeout", settings.DefaultCountdownSeconds);
        var force = GetBool(args, "force", settings.ForceCloseApps);
        var message = GetString(args, "message") ?? settings.ShutdownMessage;

        var ok = NativePower.Execute(action, Math.Max(0, timeout), force, message, out var error);
        if (!ok) return CommandResult.Fail(error);

        Context.Log.Info(Id, $"已执行 {action}（倒计时 {timeout}s，强制关闭：{force}）");
        return CommandResult.Ok(timeout > 0
            ? $"系统将在 {timeout} 秒后{Describe(action)}，可用 abort 命令取消"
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
        var removed = edited.ScheduledTasks.RemoveAll(t => t.Id == id);
        if (removed == 0) return CommandResult.Fail($"未找到任务：{id}");

        Context.ConfigManager.Replace(edited, "已删除定时任务");
        return CommandResult.Ok($"已删除任务 {id}");
    }

    private IReadOnlyList<object> GetTaskSnapshot()
    {
        lock (_lock)
        {
            return _tasks.Select(t => (object)new
            {
                t.Definition.Id,
                t.Definition.Name,
                t.Definition.Action,
                t.Definition.Mode,
                t.Definition.DelaySeconds,
                t.Definition.DailyTime,
                t.Definition.OnceAt,
                t.Definition.Enabled,
                nextRun = t.NextRun
            }).ToList();
        }
    }

    /// <summary>按当前配置重建全部定时任务（配置变更时调用）。</summary>
    private void ReloadTasks(AppConfig config)
    {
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

                var runtime = new ScheduledTaskRuntime { Definition = def };
                _tasks.Add(runtime);
                runtime.Runner = Task.Run(() => RunTaskAsync(runtime, runtime.Cts.Token));
                count++;
            }
        }

        Context.Log.Info(Id, $"已加载 {count} 个定时任务");
    }

    private async Task RunTaskAsync(ScheduledTaskRuntime runtime, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = ComputeDelay(runtime.Definition, out var next);
                runtime.NextRun = next;

                if (delay == null)
                {
                    Context.Log.Info(Id, $"定时任务 {runtime.Definition.Name} 已过期或时间无效，不再执行");
                    return;
                }

                await Task.Delay(delay.Value, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                Context.Log.Info(Id, $"定时任务触发：{runtime.Definition.Name} → {runtime.Definition.Action}");
                // 定时任务到点立即执行，不再叠加倒计时
                ExecutePowerCommand(runtime.Definition.Action, null, timeoutOverride: 0);

                // countdown / once 只执行一次；daily 继续循环等待下一次
                if (runtime.Definition.Mode != "daily") return;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, $"定时任务 {runtime.Definition.Name} 执行失败", ex);
        }
    }

    /// <summary>计算距离下次执行的等待时间；返回 null 表示不再执行。</summary>
    private static TimeSpan? ComputeDelay(ScheduledTaskDefinition def, out DateTime? next)
    {
        next = null;
        var now = DateTime.Now;

        switch (def.Mode)
        {
            case "countdown":
            {
                var seconds = Math.Max(1, def.DelaySeconds);
                next = now.AddSeconds(seconds);
                return TimeSpan.FromSeconds(seconds);
            }

            case "daily":
            {
                if (!TimeSpan.TryParse(def.DailyTime, out var timeOfDay)) timeOfDay = TimeSpan.FromHours(23);
                var today = now.Date + timeOfDay;
                next = today > now ? today : today.AddDays(1);
                return next.Value - now;
            }

            case "once":
            {
                if (def.OnceAt == null) return null;
                next = def.OnceAt;
                return def.OnceAt > now ? def.OnceAt.Value - now : null;
            }

            default:
                return null;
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
