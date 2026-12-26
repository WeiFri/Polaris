using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>一条诊断结论（本地规则或大模型给出）。</summary>
public sealed class FindingItem
{
    public string Title { get; init; } = string.Empty;
    public string Severity { get; init; } = "info";
    public string Detail { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string ActionsText { get; init; } = string.Empty;

    /// <summary>这条结论建议的修复动作 Id（一键修复只处理这些动作）。</summary>
    public IReadOnlyList<string> ActionIds { get; init; } = Array.Empty<string>();

    public string SeverityText => Severity switch
    {
        "critical" => "严重",
        "warning" => "警告",
        _ => "提示"
    };
}

/// <summary>一个可选的修复动作。</summary>
public sealed class ActionItem : ObservableObject
{
    private bool _isChecked;
    private bool _isAutoAllowed;

    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Risk { get; init; } = "low";
    public bool RequiresAdmin { get; init; }

    public event EventHandler<bool>? IsCheckedChanged;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) IsCheckedChanged?.Invoke(this, value);
        }
    }

    /// <summary>按给定策略，该动作是否允许自动执行。</summary>
    public bool CanAutoUnder(string policy) => policy switch
    {
        "auto-all" => true,
        "auto-low" => Risk == "low",
        _ => false
    };

    public bool IsAutoAllowed
    {
        get => _isAutoAllowed;
        set
        {
            if (SetProperty(ref _isAutoAllowed, value)) OnPropertyChanged(nameof(AutoText));
        }
    }

    public string RiskText => Risk switch
    {
        "high" => "高风险",
        "medium" => "中风险",
        _ => "低风险"
    };

    public string DisplayTitle => RequiresAdmin ? $"{Title}（需管理员权限）" : Title;

    public string AutoText => IsAutoAllowed ? "可自动执行" : "需确认";
}

/// <summary>AI 诊断与修复页视图模型。</summary>
public sealed class AiViewModel : ObservableObject, IDisposable
{
    private readonly IDisposable _progressSub;
    private CancellationTokenSource? _cts;

    // ---- 模型配置 ----
    private bool _enabled;
    private string _baseUrl = string.Empty;
    private string _model = string.Empty;
    private string _apiKeyInput = string.Empty;
    private string _maskedKeyText = "未配置";
    private double _timeoutSeconds = 60;
    private string _fixPolicy = "auto-low";
    private bool _includeProcessNames = true;
    private bool _includeJunkScan = true;
    private bool _allowInsecure;

    // ---- 运行状态 ----
    private bool _isBusy;
    private bool _isIndeterminate;
    private double _progressPercent;
    private string _statusMessage = "就绪";
    private string _reportSummary = "尚未检测";
    private bool _hasReport;

    public ObservableCollection<FindingItem> Findings { get; } = new();
    public ObservableCollection<ActionItem> Actions { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();

    public IReadOnlyList<OptionItem> FixPolicyOptions { get; } = new[]
    {
        new OptionItem("auto-low", "分级执行：低风险自动，其余需确认"),
        new OptionItem("manual", "全部需确认"),
        new OptionItem("auto-all", "全部自动执行（风险最高）")
    };

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value)) AnalyzeCommand.RaiseCanExecuteChanged();
        }
    }
    public string BaseUrl { get => _baseUrl; set => SetProperty(ref _baseUrl, value); }
    public string Model { get => _model; set => SetProperty(ref _model, value); }

    /// <summary>用户在密码框里输入的新密钥（留空表示不修改已保存的密钥）。</summary>
    public string ApiKeyInput { get => _apiKeyInput; set => SetProperty(ref _apiKeyInput, value); }

    public string MaskedKeyText { get => _maskedKeyText; private set => SetProperty(ref _maskedKeyText, value); }

    public double TimeoutSeconds { get => _timeoutSeconds; set => SetProperty(ref _timeoutSeconds, value); }

    /// <summary>仅用于界面下拉绑定；真正生效的策略以已保存的配置为准。</summary>
    public string FixPolicy { get => _fixPolicy; set => SetProperty(ref _fixPolicy, value); }

    public bool IncludeProcessNames { get => _includeProcessNames; set => SetProperty(ref _includeProcessNames, value); }
    public bool IncludeJunkScan { get => _includeJunkScan; set => SetProperty(ref _includeJunkScan, value); }
    public bool AllowInsecure { get => _allowInsecure; set => SetProperty(ref _allowInsecure, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;

            DiagnoseCommand.RaiseCanExecuteChanged();
            AnalyzeCommand.RaiseCanExecuteChanged();
            FixDetectedCommand.RaiseCanExecuteChanged();
            FixSelectedCommand.RaiseCanExecuteChanged();
            TestConnectionCommand.RaiseCanExecuteChanged();
            SaveSettingsCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (SetProperty(ref _progressPercent, value)) OnPropertyChanged(nameof(ProgressPercentText));
        }
    }

    public string ProgressPercentText => $"{_progressPercent:F0}%";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string ReportSummary { get => _reportSummary; private set => SetProperty(ref _reportSummary, value); }
    public bool HasReport { get => _hasReport; private set => SetProperty(ref _hasReport, value); }

    public bool HasFindings => Findings.Count > 0;
    public bool HasActions => Actions.Count > 0;
    public bool HasLogs => Logs.Count > 0;

    /// <summary>已经检测过、但一条结论都没有（界面显示"本次检测没有发现问题"，而不是"还没有检测结果"）。</summary>
    public bool ShowNoFindingsText => _hasReport && Findings.Count == 0;

    /// <summary>是否有勾选的动作（决定「执行所选修复」是否可用）。</summary>
    private bool HasCheckedActions => Actions.Any(a => a.IsChecked);
    public string SelectedCountText => $"已勾选 {Actions.Count(a => a.IsChecked)} / {Actions.Count} 项";

    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand TestConnectionCommand { get; }
    public RelayCommand DiagnoseCommand { get; }
    public RelayCommand AnalyzeCommand { get; }
    public RelayCommand FixDetectedCommand { get; }
    public RelayCommand FixSelectedCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public AiViewModel()
    {
        SaveSettingsCommand = new RelayCommand(() => SaveSettings(), () => !IsBusy);
        TestConnectionCommand = new RelayCommand(async () => await TestConnectionAsync(), () => !IsBusy);
        DiagnoseCommand = new RelayCommand(async () => await DiagnoseAsync(), () => !IsBusy);
        AnalyzeCommand = new RelayCommand(async () => await AnalyzeAsync(), () => !IsBusy && Enabled);
        FixDetectedCommand = new RelayCommand(async () => await FixDetectedAsync(), () => !IsBusy && HasFindings);
        FixSelectedCommand = new RelayCommand(async () => await FixSelectedAsync(), () => !IsBusy && HasCheckedActions);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        ClearLogsCommand = new RelayCommand(() =>
        {
            Logs.Clear();
            OnPropertyChanged(nameof(HasLogs));
        });

        _progressSub = AppServices.Events.Subscribe<ProgressReport>(r =>
        {
            // 修复动作会转交给 optimization 模块执行，它上报的进度在忙碌期间同样要显示
            if (r.ModuleId != "ai" && !(r.ModuleId == "optimization" && _isBusy)) return;

            AppServices.RunOnUi(() =>
            {
                ProgressPercent = r.Percent;
                StatusMessage = r.Message;
                IsIndeterminate = false;
            });
        });

        LoadFromConfig();
        _ = RefreshActionsAsync();
    }

    // ---------------- 配置 ----------------

    private void LoadFromConfig()
    {
        var config = AppServices.Config?.Current;
        if (config == null) return;

        var ai = config.Ai;
        Enabled = ai.Enabled;
        BaseUrl = ai.BaseUrl;
        Model = ai.Model;
        TimeoutSeconds = ai.TimeoutSeconds;
        FixPolicy = ai.FixPolicy;
        IncludeProcessNames = ai.IncludeProcessNames;
        IncludeJunkScan = ai.IncludeJunkScan;
        AllowInsecure = ai.AllowInsecureTransport;

        RefreshMaskedKey();
    }

    private void RefreshMaskedKey()
    {
        var stored = AppServices.Config?.Current.Ai.ApiKeyProtected;
        MaskedKeyText = SecretProtector.TryUnprotect(stored, out var plain)
            ? $"已配置（{SecretProtector.Mask(plain)}）"
            : string.IsNullOrEmpty(stored) ? "未配置" : "已保存但无法在本机解密，请重新填写";
    }

    /// <summary>
    /// 保存设置，返回是否成功。
    /// DPAPI 加密或写配置失败时只提示原因、不抛异常：否则保存按钮会直接让程序崩掉，
    /// 用户输入的密钥也会丢。这里保留输入内容，方便用户重试。
    /// </summary>
    private bool SaveSettings()
    {
        var config = AppServices.Config;
        if (config == null)
        {
            StatusMessage = "配置管理器未就绪";
            return false;
        }

        try
        {
            var edited = config.CloneCurrent();
            edited.Ai.Enabled = Enabled;
            edited.Ai.BaseUrl = BaseUrl?.Trim() ?? string.Empty;
            edited.Ai.Model = Model?.Trim() ?? string.Empty;

            // 越界的输入收回到合法范围并写回界面
            TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 300);
            edited.Ai.TimeoutSeconds = (int)TimeoutSeconds;
            edited.Ai.FixPolicy = FixPolicy;
            edited.Ai.IncludeProcessNames = IncludeProcessNames;
            edited.Ai.IncludeJunkScan = IncludeJunkScan;
            edited.Ai.AllowInsecureTransport = AllowInsecure;

            // 只有重新输入了密钥才覆盖；留空表示保留已保存的密钥
            if (!string.IsNullOrWhiteSpace(ApiKeyInput))
            {
                edited.Ai.ApiKeyProtected = SecretProtector.Protect(ApiKeyInput.Trim());
            }

            config.Replace(edited, "AI 设置已保存");
        }
        catch (Exception ex)
        {
            AppServices.Log.Error("AI", "保存 AI 设置失败", ex);
            StatusMessage = $"保存失败：{ex.Message}";
            AddLog($"保存失败：{ex.Message}");
            return false;
        }

        ApiKeyInput = string.Empty;
        RefreshMaskedKey();

        StatusMessage = "设置已保存";
        AddLog("设置已保存");

        // 策略或清理项变化会影响可用动作表，重新拉一次
        _ = RefreshActionsAsync();
        return true;
    }

    // ---------------- 诊断 ----------------

    private async Task DiagnoseAsync()
    {
        if (AppServices.Modules == null) return;

        BeginOperation("正在本地诊断…");

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("ai", "diagnose", null, _cts!.Token)
                .ConfigureAwait(true);

            if (result.Data is DiagnosticReport report)
            {
                await ApplyReportAsync(report).ConfigureAwait(true);
            }

            StatusMessage = result.Message;
            AddLog($"本地诊断：{result.Message}");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "操作已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"诊断失败：{ex.Message}";
            AddLog($"诊断失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task AnalyzeAsync()
    {
        if (AppServices.Modules == null) return;

        // 先落盘设置，避免"改了地址没保存就点分析"；保存失败就不再发起请求
        if (!SaveSettings()) return;

        BeginOperation("正在诊断并请求大模型…", indeterminate: true);

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("ai", "analyze", null, _cts!.Token)
                .ConfigureAwait(true);

            if (result.Data is DiagnosticReport report)
            {
                await ApplyReportAsync(report).ConfigureAwait(true);
            }

            StatusMessage = result.Message;
            AddLog($"AI 分析：{result.Message}");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "操作已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"分析失败：{ex.Message}";
            AddLog($"分析失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ApplyReportAsync(DiagnosticReport report)
    {
        // 先刷新可用动作表，结论里的动作标题才能正确显示
        await RefreshActionsAsync().ConfigureAwait(true);

        Findings.Clear();

        foreach (var f in report.LocalFindings)
        {
            Findings.Add(ToItem(f, "本地规则"));
        }

        foreach (var f in report.AiFindings ?? Array.Empty<DiagnosticFinding>())
        {
            Findings.Add(ToItem(f, "大模型"));
        }

        OnPropertyChanged(nameof(HasFindings));
        FixDetectedCommand.RaiseCanExecuteChanged();

        var local = report.LocalFindings.Count;

        ReportSummary = Findings.Count == 0
            ? (report.AiSummary != null
                ? $"检测完成，未发现问题。模型总结：{report.AiSummary}"
                : "检测完成，未发现问题")
            : (report.AiSummary != null
                ? $"共 {Findings.Count} 条结论（本地 {local} 条）；模型总结：{report.AiSummary}"
                : $"共 {Findings.Count} 条结论（本地 {local} 条，未调用大模型）");

        HasReport = true;
        OnPropertyChanged(nameof(ShowNoFindingsText));
    }

    private FindingItem ToItem(DiagnosticFinding f, string source)
    {
        var titles = f.ActionIds
            .Select(id => Actions.FirstOrDefault(a => a.Id == id)?.Title ?? id)
            .ToList();

        return new FindingItem
        {
            Title = f.Title,
            Severity = f.Severity,
            Detail = f.Detail,
            Source = source,
            ActionIds = f.ActionIds,
            ActionsText = titles.Count == 0 ? "无可执行动作" : $"建议：{string.Join("、", titles)}"
        };
    }

    // ---------------- 修复 ----------------

    /// <summary>一键修复：只针对诊断结论里提到的动作，低风险自动执行，其余留给用户确认。</summary>
    private async Task FixDetectedAsync()
    {
        var ids = Findings
            .SelectMany(f => f.ActionIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ids.Count == 0)
        {
            StatusMessage = "当前没有可执行的修复动作";
            return;
        }

        var policy = AppServices.Config?.Current.Ai.FixPolicy ?? "auto-low";
        var autoIds = ids.Where(id => FindAction(id)?.CanAutoUnder(policy) == true).ToList();
        var confirmIds = ids.Except(autoIds, StringComparer.OrdinalIgnoreCase).ToList();

        if (autoIds.Count > 0)
        {
            await RunFixAsync(autoIds, auto: true).ConfigureAwait(true);
        }

        if (confirmIds.Count == 0) return;

        // 中高风险动作不自动执行：勾选出来，等用户点「执行所选修复」
        foreach (var item in Actions) item.IsChecked = confirmIds.Contains(item.Id, StringComparer.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(SelectedCountText));
        FixSelectedCommand.RaiseCanExecuteChanged();

        StatusMessage = autoIds.Count > 0
            ? $"已自动执行 {autoIds.Count} 项低风险修复；另有 {confirmIds.Count} 项中高风险动作已勾选，确认后点「执行所选修复」。"
            : $"当前策略要求手动确认：已勾选 {confirmIds.Count} 项动作，确认后点「执行所选修复」。";
    }

    private async Task FixSelectedAsync()
    {
        var ids = Actions.Where(a => a.IsChecked).Select(a => a.Id).ToList();

        if (ids.Count == 0)
        {
            StatusMessage = "请先勾选要执行的修复动作";
            return;
        }

        await RunFixAsync(ids, auto: false).ConfigureAwait(true);
    }

    private async Task RunFixAsync(IReadOnlyList<string> ids, bool auto)
    {
        if (AppServices.Modules == null) return;

        BeginOperation("正在执行修复…");

        try
        {
            var args = JsonSerializer.SerializeToElement(new { actionIds = ids, auto });
            var result = await AppServices.Modules
                .DispatchAsync("ai", "fix", args, _cts!.Token)
                .ConfigureAwait(true);

            if (result.Data != null)
            {
                try
                {
                    var json = JsonSerializer.Serialize(result.Data, ConfigManager.Options);
                    var dto = JsonSerializer.Deserialize<FixResultDto>(json, ConfigManager.Options);

                    if (dto != null)
                    {
                        foreach (var item in dto.Results)
                        {
                            AddLog($"{item.Title}：{item.Message}");
                        }
                    }
                }
                catch
                {
                    // 结果展示失败不影响修复本身
                }
            }

            StatusMessage = result.Success
                ? $"{result.Message} 重新检测可确认修复效果"
                : result.Message;
            AddLog($"修复：{result.Message}");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "操作已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"修复失败：{ex.Message}";
            AddLog($"修复失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
            _ = RefreshActionsAsync();
        }
    }

    private ActionItem? FindAction(string id)
        => Actions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    private async Task RefreshActionsAsync()
    {
        if (AppServices.Modules == null) return;

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("ai", "list-actions", null, CancellationToken.None)
                .ConfigureAwait(true);

            if (result.Data is not IReadOnlyList<RepairAction> actions) return;

            var policy = AppServices.Config?.Current.Ai.FixPolicy ?? "auto-low";

            AppServices.RunOnUi(() =>
            {
                var previous = Actions.Where(a => a.IsChecked).Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                Actions.Clear();
                foreach (var action in actions)
                {
                    var item = new ActionItem
                    {
                        Id = action.Id,
                        Title = action.Title,
                        Description = action.Description,
                        Risk = action.Risk,
                        RequiresAdmin = action.RequiresAdmin,
                        IsAutoAllowed = action.IsAutoAllowed(policy),
                        IsChecked = previous.Contains(action.Id)
                    };

                    item.IsCheckedChanged += (_, _) =>
                    {
                        OnPropertyChanged(nameof(SelectedCountText));
                        FixSelectedCommand.RaiseCanExecuteChanged();
                    };
                    Actions.Add(item);
                }

                OnPropertyChanged(nameof(SelectedCountText));
                OnPropertyChanged(nameof(HasActions));
                FixSelectedCommand.RaiseCanExecuteChanged();
            });
        }
        catch (Exception ex)
        {
            // 动作表刷新失败不影响其他功能，只记日志
            AppServices.Log.Warn("AI", $"读取可用修复动作失败：{ex.Message}");
        }
    }

    private async Task TestConnectionAsync()
    {
        if (AppServices.Modules == null) return;

        if (!SaveSettings()) return;
        BeginOperation("正在测试连通性…", indeterminate: true);

        try
        {
            var result = await AppServices.Modules
                .DispatchAsync("ai", "test-connection", null, _cts!.Token)
                .ConfigureAwait(true);

            StatusMessage = result.Message;
            AddLog($"连通性测试：{result.Message}");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "操作已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"连通性测试失败：{ex.Message}";
            AddLog($"连通性测试失败：{ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    // ---------------- 通用 ----------------

    private void BeginOperation(string message, bool indeterminate = false)
    {
        _cts = new CancellationTokenSource();
        ProgressPercent = 0;
        IsIndeterminate = indeterminate;
        StatusMessage = message;
        IsBusy = true;
    }

    private void EndOperation()
    {
        _cts?.Dispose();
        _cts = null;
        IsBusy = false;
        IsIndeterminate = false;
    }

    private void Cancel()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        StatusMessage = "正在取消…";
    }

    /// <summary>操作记录最多保留 200 条。</summary>
    private const int MaxLogEntries = 200;

    private void AddLog(string message)
        => AppServices.RunOnUi(() =>
        {
            Logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            while (Logs.Count > MaxLogEntries) Logs.RemoveAt(Logs.Count - 1);
            OnPropertyChanged(nameof(HasLogs));
        });

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        _cts?.Dispose();
        _progressSub.Dispose();
    }

    private sealed class FixResultDto
    {
        public int Succeeded { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<FixItemDto> Results { get; set; } = new();
    }

    private sealed class FixItemDto
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public bool Ok { get; set; }
        public bool Skipped { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
