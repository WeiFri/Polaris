using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

public sealed record CleanItemScanResult(
    string ItemId,
    string Name,
    bool Exists,
    long FileCount,
    long TotalBytes,
    bool RequiresAdmin,
    string? Error)
{
    public double TotalMb => TotalBytes / 1048576.0;
}

public sealed record CleanScanResult(IReadOnlyList<CleanItemScanResult> Items, long TotalBytes, long TotalFiles, DateTime Time)
{
    public double TotalMb => TotalBytes / 1048576.0;
}

public sealed record CleanItemCleanResult(
    string ItemId,
    string Name,
    int DeletedFiles,
    long FreedBytes,
    int FailedFiles,
    string? Error)
{
    public double FreedMb => FreedBytes / 1048576.0;
}

public sealed record CleanResult(
    IReadOnlyList<CleanItemCleanResult> Items,
    int DeletedFiles,
    long FreedBytes,
    int FailedFiles,
    DateTime Time)
{
    public double FreedMb => FreedBytes / 1048576.0;
}

/// <summary>
/// 垃圾清理服务：扫描/清理临时文件、浏览器缓存、回收站、Windows 更新缓存等。
/// 内置项 + 用户自定义项统一走同一套模型，便于扩展。
/// </summary>
public sealed class CleanerService
{
    private const string ModuleId = "cleaner";

    private readonly ILogSink? _log;

    public CleanerService(ILogSink? log = null) => _log = log;

    /// <summary>内置清理项（路径支持环境变量）。</summary>
    public static IReadOnlyList<CleanItemDefinition> BuiltinItems { get; } = new List<CleanItemDefinition>
    {
        new()
        {
            Id = "user-temp", Name = "用户临时文件",
            Description = "%TEMP% 目录下的临时文件",
            Path = "%TEMP%", Pattern = "*", Recursive = true, MinAgeMinutes = 60
        },
        new()
        {
            Id = "windows-temp", Name = "Windows 临时文件",
            Description = "%SystemRoot%\\Temp，需要管理员权限",
            Path = "%SystemRoot%\\Temp", Pattern = "*", Recursive = true, MinAgeMinutes = 60, RequiresAdmin = true
        },
        new()
        {
            Id = "browser-chrome", Name = "Chrome 缓存",
            Description = "Chrome 浏览缓存目录",
            Path = "%LOCALAPPDATA%\\Google\\Chrome\\User Data\\Default\\Cache", MinAgeMinutes = 1
        },
        new()
        {
            Id = "browser-chrome-code", Name = "Chrome 代码缓存",
            Description = "Chrome Code Cache",
            Path = "%LOCALAPPDATA%\\Google\\Chrome\\User Data\\Default\\Code Cache", MinAgeMinutes = 1
        },
        new()
        {
            Id = "browser-edge", Name = "Edge 缓存",
            Description = "Edge 浏览缓存目录",
            Path = "%LOCALAPPDATA%\\Microsoft\\Edge\\User Data\\Default\\Cache", MinAgeMinutes = 1
        },
        new()
        {
            Id = "browser-edge-code", Name = "Edge 代码缓存",
            Description = "Edge Code Cache",
            Path = "%LOCALAPPDATA%\\Microsoft\\Edge\\User Data\\Default\\Code Cache", MinAgeMinutes = 1
        },
        new()
        {
            Id = "browser-firefox", Name = "Firefox 缓存",
            Description = "各配置目录下的 cache2",
            Path = "%LOCALAPPDATA%\\Mozilla\\Firefox\\Profiles", SubDirectory = "cache2", MinAgeMinutes = 1
        },
        new()
        {
            Id = "inet-cache", Name = "IE/系统网络缓存",
            Description = "INetCache 目录",
            Path = "%LOCALAPPDATA%\\Microsoft\\Windows\\INetCache", MinAgeMinutes = 60
        },
        new()
        {
            Id = "crash-dumps", Name = "崩溃转储文件",
            Description = "程序崩溃产生的 .dmp 文件",
            Path = "%LOCALAPPDATA%\\CrashDumps", Pattern = "*.dmp", MinAgeMinutes = 60
        },
        new()
        {
            Id = "thumbnails", Name = "缩略图缓存",
            Description = "资源管理器缩略图数据库",
            Path = "%LOCALAPPDATA%\\Microsoft\\Windows\\Explorer", Pattern = "thumbcache_*.db",
            Recursive = false, MinAgeMinutes = 0
        },
        new()
        {
            Id = "recycle-bin", Name = "回收站",
            Description = "通过 SHEmptyRecycleBin 清空",
            Path = string.Empty, UseRecycleBinApi = true, MinAgeMinutes = 0
        },
        new()
        {
            Id = "windows-update", Name = "Windows 更新缓存",
            Description = "SoftwareDistribution\\Download，需要管理员权限",
            Path = "%SystemRoot%\\SoftwareDistribution\\Download", MinAgeMinutes = 60, RequiresAdmin = true
        },
        new()
        {
            Id = "delivery-optimization", Name = "传递优化缓存",
            Description = "P2P 更新分发缓存，需要管理员权限",
            Path = "%ProgramData%\\Microsoft\\Network\\Downloader", MinAgeMinutes = 60, RequiresAdmin = true
        },
        new()
        {
            Id = "wer-reports", Name = "Windows 错误报告",
            Description = "WER 报告归档，需要管理员权限",
            Path = "%ProgramData%\\Microsoft\\Windows\\WER", MinAgeMinutes = 60, RequiresAdmin = true
        },
        new()
        {
            Id = "npm-cache", Name = "npm 缓存",
            Description = "%LOCALAPPDATA%\\npm-cache",
            Path = "%LOCALAPPDATA%\\npm-cache", MinAgeMinutes = 60
        },
        new()
        {
            Id = "pip-cache", Name = "pip 缓存",
            Description = "%LOCALAPPDATA%\\pip\\Cache",
            Path = "%LOCALAPPDATA%\\pip\\Cache", MinAgeMinutes = 60
        },
        new()
        {
            Id = "prefetch", Name = "预读文件（不建议）",
            Description = "Prefetch 目录，清理后短期启动会变慢，默认不勾选",
            Path = "%SystemRoot%\\Prefetch", MinAgeMinutes = 60, RequiresAdmin = true
        }
    };

    /// <summary>所有清理项（内置 + 自定义）。</summary>
    public IReadOnlyList<CleanItemDefinition> GetAllItems(AppConfig config)
    {
        var list = new List<CleanItemDefinition>(BuiltinItems);
        if (config.Cleaner.EnableCustomItems)
        {
            foreach (var custom in config.CustomCleanItems)
            {
                // 路径安全校验：不合规的自定义项直接忽略并记录，绝不参与扫描/删除
                if (!custom.UseRecycleBinApi && !IsPathAllowed(custom.Path, out var reason))
                {
                    _log?.Warn(ModuleId, $"已忽略不安全的自定义清理项「{custom.Name}」：{reason}");
                    continue;
                }

                custom.Description = string.IsNullOrWhiteSpace(custom.Description) ? "自定义清理项" : custom.Description;
                list.Add(custom);
            }
        }
        return list;
    }

    /// <summary>
    /// 清理目标路径安全校验（自定义清理项必过）。
    /// 规则：绝对路径、不含 ..、不是磁盘根目录、不是系统/程序/用户资料目录、至少两级目录。
    /// 这样即使配置被篡改（例如远程补丁写入恶意清理项），也不会删到系统文件或用户文档。
    /// </summary>
    public static bool IsPathAllowed(string? rawPath, out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            reason = "路径为空";
            return false;
        }

        var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim());

        if (expanded.Contains("..", StringComparison.Ordinal))
        {
            reason = "路径不能包含 ..";
            return false;
        }

        if (!Path.IsPathRooted(expanded))
        {
            reason = "必须是绝对路径（例如 D:\\Games\\Cache）";
            return false;
        }

        string full;
        try { full = Path.GetFullPath(expanded); }
        catch { reason = "路径无法解析"; return false; }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var trimmed = TrimSeparator(full);

        if (string.Equals(trimmed, TrimSeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            reason = "不能直接清理磁盘根目录";
            return false;
        }

        // 只禁止"恰好等于"这些目录本身，允许其下的缓存子目录（例如 AppData）
        foreach (var exact in GetProtectedExactRoots())
        {
            if (string.Equals(trimmed, exact, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"不能清理关键目录本身：{exact}";
                return false;
            }
        }

        // 这些目录及其下所有内容都禁止
        foreach (var subtree in GetProtectedSubtrees())
        {
            if (IsSameOrUnder(trimmed, subtree))
            {
                reason = $"不能清理系统或程序目录：{subtree}";
                return false;
            }
        }

        foreach (var folder in GetSensitiveUserFolders())
        {
            if (IsSameOrUnder(trimmed, folder))
            {
                reason = $"不能清理用户资料目录：{folder}";
                return false;
            }
        }

        // 至少两级目录，避免 "D:\Cache" 这种过宽的范围
        var relative = trimmed.Length > root.Length ? trimmed[root.Length..] : string.Empty;
        if (!relative.Contains(Path.DirectorySeparatorChar))
        {
            reason = "路径至少需要两级目录（例如 D:\\Games\\Cache）";
            return false;
        }

        return true;
    }

    private static IEnumerable<string> GetProtectedExactRoots()
    {
        foreach (var name in new[] { "%USERPROFILE%", "%ALLUSERSPROFILE%", "%PUBLIC%", "%SystemDrive%\\Users" })
        {
            var expanded = TryExpand(name);
            if (expanded != null) yield return expanded;
        }

        // EXE 所在目录（便携数据）以及单文件运行时的临时解压目录（正在使用的程序文件）都要保护
        yield return TrimSeparator(AppPaths.BaseDirectory);
        yield return TrimSeparator(AppContext.BaseDirectory);
    }

    private static IEnumerable<string> GetProtectedSubtrees()
    {
        foreach (var name in new[] { "%SystemRoot%", "%ProgramFiles%", "%ProgramFiles(x86)%", "%ProgramData%" })
        {
            var expanded = TryExpand(name);
            if (expanded != null) yield return expanded;
        }
    }

    private static IEnumerable<string> GetSensitiveUserFolders()
    {
        var profile = TryExpand("%USERPROFILE%");
        if (profile == null) yield break;

        string[] folders =
        {
            "Documents", "Desktop", "Pictures", "Videos", "Music", "Downloads",
            "OneDrive", "Saved Games", "Contacts", "Favorites", "Links"
        };

        foreach (var folder in folders) yield return TrimSeparator(Path.Combine(profile, folder));
    }

    private static string? TryExpand(string name)
    {
        var expanded = Environment.ExpandEnvironmentVariables(name);

        // 变量不存在时 ExpandEnvironmentVariables 会原样返回，这里视为无效
        return string.IsNullOrWhiteSpace(expanded) || expanded.Contains('%') ? null : TrimSeparator(expanded);
    }

    private static string TrimSeparator(string path) => path.TrimEnd('\\', '/');

    private static bool IsSameOrUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>当前生效（被勾选）的清理项。</summary>
    public IReadOnlyList<CleanItemDefinition> GetActiveItems(AppConfig config)
    {
        var enabledIds = new HashSet<string>(config.Cleaner.EnabledItemIds, StringComparer.OrdinalIgnoreCase);
        var builtinIds = new HashSet<string>(BuiltinItems.Select(i => i.Id), StringComparer.OrdinalIgnoreCase);

        return GetAllItems(config)
            .Where(i => builtinIds.Contains(i.Id) ? enabledIds.Contains(i.Id) : i.Enabled)
            .ToList();
    }

    public Task<CleanScanResult> ScanAsync(AppConfig config, IProgress<ProgressReport>? progress, CancellationToken ct)
        => Task.Run(() => Scan(config, progress, ct), ct);

    public Task<CleanResult> CleanAsync(AppConfig config, IEnumerable<string> itemIds, IProgress<ProgressReport>? progress, CancellationToken ct)
        => Task.Run(() => Clean(config, itemIds, progress, ct), ct);

    // ---------------- 扫描 ----------------

    private CleanScanResult Scan(AppConfig config, IProgress<ProgressReport>? progress, CancellationToken ct)
    {
        var items = GetActiveItems(config);
        var results = new List<CleanItemScanResult>(items.Count);
        long totalBytes = 0;
        long totalFiles = 0;

        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];

            progress?.Report(new ProgressReport(ModuleId, "scan",
                (i + 1) * 100.0 / items.Count, $"正在扫描：{item.Name}"));

            try
            {
                CleanItemScanResult r;
                if (item.UseRecycleBinApi)
                {
                    var ok = NativeRecycleBin.Query(out var count, out var bytes);
                    r = new CleanItemScanResult(item.Id, item.Name, ok, ok ? count : 0, ok ? bytes : 0,
                        item.RequiresAdmin, ok ? null : "无法查询回收站");
                }
                else
                {
                    var (count, bytes) = MeasureItem(item, config.Cleaner.MaxFilesPerItem, ct);
                    r = new CleanItemScanResult(item.Id, item.Name, true, count, bytes, item.RequiresAdmin, null);
                }

                results.Add(r);
                totalBytes += r.TotalBytes;
                totalFiles += r.FileCount;
            }
            catch (Exception ex)
            {
                results.Add(new CleanItemScanResult(item.Id, item.Name, false, 0, 0, item.RequiresAdmin, ex.Message));
            }
        }

        progress?.Report(new ProgressReport(ModuleId, "scan", 100, "扫描完成") { IsCompleted = true });
        return new CleanScanResult(results, totalBytes, totalFiles, DateTime.Now);
    }

    private static (long Count, long Bytes) MeasureItem(CleanItemDefinition item, int maxFiles, CancellationToken ct)
    {
        long count = 0;
        long bytes = 0;

        foreach (var root in ResolveRoots(item))
        {
            foreach (var file in EnumerateFilesSafe(root, item.Pattern, item.Recursive))
            {
                ct.ThrowIfCancellationRequested();

                // 文件数预算：异常巨大的目录不再逐个统计，保证扫描可取消、耗时有上限
                if (count >= maxFiles) return (count, bytes);

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    bytes += info.Length;
                    count++;
                }
                catch
                {
                    // 忽略无法访问的文件
                }
            }
        }

        return (count, bytes);
    }

    // ---------------- 清理 ----------------

    private CleanResult Clean(AppConfig config, IEnumerable<string> itemIds, IProgress<ProgressReport>? progress, CancellationToken ct)
    {
        var wanted = new HashSet<string>(itemIds, StringComparer.OrdinalIgnoreCase);
        var items = GetActiveItems(config).Where(i => wanted.Contains(i.Id)).ToList();

        if (items.Count == 0)
        {
            progress?.Report(new ProgressReport(ModuleId, "clean", 100, "没有需要清理的项目") { IsCompleted = true });
            return new CleanResult(Array.Empty<CleanItemCleanResult>(), 0, 0, 0, DateTime.Now);
        }

        var results = new List<CleanItemCleanResult>(items.Count);
        var totalDeleted = 0;
        var totalFailed = 0;
        long totalFreed = 0;

        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];

            progress?.Report(new ProgressReport(ModuleId, "clean",
                i * 100.0 / items.Count, $"正在清理：{item.Name}"));

            try
            {
                CleanItemCleanResult r;

                if (item.UseRecycleBinApi)
                {
                    var before = NativeRecycleBin.Query(out _, out var bytesBefore) ? bytesBefore : 0;
                    var ok = NativeRecycleBin.Empty(out var error);
                    r = new CleanItemCleanResult(item.Id, item.Name, 0, ok ? bytesBefore : 0, ok ? 0 : 1, ok ? null : error);
                }
                else
                {
                    var (deleted, freed, failed) = DeleteItem(item, config.Cleaner, progress, i * 100.0 / items.Count, ct);
                    r = new CleanItemCleanResult(item.Id, item.Name, deleted, freed, failed, null);
                }

                results.Add(r);
                totalDeleted += r.DeletedFiles;
                totalFreed += r.FreedBytes;
                totalFailed += r.FailedFiles;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                results.Add(new CleanItemCleanResult(item.Id, item.Name, 0, 0, 1, ex.Message));
                totalFailed++;
            }
        }

        progress?.Report(new ProgressReport(ModuleId, "clean", 100,
            $"清理完成，释放 {totalFreed / 1048576.0:F1} MB") { IsCompleted = true });

        return new CleanResult(results, totalDeleted, totalFreed, totalFailed, DateTime.Now);
    }

    private static (int Deleted, long Freed, int Failed) DeleteItem(
        CleanItemDefinition item,
        CleanerSettings settings,
        IProgress<ProgressReport>? progress,
        double basePercent,
        CancellationToken ct)
    {
        var minAge = item.MinAgeMinutes > 0 ? item.MinAgeMinutes : settings.SkipRecentMinutes;
        var threshold = DateTime.Now.AddMinutes(-Math.Max(0, minAge));

        var deleted = 0;
        var failed = 0;
        long freed = 0;

        foreach (var root in ResolveRoots(item))
        {
            foreach (var file in EnumerateFilesSafe(root, item.Pattern, item.Recursive))
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    if (minAge > 0 && info.LastWriteTime > threshold) continue;

                    var length = info.Length;
                    info.Delete();
                    freed += length;
                    deleted++;

                    // 每 500 个文件上报一次进度，避免长任务界面"假死"
                    if (deleted % 500 == 0)
                    {
                        progress?.Report(new ProgressReport(ModuleId, "clean", basePercent,
                            $"正在清理：{item.Name}（已删除 {deleted} 个文件）"));
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    failed++; // 需要管理员权限
                }
                catch (IOException)
                {
                    failed++; // 文件被占用
                }
                catch
                {
                    failed++;
                }
            }

            if (settings.DeleteEmptyDirectories) TryDeleteEmptyDirectories(root);
        }

        return (deleted, freed, failed);
    }

    // ---------------- 目录遍历辅助 ----------------

    /// <summary>解析清理项的实际根目录（支持 SubDirectory 匹配）。</summary>
    private static IEnumerable<string> ResolveRoots(CleanItemDefinition item)
    {
        var basePath = Environment.ExpandEnvironmentVariables(item.Path ?? string.Empty);
        if (string.IsNullOrWhiteSpace(basePath)) yield break;

        if (string.IsNullOrWhiteSpace(item.SubDirectory))
        {
            if (Directory.Exists(basePath)) yield return basePath;
            yield break;
        }

        // 在 basePath 下（最多 3 层）查找名字等于 SubDirectory 的子目录
        if (!Directory.Exists(basePath)) yield break;

        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((basePath, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();

            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subdirs)
            {
                if (string.Equals(Path.GetFileName(sub), item.SubDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    yield return sub;
                    continue;
                }

                if (depth < 3) queue.Enqueue((sub, depth + 1));
            }
        }
    }

    /// <summary>
    /// 安全遍历文件：单个目录无权限时跳过；**不跟随 junction / 符号链接**，
    /// 否则删除范围可能越界到别的磁盘或系统目录。
    /// </summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern, bool recursive)
    {
        if (!Directory.Exists(root)) yield break;

        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(dir, string.IsNullOrWhiteSpace(pattern) ? "*" : pattern);
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                if (IsReparsePoint(f)) continue;
                yield return f;
            }

            if (!recursive) continue;

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    if (IsReparsePoint(sub)) continue;
                    stack.Push(sub);
                }
            }
            catch
            {
                // 忽略无权限的子目录
            }
        }
    }

    /// <summary>是否为重解析点（junction / 符号链接）；读不到属性时保守视为"是"。</summary>
    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch { return true; }
    }

    private static void TryDeleteEmptyDirectories(string root)
    {
        try
        {
            var stack = new Stack<string>();
            var dirs = new List<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var dir = stack.Pop();

                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch { continue; }

                foreach (var sub in subs)
                {
                    if (IsReparsePoint(sub)) continue;

                    dirs.Add(sub);
                    stack.Push(sub);
                }
            }

            // 自底向上删除空目录
            foreach (var dir in dirs.OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir, false);
                }
                catch
                {
                    // 忽略
                }
            }
        }
        catch
        {
            // 忽略
        }
    }
}
