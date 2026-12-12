using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 云端客户端的传输安全与生命周期：
/// 明文连接非本机服务端必须被拒绝且不重试；显式放行时必须留下告警；
/// 启停并发不能互相踩；停止不能因为对端不应答而挂住调用方。
/// 这些都是"保存配置 / 退出程序"路径上真实踩过的坑。
/// </summary>
public sealed class CloudClientTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private (CloudClient Client, TestLogSink Log, ConfigManager Config) CreateClient(Action<CloudSettings>? customize = null)
    {
        var config = new ConfigManager(_workspace.File($"config-{Guid.NewGuid():N}.json"));
        config.Load();

        var cloud = config.Current.Cloud;
        cloud.Enabled = true;
        cloud.Mode = "websocket";
        cloud.HeartbeatSeconds = 5;
        cloud.ReconnectBaseDelayMs = 200;
        cloud.ReconnectMaxDelayMs = 1000;
        customize?.Invoke(cloud);

        var log = new TestLogSink();
        return (new CloudClient(config, log, "test-device"), log, config);
    }

    /// <summary>取一个当前没人监听的本机端口。</summary>
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }

        return condition();
    }

    // ---------------- 传输安全 ----------------

    [Fact]
    public async Task PlaintextRemoteUrl_EndsInFaultedState_AndDoesNotRetry()
    {
        var (client, log, _) = CreateClient(c => c.ServerUrl = "http://example.com");

        await using (client)
        {
            await client.StartAsync();

            Assert.True(await WaitUntilAsync(() => client.State == CloudConnectionState.Faulted),
                $"状态没有变成 Faulted，日志：\n{log.Dump()}");
            Assert.True(log.Contains("拒绝使用明文 ws 连接非本机服务端 example.com"));

            // 传输策略拒绝属于配置问题：等过退避窗口也不应该再试
            await Task.Delay(1500);
            Assert.Equal(CloudConnectionState.Faulted, client.State);
            Assert.Equal(1, log.Count("拒绝使用明文"));

            await client.StopAsync();
        }
    }

    [Fact]
    public async Task PlaintextRemoteUrl_InPollingMode_IsAlsoRejected()
    {
        var (client, log, _) = CreateClient(c =>
        {
            c.Mode = "polling";
            c.ServerUrl = "http://example.com";
        });

        await using (client)
        {
            await client.StartAsync();

            Assert.True(await WaitUntilAsync(() => client.State == CloudConnectionState.Faulted),
                $"状态没有变成 Faulted，日志：\n{log.Dump()}");
            Assert.True(log.Contains("拒绝使用明文 http 连接非本机服务端 example.com"));

            await client.StopAsync();
        }
    }

    [Fact]
    public async Task PlaintextRemoteUrl_AllowedWhenExplicitlyEnabled_LogsWarning()
    {
        // 192.0.2.1 是文档保留地址（TEST-NET-1），不会真的连上任何服务
        var (client, log, _) = CreateClient(c =>
        {
            c.ServerUrl = "http://192.0.2.1";
            c.AllowInsecureTransport = true;
        });

        await using (client)
        {
            await client.StartAsync();

            Assert.True(await WaitUntilAsync(() => log.Contains("正在使用明文 ws 连接 192.0.2.1")),
                $"没有记录明文告警，日志：\n{log.Dump()}");
            Assert.DoesNotContain("拒绝使用明文", log.Dump());
            Assert.NotEqual(CloudConnectionState.Faulted, client.State);

            await client.StopAsync();
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://localhost")]
    [InlineData("http://[::1]")]
    public async Task PlaintextLoopback_IsAllowedAndKeepsRetrying(string host)
    {
        var port = FreePort();
        var (client, log, _) = CreateClient(c => c.ServerUrl = $"{host}:{port}");

        await using (client)
        {
            await client.StartAsync();

            // 没有服务端在监听：应该进入"连接异常 → 退避重试"，而不是被传输策略拦下
            Assert.True(await WaitUntilAsync(() => log.Contains("连接异常")),
                $"没有记录连接异常，日志：\n{log.Dump()}");
            Assert.DoesNotContain("拒绝使用明文", log.Dump());
            Assert.NotEqual(CloudConnectionState.Faulted, client.State);
            Assert.NotEqual(CloudConnectionState.Connected, client.State);

            await client.StopAsync();
            Assert.Equal(CloudConnectionState.Disconnected, client.State);
        }
    }

    [Fact]
    public async Task StateChanged_ReportsConnectingThenFaulted()
    {
        var (client, _, _) = CreateClient(c => c.ServerUrl = "http://example.com");
        var states = new List<CloudConnectionState>();

        await using (client)
        {
            client.StateChanged += (_, s) =>
            {
                lock (states) states.Add(s);
            };

            await client.StartAsync();
            Assert.True(await WaitUntilAsync(() => client.State == CloudConnectionState.Faulted));

            lock (states)
            {
                Assert.Contains(CloudConnectionState.Connecting, states);
                Assert.Contains(CloudConnectionState.Faulted, states);
            }

            await client.StopAsync();
        }
    }

    // ---------------- 生命周期 ----------------

    [Fact]
    public async Task StopAsync_WithoutStart_IsNoOp()
    {
        var (client, log, _) = CreateClient();

        await using (client)
        {
            await client.StopAsync();

            Assert.Equal(CloudConnectionState.Disconnected, client.State);
            Assert.False(client.IsRunning);
            Assert.DoesNotContain("云端连接已停止", log.Dump());
        }
    }

    [Fact]
    public async Task StartAsync_WhenAlreadyRunning_IsNoOp()
    {
        var (client, _, _) = CreateClient(c => c.ServerUrl = $"http://127.0.0.1:{FreePort()}");

        await using (client)
        {
            await client.StartAsync();
            await client.StartAsync();

            Assert.True(client.IsRunning);

            await client.StopAsync();
            Assert.False(client.IsRunning);
        }
    }

    [Fact]
    public async Task StopAsync_CancelsPendingConnectionPromptly()
    {
        // 连接到不可达地址会一直挂着；停止必须靠取消令牌立刻收尾，不能等握手超时
        var (client, log, _) = CreateClient(c =>
        {
            c.ServerUrl = "http://192.0.2.1";
            c.AllowInsecureTransport = true;
        });

        await using (client)
        {
            await client.StartAsync();
            await Task.Delay(500);

            var sw = Stopwatch.StartNew();
            await client.StopAsync();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 6000, $"停止耗时 {sw.ElapsedMilliseconds}ms，日志：\n{log.Dump()}");
            Assert.Equal(CloudConnectionState.Disconnected, client.State);
            Assert.False(client.IsRunning);
        }
    }

    [Fact]
    public async Task StartAndStop_FromManyThreads_DoNotDeadlockOrThrow()
    {
        var (client, _, _) = CreateClient(c => c.ServerUrl = $"http://127.0.0.1:{FreePort()}");

        await using (client)
        {
            var tasks = new List<Task>();
            for (var i = 0; i < 6; i++)
            {
                tasks.Add(client.StartAsync());
                tasks.Add(client.StopAsync());
            }

            await Task.WhenAll(tasks);
            await client.StopAsync();

            Assert.Equal(CloudConnectionState.Disconnected, client.State);
            Assert.False(client.IsRunning);
        }
    }
}
