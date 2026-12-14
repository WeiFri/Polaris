using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.Modules;

public sealed record CloudStateChangedEvent(CloudConnectionState State);

public sealed record RemoteLogEntry(DateTime Time, string Module, string Command, bool Success, string Message)
{
    /// <summary>界面展示用的时间文本。</summary>
    public string TimeText => Time.ToString("HH:mm:ss");
}

public sealed record RemoteCommandLogEvent(RemoteLogEntry Entry);

/// <summary>
/// 模块 4：云端远程控制。
/// 负责与云端保持连接、上报设备状态、接收并执行远程指令。
/// 指令执行统一走 ModuleManager 的调度入口，因此天然支持"远程调用任意模块命令"。
/// </summary>
public sealed class CloudModule : ModuleBase
{
    private readonly List<RemoteLogEntry> _remoteLog = new();
    private readonly object _logLock = new();

    /// <summary>远程指令频率限制：防止被攻破的服务端无限刷指令。</summary>
    private readonly object _rateLock = new();
    private readonly Queue<DateTime> _recentCommands = new();
    private const int MaxCommandsPerMinute = 30;

    /// <summary>串行化"配置变更 → 重连"。</summary>
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    private CloudClient? _client;
    private DateTime _lastStatusPush = DateTime.MinValue;
    private string _appliedServerUrl = string.Empty;
    private string _appliedMode = string.Empty;
    private bool _appliedEnabled;

    public override string Id => "cloud";
    public override string Name => "云端远程控制";
    public override string Description => "设备状态上报、远程指令执行、断线重连";
    public override ModuleCategory Category => ModuleCategory.Cloud;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("connect", "连接云端服务"),
        ModuleCommand.Create("disconnect", "断开云端连接"),
        ModuleCommand.Create("status", "获取连接状态与远程指令日志"),
        ModuleCommand.Create("send-status-now", "立即上报一次设备状态"),
        ModuleCommand.Create("set-server", "修改云端服务地址并重连")
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        _client = new CloudClient(Context.ConfigManager, Context.Log,
            DeviceIdentity.GetDeviceId(Context.ConfigManager, Context.Log));
        _client.CommandReceived += OnCommandReceived;
        _client.StateChanged += (_, state) => Context.Events.Publish(new CloudStateChangedEvent(state));
        Context.Monitor.SnapshotAvailable += OnSnapshot;
        return Task.CompletedTask;
    }

    protected override async Task OnStartAsync(CancellationToken ct)
    {
        if (_client == null) return;

        var cloud = Context.Config.Cloud;
        _appliedEnabled = cloud.Enabled;
        _appliedServerUrl = cloud.ServerUrl;
        _appliedMode = cloud.Mode;

        if (cloud.Enabled) await _client.StartAsync().ConfigureAwait(false);
    }

    protected override async Task OnStopAsync(CancellationToken ct)
    {
        if (_client != null) await _client.StopAsync().ConfigureAwait(false);
    }

    protected override ValueTask OnDisposeAsync()
    {
        Context.Monitor.SnapshotAvailable -= OnSnapshot;
        if (_client != null)
        {
            _client.CommandReceived -= OnCommandReceived;
            _ = _client.DisposeAsync();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>配置变更后，只有连接相关参数变化时才重连，避免频繁断开。</summary>
    protected override async Task OnReloadConfigAsync(AppConfig config, CancellationToken ct)
    {
        if (_client == null) return;

        // 连续保存时（例如先改地址、再改回来）两个重连流程会互相踩，这里串行化
        await _reloadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cloud = config.Cloud;

            var changed = cloud.Enabled != _appliedEnabled
                          || !string.Equals(cloud.ServerUrl, _appliedServerUrl, StringComparison.OrdinalIgnoreCase)
                          || !string.Equals(cloud.Mode, _appliedMode, StringComparison.OrdinalIgnoreCase);

            if (!changed) return;

            _appliedEnabled = cloud.Enabled;
            _appliedServerUrl = cloud.ServerUrl;
            _appliedMode = cloud.Mode;

            // 延迟一小段时间，保证正在回传的指令结果先发出
            await Task.Delay(500, ct).ConfigureAwait(false);

            // 等待期间配置可能又被保存了一次：以最新配置为准
            var latest = Context.Config.Cloud;
            _appliedEnabled = latest.Enabled;
            _appliedServerUrl = latest.ServerUrl;
            _appliedMode = latest.Mode;

            await _client.StopAsync().ConfigureAwait(false);
            if (latest.Enabled) await _client.StartAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    protected override async Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        if (_client == null) return CommandResult.Fail("云端客户端未初始化");

        switch (command)
        {
            case "connect":
                await _client.StartAsync().ConfigureAwait(false);
                return CommandResult.Ok("已发起连接");

            case "disconnect":
                await _client.StopAsync().ConfigureAwait(false);
                return CommandResult.Ok("已断开连接");

            case "status":
                return CommandResult.Ok("OK", new
                {
                    state = _client.State.ToString(),
                    deviceId = _client.DeviceId,
                    mode = Context.Config.Cloud.Mode,
                    serverUrl = Context.Config.Cloud.ServerUrl,
                    logs = GetRemoteLog()
                });

            case "send-status-now":
            {
                var snapshot = Context.Monitor.Latest;
                if (snapshot == null) return CommandResult.Fail("监控数据尚未就绪");
                await _client.SendStatusAsync(snapshot, ct).ConfigureAwait(false);
                return CommandResult.Ok("状态已上报");
            }

            case "set-server":
            {
                var url = GetString(args, "url");
                if (string.IsNullOrWhiteSpace(url)) return CommandResult.Fail("缺少 url 参数");

                var edited = Context.ConfigManager.CloneCurrent();
                edited.Cloud.ServerUrl = url.Trim();
                if (GetString(args, "mode") is { } mode) edited.Cloud.Mode = mode;
                edited.Cloud.Enabled = true;
                Context.ConfigManager.Replace(edited, "云端服务地址已更新");

                return CommandResult.Ok($"服务地址已更新为 {url}，正在重连");
            }

            default:
                return CommandResult.Fail($"未知命令：{command}");
        }
    }

    // ---------------- 状态上报 ----------------

    private void OnSnapshot(object? sender, ResourceSnapshot snapshot)
    {
        if (_client is not { IsRunning: true } || _client.State != CloudConnectionState.Connected) return;

        var interval = Math.Max(1, Context.Config.Cloud.StatusPushSeconds);
        var now = DateTime.UtcNow;
        if ((now - _lastStatusPush).TotalSeconds < interval) return;
        _lastStatusPush = now;

        _ = Task.Run(async () =>
        {
            try
            {
                await _client.SendStatusAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Context.Log.Warn(Id, $"状态上报失败：{ex.Message}");
            }
        });
    }

    // ---------------- 远程指令 ----------------

    private async void OnCommandReceived(object? sender, RemoteCommandEnvelope e)
    {
        try
        {
            await HandleRemoteCommandAsync(e).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, "处理远程指令失败", ex);
        }
    }

    private async Task HandleRemoteCommandAsync(RemoteCommandEnvelope e)
    {
        CommandResult result;

        // 1) 频率限制
        if (!CheckRateLimit())
        {
            result = CommandResult.Fail($"远程指令过于频繁（每分钟上限 {MaxCommandsPerMinute} 条），已拒绝");
        }
        // 2) 授权校验：默认拒绝，只有白名单内的 (模块, 命令) 才允许，参数再单独校验
        else if (!RemotePolicy.TryAuthorize(e.Module, e.Command, e.Args, Context.Config, out var denyReason))
        {
            Context.Log.Warn(Id, $"拒绝远程指令 {e.Module}/{e.Command}：{denyReason}");
            result = CommandResult.Fail(denyReason);
        }
        else
        {
            result = await Context.Dispatch(e.Module, e.Command, e.Args, Context.AppShutdownToken)
                .ConfigureAwait(false);
        }

        var entry = new RemoteLogEntry(DateTime.Now, e.Module, e.Command, result.Success, result.Message);
        lock (_logLock)
        {
            _remoteLog.Insert(0, entry);
            if (_remoteLog.Count > 200) _remoteLog.RemoveAt(_remoteLog.Count - 1);
        }

        Context.Log.Info(Id, $"远程指令 {e.Module}/{e.Command} → {(result.Success ? "成功" : "失败")}：{result.Message}");
        Context.Events.Publish(new RemoteCommandLogEvent(entry));

        if (_client != null)
        {
            try
            {
                await _client.SendResultAsync(e.Id, result.Success, result.Message, result.Data, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Context.Log.Warn(Id, $"回传指令结果失败：{ex.Message}");
            }
        }
    }

    /// <summary>滑动窗口限流：每分钟最多允许 MaxCommandsPerMinute 条远程指令。</summary>
    private bool CheckRateLimit()
    {
        lock (_rateLock)
        {
            var now = DateTime.UtcNow;

            while (_recentCommands.Count > 0 && (now - _recentCommands.Peek()).TotalSeconds > 60)
            {
                _recentCommands.Dequeue();
            }

            if (_recentCommands.Count >= MaxCommandsPerMinute) return false;

            _recentCommands.Enqueue(now);
            return true;
        }
    }

    public IReadOnlyList<RemoteLogEntry> GetRemoteLog()
    {
        lock (_logLock) return _remoteLog.ToList();
    }
}
