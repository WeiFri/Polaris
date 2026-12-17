using System;
using System.Collections.Generic;
using SmartPCManager.Services;

namespace SmartPCManager.Config;

/// <summary>
/// 全部可配置项（JSON 持久化）。字段全部使用基础类型/字符串，
/// 避免枚举在跨版本配置导入时出现不兼容。
/// </summary>
public sealed class AppConfig
{
    /// <summary>配置结构版本，用于未来迁移。</summary>
    public int SchemaVersion { get; set; } = 1;

    public GeneralSettings General { get; set; } = new();
    public MonitorSettings Monitor { get; set; } = new();
    public OptimizationSettings Optimization { get; set; } = new();
    public CleanerSettings Cleaner { get; set; } = new();
    public SystemControlSettings SystemControl { get; set; } = new();
    public CloudSettings Cloud { get; set; } = new();
    public LimiterSettings Limiter { get; set; } = new();
    public AiSettings Ai { get; set; } = new();

    /// <summary>进程白名单（进程名，不含扩展名）。</summary>
    public List<string> ProcessWhitelist { get; set; } = new()
    {
        "explorer", "System", "Idle", "Registry", "MemCompression", "csrss", "wininit",
        "winlogon", "services", "lsass", "smss", "svchost", "dwm", "fontdrvhost",
        "Polaris", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost",
        "TextInputHost", "ctfmon", "sihost", "taskhostw", "RuntimeBroker", "audiodg"
    };

    /// <summary>自定义清理项。</summary>
    public List<CleanItemDefinition> CustomCleanItems { get; set; } = new();

    /// <summary>定时任务（电源操作）。</summary>
    public List<ScheduledTaskDefinition> ScheduledTasks { get; set; } = new();

    /// <summary>定时动作（资源限制 / AI 优化等模块命令的定时执行）。</summary>
    public List<ScheduledActionDefinition> ScheduledActions { get; set; } = new();

    public static AppConfig CreateDefault() => new();

    /// <summary>把异常值拉回合理区间，防止外部导入的坏配置导致异常行为。</summary>
    public void Validate()
    {
        // 显式写成 null 的节点按默认值处理：否则下面的遍历会抛异常，整份配置会被当成"损坏"而重置
        General ??= new GeneralSettings();
        Monitor ??= new MonitorSettings();
        Optimization ??= new OptimizationSettings();
        Cleaner ??= new CleanerSettings();
        SystemControl ??= new SystemControlSettings();
        Cloud ??= new CloudSettings();
        Limiter ??= new LimiterSettings();
        Ai ??= new AiSettings();
        ProcessWhitelist ??= new List<string>();
        CustomCleanItems ??= new List<CleanItemDefinition>();
        ScheduledTasks ??= new List<ScheduledTaskDefinition>();
        Limiter.Rules ??= new List<LimitRuleDefinition>();
        Cleaner.EnabledItemIds ??= new List<string>();
        Optimization.ServicesToStop ??= new List<string>();

        Monitor.SampleIntervalMs = Clamp(Monitor.SampleIntervalMs, 250, 10000);
        Monitor.IdleSampleIntervalMs = Clamp(Monitor.IdleSampleIntervalMs, 250, 60000);
        Monitor.ProcessScanIntervalMs = Clamp(Monitor.ProcessScanIntervalMs, 1000, 60000);
        Monitor.UiRefreshIntervalMs = Clamp(Monitor.UiRefreshIntervalMs, 250, 60000);
        Monitor.MetadataRefreshSeconds = Clamp(Monitor.MetadataRefreshSeconds, 5, 3600);
        Monitor.DriveRefreshSeconds = Clamp(Monitor.DriveRefreshSeconds, 5, 3600);

        var o = Optimization;
        o.CpuThresholdPercent = Clamp(o.CpuThresholdPercent, 10, 100);
        o.CpuSustainSeconds = Clamp(o.CpuSustainSeconds, 5, 3600);
        o.MemoryThresholdPercent = Clamp(o.MemoryThresholdPercent, 10, 100);
        o.MemorySustainSeconds = Clamp(o.MemorySustainSeconds, 5, 3600);
        o.DiskFreeThresholdPercent = Clamp(o.DiskFreeThresholdPercent, 1, 90);
        o.IdleProcessCpuPercent = Clamp(o.IdleProcessCpuPercent, 0, 100);
        o.IdleProcessMinutes = Clamp(o.IdleProcessMinutes, 1, 1440);
        o.IdleProcessMinWorkingSetMb = Clamp(o.IdleProcessMinWorkingSetMb, 0, 10240);
        o.MemoryTrimMinWorkingSetMb = Clamp(o.MemoryTrimMinWorkingSetMb, 0, 10240);
        o.RuleCooldownSeconds = Clamp(o.RuleCooldownSeconds, 10, 86400);

        Cleaner.SkipRecentMinutes = Clamp(Cleaner.SkipRecentMinutes, 0, 10080);
        Cleaner.MaxFilesPerItem = Clamp(Cleaner.MaxFilesPerItem, 1000, 5000000);

        SystemControl.DefaultCountdownSeconds = Clamp(SystemControl.DefaultCountdownSeconds, 0, 86400);

        var c = Cloud;
        c.HeartbeatSeconds = Clamp(c.HeartbeatSeconds, 5, 600);
        c.PollingIntervalMs = Clamp(c.PollingIntervalMs, 500, 300000);
        c.StatusPushSeconds = Clamp(c.StatusPushSeconds, 1, 600);
        c.ReconnectBaseDelayMs = Clamp(c.ReconnectBaseDelayMs, 200, 60000);
        c.ReconnectMaxDelayMs = Clamp(c.ReconnectMaxDelayMs, c.ReconnectBaseDelayMs, 600000);

        Limiter.ScanIntervalSeconds = Clamp(Limiter.ScanIntervalSeconds, 2, 300);
        Limiter.Rules.RemoveAll(r => string.IsNullOrWhiteSpace(r.Id));
        foreach (var r in Limiter.Rules)
        {
            if (r.TargetType is not ("process" or "website")) r.TargetType = "process";
            if (r.CpuLimitPercent is < 1 or > 100) r.CpuLimitPercent = r.CpuLimitPercent == 0 ? null : Math.Clamp(r.CpuLimitPercent.Value, 1, 100);
            if (r.BandwidthKbps is < 8 or > 10_000_000) r.BandwidthKbps = r.BandwidthKbps == 0 ? null : Math.Clamp(r.BandwidthKbps.Value, 8, 10_000_000);
            if (r.Priority is < 0 or > 2) r.Priority = null;
        }

        if (c.Mode is not ("websocket" or "polling")) c.Mode = "websocket";
        if (General.Theme is not ("system" or "light" or "dark")) General.Theme = "system";

        var ai = Ai;
        ai.TimeoutSeconds = Clamp(ai.TimeoutSeconds, 5, 300);
        ai.MaxOutputTokens = Clamp(ai.MaxOutputTokens, 100, 8000);
        ai.Temperature = Clamp(ai.Temperature, 0, 2);
        if (ai.FixPolicy is not ("auto-low" or "manual" or "auto-all")) ai.FixPolicy = "auto-low";
        ai.BaseUrl = ai.BaseUrl?.Trim() ?? string.Empty;
        ai.Model = ai.Model?.Trim() ?? string.Empty;

        // 去重、去掉空白项
        ProcessWhitelist = NormalizeList(ProcessWhitelist);
        CustomCleanItems.RemoveAll(i => string.IsNullOrWhiteSpace(i.Id) || string.IsNullOrWhiteSpace(i.Path));
        foreach (var item in CustomCleanItems)
        {
            item.MinAgeMinutes = Clamp(item.MinAgeMinutes, 0, 10080);
            if (string.IsNullOrWhiteSpace(item.Pattern)) item.Pattern = "*";
        }

        foreach (var task in ScheduledTasks)
        {
            task.DelaySeconds = Clamp(task.DelaySeconds, 1, 604800);
            if (string.IsNullOrWhiteSpace(task.Action)) task.Action = "shutdown";
            // 未知模式不能回落到倒计时：导入一份写错模式的配置，就可能在开机后自动关机。
            // 回落成 once 后没有执行时间，模块会忽略它并写日志，不会触发任何电源动作。
            task.Mode = (task.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (task.Mode is not ("countdown" or "daily" or "once" or "weekly")) task.Mode = "once";
            task.DaysOfWeek = ScheduleTime.NormalizeDays(task.DaysOfWeek);
        }

        // 定时动作只做结构性清洗；"允许执行哪些命令"由 SchedulerModule 的白名单负责
        ScheduledActions ??= new List<ScheduledActionDefinition>();
        ScheduledActions.RemoveAll(a => string.IsNullOrWhiteSpace(a.Id)
            || string.IsNullOrWhiteSpace(a.ModuleId) || string.IsNullOrWhiteSpace(a.Command));
        foreach (var action in ScheduledActions)
        {
            action.Mode = (action.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (action.Mode is not ("daily" or "once" or "weekly")) action.Mode = "daily";
            if (string.IsNullOrWhiteSpace(action.Name)) action.Name = $"{action.ModuleId}/{action.Command}";
            action.DaysOfWeek = ScheduleTime.NormalizeDays(action.DaysOfWeek);
        }
    }

    private static List<string> NormalizeList(List<string> source)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(source.Count);
        foreach (var s in source)
        {
            if (string.IsNullOrWhiteSpace(s)) continue;
            var v = s.Trim();
            if (set.Add(v)) result.Add(v);
        }
        return result;
    }

    private static int Clamp(int value, int min, int max) => Math.Min(Math.Max(value, min), max);

    private static double Clamp(double value, double min, double max) => Math.Min(Math.Max(value, min), max);
}

public sealed class GeneralSettings
{
    /// <summary>system / light / dark</summary>
    public string Theme { get; set; } = "system";
    public bool StartMonitorOnLaunch { get; set; } = true;
    public bool ShowConfirmForDangerous { get; set; } = true;
    public int LogRetentionDays { get; set; } = 7;
    public bool WriteLogToFile { get; set; } = true;

    /// <summary>
    /// 是否加载 plugins 目录下的外部插件 DLL。
    /// 默认关闭：插件等同于"以本程序权限执行任意代码"，便携目录又常常是可写的，
    /// 因此必须由用户显式开启，并确保插件来源可信。
    /// </summary>
    public bool EnablePlugins { get; set; }
}

public sealed class MonitorSettings
{
    public int SampleIntervalMs { get; set; } = 1000;

    /// <summary>无任何订阅者（界面未打开）时使用的降频采样间隔，降低后台自身占用。</summary>
    public int IdleSampleIntervalMs { get; set; } = 2000;

    public int ProcessScanIntervalMs { get; set; } = 5000;

    /// <summary>进程元数据（启动时间/窗口/响应状态）刷新周期。</summary>
    public int MetadataRefreshSeconds { get; set; } = 30;

    /// <summary>磁盘列表刷新周期（容量数值仍然每 tick 更新）。</summary>
    public int DriveRefreshSeconds { get; set; } = 30;

    /// <summary>
    /// 仪表盘界面刷新间隔：采样仍然按 SampleIntervalMs 进行（云端状态、优化规则需要），
    /// 但界面最多按这个间隔刷新一次。实测界面刷新是本程序最大的 CPU 开销来源，
    /// 默认 2000ms 可把仪表盘页 CPU 占用降低约四成，观感几乎无差别。
    /// </summary>
    public int UiRefreshIntervalMs { get; set; } = 2000;
}

public sealed class OptimizationSettings
{
    /// <summary>后台静默自动优化总开关。</summary>
    public bool AutoOptimizeEnabled { get; set; }

    /// <summary>最近一次成功执行"一键优化"的时间（用于界面展示）。</summary>
    public DateTime? LastOptimizeTime { get; set; }

    public int CpuThresholdPercent { get; set; } = 85;
    public int CpuSustainSeconds { get; set; } = 30;
    public int MemoryThresholdPercent { get; set; } = 85;
    public int MemorySustainSeconds { get; set; } = 20;
    public int DiskFreeThresholdPercent { get; set; } = 10;
    public int RuleCooldownSeconds { get; set; } = 300;

    /// <summary>判定"闲置进程"的 CPU 占用上限（%）。</summary>
    public double IdleProcessCpuPercent { get; set; } = 0.5;
    /// <summary>判定"闲置进程"所需的最短运行时长（分钟）。</summary>
    public int IdleProcessMinutes { get; set; } = 15;
    /// <summary>只对占用内存超过该值的进程动手（MB）。</summary>
    public int IdleProcessMinWorkingSetMb { get; set; } = 50;
    public bool KillNotResponding { get; set; } = true;
    public bool AllowKillOtherUsers { get; set; }

    /// <summary>一键优化包含的子动作。</summary>
    public bool ReleaseMemoryOnOptimize { get; set; } = true;

    /// <summary>内存整理时跳过工作集小于该值的进程（MB），避免对大量小进程做无意义调用。</summary>
    public int MemoryTrimMinWorkingSetMb { get; set; } = 20;

    /// <summary>内存整理时跳过白名单与系统关键进程。</summary>
    public bool MemoryTrimSkipProtected { get; set; } = true;
    public bool KillIdleProcessesOnOptimize { get; set; }
    public bool CleanOnOptimize { get; set; } = true;

    /// <summary>性能优化开关（运行时生效，不改注册表）。</summary>
    public bool VisualEffectsReduced { get; set; }
    public bool ServicesOptimizationEnabled { get; set; }
    public List<string> ServicesToStop { get; set; } = new() { "SysMain", "WSearch", "DiagTrack" };

    /// <summary>演练模式：只评估不执行（用于验证规则）。</summary>
    public bool DryRun { get; set; }
}

public sealed class CleanerSettings
{
    /// <summary>启用的内置清理项 Id 列表。</summary>
    public List<string> EnabledItemIds { get; set; } = new()
    {
        "user-temp", "browser-chrome", "browser-edge", "inet-cache", "crash-dumps", "recycle-bin"
    };

    public bool EnableCustomItems { get; set; } = true;
    /// <summary>只清理最后修改时间早于该分钟数的文件，避免删除正在使用的临时文件。</summary>
    public int SkipRecentMinutes { get; set; } = 60;
    public bool DeleteEmptyDirectories { get; set; } = true;
    /// <summary>单个清理项最多处理的文件数上限，防止异常目录导致长时间卡死。</summary>
    public int MaxFilesPerItem { get; set; } = 500000;
}

public sealed class CleanItemDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>目录路径，支持 %TEMP% 等环境变量。</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>文件通配符，默认 *。</summary>
    public string Pattern { get; set; } = "*";
    /// <summary>
    /// 可选：只清理 Path 下所有名为该值的子目录（用于 Firefox 多配置目录的 cache2 等场景）。
    /// </summary>
    public string SubDirectory { get; set; } = string.Empty;
    public bool Recursive { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public bool RequiresAdmin { get; set; }
    /// <summary>true 表示通过 SHEmptyRecycleBin 清空回收站，而不是逐文件删除。</summary>
    public bool UseRecycleBinApi { get; set; }
    /// <summary>只清理早于该分钟数的文件；0 表示使用全局 CleanerSettings.SkipRecentMinutes。</summary>
    public int MinAgeMinutes { get; set; } = 60;
}

public sealed class SystemControlSettings
{
    public int DefaultCountdownSeconds { get; set; } = 60;
    public bool ForceCloseApps { get; set; }
    public string ShutdownMessage { get; set; } = "Polaris 计划关机";
}

public sealed class ScheduledTaskDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    /// <summary>shutdown / restart / hibernate / sleep / logoff / lock</summary>
    public string Action { get; set; } = "shutdown";
    /// <summary>countdown（倒计时） / daily（每天定点） / weekly（每周指定日） / once（指定时间点）</summary>
    public string Mode { get; set; } = "countdown";
    public int DelaySeconds { get; set; } = 3600;
    /// <summary>daily / weekly 模式的执行时间，格式 HH:mm。</summary>
    public string DailyTime { get; set; } = "23:00";
    /// <summary>
    /// weekly 模式的执行日，取值与 DayOfWeek 一致（0=周日 … 6=周六），可多选；其他模式忽略。
    /// </summary>
    public List<int> DaysOfWeek { get; set; } = new();
    /// <summary>
    /// once 模式的执行时间；countdown 模式在创建时由程序填入"现在 + DelaySeconds"的截止时间，
    /// 之后只认这个绝对时间，重启程序或改配置都不会让它重新计时。
    /// </summary>
    public DateTime? OnceAt { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// 一条定时动作：到点调用某个模块的一条命令（资源限制 / AI 优化）。
/// 允许执行的（模块, 命令）由 SchedulerModule 的白名单限定，定时任务不会被当成任意命令执行器。
/// </summary>
public sealed class ScheduledActionDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;

    /// <summary>目标模块 Id：limiter / optimization。</summary>
    public string ModuleId { get; set; } = "optimization";

    /// <summary>目标命令名。</summary>
    public string Command { get; set; } = "optimize";

    /// <summary>传给命令的 JSON 参数（对象）；留空表示不带参数。</summary>
    public string ArgsJson { get; set; } = string.Empty;

    /// <summary>daily（每天定点） / weekly（每周指定日） / once（指定时间点）。</summary>
    public string Mode { get; set; } = "daily";

    /// <summary>daily / weekly 模式的执行时间，格式 HH:mm。</summary>
    public string DailyTime { get; set; } = "03:00";

    /// <summary>
    /// weekly 模式的执行日，取值与 DayOfWeek 一致（0=周日 … 6=周六），可多选；其他模式忽略。
    /// </summary>
    public List<int> DaysOfWeek { get; set; } = new();

    /// <summary>once 模式的执行时间。</summary>
    public DateTime? OnceAt { get; set; }

    public bool Enabled { get; set; } = true;
}

public sealed class CloudSettings
{
    public bool Enabled { get; set; }
    /// <summary>websocket / polling</summary>
    public string Mode { get; set; } = "websocket";
    /// <summary>自定义服务端地址，如 https://cloud.example.com 或 ws://host:port</summary>
    public string ServerUrl { get; set; } = "http://127.0.0.1:8080";

    /// <summary>
    /// 旧版本遗留的明文 API Key。只在读取旧配置或导入旧文件时用于迁移：
    /// 迁移成 DPAPI 密文（<see cref="ApiKeyProtected"/>）后会被置空，并且不再写回文件。
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>DPAPI 加密后的 API Key（带 dpapi: 前缀的 Base64），不是明文。</summary>
    public string ApiKeyProtected { get; set; } = string.Empty;

    /// <summary>留空则使用本机自动生成的设备标识。</summary>
    public string DeviceIdOverride { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;

    public int HeartbeatSeconds { get; set; } = 15;
    public int PollingIntervalMs { get; set; } = 5000;
    public int StatusPushSeconds { get; set; } = 5;
    public int ReconnectBaseDelayMs { get; set; } = 1000;
    public int ReconnectMaxDelayMs { get; set; } = 30000;

    // 远程能力授权
    public bool AllowRemoteOptimize { get; set; } = true;

    /// <summary>
    /// 是否允许远程关机 / 重启 / 注销 / 定时任务。
    /// 默认关闭：这是唯一会造成"整机中断与数据丢失风险"的能力，必须由本机用户显式开启。
    /// </summary>
    public bool AllowRemoteShutdown { get; set; }

    /// <summary>是否允许远程修改配置（仅限阈值类字段，见 RemotePolicy 的补丁白名单）。</summary>
    public bool AllowRemoteConfigWrite { get; set; } = true;

    /// <summary>
    /// 是否允许云端远程调用 limiter 模块（增删限速规则、开关 QoS 等）。
    /// 默认关闭：限速规则会直接压低本机程序的 CPU 与带宽，属于高影响操作，
    /// 必须由本机用户显式开启。
    /// </summary>
    public bool AllowRemoteLimiter { get; set; }

    /// <summary>
    /// 是否允许用明文 http/ws 连接**非本机**服务端。默认关闭：
    /// 明文通道下 API Key 与远程指令都可被中间人窃听、篡改（远程关机指令同样如此）。
    /// </summary>
    public bool AllowInsecureTransport { get; set; }
}

/// <summary>资源限制（CPU / 优先级 / 亲和性 / 出站带宽）配置。</summary>
public sealed class LimiterSettings
{
    /// <summary>
    /// 是否启用 QoS 带宽限速。默认关闭：QoS 策略会写入系统 QoS 策略存储
    /// （默认存储不可写时自动改用临时存储），需要用户知情并手动开启，且需要管理员权限。
    /// </summary>
    public bool QosEnabled { get; set; }

    /// <summary>程序退出时是否移除本程序创建的 QoS 策略。</summary>
    public bool RemoveQosOnExit { get; set; } = true;

    /// <summary>扫描新进程并套用规则的间隔（秒）。</summary>
    public int ScanIntervalSeconds { get; set; } = 5;

    public List<LimitRuleDefinition> Rules { get; set; } = new();
}

/// <summary>一条资源限制规则。</summary>
public sealed class LimitRuleDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    /// <summary>process / website</summary>
    public string TargetType { get; set; } = "process";

    /// <summary>进程名（不含扩展名，如 chrome）。</summary>
    public string ProcessName { get; set; } = string.Empty;

    /// <summary>网站域名（website 规则），限速时按解析出的 IP 匹配。</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>CPU 硬上限（百分比，规则内所有进程共享）；null 表示不限制。</summary>
    public int? CpuLimitPercent { get; set; }

    /// <summary>优先级：0=正常 1=低于正常 2=空闲；null 表示不调整。</summary>
    public int? Priority { get; set; }

    /// <summary>CPU 亲和性掩码（仅主处理器组，最多 64 核）；null 表示不限制。</summary>
    public long? AffinityMask { get; set; }

    /// <summary>出站带宽上限（Kbps）；null 表示不限制。仅在 QosEnabled 时生效。</summary>
    public int? BandwidthKbps { get; set; }
}

/// <summary>
/// AI 诊断与大模型接入配置。
///
/// 安全要点：
/// - ApiKey 不明文落盘：用 DPAPI 加密后存成 ApiKeyProtected，绑定当前用户与当前机器；
/// - 默认不允许明文 http 访问远程服务（与云端模块同一条规则）；
/// - 模型只能从固定的修复动作表里"挑选"动作，不能生成任意命令。
/// </summary>
public sealed class AiSettings
{
    /// <summary>是否允许调用大模型。关闭时只做本地规则诊断，不联网。</summary>
    public bool Enabled { get; set; }

    /// <summary>OpenAI 兼容接口根地址，例如 https://api.deepseek.com/v1</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>模型名，例如 deepseek-chat / gpt-4o-mini / qwen-plus。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>DPAPI 加密后的 API Key（带 dpapi: 前缀的 Base64），不是明文。</summary>
    public string ApiKeyProtected { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 60;
    public int MaxOutputTokens { get; set; } = 1200;
    public double Temperature { get; set; } = 0.2;

    /// <summary>是否允许用明文 http 访问非本机的大模型服务。默认关闭。</summary>
    public bool AllowInsecureTransport { get; set; }

    /// <summary>
    /// 修复策略：
    /// auto-low（默认）低风险动作自动执行，中高风险必须确认；
    /// manual 全部需要确认；
    /// auto-all 全部自动执行（风险最高，仍受修复动作表约束）。
    /// </summary>
    public string FixPolicy { get; set; } = "auto-low";

    /// <summary>发给大模型的事实摘要里是否包含占用内存最高的进程名。</summary>
    public bool IncludeProcessNames { get; set; } = true;

    /// <summary>诊断时是否顺带扫描垃圾文件体积（会遍历临时目录，稍慢）。</summary>
    public bool IncludeJunkScan { get; set; } = true;
}
