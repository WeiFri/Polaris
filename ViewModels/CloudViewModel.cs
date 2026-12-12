using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Modules;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>云端控制页视图模型：连接状态、服务地址配置、远程指令日志。</summary>
public sealed class CloudViewModel : ObservableObject, IDisposable
{
    private readonly IDisposable _stateSub;
    private readonly IDisposable _logSub;

    private string _stateText = "未连接";
    private string _serverUrl = string.Empty;
    private string _mode = "websocket";
    private string _apiKey = string.Empty;
    private string _deviceId = string.Empty;
    private string _statusMessage = "就绪";
    private bool _isConnected;

    private bool _allowRemoteOptimize = true;
    private bool _allowRemoteShutdown;
    private bool _allowRemoteConfigWrite = true;
    private bool _allowRemoteLimiter;
    private bool _allowInsecureTransport;

    public ObservableCollection<RemoteLogEntry> RemoteLogs { get; } = new();

    /// <summary>是否已有远程指令记录（用于空态显示）。</summary>
    public bool HasLogs => RemoteLogs.Count > 0;

    /// <summary>通信模式下拉项：Value 写进配置，Display 是界面上的中文。</summary>
    public IReadOnlyList<OptionItem> Modes { get; } = new[]
    {
        new OptionItem("websocket", "WebSocket 长连接（实时）"),
        new OptionItem("polling", "HTTP 轮询（兼容性最好）")
    };

    public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }
    public bool IsConnected { get => _isConnected; private set => SetProperty(ref _isConnected, value); }
    public string ServerUrl { get => _serverUrl; set => SetProperty(ref _serverUrl, value); }
    public string Mode { get => _mode; set => SetProperty(ref _mode, value); }
    public string ApiKey { get => _apiKey; set => SetProperty(ref _apiKey, value); }
    public string DeviceId { get => _deviceId; private set => SetProperty(ref _deviceId, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    // ---- 远程授权与安全开关（保存后生效） ----
    public bool AllowRemoteOptimize { get => _allowRemoteOptimize; set => SetProperty(ref _allowRemoteOptimize, value); }
    public bool AllowRemoteShutdown { get => _allowRemoteShutdown; set => SetProperty(ref _allowRemoteShutdown, value); }
    public bool AllowRemoteConfigWrite { get => _allowRemoteConfigWrite; set => SetProperty(ref _allowRemoteConfigWrite, value); }
    public bool AllowRemoteLimiter { get => _allowRemoteLimiter; set => SetProperty(ref _allowRemoteLimiter, value); }
    public bool AllowInsecureTransport { get => _allowInsecureTransport; set => SetProperty(ref _allowInsecureTransport, value); }

    public RelayCommand ConnectCommand { get; }
    public RelayCommand DisconnectCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand SendStatusCommand { get; }

    public CloudViewModel()
    {
        ConnectCommand = new RelayCommand(async () => await ConnectAsync());
        DisconnectCommand = new RelayCommand(async () => await DisconnectAsync());
        SaveCommand = new RelayCommand(Save);
        SendStatusCommand = new RelayCommand(async () => await SendStatusAsync());

        var config = AppServices.Config?.Current;
        if (config != null)
        {
            ServerUrl = config.Cloud.ServerUrl;
            Mode = config.Cloud.Mode;
            ApiKey = config.Cloud.ApiKey;
            DeviceId = DeviceIdentity.GetDeviceId(AppServices.Config);

            AllowRemoteOptimize = config.Cloud.AllowRemoteOptimize;
            AllowRemoteShutdown = config.Cloud.AllowRemoteShutdown;
            AllowRemoteConfigWrite = config.Cloud.AllowRemoteConfigWrite;
            AllowRemoteLimiter = config.Cloud.AllowRemoteLimiter;
            AllowInsecureTransport = config.Cloud.AllowInsecureTransport;
        }

        _stateSub = AppServices.Events.Subscribe<CloudStateChangedEvent>(e => AppServices.RunOnUi(() =>
        {
            StateText = e.State.ToText();
            IsConnected = e.State == CloudConnectionState.Connected;
        }));

        _logSub = AppServices.Events.Subscribe<RemoteCommandLogEvent>(e => AppServices.RunOnUi(() =>
        {
            RemoteLogs.Insert(0, e.Entry);
            while (RemoteLogs.Count > 100) RemoteLogs.RemoveAt(RemoteLogs.Count - 1);
            OnPropertyChanged(nameof(HasLogs));
        }));

        _ = RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("cloud", "status", null, CancellationToken.None)
            .ConfigureAwait(true);

        if (result.Data is null) return;

        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(result.Data, Config.ConfigManager.Options);
            using var doc = System.Text.Json.JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("state", out var state))
            {
                var text = state.GetString();
                AppServices.RunOnUi(() =>
                {
                    StateText = UiText.CloudStateToText(text);
                    IsConnected = text == nameof(CloudConnectionState.Connected);
                });
            }
        }
        catch
        {
            // 状态解析失败时忽略
        }
    }

    public void Save()
    {
        if (AppServices.Config == null) return;

        var edited = AppServices.Config.CloneCurrent();
        edited.Cloud.ServerUrl = ServerUrl?.Trim() ?? string.Empty;
        edited.Cloud.Mode = Mode;
        edited.Cloud.ApiKey = ApiKey ?? string.Empty;
        edited.Cloud.Enabled = true;

        edited.Cloud.AllowRemoteOptimize = AllowRemoteOptimize;
        edited.Cloud.AllowRemoteShutdown = AllowRemoteShutdown;
        edited.Cloud.AllowRemoteConfigWrite = AllowRemoteConfigWrite;
        edited.Cloud.AllowRemoteLimiter = AllowRemoteLimiter;
        edited.Cloud.AllowInsecureTransport = AllowInsecureTransport;

        AppServices.Config.Replace(edited, "云端配置已保存");
        StatusMessage = "云端配置已保存，正在按新配置连接";
    }

    private async Task ConnectAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("cloud", "connect", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
    }

    private async Task DisconnectAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("cloud", "disconnect", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
    }

    private async Task SendStatusAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("cloud", "send-status-now", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
    }

    public void Dispose()
    {
        _stateSub.Dispose();
        _logSub.Dispose();
    }
}
