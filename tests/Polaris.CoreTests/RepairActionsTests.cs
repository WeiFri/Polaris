using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// AI 修复动作表：动作清单的形状、按本机配置过滤的规则、自动执行策略。
/// 模型只能"从这张表里挑"，所以这张表的每条性质都直接决定 AI 最多能做什么。
/// </summary>
public sealed class RepairActionsTests
{
    private static AppConfig Default() => AppConfig.CreateDefault();

    private static RepairAction ById(string id) => RepairActions.All.Single(a => a.Id == id);

    private static string[] AvailableIds(AppConfig config)
        => RepairActions.GetAvailable(config).Select(a => a.Id).ToArray();

    // ---------------- 动作表形状 ----------------

    [Fact]
    public void All_HasNineActionsWithUniqueIds()
    {
        Assert.Equal(9, RepairActions.All.Count);
        Assert.Equal(
            RepairActions.All.Count,
            RepairActions.All.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.All(RepairActions.All, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.Id));
            Assert.False(string.IsNullOrWhiteSpace(a.Title));
            Assert.False(string.IsNullOrWhiteSpace(a.Description));
            Assert.Equal("optimization", a.TargetModule);
            Assert.Contains(a.Risk, new[] { "low", "medium", "high" });
        });
    }

    [Fact]
    public void All_ArgsJsonIsValid_AndCleanActionsReferenceKnownItems()
    {
        var defaultItems = new HashSet<string>(Default().Cleaner.EnabledItemIds, StringComparer.OrdinalIgnoreCase);

        foreach (var action in RepairActions.All)
        {
            if (action.ArgsJson == null) continue;

            using var doc = JsonDocument.Parse(action.ArgsJson); // 非法 JSON 会在这里抛
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

            if (action.TargetCommand != "clean") continue;

            var items = RepairActions.ExtractCleanItemIds(action.ArgsJson);
            Assert.NotEmpty(items);
            Assert.All(items, id => Assert.Contains(id, defaultItems));
        }
    }

    [Fact]
    public void All_OnlyServiceOptimizationRequiresAdmin()
        => Assert.Equal(new[] { "optimize-services" }, RepairActions.All.Where(a => a.RequiresAdmin).Select(a => a.Id));

    [Fact]
    public void All_RiskLevelsMatchExpectations()
    {
        string[] LowIds = { "release-memory", "clean-user-temp", "clean-browser-cache", "clean-system-caches" };
        string[] MediumIds = { "empty-recycle-bin", "reduce-visual-effects" };
        string[] HighIds = { "kill-unresponsive", "optimize-processes", "optimize-services" };

        foreach (var a in RepairActions.All)
        {
            var expected = LowIds.Contains(a.Id) ? "low" : MediumIds.Contains(a.Id) ? "medium" : HighIds.Contains(a.Id) ? "high" : "?";
            Assert.Equal(expected, a.Risk);
        }
    }

    /// <summary>修复动作最终都会变成 optimization 模块的命令，这些命令必须在远程白名单里（否则"一键修复"与远程授权表脱节）。</summary>
    [Fact]
    public void All_TargetCommandsAreRemotelyAuthorized()
    {
        foreach (var action in RepairActions.All)
        {
            JsonElement? args = null;
            if (action.ArgsJson != null)
            {
                using var doc = JsonDocument.Parse(action.ArgsJson);
                args = doc.RootElement.Clone();
            }

            var ok = RemotePolicy.TryAuthorize(action.TargetModule, action.TargetCommand, args, Default(), out var reason);
            Assert.True(ok, $"{action.Id} → {action.TargetModule}/{action.TargetCommand} 被拒绝：{reason}");
        }
    }

    // ---------------- 按本机配置过滤 ----------------

    [Fact]
    public void GetAvailable_DefaultConfig_OffersAllNine()
        => Assert.Equal(9, RepairActions.GetAvailable(Default()).Count);

    [Fact]
    public void GetAvailable_FiltersCleanActionsWhoseItemsAreDisabled()
    {
        var config = Default();
        config.Cleaner.EnabledItemIds = new List<string> { "user-temp" };

        var ids = AvailableIds(config);

        Assert.Contains("clean-user-temp", ids);
        Assert.DoesNotContain("clean-browser-cache", ids);
        Assert.DoesNotContain("clean-system-caches", ids);
        Assert.DoesNotContain("empty-recycle-bin", ids);
        Assert.Equal(6, ids.Length);
    }

    [Fact]
    public void GetAvailable_HidesActionsAlreadyAppliedOrDisabled()
    {
        var config = Default();
        config.Optimization.VisualEffectsReduced = true;
        config.Optimization.ServicesOptimizationEnabled = true;
        config.Optimization.KillNotResponding = false;

        var ids = AvailableIds(config);

        Assert.DoesNotContain("reduce-visual-effects", ids);
        Assert.DoesNotContain("optimize-services", ids);
        Assert.DoesNotContain("kill-unresponsive", ids);
        Assert.Equal(6, ids.Length);
    }

    [Fact]
    public void GetAvailable_HidesServiceOptimizationWhenNothingIsConfigured()
    {
        var config = Default();
        config.Optimization.ServicesToStop.Clear();

        Assert.DoesNotContain("optimize-services", AvailableIds(config));
    }

    [Fact]
    public void GetAvailable_EmptyCleanList_HidesAllCleanActions()
    {
        var config = Default();
        config.Cleaner.EnabledItemIds.Clear();

        var ids = AvailableIds(config);

        Assert.DoesNotContain(ids, id => id.StartsWith("clean-", StringComparison.Ordinal) || id == "empty-recycle-bin");
        Assert.Contains("release-memory", ids);
    }

    [Fact]
    public void GetAvailable_IsCaseInsensitiveForCleanItems()
    {
        var config = Default();
        config.Cleaner.EnabledItemIds = new List<string>
        {
            "USER-TEMP", "Browser-Chrome", "BROWSER-EDGE", "Inet-Cache", "CRASH-DUMPS", "Recycle-Bin"
        };

        Assert.Equal(9, RepairActions.GetAvailable(config).Count);
    }

    // ---------------- 参数解析 ----------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{\"items\":\"user-temp\"}")]
    [InlineData("{\"other\":[\"user-temp\"]}")]
    [InlineData("[]")]
    public void ExtractCleanItemIds_InvalidInput_ReturnsEmpty(string? json)
        => Assert.Empty(RepairActions.ExtractCleanItemIds(json));

    [Fact]
    public void ExtractCleanItemIds_KeepsOnlyStringItems()
        => Assert.Equal(
            new[] { "user-temp", "recycle-bin" },
            RepairActions.ExtractCleanItemIds("{\"items\":[\"user-temp\",1,null,\"recycle-bin\",{}]}"));

    // ---------------- 自动执行策略 ----------------

    [Theory]
    [InlineData("release-memory", "auto-low", true)]
    [InlineData("clean-user-temp", "auto-low", true)]
    [InlineData("clean-browser-cache", "auto-low", true)]
    [InlineData("clean-system-caches", "auto-low", true)]
    [InlineData("empty-recycle-bin", "auto-low", false)]
    [InlineData("reduce-visual-effects", "auto-low", false)]
    [InlineData("kill-unresponsive", "auto-low", false)]
    [InlineData("optimize-processes", "auto-low", false)]
    [InlineData("optimize-services", "auto-low", false)]
    [InlineData("kill-unresponsive", "auto-all", true)]
    [InlineData("optimize-services", "auto-all", true)]
    [InlineData("release-memory", "manual", false)]
    [InlineData("empty-recycle-bin", "manual", false)]
    [InlineData("release-memory", "bogus", false)]
    [InlineData("release-memory", "", false)]
    public void IsAutoAllowed_FollowsFixPolicy(string id, string policy, bool expected)
        => Assert.Equal(expected, ById(id).IsAutoAllowed(policy));

    [Fact]
    public void DefaultFixPolicy_OnlyAutoRunsLowRiskActions()
    {
        var config = Default();

        Assert.Equal("auto-low", config.Ai.FixPolicy);
        Assert.All(
            RepairActions.GetAvailable(config),
            a => Assert.Equal(a.Risk == "low", a.IsAutoAllowed(config.Ai.FixPolicy)));
    }
}
