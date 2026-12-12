using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Native;

namespace SmartPCManager.Services;

public enum CloudConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Faulted
}

/// <summary>传输层安全策略拒绝（明文连接非本机服务端）。</summary>
public sealed class TransportSecurityException : Exception
{
    public TransportSecurityException(string message) : base(message) { }
}

/// <summary>云端下发的远程指令（已解析）。</summary>
public sealed record RemoteCommandEnvelope(
    string Id,
    string Module,
    string Command,
    JsonElement? Args,
    DateTime ReceivedAt);

/// <summary>上报给云端的设备状态载荷。</summary>
public sealed record DeviceStatusPayload(
    string DeviceId,
    string DeviceName,
    long Timestamp,
    double CpuPercent,
    double MemoryPercent,
    double MemoryUsedMb,
    double MemoryTotalMb,
    double DiskUsedPercent,
    double? DiskBusyPercent,
    int ProcessCount,
    bool IsAdmin,
    string Version);

/// <summary>
/// 云端通信客户端：支持 WebSocket 长连接与 HTTP 轮询两种模式。
/// 协议为 JSON 信封格式（见 docs/云端通信协议.md），断线后指数退避自动重连。
/// </summary>
public sealed class CloudClient : IAsyncDisposable
{
    /// <summary>单条云端消息大小上限，防止恶意/异常服务端把客户端内存打爆。</summary>
    private const int MaxMessageBytes = 1024 * 1024;

    /// <summary>module / command / id 的长度上限。</summary>
    private const int MaxTokenLength = 128;

    private readonly ConfigManager _config;
    private readonly ILogSink _log;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(35) };
    private bool _insecureWarned;
    private bool _apiKeyWarned;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>串行化 Start/Stop：配置保存、界面按钮、退出流程可能同时调用，不能互相踩。</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private readonly string _deviceId;

    private CancellationTokenSource? _cts;
    private Task? _worker;
    private ClientWebSocket? _ws;
    private int _reconnectAttempt;

    public string DeviceId => _deviceId;

    public CloudConnectionState State { get; private set; } = CloudConnectionState.Disconnected;

    public bool IsRunning => _worker != null && _cts is { IsCancellationRequested: false };

    public event EventHandler<CloudConnectionState>? StateChanged;
    public event EventHandler<RemoteCommandEnvelope>? CommandReceived;

    public CloudClient(ConfigManager config, ILogSink log, string deviceId)
    {
        _config = config;
        _log = log;
        _deviceId = deviceId;
    }

    // ---------------- 生命周期 ----------------

    public async Task StartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRunning) return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var mode = _config.Current.Cloud.Mode;

            _log.Info("Cloud", $"启动云端连接（模式：{mode}，设备：{_deviceId}）");
            _worker = Task.Run(
                () => mode == "polling" ? RunPollingLoopAsync(token) : RunWebSocketLoopAsync(token),
                token);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cts == null) return;

            try { _cts.Cancel(); } catch { /* 忽略 */ }

            if (_ws is { State: WebSocketState.Open })
            {
                // 关闭握手最多等 2 秒：服务端不应答（或接收循环已经中止了连接）时，
                // 不能让"保存配置""退出程序"这些调用方一直挂在这里。
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client shutdown", closeCts.Token)
                        .ConfigureAwait(false);
                }
                catch { /* 超时或连接已中止都无所谓，下面统一 Abort */ }
            }

            if (_worker != null)
            {
                try { await _worker.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { /* 忽略 */ }
            }

            // 兜底：无论关闭握手结果如何都把底层连接彻底断掉，避免半开连接一直占着套接字
            try { _ws?.Abort(); } catch { /* 忽略 */ }

            _cts.Dispose();
            _cts = null;
            _worker = null;
            _ws?.Dispose();
            _ws = null;
            SetState(CloudConnectionState.Disconnected);
            _log.Info("Cloud", "云端连接已停止");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    // ---------------- WebSocket 模式 ----------------

    private async Task RunWebSocketLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetState(_reconnectAttempt == 0 ? CloudConnectionState.Connecting : CloudConnectionState.Reconnecting);
                await ConnectAndReceiveAsync(ct).ConfigureAwait(false);
                _reconnectAttempt = 0;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (TransportSecurityException ex)
            {
                // 传输策略拒绝属于"配置问题"，重试没有意义，直接停在 Faulted
                _log.Error("Cloud", ex.Message);
                SetState(CloudConnectionState.Faulted);
                return;
            }
            catch (Exception ex)
            {
                _log.Warn("Cloud", $"WebSocket 连接异常：{ex.Message}");
                SetState(CloudConnectionState.Reconnecting);
            }

            await DelayWithBackoffAsync(ct).ConfigureAwait(false);
        }

        SetState(CloudConnectionState.Disconnected);
    }

    private async Task ConnectAndReceiveAsync(CancellationToken ct)
    {
        var cloud = _config.Current.Cloud;
        var uri = BuildWebSocketUri(cloud.ServerUrl);

        _ws?.Dispose();
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(Math.Max(5, cloud.HeartbeatSeconds));
        var wsApiKey = ResolveApiKey();
        if (!string.IsNullOrEmpty(wsApiKey)) _ws.Options.SetRequestHeader("X-Api-Key", wsApiKey);

        await _ws.ConnectAsync(uri, ct).ConfigureAwait(false);
        SetState(CloudConnectionState.Connected);
        _log.Info("Cloud", $"已连接云端：{uri}");

        // 握手：上报设备信息
        await SendEnvelopeAsync(new Envelope("hello", NewId(), Now(), _deviceId, new
        {
            deviceName = DeviceIdentity.GetDeviceName(_config),
            version = AppVersion,
            isAdmin = NativePower.IsAdministrator(),
            os = Environment.OSVersion.VersionString
        }), ct).ConfigureAwait(false);

        // 心跳协程：用独立的取消源，接收循环退出时能立刻停掉它
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _config.Current.Cloud.HeartbeatSeconds)), heartbeatCts.Token)
                            .ConfigureAwait(false);
                        await SendEnvelopeAsync(new Envelope("ping", NewId(), Now(), _deviceId, null), heartbeatCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* 心跳失败由接收循环处理 */ }
                }
            }
            catch
            {
                // 心跳协程里的任何意外都不能把主循环带崩
            }
        }, heartbeatCts.Token);

        var buffer = new byte[8192];
        var stream = new System.IO.MemoryStream();

        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _log.Warn("Cloud", "云端主动关闭连接");
                    break;
                }

                stream.Write(buffer, 0, result.Count);

                if (stream.Length > MaxMessageBytes)
                {
                    throw new InvalidOperationException(
                        $"云端消息超过 {MaxMessageBytes / 1024} KB 上限，已断开连接");
                }

                if (!result.EndOfMessage) continue;

                var json = Encoding.UTF8.GetString(stream.ToArray());
                stream.SetLength(0);
                HandleIncoming(json);
            }
        }
        finally
        {
            stream.Dispose();

            // 接收循环无论正常还是异常退出，都要先停掉心跳再回收。
            // 否则异常路径下（例如服务端发来超过 1 MB 的消息）连接仍然是 Open，
            // 心跳协程会一直发 ping，主循环永远卡在 await heartbeat 上走不到重连。
            heartbeatCts.Cancel();
            try { await heartbeat.ConfigureAwait(false); } catch { /* 忽略 */ }

            // 异常退出时主动中止底层连接，避免半开连接一直占着套接字
            try { _ws?.Abort(); } catch { /* 忽略 */ }
        }
    }

    // ---------------- HTTP 轮询模式 ----------------

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        SetState(CloudConnectionState.Connecting);

        try
        {
            // 与 WebSocket 模式保持一致：轮询模式同样使用统一信封 { type, id, ts, deviceId, payload }
            await PostAsync($"api/v1/devices/{_deviceId}/hello",
                new Envelope("hello", NewId(), Now(), _deviceId, new
                {
                    deviceName = DeviceIdentity.GetDeviceName(_config),
                    version = AppVersion,
                    isAdmin = NativePower.IsAdministrator(),
                    os = Environment.OSVersion.VersionString
                }), ct).ConfigureAwait(false);

            SetState(CloudConnectionState.Connected);
            _log.Info("Cloud", "HTTP 轮询模式已就绪");
        }
        catch (OperationCanceledException)
        {
            SetState(CloudConnectionState.Disconnected);
            return;
        }
        catch (TransportSecurityException ex)
        {
            _log.Error("Cloud", ex.Message);
            SetState(CloudConnectionState.Faulted);
            return;
        }
        catch (Exception ex)
        {
            _log.Warn("Cloud", $"轮询握手失败：{ex.Message}");
            SetState(CloudConnectionState.Reconnecting);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var json = await GetStringAsync(
                    $"api/v1/devices/{_deviceId}/commands?wait=20", ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(json)) HandleIncoming(json);

                if (State != CloudConnectionState.Connected) SetState(CloudConnectionState.Connected);
                _reconnectAttempt = 0;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (TransportSecurityException ex)
            {
                _log.Error("Cloud", ex.Message);
                SetState(CloudConnectionState.Faulted);
                return;
            }
            catch (Exception ex)
            {
                _log.Warn("Cloud", $"轮询失败：{ex.Message}");
                SetState(CloudConnectionState.Reconnecting);
                await DelayWithBackoffAsync(ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                await Task.Delay(Math.Max(500, _config.Current.Cloud.PollingIntervalMs), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetState(CloudConnectionState.Disconnected);
    }

    // ---------------- 对外发送 ----------------

    /// <summary>上报设备实时资源状态（两种模式通用）。</summary>
    public async Task SendStatusAsync(ResourceSnapshot snapshot, CancellationToken ct)
    {
        var payload = new DeviceStatusPayload(
            _deviceId,
            DeviceIdentity.GetDeviceName(_config),
            Now(),
            Math.Round(snapshot.CpuPercent, 2),
            Math.Round(snapshot.Memory.UsedPercent, 2),
            Math.Round(snapshot.Memory.UsedGb * 1024, 1),
            Math.Round(snapshot.Memory.TotalGb * 1024, 1),
            Math.Round(snapshot.SystemDisk?.UsedPercent ?? 0, 2),
            snapshot.DiskBusyPercent is null ? null : Math.Round(snapshot.DiskBusyPercent.Value, 2),
            snapshot.ProcessCount,
            NativePower.IsAdministrator(),
            AppVersion);

        var envelope = new Envelope("status", NewId(), Now(), _deviceId, payload);

        if (_config.Current.Cloud.Mode == "polling")
        {
            await PostAsync($"api/v1/devices/{_deviceId}/status", envelope, ct).ConfigureAwait(false);
            return;
        }

        await SendEnvelopeAsync(envelope, ct).ConfigureAwait(false);
    }

    /// <summary>回传远程指令的执行结果。data 为命令返回的结构化数据（可为空）。</summary>
    public async Task SendResultAsync(string commandId, bool success, string message, object? data, CancellationToken ct)
    {
        var payload = new { commandId, success, message, data = NormalizeData(data) };

        var envelope = new Envelope("result", commandId, Now(), _deviceId, payload);

        if (_config.Current.Cloud.Mode == "polling")
        {
            await PostAsync($"api/v1/devices/{_deviceId}/results", envelope, ct).ConfigureAwait(false);
            return;
        }

        await SendEnvelopeAsync(envelope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 模块返回的 Data 常常已经是序列化好的 JSON 字符串（例如 config/get-config），
    /// 这里还原成真正的 JSON 节点，避免在 payload 里出现"字符串套 JSON"的双重编码。
    /// </summary>
    private static object? NormalizeData(object? data)
    {
        if (data is not string text) return data;

        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return data;

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(text, ConfigManager.Options);
        }
        catch
        {
            return data;
        }
    }

    // ---------------- 内部实现 ----------------

    /// <summary>
    /// 回复保活 pong。WebSocket 模式走长连接；轮询模式走通用上行端点 /messages。
    /// 保活失败不影响主流程，只记一条警告。
    /// </summary>
    private async Task SendPongAsync(string pingId)
    {
        var envelope = new Envelope("pong", pingId, Now(), _deviceId, null);

        try
        {
            if (_config.Current.Cloud.Mode == "polling")
            {
                await PostAsync($"api/v1/devices/{_deviceId}/messages", envelope, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            await SendEnvelopeAsync(envelope, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("Cloud", $"回复 pong 失败：{ex.Message}");
        }
    }

    private async Task SendEnvelopeAsync(Envelope envelope, CancellationToken ct)
    {
        if (_ws is not { State: WebSocketState.Open }) return;

        var json = JsonSerializer.Serialize(envelope, ConfigManager.Options);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task PostAsync(string relativePath, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, ConfigManager.Options);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildHttpUri(relativePath)) { Content = content };

        var apiKey = ResolveApiKey();
        if (!string.IsNullOrEmpty(apiKey)) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>带 X-Api-Key 的 GET（拉取远程指令）。</summary>
    private async Task<string> GetStringAsync(string relativePath, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildHttpUri(relativePath));

        var apiKey = ResolveApiKey();
        if (!string.IsNullOrEmpty(apiKey)) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private void HandleIncoming(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is not ("command" or "ping")) return;

            var id = root.TryGetProperty("id", out var idEl) && idEl.GetString() is { } s
                ? s
                : Guid.NewGuid().ToString("N");

            if (id.Length > MaxTokenLength) id = Guid.NewGuid().ToString("N");

            if (type == "ping")
            {
                _ = SendPongAsync(id);
                return;
            }

            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            string module = string.Empty;
            string command = string.Empty;
            JsonElement? args = null;

            if (payload.ValueKind == JsonValueKind.Object)
            {
                if (payload.TryGetProperty("module", out var m)) module = m.GetString() ?? string.Empty;
                if (payload.TryGetProperty("command", out var c)) command = c.GetString() ?? string.Empty;
                if (payload.TryGetProperty("args", out var a) && a.ValueKind != JsonValueKind.Null) args = a.Clone();
            }

            if (string.IsNullOrWhiteSpace(module) || string.IsNullOrWhiteSpace(command)
                || module.Length > MaxTokenLength || command.Length > MaxTokenLength)
            {
                // 不把原始报文写进日志：里面可能带有凭据或业务数据
                _log.Warn("Cloud", "收到无效指令（缺少或超长的 module/command），已丢弃");
                return;
            }

            CommandReceived?.Invoke(this, new RemoteCommandEnvelope(id, module, command, args, DateTime.Now));
        }
        catch (Exception ex)
        {
            _log.Warn("Cloud", $"解析云端消息失败：{ex.Message}");
        }
    }

    private async Task DelayWithBackoffAsync(CancellationToken ct)
    {
        var cloud = _config.Current.Cloud;
        var baseDelay = Math.Max(200, cloud.ReconnectBaseDelayMs);
        var maxDelay = Math.Max(baseDelay, cloud.ReconnectMaxDelayMs);

        _reconnectAttempt++;
        var delay = Math.Min(maxDelay, baseDelay * Math.Pow(2, Math.Min(_reconnectAttempt, 10)));
        var jitter = Random.Shared.Next(0, (int)(delay * 0.3));
        var total = (int)Math.Min(maxDelay, delay + jitter);

        _log.Info("Cloud", $"{total}ms 后重试连接（第 {_reconnectAttempt} 次）");

        try
        {
            await Task.Delay(total, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消时直接返回
        }
    }

    /// <summary>
    /// 取出云端 API Key：优先解密 DPAPI 密文；旧版本遗留的明文字段只在迁移失败时兜底。
    /// 密文存在但解不开（配置来自其它机器或用户）时按"未配置"处理，并只告警一次。
    /// </summary>
    private string? ResolveApiKey()
    {
        var cloud = _config.Current.Cloud;

        if (SecretProtector.TryUnprotect(cloud.ApiKeyProtected, out var plain)) return plain;
        if (!string.IsNullOrEmpty(cloud.ApiKey)) return cloud.ApiKey;

        if (!string.IsNullOrEmpty(cloud.ApiKeyProtected) && !_apiKeyWarned)
        {
            _apiKeyWarned = true;
            _log.Warn("Cloud", "已保存的 API Key 无法在本机解密（配置可能来自其它机器或用户），本次连接不带认证头");
        }

        return null;
    }

    private Uri BuildHttpUri(string relativePath)
    {
        var baseUrl = _config.Current.Cloud.ServerUrl.TrimEnd('/');
        if (!baseUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) baseUrl = "http://" + baseUrl;

        var uri = new Uri($"{baseUrl}/{relativePath}");
        EnsureTransportAllowed(uri);
        return uri;
    }

    private Uri BuildWebSocketUri(string serverUrl)
    {
        var url = serverUrl.TrimEnd('/');

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) url = "wss://" + url[8..];
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "ws://" + url[7..];
        else if (!url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
                 && !url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) url = "ws://" + url;

        if (!url.EndsWith("/ws/device", StringComparison.OrdinalIgnoreCase)) url += "/ws/device";

        var uri = new Uri(url);
        EnsureTransportAllowed(uri);
        return uri;
    }

    /// <summary>
    /// 传输安全策略：非本机服务端必须使用 https/wss。
    /// 明文通道下 API Key 与远程指令（包含关机/重启）都可被中间人窃听和篡改。
    /// </summary>
    private void EnsureTransportAllowed(Uri uri)
    {
        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (IsLoopbackHost(uri.Host)) return;

        if (_config.Current.Cloud.AllowInsecureTransport)
        {
            if (!_insecureWarned)
            {
                _insecureWarned = true;
                _log.Warn("Cloud",
                    $"正在使用明文 {uri.Scheme} 连接 {uri.Host}（已在配置中显式允许），通信内容可能被窃听或篡改");
            }

            return;
        }

        throw new TransportSecurityException(
            $"拒绝使用明文 {uri.Scheme} 连接非本机服务端 {uri.Host}：" +
            "请把服务地址改为 https:// 或 wss://，或在本机 config.json 中设置 Cloud.AllowInsecureTransport = true");
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

        // Uri.Host 对 IPv6 字面量会带方括号（[::1]），IPAddress.TryParse 不接受方括号
        var bare = host.Length > 1 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        return IPAddress.TryParse(bare, out var ip) && IPAddress.IsLoopback(ip);
    }

    private void SetState(CloudConnectionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string AppVersion =>
        typeof(CloudClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _http.Dispose();
        _sendLock.Dispose();
        _lifecycleLock.Dispose();
    }

    /// <summary>统一 JSON 信封：{ type, id, ts, deviceId, payload }</summary>
    private sealed record Envelope(string Type, string Id, long Ts, string DeviceId, object? Payload);
}
