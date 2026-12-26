using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.Modules;

/// <summary>可被定时的动作（界面下拉框与白名单共用同一份）。</summary>
/// <param name="ModuleId">目标模块。</param>
/// <param name="Command">目标命令。</param>
/// <param name="Display">界面显示名。</param>
/// <param name="RequiresAdmin">是否需要管理员权限才能生效。</param>
/// <param name="ToggleEnabled">非空表示这是"启用/停用某条规则"动作，值为要写入的 enabled。</param>
public sealed record SchedulableAction(
    string ModuleId, string Command, string Display, bool RequiresAdmin, bool? ToggleEnabled = null)
{
    /// <summary>是否必须指定一条资源限制规则。</summary>
    public bool NeedsRuleId => ToggleEnabled.HasValue;
}

/// <summary>
/// 定时任务模块：到点自动执行「资源限制」与「AI 优化」的预设动作。
///
/// 安全边界：
/// - 只允许白名单（<see cref="Catalog"/>）里的（模块, 命令），定时任务不会被当成任意命令执行器；
/// - 导入的旧配置同样要过白名单，不合法的动作只记日志、不计时；
/// - 不在 RemotePolicy 的远程白名单里，云端不能新增、修改或触发定时动作。
/// </summary>
public sealed class SchedulerModule : ModuleBase
{
    private const int MaxArgsLength = 4096;

    private ScheduleService? _service;

    /// <summary>上一次已装载的定时动作指纹（用于跳过与定时任务无关的配置变更）。</summary>
    private string? _appliedFingerprint;

    public override string Id => "scheduler";
    public override string Name => "定时任务";
    public override string Description => "到点自动执行资源限制与 AI 优化的预设动作";
    public override ModuleCategory Category => ModuleCategory.Configuration;

    /// <summary>可被定时的动作白名单。</summary>
    public static IReadOnlyList<SchedulableAction> Catalog { get; } = new[]
    {
        new SchedulableAction("optimization", "optimize", "一键优化", false),
        new SchedulableAction("optimization", "clean", "扫描并清理垃圾", false),
        new SchedulableAction("optimization", "release-memory", "释放内存", false),
        new SchedulableAction("optimization", "optimize-processes", "优化后台进程", false),
        new SchedulableAction("limiter", "apply-now", "重新同步限速规则", true),
        new SchedulableAction("limiter", "release-all", "解除全部限制", true),
        new SchedulableAction("limiter", "toggle-rule", "启用规则", true, ToggleEnabled: true),
        new SchedulableAction("limiter", "toggle-rule", "停用规则", true, ToggleEnabled: false)
    };

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("list", "列出全部定时动作"),
        ModuleCommand.Create("catalog", "列出可被定时的动作"),
        ModuleCommand.Create("add", "新增或覆盖定时动作"),
        ModuleCommand.Create("remove", "删除定时动作"),
        ModuleCommand.Create("toggle", "启用或停用定时动作"),
        ModuleCommand.Create("run-now", "立即执行一次定时动作")
    };

    // ---------------- 生命周期 ----------------

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        _service = new ScheduleService(Context.Log, Context.Dispatch, Context.Events);
        return Task.CompletedTask;
    }

    protected override Task OnStartAsync(CancellationToken ct)
    {
        ReloadService(Context.Config);
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync(CancellationToken ct)
    {
        _service?.Stop();
        return Task.CompletedTask;
    }

    protected override Task OnReloadConfigAsync(AppConfig config, CancellationToken ct)
    {
        if (State != ModuleState.Running) return Task.CompletedTask;

        // 只有"定时动作"这一段真的变了才重建。任何配置改动（换主题、改清理阈值……）都会走到这里，
        // 每次都停掉再重建全部定时器没有意义，还会多刷一行日志。
        if (Fingerprint(config) == _appliedFingerprint) return Task.CompletedTask;

        ReloadService(config);
        return Task.CompletedTask;
    }

    protected override ValueTask OnDisposeAsync()
    {
        _service?.Dispose();
        _service = null;
        return ValueTask.CompletedTask;
    }

    // ---------------- 命令 ----------------

    protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
        => command switch
        {
            "list" => Task.FromResult(CommandResult.Ok("OK", BuildSnapshot())),
            "catalog" => Task.FromResult(CommandResult.Ok("OK", Catalog)),
            "add" => Task.FromResult(AddAction(args)),
            "remove" => Task.FromResult(RemoveAction(GetString(args, "id"))),
            "toggle" => Task.FromResult(ToggleAction(GetString(args, "id"), GetBool(args, "enabled", true))),
            "run-now" => RunNowAsync(GetString(args, "id"), ct),
            _ => Task.FromResult(CommandResult.Fail($"不支持的命令：{command}"))
        };

    private CommandResult AddAction(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object })
            return CommandResult.Fail("任务参数必须是 JSON 对象");

        var action = args.Value.Deserialize<ScheduledActionDefinition>(ConfigManager.Options);
        if (action == null || string.IsNullOrWhiteSpace(action.Name))
            return CommandResult.Fail("任务名称不能为空");

        if (string.IsNullOrWhiteSpace(action.Id)) action.Id = Guid.NewGuid().ToString("N");

        if (!TryValidateTarget(action, out var reason))
            return CommandResult.Fail(reason);

        var edited = Context.ConfigManager.CloneCurrent();
        edited.ScheduledActions.RemoveAll(a => string.Equals(a.Id, action.Id, StringComparison.OrdinalIgnoreCase));
        edited.ScheduledActions.Add(action);
        Context.ConfigManager.Replace(edited, $"已新增定时任务：{action.Name}");

        return CommandResult.Ok($"已新增定时任务：{action.Name}", action);
    }

    private CommandResult RemoveAction(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("缺少任务 Id");

        var edited = Context.ConfigManager.CloneCurrent();
        var removed = edited.ScheduledActions.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return CommandResult.Fail($"未找到任务：{id}");

        Context.ConfigManager.Replace(edited, "已删除定时任务");
        return CommandResult.Ok($"已删除任务 {id}");
    }

    private CommandResult ToggleAction(string? id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("缺少任务 Id");

        var edited = Context.ConfigManager.CloneCurrent();
        var action = edited.ScheduledActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        if (action == null) return CommandResult.Fail($"未找到任务：{id}");

        action.Enabled = enabled;
        Context.ConfigManager.Replace(edited, enabled ? $"已启用定时任务：{action.Name}" : $"已停用定时任务：{action.Name}");
        return CommandResult.Ok(enabled ? $"已启用：{action.Name}" : $"已停用：{action.Name}");
    }

    private async Task<CommandResult> RunNowAsync(string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) return CommandResult.Fail("缺少任务 Id");
        if (_service == null) return CommandResult.Fail("定时服务未初始化");

        var action = Context.Config.ScheduledActions
            .FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        if (action == null) return CommandResult.Fail($"未找到任务：{id}");

        if (!TryValidateTarget(action, out var reason)) return CommandResult.Fail(reason);

        // 停用的动作也允许手动执行一次
        return await _service.RunNowAsync(action, ct).ConfigureAwait(false);
    }

    // ---------------- 校验与快照 ----------------

    /// <summary>
    /// 校验动作目标与参数：只允许白名单里的（模块, 命令）。
    /// 新增、导入配置、手动执行都会走这里。
    /// </summary>
    public static bool TryValidateTarget(ScheduledActionDefinition action, out string reason)
    {
        reason = string.Empty;

        if (action == null)
        {
            reason = "缺少定时动作";
            return false;
        }

        var entry = Catalog.FirstOrDefault(c =>
            string.Equals(c.ModuleId, action.ModuleId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Command, action.Command, StringComparison.OrdinalIgnoreCase));

        if (entry == null)
        {
            reason = $"不支持定时执行：{action.ModuleId}/{action.Command}";
            return false;
        }

        if (action.Mode is not ("daily" or "weekly" or "once"))
        {
            reason = "模式只能是 daily（每天定点）、weekly（每周指定日）或 once（指定时间点）";
            return false;
        }

        if (action.Mode == "once")
        {
            if (action.OnceAt == null)
            {
                reason = "指定时间点模式必须提供 onceAt";
                return false;
            }
        }
        else
        {
            if (!ScheduleService.TryParseDailyTime(action.DailyTime, out _))
            {
                reason = "执行时间格式应为 HH:mm";
                return false;
            }

            if (action.Mode == "weekly" && ScheduleTime.NormalizeDays(action.DaysOfWeek).Count == 0)
            {
                reason = "每周模式必须至少选择一个星期";
                return false;
            }
        }

        if ((action.ArgsJson?.Length ?? 0) > MaxArgsLength)
        {
            reason = "参数过长";
            return false;
        }

        var hasArgs = TryParseArgsObject(action.ArgsJson, out var parsed);

        if (entry.NeedsRuleId)
        {
            // 启用/停用规则必须带规则 id 与 enabled，否则到点只会失败
            if (!hasArgs
                || !parsed.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString())
                || !parsed.TryGetProperty("enabled", out var enabled)
                || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                reason = "启用/停用规则必须指定规则 id 与 enabled";
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(action.ArgsJson) && !hasArgs)
        {
            reason = "参数必须是 JSON 对象";
            return false;
        }

        return true;
    }

    private static bool TryParseArgsObject(string? json, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Fingerprint(AppConfig config)
        => JsonSerializer.Serialize(config.ScheduledActions, ConfigManager.Options);

    private void ReloadService(AppConfig config)
    {
        if (_service == null) return;

        _appliedFingerprint = Fingerprint(config);

        var valid = new List<ScheduledActionDefinition>();        foreach (var action in config.ScheduledActions)
        {
            if (TryValidateTarget(action, out var reason))
            {
                valid.Add(action);
            }
            else
            {
                Context.Log.Warn(Id, $"定时动作 {action.Name} 无效，已忽略：{reason}");
            }
        }

        _service.Reload(valid);
    }

    private IReadOnlyList<ScheduledActionSnapshot> BuildSnapshot()
    {
        var nextRuns = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        if (_service != null)
        {
            foreach (var s in _service.GetSnapshot()) nextRuns[s.Id] = s.NextRun;
        }

        return Context.Config.ScheduledActions
            .Select(a => new ScheduledActionSnapshot(
                a.Id, a.Name, a.ModuleId, a.Command, a.Mode, a.DailyTime, a.OnceAt, a.Enabled, a.ArgsJson,
                a.Enabled && nextRuns.TryGetValue(a.Id, out var next) ? next : null,
                ScheduleTime.NormalizeDays(a.DaysOfWeek)))
            .ToList();
    }
}
