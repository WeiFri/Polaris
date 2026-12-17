using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SmartPCManager.Core;
using SmartPCManager.Native;

namespace SmartPCManager.Config;

public sealed class ConfigChangedEventArgs : EventArgs
{
    public AppConfig Config { get; init; } = null!;
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// 配置管理通用类：负责 JSON 配置的加载、保存、导入、导出、恢复默认与增量补丁。
/// 默认存放于 EXE 同级目录（便携模式），不写注册表。
/// </summary>
public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>配置文件大小上限，防止异常/恶意文件把内存打爆。</summary>
    private const long MaxConfigBytes = 8L * 1024 * 1024;

    private readonly object _sync = new();
    private AppConfig _current = AppConfig.CreateDefault();

    /// <summary>序列化选项（云端协议、导出文件共用，保证格式一致）。</summary>
    public static JsonSerializerOptions Options => JsonOptions;

    public string ConfigPath { get; private set; }

    /// <summary>当前生效的配置（引用稳定，字段可能被原地修改，请通过 Save 持久化）。</summary>
    public AppConfig Current
    {
        get { lock (_sync) return _current; }
        private set { lock (_sync) _current = value; }
    }

    /// <summary>EXE 同级目录是否可写；不可写时会回落到 LocalAppData。</summary>
    public bool IsPortablePathWritable { get; private set; } = true;

    /// <summary>本次 Load() 是否把旧版明文云端 API Key 迁移成了 DPAPI 密文（供启动日志留痕）。</summary>
    public bool CloudApiKeyMigratedOnLoad { get; private set; }

    public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

    public ConfigManager(string? configPath = null)
    {
        ConfigPath = configPath ?? Path.Combine(AppPaths.BaseDirectory, "config.json");

        var dir = Path.GetDirectoryName(ConfigPath)!;
        Directory.CreateDirectory(dir);
        if (!ProbeWritable(dir))
        {
            // 便携目录只读（例如被放在 Program Files）：回落到用户目录并明确告知
            IsPortablePathWritable = false;

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            ConfigPath = Path.Combine(appData, "Polaris", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);

            MigrateLegacyFallbackConfig(appData);
        }
    }

    /// <summary>
    /// 改名（SmartPC Manager → Polaris）前，配置回落到 %LOCALAPPDATA%\SmartPCManager。
    /// 新目录里还没有配置时，把旧目录的配置搬过来，避免用户设置凭空消失。
    /// </summary>
    private void MigrateLegacyFallbackConfig(string appData)
    {
        try
        {
            if (File.Exists(ConfigPath)) return;

            var legacy = Path.Combine(appData, "SmartPCManager", "config.json");
            if (!File.Exists(legacy)) return;

            File.Copy(legacy, ConfigPath, overwrite: false);
        }
        catch
        {
            // 迁移失败不算错误：后续 Load 会生成默认配置
        }
    }

    /// <summary>加载配置：文件不存在或损坏时自动生成默认配置。</summary>
    public AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                Swap(AppConfig.CreateDefault(), save: true);
                RaiseChanged("首次启动，已生成默认配置");
                return Current;
            }

            var json = ReadConfigText(ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? AppConfig.CreateDefault();
            config.Validate();

            // 旧配置里的明文云端 Key 立刻换成 DPAPI 密文并落盘，不让明文在磁盘上多留一次
            var migrated = MigrateCloudApiKey(config);

            // 没发生迁移时不重写文件：保持用户文件原样（未知字段、原有排版都不动）
            Swap(config, save: migrated);
            CloudApiKeyMigratedOnLoad = migrated;
            RaiseChanged(migrated ? "已加载配置文件，云端 API Key 已迁移为 DPAPI 加密" : "已加载配置文件");
        }
        catch (Exception ex)
        {
            // 损坏的配置先备份，再使用默认值，避免直接覆盖用户数据
            TryBackupCorruptedFile();

            try
            {
                Swap(AppConfig.CreateDefault(), save: true);
            }
            catch
            {
                // 目录也写不进去：本次运行只用内存里的默认配置，不能因此起不来
                Current = AppConfig.CreateDefault();
            }

            RaiseChanged($"配置文件损坏（{ex.Message}），已恢复默认配置");
        }

        return Current;
    }

    public void Save()
    {
        lock (_sync) SaveCore();
    }

    /// <summary>导出当前配置到指定文件。</summary>
    public void Export(string path)
    {
        // 导出文件可能被拷到别的机器或发给别人：明文字段一律不带出去
        // （正常情况下它本来就是空的；DPAPI 密文保留，同一台机器上导入后可直接恢复）
        var snapshot = CloneCurrent();
        snapshot.Cloud.ApiKey = null;

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        WriteAllTextAtomic(path, json);
    }

    /// <summary>导入本地 JSON 配置并立即生效。</summary>
    public AppConfig Import(string path)
    {
        var json = ReadConfigText(path);
        var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                     ?? throw new InvalidDataException("配置文件内容为空");
        config.Validate();
        Swap(config, save: true);
        RaiseChanged($"已导入配置：{Path.GetFileName(path)}");
        return Current;
    }

    /// <summary>一键恢复默认配置。</summary>
    public AppConfig ResetToDefault()
    {
        Swap(AppConfig.CreateDefault(), save: true);
        RaiseChanged("已恢复默认配置");
        return Current;
    }

    /// <summary>
    /// 增量补丁：把 patch（JSON 对象）深度合并到当前配置上。
    /// 用于云端"远程修改设备配置"，只传需要改动的字段即可。
    /// </summary>
    public AppConfig ApplyPatch(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("配置补丁必须是 JSON 对象");

        AppConfig config;

        // 读-改-写在一个锁内完成：云端线程打补丁时不会被界面或定时任务的保存插队覆盖
        lock (_sync)
        {
            var currentNode = JsonNode.Parse(JsonSerializer.Serialize(_current, JsonOptions));
            var patchNode = JsonNode.Parse(patch.GetRawText());
            var merged = DeepMerge(currentNode, patchNode);

            config = merged.Deserialize<AppConfig>(JsonOptions)
                     ?? throw new InvalidDataException("合并后的配置无效");
            config.Validate();
            _current = config;
            SaveCore();
        }

        RaiseChanged("已应用配置补丁");
        return Current;
    }

    public string ToJson()
    {
        lock (_sync) return JsonSerializer.Serialize(_current, JsonOptions);
    }

    public static AppConfig Clone(AppConfig config)
        => JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(config, JsonOptions), JsonOptions)!;

    /// <summary>深拷贝当前配置（供 UI 做"修改后保存"而不影响运行中的配置）。</summary>
    public AppConfig CloneCurrent()
    {
        lock (_sync) return Clone(_current);
    }

    /// <summary>用编辑后的副本整体替换当前配置并保存。</summary>
    public void Replace(AppConfig edited, string reason = "配置已更新")
    {
        lock (_sync)
        {
            edited.Validate();
            _current = edited;
            SaveCore();
        }

        // 事件在锁外触发：处理器里可能再去读写配置，锁内回调容易和别的线程互相等待
        RaiseChanged(reason);
    }

    // ---------------- 内部实现 ----------------

    /// <summary>
    /// 换上新配置并按需写盘。
    /// 写盘必须和别的保存串行：两个线程同时写同一个临时文件会抛 IOException，
    /// 表现为"配置偶发保存失败"。
    /// </summary>
    private void Swap(AppConfig config, bool save)
    {
        lock (_sync)
        {
            _current = config;
            if (save) SaveCore();
        }
    }

    /// <summary>把当前配置写盘（调用方必须已持有 <see cref="_sync"/>）。</summary>
    private void SaveCore()
    {
        // 最后一道防线：无论哪条路径改了配置，都不允许把明文云端 Key 写进文件
        MigrateCloudApiKey(_current);

        var json = JsonSerializer.Serialize(_current, JsonOptions);
        WriteAllTextAtomic(ConfigPath, json);
    }

    /// <summary>
    /// 把旧配置里的明文云端 API Key 迁移成 DPAPI 密文，返回是否真的发生了迁移。
    ///
    /// 导入、补丁、整体替换都会经过 Save()，所以迁移点放在 Save() 与 Load() 两处：
    /// Save() 保证"任何路径都不落明文"，Load() 保证"升级后第一次启动就把磁盘上的明文换掉"。
    /// 导出走的是另一条路：它在序列化前直接把明文字段清掉。
    /// DPAPI 不可用时保留明文（本次运行照常可用，下次启动再试），绝不因为加密失败丢配置。
    /// </summary>
    private static bool MigrateCloudApiKey(AppConfig config)
    {
        if (string.IsNullOrEmpty(config.Cloud.ApiKey)) return false;

        try
        {
            config.Cloud.ApiKeyProtected = SecretProtector.Protect(config.Cloud.ApiKey);
            config.Cloud.ApiKey = null;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RaiseChanged(string reason)
        => ConfigChanged?.Invoke(this, new ConfigChangedEventArgs { Config = Current, Reason = reason });

    private static JsonNode? DeepMerge(JsonNode? target, JsonNode? patch)
    {
        if (patch is JsonObject patchObj && target is JsonObject targetObj)
        {
            var result = new JsonObject();
            foreach (var kv in targetObj)
                result[kv.Key] = kv.Value?.DeepClone();

            foreach (var kv in patchObj)
            {
                var existing = result[kv.Key];
                result[kv.Key] = kv.Value is JsonObject subPatch
                    ? DeepMerge(existing, subPatch)
                    : kv.Value?.DeepClone();
            }
            return result;
        }

        return patch?.DeepClone() ?? target;
    }

    private static string ReadConfigText(string path)
    {
        var info = new FileInfo(path);

        if (info.Exists && info.Length > MaxConfigBytes)
        {
            throw new InvalidDataException($"配置文件过大（{info.Length} 字节），上限 {MaxConfigBytes} 字节");
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        // 原子替换：Move(overwrite) 在同一卷上是原子的，避免写一半导致配置损坏
        File.Move(tmp, path, overwrite: true);
    }

    private static bool ProbeWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".write_probe_{Guid.NewGuid():N}");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TryBackupCorruptedFile()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var bak = ConfigPath + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}.bak";
            File.Copy(ConfigPath, bak, overwrite: true);
        }
        catch
        {
            // 备份失败不影响恢复默认
        }
    }
}
