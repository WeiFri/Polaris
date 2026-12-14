using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

/// <summary>
/// 修复动作：AI 只能从这张固定表里"挑选"，不能生成任意命令。
/// 每个动作都对应宿主已有模块的一条命令，因此模型的幻觉最多是"选错动作"，
/// 破坏范围被锁死在表内，不会出现任意文件删除、任意命令执行。
/// </summary>
public sealed record RepairAction(
    string Id,
    string Title,
    string Description,
    string TargetModule,
    string TargetCommand,
    string? ArgsJson,
    /// <summary>low / medium / high</summary>
    string Risk,
    bool RequiresAdmin)
{
    /// <summary>按本机策略判断该动作是否允许"自动执行"（无需用户确认）。</summary>
    public bool IsAutoAllowed(string policy) => policy switch
    {
        "auto-all" => true,
        "auto-low" => Risk == "low",
        _ => false
    };
}

/// <summary>固定的修复动作表。</summary>
public static class RepairActions
{
    public static IReadOnlyList<RepairAction> All { get; } = new[]
    {
        new RepairAction("release-memory", "释放物理内存",
            "整理各进程工作集并清理备用内存列表，不会结束任何进程。",
            "optimization", "release-memory", null, "low", false),

        new RepairAction("clean-user-temp", "清理用户临时文件",
            "删除 %TEMP% 下最后修改时间早于设定值的文件。",
            "optimization", "clean", "{\"items\":[\"user-temp\"]}", "low", false),

        new RepairAction("clean-browser-cache", "清理浏览器缓存",
            "删除 Chrome / Edge 的缓存目录，不影响书签与已保存的密码。",
            "optimization", "clean", "{\"items\":[\"browser-chrome\",\"browser-edge\"]}", "low", false),

        new RepairAction("clean-system-caches", "清理系统缓存",
            "删除系统网络缓存与崩溃转储文件。",
            "optimization", "clean", "{\"items\":[\"inet-cache\",\"crash-dumps\"]}", "low", false),

        new RepairAction("empty-recycle-bin", "清空回收站",
            "清空后无法还原，请确认里面没有还需要恢复的文件。",
            "optimization", "clean", "{\"items\":[\"recycle-bin\"]}", "medium", false),

        new RepairAction("reduce-visual-effects", "精简系统视觉效果",
            "关闭动画与阴影以降低占用，会让界面观感变朴素。",
            "optimization", "set-visual-effects", "{\"reduce\":true}", "medium", false),

        new RepairAction("kill-unresponsive", "结束无响应进程",
            "终止当前无响应的窗口进程，这些进程里未保存的内容会丢失。",
            "optimization", "kill-unresponsive", null, "high", false),

        new RepairAction("optimize-processes", "结束后台闲置进程",
            "终止符合闲置判定（无窗口、CPU 极低、运行够久、占用内存够大）的后台进程。",
            "optimization", "optimize-processes", null, "high", false),

        new RepairAction("optimize-services", "停止后台优化服务",
            "停止配置里列出的后台服务，需要管理员权限。",
            "optimization", "set-services-optimization", "{\"enable\":true}", "high", true)
    };

    /// <summary>
    /// 按本机配置过滤出"当前真正可用"的动作。
    /// 例如：用户没启用的清理项不会出现在候选里，AI 也就选不到；
    /// 已经精简过视觉效果时，不会再建议一次。
    /// </summary>
    public static IReadOnlyList<RepairAction> GetAvailable(AppConfig config)
    {
        var enabledCleanIds = new HashSet<string>(config.Cleaner.EnabledItemIds, StringComparer.OrdinalIgnoreCase);
        var result = new List<RepairAction>();

        foreach (var action in All)
        {
            var cleanIds = ExtractCleanItemIds(action.ArgsJson);
            if (cleanIds.Length > 0 && cleanIds.Any(id => !enabledCleanIds.Contains(id))) continue;

            if (action.Id == "kill-unresponsive" && !config.Optimization.KillNotResponding) continue;
            if (action.Id == "reduce-visual-effects" && config.Optimization.VisualEffectsReduced) continue;
            if (action.Id == "optimize-services"
                && (config.Optimization.ServicesOptimizationEnabled || config.Optimization.ServicesToStop.Count == 0)) continue;

            result.Add(action);
        }

        return result;
    }

    /// <summary>从动作参数里取出清理项 Id（用于按启用列表过滤）。</summary>
    public static string[] ExtractCleanItemIds(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return Array.Empty<string>();

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            return items.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}

/// <summary>一条诊断结论。</summary>
public sealed record DiagnosticFinding(
    string Id,
    string Title,
    /// <summary>info / warning / critical</summary>
    string Severity,
    string Detail,
    IReadOnlyList<string> ActionIds);

public sealed record DiskBrief(string Name, double TotalGb, double FreeGb, double UsedPercent);

/// <summary>一次诊断的完整结果。</summary>
public sealed record DiagnosticReport(
    DateTime Time,
    bool IsAdministrator,
    double CpuPercent,
    double MemoryPercent,
    double MemoryTotalGb,
    double MemoryAvailableGb,
    double? DiskBusyPercent,
    TimeSpan Uptime,
    IReadOnlyList<DiskBrief> Disks,
    int ProcessCount,
    int UnresponsiveCount,
    int IdleCandidateCount,
    double IdleCandidateMb,
    IReadOnlyList<string> TopMemoryProcesses,
    double JunkMb,
    long JunkFiles,
    IReadOnlyList<DiagnosticFinding> LocalFindings,
    string? AiSummary = null,
    IReadOnlyList<DiagnosticFinding>? AiFindings = null,
    string? AiError = null);

/// <summary>
/// AI 诊断服务。
///
/// 分两步：
/// 1. 本地诊断 —— 只用本机数据（资源快照、进程候选、垃圾体积），不联网，结果完全确定；
/// 2. 模型分析 —— 把"事实摘要 + 本地结论 + 候选动作"发给大模型，让它补充判断与排序。
///    模型输出会被严格校验：动作 Id 必须在候选表内，字段长度与条数都有上限。
/// </summary>
public sealed class AiDiagnosticService
{
    private const int MaxAiFindings = 5;
    private const int MaxTitleLength = 80;
    private const int MaxDetailLength = 400;

    private readonly ConfigManager _config;
    private readonly ResourceMonitorService _monitor;
    private readonly ILogSink _log;
    private readonly CleanerService _cleaner = new();

    public AiDiagnosticService(ConfigManager config, ResourceMonitorService monitor, ILogSink log)
    {
        _config = config;
        _monitor = monitor;
        _log = log;
    }

    /// <summary>本地诊断：不联网，结果完全由本机数据决定。</summary>
    public async Task<DiagnosticReport> DiagnoseAsync(IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("正在读取资源快照…");

        var snapshot = _monitor.Latest
                       ?? throw new InvalidOperationException("监控数据尚未就绪，请稍候再试");

        var config = _config.Current;
        ct.ThrowIfCancellationRequested();

        progress?.Report("正在分析进程…");
        var unresponsive = ProcessOptimizerService
            .FindCandidates(config, snapshot, onlyIdle: false, includeUnresponsive: true)
            .Where(c => c.CanKill)
            .ToList();

        var idle = ProcessOptimizerService
            .FindCandidates(config, snapshot, onlyIdle: true, includeUnresponsive: false)
            .Where(c => c.CanKill)
            .ToList();

        var topMemory = snapshot.Processes
            .OrderByDescending(p => p.WorkingSetBytes)
            .Take(5)
            .Select(p => $"{p.Name}（{p.WorkingSetMb:F0}MB）")
            .ToList();

        double junkMb = 0;
        long junkFiles = 0;

        if (config.Ai.IncludeJunkScan)
        {
            progress?.Report("正在统计垃圾文件体积…");
            try
            {
                var scanProgress = new InlineProgress<ProgressReport>(r => progress?.Report(r.Message));
                var scan = await _cleaner.ScanAsync(config, scanProgress, ct).ConfigureAwait(false);
                junkMb = scan.TotalMb;
                junkFiles = scan.TotalFiles;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn("AI", $"垃圾体积统计失败：{ex.Message}");
            }
        }

        var disks = snapshot.Disks
            .Select(d => new DiskBrief(d.Name, d.TotalGb, d.FreeGb, d.UsedPercent))
            .ToList();

        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var isAdmin = NativePower.IsAdministrator();

        var report = new DiagnosticReport(
            DateTime.Now,
            isAdmin,
            snapshot.CpuPercent,
            snapshot.Memory.UsedPercent,
            snapshot.Memory.TotalGb,
            snapshot.Memory.AvailableGb,
            snapshot.DiskBusyPercent,
            uptime,
            disks,
            snapshot.ProcessCount,
            unresponsive.Count,
            idle.Count,
            idle.Sum(c => c.Snapshot.WorkingSetMb),
            topMemory,
            junkMb,
            junkFiles,
            Array.Empty<DiagnosticFinding>());

        var findings = BuildLocalFindings(report, config);

        return report with { LocalFindings = findings };
    }

    /// <summary>在本地诊断的基础上调用大模型，返回带 AI 结论的新报告。</summary>
    public async Task<DiagnosticReport> AnalyzeAsync(
        DiagnosticReport report,
        LlmClient client,
        string apiKey,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var config = _config.Current;
        var available = RepairActions.GetAvailable(config);

        progress?.Report("正在请求大模型…");

        LlmReply reply;
        try
        {
            reply = await client.ChatAsync(
                config.Ai,
                apiKey,
                BuildSystemPrompt(),
                BuildUserPrompt(report, available, config),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 用户取消或超时取消一律交给上层统一处理
            throw;
        }
        catch (LlmException ex)
        {
            // 请求阶段失败（地址、鉴权、超时、返回格式）时保留本地诊断结果：
            // 界面仍然能看到本地结论，只是没有模型补充
            _log.Warn("AI", $"大模型请求失败：{ex.Message}");
            return report with { AiError = ex.Message };
        }

        progress?.Report("正在校验模型输出…");

        try
        {
            var (summary, findings) = ParseAiReply(reply.Content, available);
            return report with { AiSummary = summary, AiFindings = findings, AiError = null };
        }
        catch (Exception ex) when (ex is JsonException or LlmException)
        {
            _log.Warn("AI", $"模型输出解析失败：{ex.Message}");
            return report with { AiError = $"模型输出无法解析：{ex.Message}" };
        }
    }

    // ---------------- 本地规则 ----------------

    private static List<DiagnosticFinding> BuildLocalFindings(DiagnosticReport report, AppConfig config)
    {
        var findings = new List<DiagnosticFinding>();
        var opt = config.Optimization;
        var availableIds = new HashSet<string>(
            RepairActions.GetAvailable(config).Select(a => a.Id), StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> Filter(params string[] ids)
            => ids.Where(availableIds.Contains).ToList();

        if (report.CpuPercent >= opt.CpuThresholdPercent)
        {
            findings.Add(new DiagnosticFinding("cpu-high", "CPU 占用偏高", "warning",
                $"当前 CPU 占用 {report.CpuPercent:F1}%，已超过设定阈值 {opt.CpuThresholdPercent}%。",
                Filter("optimize-processes")));
        }

        if (report.MemoryPercent >= opt.MemoryThresholdPercent)
        {
            findings.Add(new DiagnosticFinding("memory-high", "内存占用偏高", "warning",
                $"物理内存已用 {report.MemoryPercent:F1}%（{report.MemoryTotalGb - report.MemoryAvailableGb:F1}GB / {report.MemoryTotalGb:F1}GB）。",
                Filter("release-memory")));
        }

        foreach (var disk in report.Disks)
        {
            var freePercent = disk.TotalGb <= 0 ? 0 : disk.FreeGb * 100.0 / disk.TotalGb;
            if (freePercent >= opt.DiskFreeThresholdPercent) continue;

            findings.Add(new DiagnosticFinding($"disk-low-{disk.Name}", $"{disk.Name} 磁盘空间不足", "critical",
                $"{disk.Name} 剩余 {disk.FreeGb:F1}GB（{freePercent:F1}%），低于设定阈值 {opt.DiskFreeThresholdPercent}%。",
                Filter("clean-user-temp", "clean-browser-cache", "clean-system-caches", "empty-recycle-bin")));
        }

        if (report.UnresponsiveCount > 0)
        {
            findings.Add(new DiagnosticFinding("unresponsive", "存在无响应进程", "warning",
                $"发现 {report.UnresponsiveCount} 个无响应的窗口进程。",
                Filter("kill-unresponsive")));
        }

        if (report.IdleCandidateCount > 0)
        {
            findings.Add(new DiagnosticFinding("idle-processes", "后台闲置进程可回收", "info",
                $"发现 {report.IdleCandidateCount} 个符合闲置判定的后台进程，合计占用约 {report.IdleCandidateMb:F0}MB。",
                Filter("optimize-processes")));
        }

        if (report.JunkMb >= 512)
        {
            findings.Add(new DiagnosticFinding("junk", "垃圾文件较多", "info",
                $"可清理文件 {report.JunkFiles} 个，约 {report.JunkMb:F0}MB。",
                Filter("clean-user-temp", "clean-browser-cache", "clean-system-caches")));
        }

        if (!opt.VisualEffectsReduced && availableIds.Contains("reduce-visual-effects"))
        {
            findings.Add(new DiagnosticFinding("visual-effects", "未开启视觉效果精简", "info",
                "关闭动画与阴影可以降低一部分系统开销，代价是界面观感变朴素。",
                Filter("reduce-visual-effects")));
        }

        if (!opt.AutoOptimizeEnabled)
        {
            findings.Add(new DiagnosticFinding("auto-optimize-off", "后台自动优化未开启", "info",
                "开启后，资源占用持续超过阈值时会在后台自动处理，无需手动点击。",
                Array.Empty<string>()));
        }

        if (!report.IsAdministrator)
        {
            findings.Add(new DiagnosticFinding("not-admin", "当前不是管理员权限", "info",
                "系统目录清理、服务启停与出站限速需要管理员权限，这些能力当前不可用。",
                Array.Empty<string>()));
        }

        if (findings.Count == 0)
        {
            findings.Add(new DiagnosticFinding("healthy", "未发现明显问题", "info",
                "各项指标都在设定阈值之内。", Array.Empty<string>()));
        }

        return findings;
    }

    // ---------------- 提示词 ----------------

    private static string BuildSystemPrompt()
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是一名 Windows 系统运维助手，会收到一份本机诊断事实摘要。");
        sb.AppendLine("请只输出一个 JSON 对象，不要输出任何额外文字，不要使用 Markdown 代码块。");
        sb.AppendLine("JSON 结构：");
        sb.AppendLine("{");
        sb.AppendLine("  \"summary\": \"一句话总体结论，不超过 60 个字\",");
        sb.AppendLine("  \"findings\": [");
        sb.AppendLine("    {");
        sb.AppendLine("      \"title\": \"问题标题\",");
        sb.AppendLine("      \"severity\": \"info 或 warning 或 critical\",");
        sb.AppendLine("      \"detail\": \"具体说明与判断依据\",");
        sb.AppendLine("      \"actionIds\": [\"从候选动作里选 1 到 2 个最合适的 id\"]");
        sb.AppendLine("    }");
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        sb.AppendLine("要求：");
        sb.AppendLine("1. actionIds 只能使用候选动作列表里的 id，绝对不能编造；没有合适动作时给空数组。");
        sb.AppendLine("2. 不要重复事实摘要里已经列出的本地结论，除非你能补充判断依据。");
        sb.AppendLine("3. findings 最多 5 条，按严重程度从高到低排列。");
        sb.AppendLine("4. 严禁给出任何命令行、脚本或注册表操作建议，只能推荐候选动作。");
        return sb.ToString();
    }

    private static string BuildUserPrompt(
        DiagnosticReport report,
        IReadOnlyList<RepairAction> available,
        AppConfig config)
    {
        var sb = new StringBuilder();

        sb.AppendLine("【事实摘要】");
        sb.AppendLine($"CPU 占用：{report.CpuPercent:F1}%");
        sb.AppendLine($"内存：已用 {report.MemoryPercent:F1}%，可用 {report.MemoryAvailableGb:F1}GB / 总 {report.MemoryTotalGb:F1}GB");
        sb.AppendLine($"磁盘活动率：{(report.DiskBusyPercent.HasValue ? $"{report.DiskBusyPercent.Value:F1}%" : "未知")}");

        foreach (var disk in report.Disks)
        {
            sb.AppendLine($"磁盘 {disk.Name}：剩余 {disk.FreeGb:F1}GB / 总 {disk.TotalGb:F1}GB");
        }

        sb.AppendLine($"系统已运行：{report.Uptime.Days} 天 {report.Uptime.Hours} 小时");
        sb.AppendLine($"进程总数：{report.ProcessCount}");
        sb.AppendLine($"无响应进程：{report.UnresponsiveCount} 个");
        sb.AppendLine($"可回收的闲置进程：{report.IdleCandidateCount} 个，合计约 {report.IdleCandidateMb:F0}MB");
        sb.AppendLine($"可清理垃圾：{report.JunkFiles} 个文件，约 {report.JunkMb:F0}MB");
        sb.AppendLine($"管理员权限：{(report.IsAdministrator ? "是" : "否")}");

        if (config.Ai.IncludeProcessNames && report.TopMemoryProcesses.Count > 0)
        {
            sb.AppendLine($"占用内存最高的进程：{string.Join("、", report.TopMemoryProcesses)}");
        }

        sb.AppendLine();
        sb.AppendLine("【本地规则已得出的结论】");
        foreach (var f in report.LocalFindings)
        {
            sb.AppendLine($"- [{f.Severity}] {f.Title}：{f.Detail}");
        }

        sb.AppendLine();
        sb.AppendLine("【候选修复动作】");
        if (available.Count == 0)
        {
            sb.AppendLine("（当前没有可用的修复动作）");
        }
        else
        {
            foreach (var a in available)
            {
                sb.AppendLine($"- {a.Id}：{a.Title}。{a.Description}");
            }
        }

        return sb.ToString();
    }

    // ---------------- 模型输出解析与校验 ----------------

    private static (string Summary, IReadOnlyList<DiagnosticFinding> Findings) ParseAiReply(
        string content,
        IReadOnlyList<RepairAction> available)
    {
        var json = ExtractJsonObject(content);

        var dto = JsonSerializer.Deserialize<AiResponseDto>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true
        });

        if (dto == null) throw new LlmException("模型输出为空");

        var availableIds = new HashSet<string>(available.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        var findings = new List<DiagnosticFinding>();

        foreach (var f in dto.Findings ?? new List<AiFindingDto>())
        {
            if (findings.Count >= MaxAiFindings) break;
            if (string.IsNullOrWhiteSpace(f.Title)) continue;

            // 动作 Id 一律以本机候选表为准：模型写了表外的 id 直接丢弃
            var actionIds = (f.ActionIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id) && availableIds.Contains(id.Trim()))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToList();

            findings.Add(new DiagnosticFinding(
                $"ai-{findings.Count + 1}",
                Truncate(f.Title.Trim(), MaxTitleLength),
                NormalizeSeverity(f.Severity),
                Truncate(f.Detail?.Trim() ?? string.Empty, MaxDetailLength),
                actionIds));
        }

        var summary = Truncate(dto.Summary?.Trim() ?? string.Empty, 120);
        if (summary.Length == 0 && findings.Count == 0)
            throw new LlmException("模型没有给出结论");

        return (summary, findings);
    }

    private static string ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new LlmException("模型输出里找不到 JSON 对象");
        return text.Substring(start, end - start + 1);
    }

    private static string NormalizeSeverity(string? severity) => severity?.Trim().ToLowerInvariant() switch
    {
        "critical" => "critical",
        "warning" => "warning",
        _ => "info"
    };

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text.Substring(0, max) + "…";

    private sealed class AiResponseDto
    {
        public string? Summary { get; set; }
        public List<AiFindingDto>? Findings { get; set; }
    }

    private sealed class AiFindingDto
    {
        public string? Title { get; set; }
        public string? Severity { get; set; }
        public string? Detail { get; set; }
        public List<string>? ActionIds { get; set; }
    }
}
