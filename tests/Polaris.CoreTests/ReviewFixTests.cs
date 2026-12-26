using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Modules;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 通读修复对应的回归测试：只读命令不刷日志、规则修改（ID 不变）、同目标重复规则、
/// 亲和性掩码裁剪、无关配置变更不重建定时任务。
///
/// 这些测试都不改动真实进程与 QoS 策略：规则全部指向一个本机不存在的进程名，
/// 不设置带宽限速，QoS 总开关保持默认的关闭状态。
/// </summary>
public sealed class ReviewFixTests : IDisposable
{
    /// <summary>一个本机不存在的进程名：套用规则时匹配不到任何进程，测试因此没有系统副作用。</summary>
    private const string MissingProcess = "polaris-test-no-such-process.exe";

    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    // ---------------- 只读命令不刷日志 ----------------

    [Theory]
    [InlineData("list-rules")]
    [InlineData("LIST")]
    [InlineData("list-actions")]
    [InlineData("schedule-list")]
    [InlineData("status")]
    public void IsQuietCommand_CoversReadOnlyQueries(string command)
        => Assert.True(ModuleManager.IsQuietCommand(command));

    [Theory]
    [InlineData("add-rule")]
    [InlineData("update-rule")]
    [InlineData("remove-rule")]
    [InlineData("optimize")]
    [InlineData("connect")]
    public void IsQuietCommand_DoesNotCoverMutations(string command)
        => Assert.False(ModuleManager.IsQuietCommand(command));

    [Fact]
    public async Task Dispatch_QuietCommandSuccess_WritesNoLog()
    {
        var config = CreateConfig();
        var log = new TestLogSink();
        await using var manager = CreateManager(log, new StubModule(ok: true));
        await InitializeAsync(manager, config);

        var result = await manager.DispatchAsync("stub", "list", null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.DoesNotContain(log.Lines, line => line.Contains("stub/list"));
    }

    [Fact]
    public async Task Dispatch_QuietCommandFailure_WritesSingleWarning()
    {
        var config = CreateConfig();
        var log = new TestLogSink();
        await using var manager = CreateManager(log, new StubModule(ok: false));
        await InitializeAsync(manager, config);

        var result = await manager.DispatchAsync("stub", "list", null, CancellationToken.None);

        Assert.False(result.Success);

        var line = Assert.Single(log.Lines, l => l.Contains("stub/list"));
        Assert.StartsWith("[Warn]", line);
        Assert.Contains("失败了", line);
    }

    [Fact]
    public async Task Dispatch_MutatingCommand_StillWritesInfoLines()
    {
        var config = CreateConfig();
        var log = new TestLogSink();
        await using var manager = CreateManager(log, new StubModule(ok: true));
        await InitializeAsync(manager, config);

        var result = await manager.DispatchAsync("stub", "act", null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, log.Count("stub/act"));
        Assert.Contains(log.Lines, line => line.StartsWith("[Info]") && line.Contains("执行命令 stub/act"));
    }

    // ---------------- 规则修改（ID 不变，保留启用状态） ----------------

    [Fact]
    public async Task UpdateRule_KeepsIdAndEnabledState()
    {
        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var added = await DispatchRuleAsync(manager, "add-rule", new LimitRuleDefinition
        {
            Name = "测试规则",
            ProcessName = MissingProcess,
            CpuLimitPercent = 50
        });

        Assert.True(added.Success, added.Message);
        var id = Assert.Single(config.Current.Limiter.Rules).Id;

        // 先把规则停用：修改时必须保留这个状态（直接改配置，避开会调用 PowerShell 的 toggle-rule）
        var disabled = config.CloneCurrent();
        disabled.Limiter.Rules[0].Enabled = false;
        config.Replace(disabled, "停用规则");

        var updated = await DispatchRuleAsync(manager, "update-rule", new LimitRuleDefinition
        {
            Id = id,
            Name = "测试规则（已修改）",
            ProcessName = MissingProcess,
            CpuLimitPercent = 80
        });

        Assert.True(updated.Success, updated.Message);

        var rule = Assert.Single(config.Current.Limiter.Rules);
        Assert.Equal(id, rule.Id);
        Assert.False(rule.Enabled);
        Assert.Equal("测试规则（已修改）", rule.Name);
        Assert.Equal(80, rule.CpuLimitPercent);
    }

    [Fact]
    public async Task UpdateRule_UnknownId_Fails()
    {
        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var result = await DispatchRuleAsync(manager, "update-rule", new LimitRuleDefinition
        {
            Id = "no-such-rule",
            Name = "测试规则",
            ProcessName = MissingProcess,
            CpuLimitPercent = 50
        });

        Assert.False(result.Success);
        Assert.Contains("未找到要修改的规则", result.Message);
        Assert.Empty(config.Current.Limiter.Rules);
    }

    [Fact]
    public async Task UpdateRule_WithoutId_Fails()
    {
        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var result = await DispatchRuleAsync(manager, "update-rule", new LimitRuleDefinition
        {
            Id = string.Empty,
            Name = "测试规则",
            ProcessName = MissingProcess,
            CpuLimitPercent = 50
        });

        Assert.False(result.Success);
        Assert.Contains("ID", result.Message);
        Assert.Empty(config.Current.Limiter.Rules);
    }

    // ---------------- 同目标重复规则 ----------------

    [Fact]
    public async Task AddRule_SameTargetTwice_IsRejected()
    {
        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var first = await DispatchRuleAsync(manager, "add-rule", ProcessRule("规则 A", "polaris-test-dup.exe", 50));
        Assert.True(first.Success, first.Message);

        var second = await DispatchRuleAsync(manager, "add-rule", ProcessRule("规则 B", "POLARIS-TEST-DUP.EXE", 30));

        Assert.False(second.Success);
        Assert.Contains("已存在针对", second.Message);
        Assert.Single(config.Current.Limiter.Rules);
    }

    [Fact]
    public async Task UpdateRule_TargetAlreadyUsedByAnotherRule_IsRejected()
    {
        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        Assert.True((await DispatchRuleAsync(manager, "add-rule", ProcessRule("规则 A", "polaris-test-a.exe", 50))).Success);
        Assert.True((await DispatchRuleAsync(manager, "add-rule", ProcessRule("规则 B", "polaris-test-b.exe", 50))).Success);

        var idB = config.Current.Limiter.Rules.Single(r => r.Name == "规则 B").Id;

        var result = await DispatchRuleAsync(manager, "update-rule", new LimitRuleDefinition
        {
            Id = idB,
            Name = "规则 B",
            ProcessName = "polaris-test-a.exe",
            CpuLimitPercent = 50
        });

        Assert.False(result.Success);
        Assert.Contains("已存在针对", result.Message);
        Assert.Equal("polaris-test-b.exe", config.Current.Limiter.Rules.Single(r => r.Id == idB).ProcessName);
    }

    // ---------------- 亲和性掩码裁剪 ----------------

    [Fact]
    public async Task AddRule_AffinityPartlyBeyondCoreCount_IsTrimmed()
    {
        var cores = Environment.ProcessorCount;
        if (cores >= 51) return; // 需要一个本机不存在的核位（bit 50）才能构造"部分越界"

        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var validBit = 1L << (cores - 1);

        var result = await DispatchRuleAsync(manager, "add-rule", new LimitRuleDefinition
        {
            Name = "亲和性规则",
            ProcessName = MissingProcess,
            AffinityMask = validBit | (1L << 50)
        });

        Assert.True(result.Success, result.Message);
        Assert.Contains("裁剪", result.Message);
        Assert.Equal(validBit, Assert.Single(config.Current.Limiter.Rules).AffinityMask);
    }

    [Fact]
    public async Task AddRule_AffinityCompletelyOutOfRange_Fails()
    {
        if (Environment.ProcessorCount >= 61) return;

        var config = CreateConfig();
        await using var manager = await CreateLimiterAsync(config);

        var result = await DispatchRuleAsync(manager, "add-rule", new LimitRuleDefinition
        {
            Name = "越界亲和性",
            ProcessName = MissingProcess,
            AffinityMask = 1L << 60
        });

        Assert.False(result.Success);
        Assert.Contains("超出了本机处理器数量", result.Message);
        Assert.Empty(config.Current.Limiter.Rules);
    }

    // ---------------- 无关配置变更不重建定时任务 ----------------

    [Fact]
    public async Task SchedulerReload_UnrelatedConfigChange_DoesNotRebuildTimers()
    {
        var log = new TestLogSink();
        var config = CreateConfig();

        // 一条不合法的定时动作：每次重建定时器都会为它记一行"已忽略"警告，可以拿来数重建次数
        var edited = config.CloneCurrent();
        edited.ScheduledActions.Add(new ScheduledActionDefinition
        {
            Id = "bad",
            Name = "坏任务",
            ModuleId = "limiter",
            Command = "shutdown",
            Mode = "daily",
            DailyTime = "23:00"
        });
        config.Replace(edited, "准备测试配置");

        await using var manager = CreateManager(log, new SchedulerModule());
        await InitializeAsync(manager, config);
        await manager.StartAllAsync(CancellationToken.None);

        Assert.Equal(1, log.Count("无效，已忽略"));

        // 改一个与定时任务无关的设置：不应该重建
        var unrelated = config.CloneCurrent();
        unrelated.General.Theme = "dark";
        config.Replace(unrelated, "换主题");
        await manager.ReloadAllConfigsAsync(config.Current, CancellationToken.None);

        Assert.Equal(1, log.Count("无效，已忽略"));

        // 定时任务本身变了：重建
        var related = config.CloneCurrent();
        related.ScheduledActions[0].Name = "坏任务（改名）";
        config.Replace(related, "改任务");
        await manager.ReloadAllConfigsAsync(config.Current, CancellationToken.None);

        Assert.Equal(2, log.Count("无效，已忽略"));
    }

    // ---------------- 辅助 ----------------

    private ConfigManager CreateConfig()
    {
        var config = new ConfigManager(_workspace.File("config.json"));
        config.Load();
        return config;
    }

    private static ModuleManager CreateManager(TestLogSink log, IModule module)
    {
        var manager = new ModuleManager(log);
        manager.Register(new DiscoveredModule(module, false, null));
        return manager;
    }

    private static Task InitializeAsync(ModuleManager manager, ConfigManager config)
        => manager.InitializeAllAsync(
            manager.CreateContext(config, new EventBus(), null!, CancellationToken.None),
            CancellationToken.None);

    private static async Task<ModuleManager> CreateLimiterAsync(ConfigManager config)
    {
        // 只初始化、不启动：不跑后台扫描循环，测试只走命令入口
        var manager = CreateManager(new TestLogSink(), new LimiterModule());
        await InitializeAsync(manager, config);
        return manager;
    }

    private static Task<CommandResult> DispatchRuleAsync(ModuleManager manager, string command, LimitRuleDefinition rule)
        => manager.DispatchAsync(
            "limiter",
            command,
            JsonSerializer.SerializeToElement(rule, ConfigManager.Options),
            CancellationToken.None);

    private static LimitRuleDefinition ProcessRule(string name, string process, int cpuPercent)
        => new() { Name = name, ProcessName = process, CpuLimitPercent = cpuPercent };

    /// <summary>命令结果固定的测试模块：list 是只读查询，act 是会改状态的命令。</summary>
    private sealed class StubModule : ModuleBase
    {
        private readonly bool _ok;

        public StubModule(bool ok) => _ok = ok;

        public override string Id => "stub";
        public override string Name => "测试模块";
        public override string Description => "只用于单测";
        public override ModuleCategory Category => ModuleCategory.Extension;

        public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
        {
            ModuleCommand.Create("list", "只读查询"),
            ModuleCommand.Create("act", "会改状态的命令")
        };

        protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
            => Task.FromResult(_ok ? CommandResult.Ok("OK") : CommandResult.Fail("失败了"));
    }
}
