using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 日志落盘：多线程同时写同一个文件时不能丢行。
/// 修复前用的是无锁的 File.AppendAllText，并发打开文件会抛 IOException，
/// 整行被 catch 吞掉（日志里会随机缺行）。
/// </summary>
public sealed class LogServiceTests
{
    [Fact]
    public void ConcurrentWrites_KeepEveryLine()
    {
        using var workspace = new TempWorkspace();
        var log = new LogService(workspace.Directory_("logs"));

        const int threads = 8;
        const int perThread = 50;

        Parallel.For(0, threads, t =>
        {
            for (var i = 0; i < perThread; i++) log.Info("Test", $"t{t}-line{i}");
        });

        var file = Directory.EnumerateFiles(log.LogDirectory, "app-*.log").Single();
        var lines = File.ReadAllLines(file);

        Assert.Equal(threads * perThread, lines.Length);
        Assert.Equal(threads * perThread, lines.Count(l => l.Contains("-line")));
    }

    [Fact]
    public void Secrets_AreRedactedBeforeReachingDisk()
    {
        using var workspace = new TempWorkspace();
        var log = new LogService(workspace.Directory_("logs"));

        log.Warn("Cloud", "连接失败，Authorization: Bearer abcdef123456");

        var file = Directory.EnumerateFiles(log.LogDirectory, "app-*.log").Single();
        var text = File.ReadAllText(file);

        Assert.DoesNotContain("abcdef123456", text);
        Assert.Contains("***", text);
    }
}
