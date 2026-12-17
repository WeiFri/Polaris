using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Native;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 配置管理：默认值、原子写入、损坏恢复、取值校验、补丁合并，以及最重要的一条——
/// 云端 API Key 无论走哪条路径都不会以明文落盘。
/// </summary>
public sealed class ConfigManagerTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private ConfigManager NewManager(string name = "config.json") => new(_workspace.File(name));

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    // ---------------- 默认值与持久化 ----------------

    [Fact]
    public void Load_MissingFile_CreatesDefaultsOnDisk()
    {
        var path = _workspace.File("config.json");
        var manager = new ConfigManager(path);

        Assert.Equal(path, manager.ConfigPath);
        Assert.True(manager.IsPortablePathWritable);
        Assert.False(File.Exists(path));

        var config = manager.Load();

        Assert.True(File.Exists(path));
        Assert.Equal("websocket", config.Cloud.Mode);
        Assert.Equal("http://127.0.0.1:8080", config.Cloud.ServerUrl);
        Assert.False(config.Cloud.Enabled);
        Assert.False(config.General.EnablePlugins);
        Assert.Equal(60, config.Ai.TimeoutSeconds);
        Assert.Equal("auto-low", config.Ai.FixPolicy);
        Assert.False(manager.CloudApiKeyMigratedOnLoad);
    }

    [Fact]
    public void Save_WritesUtf8WithoutBom_AndLeavesNoTempFile()
    {
        var manager = NewManager();
        manager.Load();
        manager.Save();

        var bytes = File.ReadAllBytes(manager.ConfigPath);

        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.False(File.Exists(manager.ConfigPath + ".tmp"));
    }

    [Fact]
    public void Save_ThenReload_RoundTripsValues()
    {
        var manager = NewManager();
        manager.Load();
        manager.Current.Cloud.ServerUrl = "https://cloud.example.com";
        manager.Current.Optimization.CpuThresholdPercent = 70;
        manager.Current.General.EnablePlugins = true;
        manager.Save();

        var reloaded = new ConfigManager(manager.ConfigPath).Load();

        Assert.Equal("https://cloud.example.com", reloaded.Cloud.ServerUrl);
        Assert.Equal(70, reloaded.Optimization.CpuThresholdPercent);
        Assert.True(reloaded.General.EnablePlugins);
    }

    [Fact]
    public void ToJson_OmitsNullLegacyPlaintextKeyField()
    {
        var manager = NewManager();
        manager.Load();

        Assert.Null(manager.Current.Cloud.ApiKey);
        Assert.DoesNotContain("\"apiKey\"", manager.ToJson());
    }

    // ---------------- 密钥保护 ----------------

    [Fact]
    public void Save_EncryptsPlaintextCloudKey_AndNeverWritesItToDisk()
    {
        var manager = NewManager();
        manager.Load();
        manager.Current.Cloud.ApiKey = "sk-plain-123456";

        manager.Save();

        Assert.DoesNotContain("sk-plain-123456", File.ReadAllText(manager.ConfigPath));
        Assert.Null(manager.Current.Cloud.ApiKey);
        Assert.StartsWith("dpapi:", manager.Current.Cloud.ApiKeyProtected);
        Assert.True(SecretProtector.TryUnprotect(manager.Current.Cloud.ApiKeyProtected, out var plain));
        Assert.Equal("sk-plain-123456", plain);
    }

    [Fact]
    public void Load_MigratesLegacyPlaintextKey_AndRewritesFile()
    {
        var path = _workspace.File("legacy.json");
        File.WriteAllText(path,
            "{\"schemaVersion\":1,\"cloud\":{\"serverUrl\":\"https://cloud.example.com\",\"apiKey\":\"sk-legacy-999\"}}");

        var manager = new ConfigManager(path);
        var config = manager.Load();

        Assert.True(manager.CloudApiKeyMigratedOnLoad);
        Assert.Null(config.Cloud.ApiKey);
        Assert.True(SecretProtector.TryUnprotect(config.Cloud.ApiKeyProtected, out var plain));
        Assert.Equal("sk-legacy-999", plain);
        Assert.DoesNotContain("sk-legacy-999", File.ReadAllText(path));

        // 第二次加载不再迁移
        var again = new ConfigManager(path);
        again.Load();
        Assert.False(again.CloudApiKeyMigratedOnLoad);
        Assert.True(SecretProtector.TryUnprotect(again.Current.Cloud.ApiKeyProtected, out var plainAgain));
        Assert.Equal("sk-legacy-999", plainAgain);
    }

    [Fact]
    public void Export_NeverLeaksPlaintextSecrets()
    {
        var manager = NewManager();
        manager.Load();
        manager.Current.Cloud.ApiKey = "sk-plain-export";
        manager.Current.Ai.ApiKeyProtected = SecretProtector.Protect("sk-ai-secret");

        var exportPath = _workspace.File("export.json");
        manager.Export(exportPath);

        var text = File.ReadAllText(exportPath);
        Assert.DoesNotContain("sk-plain-export", text);
        Assert.DoesNotContain("sk-ai-secret", text);
        Assert.DoesNotContain("\"apiKey\"", text);
        Assert.Contains("dpapi:", text); // 密文保留：同一台机器上导入后可直接恢复

        // 导出不影响运行中的配置
        Assert.Equal("sk-plain-export", manager.Current.Cloud.ApiKey);
    }

    // ---------------- 损坏恢复 ----------------

    [Fact]
    public void Load_CorruptedFile_BacksUpOriginalAndRestoresDefaults()
    {
        var path = _workspace.File("broken.json");
        File.WriteAllText(path, "{ this is not json");

        var manager = new ConfigManager(path);
        var reasons = new List<string>();
        manager.ConfigChanged += (_, e) => reasons.Add(e.Reason);

        var config = manager.Load();

        Assert.Equal("websocket", config.Cloud.Mode);
        Assert.Contains(reasons, r => r.Contains("配置文件损坏"));

        var backup = Assert.Single(Directory.GetFiles(_workspace.Root, "broken.json.corrupt-*.bak"));
        Assert.Equal("{ this is not json", File.ReadAllText(backup));

        // 恢复后的文件是合法配置
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    [Fact]
    public void Load_OversizedFile_IsRejectedInsteadOfBeingParsed()
    {
        var path = _workspace.File("huge.json");
        File.WriteAllBytes(path, new byte[8L * 1024 * 1024 + 1]);

        var manager = new ConfigManager(path);
        var reasons = new List<string>();
        manager.ConfigChanged += (_, e) => reasons.Add(e.Reason);

        var config = manager.Load();

        Assert.Equal("websocket", config.Cloud.Mode);
        Assert.Contains(reasons, r => r.Contains("配置文件过大"));
    }

    // ---------------- 校验 ----------------

    [Fact]
    public void Validate_ClampsOutOfRangeValues()
    {
        var config = AppConfig.CreateDefault();
        config.Monitor.SampleIntervalMs = 1;
        config.Optimization.CpuThresholdPercent = 500;
        config.Optimization.MemorySustainSeconds = 0;
        config.Cloud.HeartbeatSeconds = 1;
        config.Cloud.Mode = "bogus";
        config.General.Theme = "neon";
        config.Ai.TimeoutSeconds = 1;
        config.Ai.MaxOutputTokens = 10;
        config.Ai.Temperature = 9;
        config.Ai.FixPolicy = "yolo";
        config.Ai.BaseUrl = "  https://api.example.com/v1  ";

        config.Validate();

        Assert.Equal(250, config.Monitor.SampleIntervalMs);
        Assert.Equal(100, config.Optimization.CpuThresholdPercent);
        Assert.Equal(5, config.Optimization.MemorySustainSeconds);
        Assert.Equal(5, config.Cloud.HeartbeatSeconds);
        Assert.Equal("websocket", config.Cloud.Mode);
        Assert.Equal("system", config.General.Theme);
        Assert.Equal(5, config.Ai.TimeoutSeconds);
        Assert.Equal(100, config.Ai.MaxOutputTokens);
        Assert.Equal(2.0, config.Ai.Temperature);
        Assert.Equal("auto-low", config.Ai.FixPolicy);
        Assert.Equal("https://api.example.com/v1", config.Ai.BaseUrl);
    }

    [Fact]
    public void Validate_NormalizesLimiterRules()
    {
        var config = AppConfig.CreateDefault();
        config.Limiter.Rules.Add(new LimitRuleDefinition { Id = "  ", ProcessName = "ghost" });
        config.Limiter.Rules.Add(new LimitRuleDefinition
        {
            Id = "keep",
            TargetType = "bogus",
            CpuLimitPercent = 500,
            BandwidthKbps = 1,
            Priority = 9
        });
        config.Limiter.Rules.Add(new LimitRuleDefinition { Id = "zero", CpuLimitPercent = 0, BandwidthKbps = 0 });

        config.Validate();

        Assert.Equal(2, config.Limiter.Rules.Count);
        Assert.DoesNotContain(config.Limiter.Rules, r => r.Id == "  ");

        var keep = config.Limiter.Rules.Single(r => r.Id == "keep");
        Assert.Equal("process", keep.TargetType);
        Assert.Equal(100, keep.CpuLimitPercent);
        Assert.Equal(8, keep.BandwidthKbps);
        Assert.Null(keep.Priority);

        var zero = config.Limiter.Rules.Single(r => r.Id == "zero");
        Assert.Null(zero.CpuLimitPercent);   // 0 表示"不限制"
        Assert.Null(zero.BandwidthKbps);
    }

    [Fact]
    public void Import_ValidatesAndAppliesImmediately()
    {
        var importPath = _workspace.File("import.json");
        File.WriteAllText(importPath,
            "{\"schemaVersion\":1,\"cloud\":{\"serverUrl\":\"https://cloud.example.com\",\"mode\":\"bogus\"},\"ai\":{\"timeoutSeconds\":1}}");

        var manager = NewManager();
        manager.Load();
        var reasons = new List<string>();
        manager.ConfigChanged += (_, e) => reasons.Add(e.Reason);

        var config = manager.Import(importPath);

        Assert.Equal("https://cloud.example.com", config.Cloud.ServerUrl);
        Assert.Equal("websocket", config.Cloud.Mode);
        Assert.Equal(5, config.Ai.TimeoutSeconds);
        Assert.Contains(reasons, r => r.Contains("已导入配置"));
        Assert.Equal("https://cloud.example.com", new ConfigManager(manager.ConfigPath).Load().Cloud.ServerUrl);
    }

    [Fact]
    public void Import_MissingOrBrokenFile_ThrowsAndKeepsCurrentConfig()
    {
        var manager = NewManager();
        manager.Load();
        var before = manager.Current.Cloud.ServerUrl;

        Assert.ThrowsAny<Exception>(() => manager.Import(_workspace.File("does-not-exist.json")));

        var broken = _workspace.File("broken-import.json");
        File.WriteAllText(broken, "not json");
        Assert.ThrowsAny<Exception>(() => manager.Import(broken));

        Assert.Equal(before, manager.Current.Cloud.ServerUrl);
    }

    // ---------------- 补丁、克隆、替换、重置 ----------------

    [Fact]
    public void ApplyPatch_DeepMergesOnlyTouchedFields()
    {
        var manager = NewManager();
        manager.Load();
        var memoryBefore = manager.Current.Optimization.MemoryThresholdPercent;
        var urlBefore = manager.Current.Cloud.ServerUrl;

        var config = manager.ApplyPatch(Json("{\"optimization\":{\"cpuThresholdPercent\":70}}"));

        Assert.Equal(70, config.Optimization.CpuThresholdPercent);
        Assert.Equal(memoryBefore, config.Optimization.MemoryThresholdPercent);
        Assert.Equal(urlBefore, config.Cloud.ServerUrl);
        Assert.Equal(70, new ConfigManager(manager.ConfigPath).Load().Optimization.CpuThresholdPercent);
    }

    [Fact]
    public void ApplyPatch_ReplacesListsInsteadOfMerging()
    {
        var manager = NewManager();
        manager.Load();

        var config = manager.ApplyPatch(Json("{\"cleaner\":{\"enabledItemIds\":[\"user-temp\"]}}"));

        Assert.Equal(new[] { "user-temp" }, config.Cleaner.EnabledItemIds);
    }

    [Fact]
    public void ApplyPatch_ValidatesResult()
    {
        var manager = NewManager();
        manager.Load();

        var config = manager.ApplyPatch(Json("{\"optimization\":{\"cpuThresholdPercent\":5000},\"ai\":{\"fixPolicy\":\"yolo\"}}"));

        Assert.Equal(100, config.Optimization.CpuThresholdPercent);
        Assert.Equal("auto-low", config.Ai.FixPolicy);
    }

    [Fact]
    public void ApplyPatch_NonObject_Throws()
    {
        var manager = NewManager();
        manager.Load();

        var ex = Assert.Throws<InvalidDataException>(() => manager.ApplyPatch(Json("[]")));
        Assert.Contains("配置补丁必须是 JSON 对象", ex.Message);
    }

    [Fact]
    public void CloneCurrent_IsDeepCopy()
    {
        var manager = NewManager();
        manager.Load();

        var clone = manager.CloneCurrent();
        clone.Optimization.CpuThresholdPercent = 1;
        clone.Cleaner.EnabledItemIds.Add("extra-item");
        clone.Cloud.ServerUrl = "https://changed.example.com";

        Assert.NotEqual(1, manager.Current.Optimization.CpuThresholdPercent);
        Assert.DoesNotContain("extra-item", manager.Current.Cleaner.EnabledItemIds);
        Assert.Equal("http://127.0.0.1:8080", manager.Current.Cloud.ServerUrl);
    }

    [Fact]
    public void Replace_ValidatesPersistsAndNotifies()
    {
        var manager = NewManager();
        manager.Load();
        var reasons = new List<string>();
        manager.ConfigChanged += (_, e) => reasons.Add(e.Reason);

        var edited = manager.CloneCurrent();
        edited.Ai.TimeoutSeconds = 1;
        edited.Cloud.Mode = "bogus";
        edited.Cloud.ServerUrl = "https://cloud.example.com";

        manager.Replace(edited, "测试替换");

        Assert.Equal(5, manager.Current.Ai.TimeoutSeconds);
        Assert.Equal("websocket", manager.Current.Cloud.Mode);

        var reloaded = new ConfigManager(manager.ConfigPath).Load();
        Assert.Equal("https://cloud.example.com", reloaded.Cloud.ServerUrl);
        Assert.Equal(5, reloaded.Ai.TimeoutSeconds);
        Assert.Contains("测试替换", reasons);
    }

    [Fact]
    public void ResetToDefault_RestoresDefaultsAndNotifies()
    {
        var manager = NewManager();
        manager.Load();
        manager.Current.Cloud.ServerUrl = "https://cloud.example.com";
        manager.Current.General.EnablePlugins = true;
        manager.Save();

        var reasons = new List<string>();
        manager.ConfigChanged += (_, e) => reasons.Add(e.Reason);

        var config = manager.ResetToDefault();

        Assert.Equal("http://127.0.0.1:8080", config.Cloud.ServerUrl);
        Assert.False(config.General.EnablePlugins);
        Assert.Equal("http://127.0.0.1:8080", new ConfigManager(manager.ConfigPath).Load().Cloud.ServerUrl);
        Assert.Contains("已恢复默认配置", reasons);
    }

    [Fact]
    public void Replace_ConcurrentFromManyThreads_NeverThrowsAndKeepsFileValid()
    {
        var manager = NewManager();
        manager.Load();

        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 64, i =>
        {
            try
            {
                var edited = manager.CloneCurrent();
                edited.General.LogRetentionDays = 1 + i % 7;
                manager.Replace(edited, "并发保存");
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        // 修复前：两个线程同时写 config.json.tmp 会抛 IOException（文件被占用）
        Assert.Empty(errors);

        // 文件仍是合法配置
        var reloaded = new ConfigManager(manager.ConfigPath).Load();
        Assert.InRange(reloaded.General.LogRetentionDays, 1, 7);
    }
}
