using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using SmartPCManager.Core;

namespace SmartPCManager.Services;

public enum LogLevel
{
    Info,
    Warn,
    Error
}

public sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    /// <summary>界面展示用的时间文本。</summary>
    public string TimeText => Time.ToString("HH:mm:ss");

    /// <summary>界面展示用的级别文本。</summary>
    public string LevelText => Level switch
    {
        LogLevel.Warn => "警告",
        LogLevel.Error => "错误",
        _ => "信息"
    };
}

/// <summary>日志接收接口（模块只依赖它）。</summary>
public interface ILogSink
{
    void Info(string source, string message);
    void Warn(string source, string message);
    void Error(string source, string message, Exception? ex = null);
}

/// <summary>
/// 日志服务：内存环形缓冲（供 UI 展示）+ 可选文件落盘（logs/app-yyyyMMdd.log）。
/// 线程安全；写文件失败不影响主流程。
/// </summary>
public sealed class LogService : ILogSink
{
    /// <summary>
    /// 敏感信息脱敏：日志里不出现 API Key / Token / 密码等凭据。
    /// 两种写法都要盖住：
    /// 1) "api_key=xxx"、"Authorization: Bearer xxx"（冒号后面可能先跟一个方案名）；
    /// 2) 单独出现的 "Bearer xxxxxxxx"（前面没有键名）。
    /// 原来的写法只盖住 "Authorization: " 后面的第一个词，"Bearer" 被当成值，
    /// 真正的令牌反而原样写进了日志。
    /// </summary>
    private static readonly Regex SecretPattern = new(
        @"(?i)((?:api[_-]?key|x-api-key|authorization|bearer|token|secret|password)\s*[:=]\s*[""']?(?:(?:bearer|basic|token)\s+)?)([^\s""',;]{4,})"
        + @"|(?i)((?:bearer|basic)\s+)([A-Za-z0-9._\-+/=]{8,})",
        RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly LinkedList<LogEntry> _entries = new();
    private readonly string _logDirectory;
    private const int MaxEntries = 500;

    /// <summary>写文件用的全局锁：可能有多个日志实例指向同一个目录。</summary>
    private static readonly object FileLock = new();

    public bool WriteToFile { get; set; } = true;

    /// <summary>日志目录（供设置页展示与打开）。</summary>
    public string LogDirectory => _logDirectory;

    public event EventHandler<LogEntry>? EntryAdded;

    public LogService(string? logDirectory = null)
        => _logDirectory = logDirectory ?? Path.Combine(AppPaths.BaseDirectory, "logs");

    public IReadOnlyList<LogEntry> GetEntries()
    {
        lock (_lock) return new List<LogEntry>(_entries);
    }

    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }

    public void Info(string source, string message) => Add(LogLevel.Info, source, message, null);
    public void Warn(string source, string message) => Add(LogLevel.Warn, source, message, null);
    public void Error(string source, string message, Exception? ex = null) => Add(LogLevel.Error, source, message, ex);

    private void Add(LogLevel level, string source, string message, Exception? ex)
    {
        var entry = new LogEntry(DateTime.Now, level, source,
            Redact(ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}"));

        lock (_lock)
        {
            _entries.AddLast(entry);
            while (_entries.Count > MaxEntries) _entries.RemoveFirst();
        }

        if (WriteToFile) TryWriteFile(entry);
        EntryAdded?.Invoke(this, entry);
    }

    private static string Redact(string message)
    {
        if (string.IsNullOrEmpty(message)) return message;

        try { return SecretPattern.Replace(message, "$1$3***"); }
        catch { return message; }
    }

    private void TryWriteFile(LogEntry entry)
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var file = Path.Combine(_logDirectory, $"app-{entry.Time:yyyyMMdd}.log");
            var line = string.Format(
                CultureInfo.InvariantCulture,
                "{0:yyyy-MM-dd HH:mm:ss.fff} [{1,-5}] [{2}] {3}",
                entry.Time, entry.Level, entry.Source, entry.Message);

            // 多线程同时写同一个文件：AppendAllText 打开文件时只允许别的进程读，
            // 并发打开会抛 IOException，整行就被 catch 吞掉了（表现为日志偶发缺行）。
            // 写文件不放在 _lock 里：磁盘慢的时候不该卡住界面读日志。
            lock (FileLock)
            {
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(line);
            }
        }
        catch
        {
            // 便携目录只读或被占用时静默降级为仅内存日志
        }
    }

    /// <summary>统计日志目录占用（字节），失败返回 0。</summary>
    public long GetTotalSizeBytes()
    {
        try
        {
            if (!Directory.Exists(_logDirectory)) return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(_logDirectory, "app-*.log"))
            {
                try { total += new FileInfo(file).Length; } catch { /* 忽略 */ }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>按保留天数清理历史日志文件。</summary>
    public void PurgeOldFiles(int retentionDays)
    {
        try
        {
            if (!Directory.Exists(_logDirectory)) return;
            var threshold = DateTime.Now.AddDays(-Math.Max(1, retentionDays));

            foreach (var file in Directory.EnumerateFiles(_logDirectory, "app-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < threshold) File.Delete(file);
                }
                catch
                {
                    // 忽略被占用的文件
                }
            }
        }
        catch
        {
            // 忽略
        }
    }
}
