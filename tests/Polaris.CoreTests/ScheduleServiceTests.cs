using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Modules;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 定时功能：时间计算、分段等待、并发保护、scheduler 模块的白名单与配置读写、远程授权边界。
/// </summary>
public sealed class ScheduleServiceTests
{
    private static ScheduledActionDefinition Daily(string id = "a1", string time = "03:00", bool enabled = true) => new()
    {
        Id = id,
        Name = "测试动作",
        ModuleId = "optimization",
        Command = "optimize",
        Mode = "daily",
        DailyTime = time,
        Enabled = enabled
    };

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    // ---------------- 时间计算 ----------------

    [Fact]
    public void ComputeDelay_Daily_ReturnsNextOccurrence()
    {
        foreach (var offsetHours in new[] { -2, 2 })
        {
            var time = DateTime.Now.AddHours(offsetHours).ToString("HH\\:mm");
            var def = Daily(time: time);

            var delay = ScheduleService.ComputeDelay(def, out var next);

            Assert.NotNull(delay);
            Assert.NotNull(next);

            var parsed = TimeSpan.Parse(time);
            var expected = DateTime.Now.Date + parsed;
            if (expected <= DateTime.Now) expected = expected.AddDays(1);

            Assert.Equal(expected, next!.Value);
            Assert.InRange(delay!.Value.TotalSeconds, 0, 24 * 3600);
        }
    }

    [Fact]
    public void ComputeDelay_Once_Future_ReturnsDelay_Past_OrMissing_ReturnsNull()
    {
        var future = new ScheduledActionDefinition { Mode = "once", OnceAt = DateTime.Now.AddMinutes(5) };
        Assert.NotNull(ScheduleService.ComputeDelay(future, out var next));
        Assert.Equal(future.OnceAt, next);

        var past = new ScheduledActionDefinition { Mode = "once", OnceAt = DateTime.Now.AddMinutes(-5) };
        Assert.Null(ScheduleService.ComputeDelay(past, out _));

        var missing = new ScheduledActionDefinition { Mode = "once", OnceAt = null };
        Assert.Null(ScheduleService.ComputeDelay(missing, out _));
    }

    [Theory]
    [InlineData("03:00", true)]
    [InlineData("00:00", true)]
    [InlineData("23:59", true)]
    [InlineData("24:00", false)]
    [InlineData("-01:00", false)]
    [InlineData("3", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    public void TryParseDailyTime_OnlyAcceptsTimeOfDay(string text, bool expected)
        => Assert.Equal(expected, ScheduleService.TryParseDailyTime(text, out _));

    // ---------------- 每周模式 ----------------

    [Fact]
    public void NextRun_Weekly_PicksSelectedWeekday()
    {
        // 2026-12-17 是周四
        var now = new DateTime(2026, 12, 17, 10, 0, 0);

        // 周五 03:00：明天
        Assert.Equal(new DateTime(2026, 12, 18, 3, 0, 0),
            ScheduleTime.NextRun("weekly", "03:00", null, new[] { 5 }, now));

        // 今天周四 23:00：还没过点，就是今天
        Assert.Equal(new DateTime(2026, 12, 17, 23, 0, 0),
            ScheduleTime.NextRun("weekly", "23:00", null, new[] { 4 }, now));

        // 今天周四 03:00：已经过点，等下周四
        Assert.Equal(new DateTime(2026, 12, 24, 3, 0, 0),
            ScheduleTime.NextRun("weekly", "03:00", null, new[] { 4 }, now));

        // 下周一
        Assert.Equal(new DateTime(2026, 12, 21, 3, 0, 0),
            ScheduleTime.NextRun("weekly", "03:00", null, new[] { 1 }, now));

        // 没选星期、时间无效：不执行
        Assert.Null(ScheduleTime.NextRun("weekly", "03:00", null, Array.Empty<int>(), now));
        Assert.Null(ScheduleTime.NextRun("weekly", "25:00", null, new[] { 4 }, now));
    }

    [Fact]
    public void ComputeDelay_Weekly_UsesDaysOfWeek()
    {
        var today = (int)DateTime.Now.DayOfWeek;

        // 00:00 今天一定已经过点：只选今天时要等到下周同一天
        var def = new ScheduledActionDefinition
        {
            Mode = "weekly",
            DailyTime = "00:00",
            DaysOfWeek = new List<int> { today }
        };

        var delay = ScheduleService.ComputeDelay(def, out var next);

        Assert.NotNull(delay);
        Assert.NotNull(next);
        Assert.Equal(DateTime.Now.Date.AddDays(7), next!.Value.Date);
        Assert.Equal(today, (int)next.Value.DayOfWeek);

        // 没选星期：不再执行
        var empty = new ScheduledActionDefinition { Mode = "weekly", DailyTime = "03:00" };
        Assert.Null(ScheduleService.ComputeDelay(empty, out var none));
        Assert.Null(none);
    }

    [Fact]
    public void Describe_Weekly_ListsWeekdaysMondayFirst()
    {
        Assert.Equal("每周 周一、周三 03:00", ScheduleTime.Describe("weekly", "03:00", null, new[] { 3, 1 }, 0));
        Assert.Equal("每周 周一、周日 03:00", ScheduleTime.Describe("weekly", "03:00", null, new[] { 0, 1 }, 0));
        Assert.Equal("每天 03:00", ScheduleTime.Describe("weekly", "03:00", null, new[] { 0, 1, 2, 3, 4, 5, 6 }, 0));
        Assert.Equal("每周 未选择星期 03:00", ScheduleTime.Describe("weekly", "03:00", null, null, 0));
    }

    [Fact]
    public void TryValidateTarget_Weekly_RequiresTimeAndDay()
    {
        var action = new ScheduledActionDefinition
        {
            Name = "每周清理",
            ModuleId = "optimization",
            Command = "clean",
            Mode = "weekly",
            DailyTime = "03:00"
        };

        Assert.False(SchedulerModule.TryValidateTarget(action, out var reason));
        Assert.Contains("至少选择一个星期", reason);

        action.DaysOfWeek = new List<int> { 1, 3 };
        Assert.True(SchedulerModule.TryValidateTarget(action, out _));

        action.DailyTime = "25:00";
        Assert.False(SchedulerModule.TryValidateTarget(action, out var timeReason));
        Assert.Contains("HH:mm", timeReason);
    }

    [Fact]
    public void Reload_Snapshot_CarriesNormalizedDaysOfWeek()
    {
        using var service = new ScheduleService(new TestLogSink(), (_, _, _, _) => Task.FromResult(CommandResult.Ok()));

        service.Reload(new[]
        {
            new ScheduledActionDefinition
            {
                Id = "w1",
                Name = "每周一、周三清理",
                ModuleId = "optimization",
                Command = "clean",
                Mode = "weekly",
                DailyTime = "03:00",
                DaysOfWeek = new List<int> { 3, 1, 9, 1 },
                Enabled = true
            }
        });

        var item = Assert.Single(service.GetSnapshot());
        Assert.Equal(new[] { 1, 3 }, item.DaysOfWeek);
        Assert.NotNull(item.NextRun);
    }

    // ---------------- 运行 ----------------

    [Fact]
    public void Reload_Snapshot_ShowsNextRunOnlyForEnabledActions()
    {
        using var service = new ScheduleService(new TestLogSink(), (_, _, _, _) => Task.FromResult(CommandResult.Ok()));

        service.Reload(new[] { Daily("on", enabled: true), Daily("off", enabled: false) });

        var snapshot = service.GetSnapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.NotNull(snapshot.Single(s => s.Id == "on").NextRun);
        Assert.Null(snapshot.Single(s => s.Id == "off").NextRun);

        service.Stop();
        Assert.Empty(service.GetSnapshot());
    }

    [Fact]
    public async Task RunNowAsync_DispatchesWithArgs_AndPublishesEvent()
    {
        var events = new EventBus();
        ScheduledActionTriggeredEvent? received = null;
        using var subscription = events.Subscribe<ScheduledActionTriggeredEvent>(e => received = e);

        string? module = null;
        string? command = null;
        JsonElement? args = null;

        using var service = new ScheduleService(
            new TestLogSink(),
            (m, c, a, _) =>
            {
                module = m;
                command = c;
                args = a;
                return Task.FromResult(CommandResult.Ok("已执行"));
            },
            events);

        var def = Daily();
        def.ArgsJson = "{\"id\":\"rule-1\",\"enabled\":true}";

        var result = await service.RunNowAsync(def, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("optimization", module);
        Assert.Equal("optimize", command);
        Assert.NotNull(args);
        Assert.Equal("rule-1", args!.Value.GetProperty("id").GetString());

        Assert.NotNull(received);
        Assert.True(received!.Success);
        Assert.True(received.Manual);
        Assert.Equal("a1", received.ActionId);
    }

    [Fact]
    public async Task RunNowAsync_SkipsWhenPreviousRunStillRunning()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var service = new ScheduleService(new TestLogSink(), async (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.ConfigureAwait(false);
            return CommandResult.Ok();
        });

        var def = Daily();
        service.Reload(new[] { def });

        var first = service.RunNowAsync(def, CancellationToken.None);
        Assert.True(await WaitUntilAsync(() => Volatile.Read(ref calls) == 1));

        var second = await service.RunNowAsync(def, CancellationToken.None);
        Assert.False(second.Success);
        Assert.Contains("尚未结束", second.Message);

        gate.SetResult();
        Assert.True((await first).Success);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Reload_WhilePreviousRunInFlight_StillBlocksSameAction()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var service = new ScheduleService(new TestLogSink(), async (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.ConfigureAwait(false);
            return CommandResult.Ok();
        });

        // 时间取两小时后：测试期间不会被定时触发干扰
        var def = Daily("reload-race", time: DateTime.Now.AddHours(2).ToString("HH\\:mm"));
        service.Reload(new[] { def });

        var first = service.RunNowAsync(def, CancellationToken.None);
        Assert.True(await WaitUntilAsync(() => Volatile.Read(ref calls) == 1));

        // 配置变更会重建全部运行实例；上一次执行还在跑时，同一个动作不能被重复触发
        service.Reload(new[] { def });

        var second = await service.RunNowAsync(def, CancellationToken.None);
        Assert.False(second.Success);
        Assert.Contains("尚未结束", second.Message);

        gate.SetResult();
        Assert.True((await first).Success);
        Assert.Equal(1, calls);

        // 上一次结束后可以再次手动执行
        var third = await service.RunNowAsync(def, CancellationToken.None);
        Assert.True(third.Success);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Scheduled_OnceAction_FiresAtTime_ThenStops()
    {
        var fired = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new ScheduleService(new TestLogSink(), (_, _, _, _) =>
        {
            fired.TrySetResult(CommandResult.Ok());
            return Task.FromResult(CommandResult.Ok());
        });

        service.Reload(new[]
        {
            new ScheduledActionDefinition
            {
                Id = "once1",
                Name = "一次性动作",
                ModuleId = "optimization",
                Command = "release-memory",
                Mode = "once",
                OnceAt = DateTime.Now.AddMilliseconds(1200)
            }
        });

        var completed = await Task.WhenAny(fired.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(fired.Task, completed);
        Assert.True((await fired.Task).Success);

        // 一次性动作执行后不再计时
        Assert.True(await WaitUntilAsync(() => service.GetSnapshot()[0].NextRun == null, 2000));
    }

    // ---------------- scheduler 模块白名单 ----------------

    [Fact]
    public void TryValidateTarget_AcceptsEveryCatalogEntry()
    {
        Assert.NotEmpty(SchedulerModule.Catalog);

        foreach (var entry in SchedulerModule.Catalog)
        {
            var action = new ScheduledActionDefinition
            {
                Name = entry.Display,
                ModuleId = entry.ModuleId,
                Command = entry.Command,
                Mode = "daily",
                DailyTime = "03:00",
                ArgsJson = entry.NeedsRuleId ? "{\"id\":\"rule-1\",\"enabled\":true}" : string.Empty
            };

            Assert.True(SchedulerModule.TryValidateTarget(action, out var reason), $"{entry.ModuleId}/{entry.Command}：{reason}");
        }
    }

    [Theory]
    [InlineData("system-control", "shutdown")]
    [InlineData("system-control", "schedule-add")]
    [InlineData("scheduler", "add")]
    [InlineData("cloud", "connect")]
    [InlineData("config", "reset")]
    [InlineData("optimization", "set-services-optimization")]
    [InlineData("limiter", "add-rule")]
    public void TryValidateTarget_RejectsEverythingOutsideCatalog(string moduleId, string command)
    {
        var action = new ScheduledActionDefinition { Name = "越权", ModuleId = moduleId, Command = command };

        Assert.False(SchedulerModule.TryValidateTarget(action, out var reason));
        Assert.Contains("不支持定时执行", reason);
    }

    [Fact]
    public void TryValidateTarget_RequiresRuleIdForToggleRule()
    {
        var missing = new ScheduledActionDefinition { Name = "启用规则", ModuleId = "limiter", Command = "toggle-rule" };
        Assert.False(SchedulerModule.TryValidateTarget(missing, out var reason));
        Assert.Contains("规则 id", reason);

        var noEnabled = new ScheduledActionDefinition
        {
            Name = "启用规则", ModuleId = "limiter", Command = "toggle-rule", ArgsJson = "{\"id\":\"r1\"}"
        };
        Assert.False(SchedulerModule.TryValidateTarget(noEnabled, out _));

        var ok = new ScheduledActionDefinition
        {
            Name = "启用规则", ModuleId = "limiter", Command = "toggle-rule", ArgsJson = "{\"id\":\"r1\",\"enabled\":false}"
        };
        Assert.True(SchedulerModule.TryValidateTarget(ok, out _));
    }

    [Fact]
    public void TryValidateTarget_RejectsBadModeTimeAndArgs()
    {
        var onceWithoutTime = new ScheduledActionDefinition { Name = "x", ModuleId = "optimization", Command = "optimize", Mode = "once" };
        Assert.False(SchedulerModule.TryValidateTarget(onceWithoutTime, out var r1));
        Assert.Contains("onceAt", r1);

        var countdown = new ScheduledActionDefinition { Name = "x", ModuleId = "optimization", Command = "optimize", Mode = "countdown" };
        Assert.False(SchedulerModule.TryValidateTarget(countdown, out _));

        var badTime = Daily(time: "25:00");
        Assert.False(SchedulerModule.TryValidateTarget(badTime, out var r2));
        Assert.Contains("HH:mm", r2);

        var badArgs = Daily();
        badArgs.ArgsJson = "[1,2,3]";
        Assert.False(SchedulerModule.TryValidateTarget(badArgs, out var r3));
        Assert.Contains("JSON 对象", r3);

        var brokenJson = Daily();
        brokenJson.ArgsJson = "{not json";
        Assert.False(SchedulerModule.TryValidateTarget(brokenJson, out _));
    }

    // ---------------- scheduler 模块集成 ----------------

    [Fact]
    public async Task Module_AddListToggleRemove_Roundtrip()
    {
        using var workspace = new TempWorkspace();
        var log = new TestLogSink();
        var config = new ConfigManager(workspace.File("config.json"));
        config.Load();

        await using var manager = new ModuleManager(log);
        manager.Register(new DiscoveredModule(new SchedulerModule(), IsPlugin: false, SourceFile: null));

        var context = manager.CreateContext(config, new EventBus(), null!, CancellationToken.None);
        await manager.InitializeAllAsync(context, CancellationToken.None);
        await manager.StartAllAsync(CancellationToken.None);

        var add = await manager.DispatchAsync("scheduler", "add",
            Args("{\"id\":\"t1\",\"name\":\"每天三点清理\",\"moduleId\":\"optimization\",\"command\":\"clean\",\"mode\":\"daily\",\"dailyTime\":\"03:00\"}"),
            CancellationToken.None);
        Assert.True(add.Success, add.Message);
        Assert.Single(config.Current.ScheduledActions);

        // 同 Id 覆盖而不是追加
        var overwrite = await manager.DispatchAsync("scheduler", "add",
            Args("{\"id\":\"t1\",\"name\":\"每天四点清理\",\"moduleId\":\"optimization\",\"command\":\"clean\",\"mode\":\"daily\",\"dailyTime\":\"04:00\"}"),
            CancellationToken.None);
        Assert.True(overwrite.Success, overwrite.Message);
        Assert.Single(config.Current.ScheduledActions);
        Assert.Equal("每天四点清理", config.Current.ScheduledActions[0].Name);

        var list = await manager.DispatchAsync("scheduler", "list", null, CancellationToken.None);
        Assert.True(list.Success);
        var snapshot = Assert.IsAssignableFrom<IReadOnlyList<ScheduledActionSnapshot>>(list.Data);
        var item = Assert.Single(snapshot);
        Assert.Equal("t1", item.Id);
        Assert.Equal("04:00", item.DailyTime);

        var toggle = await manager.DispatchAsync("scheduler", "toggle", Args("{\"id\":\"t1\",\"enabled\":false}"), CancellationToken.None);
        Assert.True(toggle.Success, toggle.Message);
        Assert.False(config.Current.ScheduledActions[0].Enabled);

        // 停用的动作也允许手动执行一次：这里没有注册 optimization 模块，能走到调度就说明链路是通的
        var run = await manager.DispatchAsync("scheduler", "run-now", Args("{\"id\":\"t1\"}"), CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("未找到模块：optimization", run.Message);

        var remove = await manager.DispatchAsync("scheduler", "remove", Args("{\"id\":\"t1\"}"), CancellationToken.None);
        Assert.True(remove.Success, remove.Message);
        Assert.Empty(config.Current.ScheduledActions);

        // 白名单之外的动作：不写入配置
        var bad = await manager.DispatchAsync("scheduler", "add",
            Args("{\"name\":\"半夜关机\",\"moduleId\":\"system-control\",\"command\":\"shutdown\",\"mode\":\"daily\",\"dailyTime\":\"02:00\"}"),
            CancellationToken.None);
        Assert.False(bad.Success);
        Assert.Contains("不支持定时执行", bad.Message);
        Assert.Empty(config.Current.ScheduledActions);
    }

    [Fact]
    public async Task Module_Start_SkipsInvalidActionsFromConfig()
    {
        using var workspace = new TempWorkspace();
        var log = new TestLogSink();
        var config = new ConfigManager(workspace.File("config.json"));
        config.Load();

        config.Current.ScheduledActions.Add(new ScheduledActionDefinition
        {
            Id = "bad", Name = "导入进来的关机", ModuleId = "system-control", Command = "shutdown", Mode = "daily", DailyTime = "02:00"
        });
        config.Current.ScheduledActions.Add(Daily("good"));

        await using var manager = new ModuleManager(log);
        manager.Register(new DiscoveredModule(new SchedulerModule(), IsPlugin: false, SourceFile: null));

        var context = manager.CreateContext(config, new EventBus(), null!, CancellationToken.None);
        await manager.InitializeAllAsync(context, CancellationToken.None);
        await manager.StartAllAsync(CancellationToken.None);

        Assert.True(log.Contains("无效，已忽略"));
        Assert.True(log.Contains("已加载 1 个定时动作（共 1 个）"));
    }

    // ---------------- 远程授权 ----------------

    [Fact]
    public void Remote_CannotCallScheduler_OrPatchScheduledActions()
    {
        var config = AppConfig.CreateDefault();
        config.Cloud.AllowRemoteShutdown = true;
        config.Cloud.AllowRemoteLimiter = true;
        config.Cloud.AllowRemoteOptimize = true;

        Assert.False(RemotePolicy.TryAuthorize("scheduler", "add", null, config, out var reason));
        Assert.Contains("不在远程白名单内", reason);

        Assert.False(RemotePolicy.TryAuthorize("scheduler", "run-now", null, config, out _));
        Assert.False(RemotePolicy.TryAuthorize("scheduler", "list", null, config, out _));

        var patch = Args("{\"scheduledActions\":[{\"moduleId\":\"system-control\",\"command\":\"shutdown\"}]}");
        Assert.False(RemotePolicy.TryAuthorize("config", "apply-patch", patch, config, out var patchReason));
        Assert.Contains("scheduledActions", patchReason);
    }
}
