using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Modules;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>云端控制页视图模型：连接状态、服务地址配置、远程指令日志。</summary>
public sealed class CloudViewModel : ObservableObject, IDisposable
{
    private readonly IDisposable _stateSub;
    private readonly IDisposable _logSub;

    private CloudConnectionState _state = CloudConnectionState.Disconnected;
    private string _stateText = "未连接";
    private bool _enabled;
    private bool _isBusy;
    private string _serverUrl = string.Empty;
    private string _mode = "websocket";
    private string _apiKeyInput = string.Empty;
    private string _maskedKeyText = string.Empty;
    private bool _hasStoredKey;
    private string _deviceId = string.Empty;
    private string _statusMessage = "就绪";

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

    /// <summary>连接状态。界面上的状态圆点按它着色（界面按枚举判断，不去比中文文字）。</summary>
    public CloudConnectionState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(IsConnected));
            RefreshCommandStates();
        }
    }

    /// <summary>
    /// 是否启用云端连接。开启：启动时自动连接；关闭：断开并且以后不再自动连接。
    /// 保存后生效；「连接」「断开」按钮会同步切换它。
    /// </summary>
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            RefreshCommandStates();
        }
    }

    public bool IsConnected => _state == CloudConnectionState.Connected;

    /// <summary>未连接或连接失败时可以点「连接」。</summary>
    public bool CanConnect => !_isBusy && _state is CloudConnectionState.Disconnected or CloudConnectionState.Faulted;

    /// <summary>正在连接、已连接或重连中时可以点「断开」。</summary>
    public bool CanDisconnect => !_isBusy
                                 && _state is CloudConnectionState.Connecting
                                     or CloudConnectionState.Connected
                                     or CloudConnectionState.Reconnecting;

    /// <summary>只有已连接时才能上报状态。</summary>
    public bool CanSendStatus => !_isBusy && _state == CloudConnectionState.Connected;

    public string ServerUrl { get => _serverUrl; set => SetProperty(ref _serverUrl, value); }
    public string Mode { get => _mode; set => SetProperty(ref _mode, value); }

    /// <summary>用户在密码框里输入的新密钥（留空表示不修改已保存的密钥）。</summary>
    public string ApiKeyInput { get => _apiKeyInput; set => SetProperty(ref _apiKeyInput, value); }

    /// <summary>已保存密钥的脱敏状态（界面不回显明文）。</summary>
    public string MaskedKeyText { get => _maskedKeyText; private set => SetProperty(ref _maskedKeyText, value); }

    /// <summary>是否已有保存的密钥（决定「清除密钥」是否可用）。</summary>
    public bool HasStoredKey { get => _hasStoredKey; private set => SetProperty(ref _hasStoredKey, value); }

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
    public RelayCommand ClearKeyCommand { get; }
    public RelayCommand SendStatusCommand { get; }

    public CloudViewModel()
    {
        ConnectCommand = new RelayCommand(async () => await ConnectAsync(), () => CanConnect);
        DisconnectCommand = new RelayCommand(async () => await DisconnectAsync(), () => CanDisconnect);
        SaveCommand = new RelayCommand(() => Save());
        ClearKeyCommand = new RelayCommand(ClearKey);
        SendStatusCommand = new RelayCommand(async () => await SendStatusAsync(), () => CanSendStatus);

        var config = AppServices.Config?.Current;
        if (config != null)
        {
            ServerUrl = config.Cloud.ServerUrl;
            Mode = config.Cloud.Mode;
            Enabled = config.Cloud.Enabled;
            DeviceId = DeviceIdentity.GetDeviceId(AppServices.Config);

            AllowRemoteOptimize = config.Cloud.AllowRemoteOptimize;
            AllowRemoteShutdown = config.Cloud.AllowRemoteShutdown;
            AllowRemoteConfigWrite = config.Cloud.AllowRemoteConfigWrite;
            AllowRemoteLimiter = config.Cloud.AllowRemoteLimiter;
            AllowInsecureTransport = config.Cloud.AllowInsecureTransport;
        }

        RefreshMaskedKey();

        _stateSub = AppServices.Events.Subscribe<CloudStateChangedEvent>(e => AppServices.RunOnUi(() => SetState(e.State)));

        _logSub = AppServices.Events.Subscribe<RemoteCommandLogEvent>(e => AppServices.RunOnUi(() =>
        {
            RemoteLogs.Insert(0, e.Entry);
            while (RemoteLogs.Count > 100) RemoteLogs.RemoveAt(RemoteLogs.Count - 1);
            OnPropertyChanged(nameof(HasLogs));
        }));

        _ = RefreshStatusAsync();
    }

    private void SetState(CloudConnectionState state)
    {
        State = state;
        StateText = state.ToText();
    }

    private void RefreshCommandStates()
    {
        ConnectCommand.RaiseCanExecuteChanged();
        DisconnectCommand.RaiseCanExecuteChanged();
        SendStatusCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(CanSendStatus));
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
                if (Enum.TryParse<CloudConnectionState>(text, ignoreCase: true, out var parsed))
                {
                    AppServices.RunOnUi(() => SetState(parsed));
                }
            }
        }
        catch
        {
            // 状态解析失败时忽略
        }
    }

    /// <summary>保存配置，返回是否成功。</summary>
    public bool Save()
    {
        if (AppServices.Config == null) return false;

        try
        {
            var edited = AppServices.Config.CloneCurrent();
            edited.Cloud.ServerUrl = ServerUrl?.Trim() ?? string.Empty;
            edited.Cloud.Mode = Mode;
            edited.Cloud.ApiKey = null;

            // 只有重新输入了密钥才覆盖；留空表示保留已保存的密钥
            if (!string.IsNullOrWhiteSpace(ApiKeyInput))
                edited.Cloud.ApiKeyProtected = SecretProtector.Protect(ApiKeyInput.Trim());

            edited.Cloud.Enabled = Enabled;

            edited.Cloud.AllowRemoteOptimize = AllowRemoteOptimize;
            edited.Cloud.AllowRemoteShutdown = AllowRemoteShutdown;
            edited.Cloud.AllowRemoteConfigWrite = AllowRemoteConfigWrite;
            edited.Cloud.AllowRemoteLimiter = AllowRemoteLimiter;
            edited.Cloud.AllowInsecureTransport = AllowInsecureTransport;

            AppServices.Config.Replace(edited, "云端配置已保存");
            ApiKeyInput = string.Empty;
            RefreshMaskedKey();
            StatusMessage = Enabled ? "云端配置已保存，正在按新配置连接" : "云端配置已保存（云端连接未启用）";
            return true;
        }
        catch (Exception ex)
        {
            // DPAPI 加密或写配置失败时不能让程序崩掉，把原因显示在界面上
            StatusMessage = $"保存失败：{ex.Message}";
            return false;
        }
    }

    private void ClearKey()
    {
        if (AppServices.Config == null) return;

        try
        {
            var edited = AppServices.Config.CloneCurrent();
            edited.Cloud.ApiKey = null;
            edited.Cloud.ApiKeyProtected = string.Empty;

            AppServices.Config.Replace(edited, "云端 API Key 已清除");
            ApiKeyInput = string.Empty;
            RefreshMaskedKey();
            StatusMessage = "已清除保存的 API Key";
        }
        catch (Exception ex)
        {
            StatusMessage = $"清除失败：{ex.Message}";
        }
    }

    /// <summary>刷新已保存密钥的脱敏状态（只显示首尾各 4 位，不回显明文）。</summary>
    private void RefreshMaskedKey()
    {
        var cloud = AppServices.Config?.Current.Cloud;
        var stored = cloud?.ApiKeyProtected;

        HasStoredKey = !string.IsNullOrEmpty(stored) || !string.IsNullOrEmpty(cloud?.ApiKey);

        if (SecretProtector.TryUnprotect(stored, out var plain))
            MaskedKeyText = $"已配置（{SecretProtector.Mask(plain)}）";
        else if (!string.IsNullOrEmpty(cloud?.ApiKey))
            MaskedKeyText = "已配置（旧版明文，下次保存时自动加密）";
        else
            MaskedKeyText = string.IsNullOrEmpty(stored) ? "未配置" : "已保存但无法在本机解密，请重新填写";
    }

    private async Task ConnectAsync()
    {
        if (AppServices.Modules == null) return;

        // 先把地址/模式/密钥落盘再连接：否则"改了地址没保存就点连接"，连的还是旧地址
        Enabled = true;
        if (!Save()) return;

        IsBusy = true;
        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("cloud", "connect", null, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DisconnectAsync()
    {
        if (AppServices.Modules == null) return;

        // 断开的同时关掉"启用"：否则下次启动还会自动连回来
        Enabled = false;
        var saved = Save();
        var saveError = saved ? null : StatusMessage;

        IsBusy = true;
        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("cloud", "disconnect", null, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = saveError == null
                ? result.Message
                : $"{result.Message}（但保存设置失败：{saveError}）";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SendStatusAsync()
    {
        if (AppServices.Modules == null) return;

        IsBusy = true;
        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("cloud", "send-status-now", null, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose()
    {
        _stateSub.Dispose();
        _logSub.Dispose();
    }
}
