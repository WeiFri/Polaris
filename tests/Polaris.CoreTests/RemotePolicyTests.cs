using System;
using System.Text.Json;
using SmartPCManager.Config;
using SmartPCManager.Core;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 远程授权策略（默认拒绝）的回归测试。
/// 这组测试是安全边界的"防退步清单"：任何人放宽白名单、默认授权或补丁字段，这里都会立刻红。
/// </summary>
public sealed class RemotePolicyTests
{
    private static AppConfig Default() => AppConfig.CreateDefault();

    private static AppConfig AllEnabled()
    {
        var config = Default();
        config.Cloud.AllowRemoteOptimize = true;
        config.Cloud.AllowRemoteConfigWrite = true;
        config.Cloud.AllowRemoteShutdown = true;
        config.Cloud.AllowRemoteLimiter = true;
        return config;
    }

    private static JsonElement? Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>返回是否放行；expectDeny 非空时同时断言拒绝原因里包含该片段。</summary>
    private static bool Authorize(
        string module,
        string command,
        AppConfig config,
        string? argsJson = null,
        string? expectDeny = null)
    {
        var ok = RemotePolicy.TryAuthorize(
            module, command, argsJson == null ? null : Args(argsJson), config, out var reason);

        if (expectDeny != null)
        {
            Assert.False(ok);
            Assert.Contains(expectDeny, reason);
        }
        else if (ok)
        {
            Assert.Equal(string.Empty, reason);
        }

        return ok;
    }

    // ---------------- 通用 ----------------

    [Theory]
    [InlineData("", "status")]
    [InlineData("cloud", "")]
    [InlineData("   ", "status")]
    [InlineData("cloud", "   ")]
    public void MissingModuleOrCommand_IsDenied(string module, string command)
        => Assert.False(Authorize(module, command, Default(), expectDeny: "指令缺少 module 或 command"));

    [Theory]
    [InlineData("startup")]      // 示例插件
    [InlineData("ai")]
    [InlineData("my-plugin")]
    [InlineData("cloud2")]
    [InlineData(" cloud")]       // 不做 Trim：带空格的模块名同样按未知模块拒绝
    [InlineData("../cloud")]
    public void UnknownModules_AreAlwaysDenied(string module)
        => Assert.False(Authorize(module, "status", AllEnabled(), expectDeny: $"模块 {module} 不在远程白名单内"));

    [Theory]
    [InlineData("CLOUD", "STATUS")]
    [InlineData("Optimization", "Release-Memory")]
    [InlineData("System-Control", "Shutdown")]
    [InlineData("CONFIG", "Get-Config")]
    public void ModuleAndCommand_AreCaseInsensitive(string module, string command)
        => Assert.True(Authorize(module, command, AllEnabled()));

    // ---------------- cloud ----------------

    [Theory]
    [InlineData("connect")]
    [InlineData("disconnect")]
    [InlineData("status")]
    [InlineData("send-status-now")]
    public void Cloud_AllowsOnlyConnectionCommands(string command)
        => Assert.True(Authorize("cloud", command, Default()));

    [Theory]
    [InlineData("set-server")]
    [InlineData("set-config")]
    [InlineData("run-as-admin")]
    [InlineData("export")]
    public void Cloud_RejectsEverythingElse(string command)
        => Assert.False(Authorize("cloud", command, AllEnabled(), expectDeny: "不允许远程调用 cloud/"));

    // ---------------- optimization ----------------

    [Theory]
    [InlineData("optimize")]
    [InlineData("release-memory")]
    [InlineData("optimize-processes")]
    [InlineData("kill-unresponsive")]
    [InlineData("scan-junk")]
    [InlineData("clean")]
    [InlineData("set-visual-effects")]
    [InlineData("set-services-optimization")]
    [InlineData("set-auto-mode")]
    [InlineData("get-status")]
    public void Optimization_AllowedByDefault(string command)
        => Assert.True(Authorize("optimization", command, Default()));

    [Theory]
    [InlineData("optimize")]
    [InlineData("release-memory")]
    [InlineData("clean")]
    public void Optimization_DeniedWhenDisabled(string command)
    {
        var config = Default();
        config.Cloud.AllowRemoteOptimize = false;
        Assert.False(Authorize("optimization", command, config, expectDeny: "远程优化已被本机禁用"));
    }

    [Theory]
    [InlineData("format-disk")]
    [InlineData("run-powershell")]
    [InlineData("set-services")]
    [InlineData("import")]
    public void Optimization_UnknownCommands_AreDenied(string command)
        => Assert.False(Authorize("optimization", command, AllEnabled(), expectDeny: $"不允许远程调用 optimization/{command}"));

    [Theory]
    [InlineData("{\"services\":[\"SysMain\"]}", true, null)]
    [InlineData("{\"services\":[\"SysMain\",\"WSearch\",\"DiagTrack\"]}", true, null)]
    [InlineData("{\"services\":[\"sysmain\"]}", true, null)]
    [InlineData("{\"services\":[]}", true, null)]
    [InlineData("{\"enable\":true}", true, null)]
    [InlineData("{\"services\":\"SysMain\"}", true, null)]
    [InlineData("{\"services\":[\"SysMain\",\"WinDefend\"]}", false, "服务 WinDefend 不在本机配置的优化列表内")]
    [InlineData("{\"services\":[\"SysMain\",\"wuauserv\",\"DiagTrack\"]}", false, "服务 wuauserv 不在本机配置的优化列表内")]
    [InlineData("{\"services\":[123]}", false, "services 参数包含无效项")]
    [InlineData("{\"services\":[null]}", false, "services 参数包含无效项")]
    public void ServicesOptimization_OnlyAllowsLocallyConfiguredServices(string args, bool expected, string? deny)
    {
        var config = Default(); // 默认 ServicesToStop = SysMain / WSearch / DiagTrack
        Assert.Equal(expected, Authorize("optimization", "set-services-optimization", config, args, deny));
    }

    [Theory]
    [InlineData("{\"items\":[\"user-temp\"]}", true, null)]
    [InlineData("{\"items\":[\"user-temp\",\"recycle-bin\"]}", true, null)]
    [InlineData("{\"items\":[\"USER-TEMP\"]}", true, null)]
    [InlineData("{\"items\":[]}", true, null)]
    [InlineData("{\"items\":[\"user-temp\",\"windows-update\"]}", false, "清理项 windows-update 不在本机已启用的列表内")]
    [InlineData("{\"items\":[\"\"]}", false, "不在本机已启用的列表内")]
    [InlineData("{\"items\":[null]}", false, "清理项 (空)")]
    [InlineData("{\"items\":[42]}", false, "清理项 (空)")]
    public void Clean_OnlyAllowsLocallyEnabledItems(string args, bool expected, string? deny)
        => Assert.Equal(expected, Authorize("optimization", "clean", Default(), args, deny));

    [Fact]
    public void Clean_RespectsLocallyDisabledItems()
    {
        var config = Default();
        config.Cleaner.EnabledItemIds = new System.Collections.Generic.List<string> { "user-temp" };

        Assert.False(Authorize("optimization", "clean", config, "{\"items\":[\"recycle-bin\"]}",
            "清理项 recycle-bin 不在本机已启用的列表内"));
        Assert.True(Authorize("optimization", "clean", config, "{\"items\":[\"user-temp\"]}"));
    }

    // ---------------- system-control ----------------

    [Theory]
    [InlineData("shutdown")]
    [InlineData("restart")]
    [InlineData("hibernate")]
    [InlineData("sleep")]
    [InlineData("logoff")]
    [InlineData("lock")]
    [InlineData("abort")]
    [InlineData("schedule-add")]
    [InlineData("schedule-remove")]
    [InlineData("schedule-list")]
    public void SystemControl_DeniedByDefault(string command)
        => Assert.False(Authorize("system-control", command, Default(), expectDeny: "远程系统控制已被本机禁用"));

    [Theory]
    [InlineData("shutdown")]
    [InlineData("restart")]
    [InlineData("hibernate")]
    [InlineData("sleep")]
    [InlineData("logoff")]
    [InlineData("lock")]
    [InlineData("abort")]
    [InlineData("schedule-add")]
    [InlineData("schedule-remove")]
    [InlineData("schedule-list")]
    public void SystemControl_AllowedWhenExplicitlyEnabled(string command)
    {
        var config = Default();
        config.Cloud.AllowRemoteShutdown = true;
        Assert.True(Authorize("system-control", command, config));
    }

    [Theory]
    [InlineData("run-as-admin")]
    [InlineData("format-disk")]
    [InlineData("run-script")]
    public void SystemControl_NeverAllowsElevationOrScripts(string command)
        => Assert.False(Authorize("system-control", command, AllEnabled(), expectDeny: $"不允许远程调用 system-control/{command}"));

    // ---------------- config ----------------

    [Fact]
    public void Config_GetConfig_IsAllowedEvenWhenWritesAreDisabled()
    {
        var config = Default();
        config.Cloud.AllowRemoteConfigWrite = false;
        Assert.True(Authorize("config", "get-config", config));
    }

    [Theory]
    [InlineData("import")]
    [InlineData("export")]
    [InlineData("set-api-key")]
    public void Config_ImportExport_AreNeverAllowed(string command)
        => Assert.False(Authorize("config", command, AllEnabled(), expectDeny: $"不允许远程调用 config/{command}"));

    [Theory]
    [InlineData("apply-patch", "{\"optimization\":{\"cpuThresholdPercent\":70}}")]
    [InlineData("reset", null)]
    public void Config_WritesDeniedWhenDisabled(string command, string? args)
    {
        var config = Default();
        config.Cloud.AllowRemoteConfigWrite = false;
        Assert.False(Authorize("config", command, config, args, "远程修改配置已被本机禁用"));
    }

    [Theory]
    [InlineData("{\"monitor\":{\"sampleIntervalMs\":2000}}")]
    [InlineData("{\"monitor\":{\"idleSampleIntervalMs\":4000,\"processScanIntervalMs\":8000}}")]
    [InlineData("{\"optimization\":{\"cpuThresholdPercent\":70,\"memorySustainSeconds\":15}}")]
    [InlineData("{\"optimization\":{\"autoOptimizeEnabled\":true}}")]
    [InlineData("{\"cleaner\":{\"skipRecentMinutes\":30,\"maxFilesPerItem\":1000,\"deleteEmptyDirectories\":false}}")]
    [InlineData("{\"limiter\":{\"scanIntervalSeconds\":10}}")]
    [InlineData("{\"patch\":{\"optimization\":{\"cpuThresholdPercent\":70}}}")]
    [InlineData("{}")]
    public void Patch_AllowsWhitelistedFields(string args)
        => Assert.True(Authorize("config", "apply-patch", AllEnabled(), args));

    [Theory]
    [InlineData("cloud")]
    [InlineData("processWhitelist")]
    [InlineData("customCleanItems")]
    [InlineData("scheduledTasks")]
    [InlineData("general")]
    [InlineData("schemaVersion")]
    [InlineData("ai")]
    [InlineData("cleaner2")]
    public void Patch_RejectsForbiddenSections(string section)
        => Assert.False(Authorize("config", "apply-patch", AllEnabled(), "{\"" + section + "\":{}}",
            $"配置节 {section} 不允许远程修改"));

    [Theory]
    [InlineData("{\"optimization\":{\"servicesToStop\":[]}}", "optimization.servicesToStop")]
    [InlineData("{\"optimization\":{\"killNotResponding\":true}}", "optimization.killNotResponding")]
    [InlineData("{\"optimization\":{\"dryRun\":true}}", "optimization.dryRun")]
    [InlineData("{\"monitor\":{\"uiRefreshIntervalMs\":5000}}", "monitor.uiRefreshIntervalMs")]
    [InlineData("{\"cleaner\":{\"enabledItemIds\":[]}}", "cleaner.enabledItemIds")]
    [InlineData("{\"cleaner\":{\"customCleanItems\":[]}}", "cleaner.customCleanItems")]
    public void Patch_RejectsForbiddenFields(string args, string field)
        => Assert.False(Authorize("config", "apply-patch", Default(), args, $"配置项 {field} 不允许远程修改"));

    [Fact]
    public void Patch_LimiterSection_RequiresRemoteLimiterPermission()
    {
        var config = Default();
        config.Cloud.AllowRemoteLimiter = false;

        Assert.False(Authorize("config", "apply-patch", config, "{\"limiter\":{\"qosEnabled\":true}}",
            "远程资源限制已被本机禁用"));

        config.Cloud.AllowRemoteLimiter = true;
        Assert.True(Authorize("config", "apply-patch", config, "{\"limiter\":{\"qosEnabled\":true}}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("\"optimization\"")]
    [InlineData("123")]
    public void Patch_MustBeJsonObject(string? args)
        => Assert.False(Authorize("config", "apply-patch", AllEnabled(), args, "补丁必须是 JSON 对象"));

    [Fact]
    public void Patch_SectionValueMustBeObject()
        => Assert.False(Authorize("config", "apply-patch", AllEnabled(), "{\"monitor\":123}", "配置节 monitor 必须是对象"));

    [Fact]
    public void Patch_MixedAllowedAndForbidden_IsRejectedAsAWhole()
        => Assert.False(Authorize("config", "apply-patch", AllEnabled(),
            "{\"monitor\":{\"sampleIntervalMs\":2000},\"cloud\":{\"serverUrl\":\"http://evil.example.com\"}}",
            "配置节 cloud 不允许远程修改"));

    // ---------------- limiter ----------------

    [Theory]
    [InlineData("list-rules")]
    [InlineData("add-rule")]
    [InlineData("remove-rule")]
    [InlineData("toggle-rule")]
    [InlineData("apply-now")]
    [InlineData("resolve-domain")]
    [InlineData("set-qos-enabled")]
    [InlineData("remove-all-qos")]
    [InlineData("release-all")]
    public void Limiter_DeniedByDefault(string command)
        => Assert.False(Authorize("limiter", command, Default(), expectDeny: "远程资源限制已被本机禁用"));

    [Theory]
    [InlineData("list-rules")]
    [InlineData("add-rule")]
    [InlineData("remove-rule")]
    [InlineData("toggle-rule")]
    [InlineData("apply-now")]
    [InlineData("resolve-domain")]
    [InlineData("set-qos-enabled")]
    [InlineData("remove-all-qos")]
    [InlineData("release-all")]
    public void Limiter_AllowedWhenExplicitlyEnabled(string command)
    {
        var config = Default();
        config.Cloud.AllowRemoteLimiter = true;
        Assert.True(Authorize("limiter", command, config));
    }

    [Theory]
    [InlineData("clear-rules")]
    [InlineData("set-global-limit")]
    public void Limiter_UnknownCommands_AreDenied(string command)
        => Assert.False(Authorize("limiter", command, AllEnabled(), expectDeny: $"不允许远程调用 limiter/{command}"));

    // ---------------- 组合场景 ----------------

    /// <summary>
    /// 即使本机把四项远程授权全部打开，下面这些"一旦放行就等于交出机器"的指令仍然必须被拒绝。
    /// </summary>
    [Fact]
    public void EvenWithEverythingEnabled_DangerousCommandsStayDenied()
    {
        var config = AllEnabled();

        Assert.False(Authorize("cloud", "set-server", config));                          // 劫持连接 / 偷 API Key
        Assert.False(Authorize("system-control", "run-as-admin", config));                // 远程提权
        Assert.False(Authorize("config", "import", config));                              // 任意路径读
        Assert.False(Authorize("config", "export", config));                              // 任意路径写
        Assert.False(Authorize("optimization", "format-disk", config));                   // 不存在的危险命令
        Assert.False(Authorize("startup", "list-startup", config));                       // 第三方插件
        Assert.False(Authorize("config", "apply-patch", config, "{\"cloud\":{\"serverUrl\":\"http://evil.example.com\"}}"));
        Assert.False(Authorize("config", "apply-patch", config, "{\"processWhitelist\":[]}"));
        Assert.False(Authorize("optimization", "clean", config, "{\"items\":[\"windows\"]}"));
        Assert.False(Authorize("optimization", "set-services-optimization", config, "{\"services\":[\"WinDefend\"]}"));
    }

    /// <summary>默认配置下，四个远程开关里只有"优化"和"改配置"是开的，关机与限速必须默认关闭。</summary>
    [Fact]
    public void DefaultConfig_KeepsShutdownAndLimiterDisabled()
    {
        var config = Default();

        Assert.True(config.Cloud.AllowRemoteOptimize);
        Assert.True(config.Cloud.AllowRemoteConfigWrite);
        Assert.False(config.Cloud.AllowRemoteShutdown);
        Assert.False(config.Cloud.AllowRemoteLimiter);
        Assert.False(config.Cloud.AllowInsecureTransport);
        Assert.False(config.Cloud.Enabled);
    }
}
