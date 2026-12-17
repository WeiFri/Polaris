using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Modules;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

/// <summary>规则下拉选项（启用/停用规则时用）。</summary>
public sealed record RuleOption(string Id, string Name);

/// <summary>列表里的一条定时任务（界面只读）。</summary>
public sealed class ScheduledActionItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ActionText { get; init; } = string.Empty;
    public string ScheduleText { get; init; } = string.Empty;
    public string NextRunText { get; init; } = string.Empty;
    public bool Enabled { get; init; }

    public string ToggleText => Enabled ? "停用" : "启用";
}

/// <summary>
/// 「定时任务」卡片视图模型：资源限制页与优化清理页各放一个，只显示本模块的定时动作。
/// WinUI 3 版与 WPF 版共用，所有操作都走 scheduler 模块的命令入口。
/// </summary>
public sealed class SchedulePanelViewModel : ObservableObject
{
    private readonly string _moduleId;
    private readonly Func<IReadOnlyList<RuleOption>>? _ruleProvider;

    private int _actionIndex;
    private int _ruleIndex = -1;
    private int _modeIndex;
    private string _timeText = "03:00";
    private string _dateText = DateTime.Now.AddDays(1).ToString("yyyy-MM-dd");
    private string _statusMessage = string.Empty;

    /// <summary>本模块可被定时的动作（来自 SchedulerModule 的白名单）。</summary>
    public IReadOnlyList<SchedulableAction> Actions { get; }

    public IReadOnlyList<string> Modes { get; } = new[] { "每天定点", "每周指定日", "指定时间点" };

    /// <summary>每周模式可勾选的星期（周一到周日，默认勾选今天）。</summary>
    public IReadOnlyList<DayOption> Days { get; } = DayOption.CreateDefault();

    public ObservableCollection<RuleOption> Rules { get; } = new();

    public ObservableCollection<ScheduledActionItem> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public bool NeedsRule => CurrentAction?.NeedsRuleId == true;

    public bool IsWeekly => _modeIndex == 1;

    public bool IsOnce => _modeIndex == 2;

    /// <summary>0=每天定点 1=每周指定日 2=指定时间点。</summary>
    public int ModeIndex
    {
        get => _modeIndex;
        set
        {
            if (SetProperty(ref _modeIndex, value))
            {
                OnPropertyChanged(nameof(IsOnce));
                OnPropertyChanged(nameof(IsWeekly));
            }
        }
    }

    public int ActionIndex
    {
        get => _actionIndex;
        set
        {
            if (!SetProperty(ref _actionIndex, value)) return;
            OnPropertyChanged(nameof(NeedsRule));
            RefreshRules();
        }
    }

    public int RuleIndex { get => _ruleIndex; set => SetProperty(ref _ruleIndex, value); }

    /// <summary>执行时间，格式 HH:mm（两种周期都用）。</summary>
    public string TimeText { get => _timeText; set => SetProperty(ref _timeText, value); }

    /// <summary>指定时间点的日期，格式 yyyy-MM-dd。</summary>
    public string DateText { get => _dateText; set => SetProperty(ref _dateText, value); }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public RelayCommand AddCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand RunNowCommand { get; }

    private SchedulableAction? CurrentAction
        => _actionIndex >= 0 && _actionIndex < Actions.Count ? Actions[_actionIndex] : null;

    public SchedulePanelViewModel(string moduleId, Func<IReadOnlyList<RuleOption>>? ruleProvider = null)
    {
        _moduleId = moduleId;
        _ruleProvider = ruleProvider;

        Actions = SchedulerModule.Catalog
            .Where(a => string.Equals(a.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        AddCommand = new RelayCommand(async () => await AddAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
        ToggleCommand = new RelayCommand(async p => await ToggleAsync(p as ScheduledActionItem));
        RemoveCommand = new RelayCommand(async p => await RemoveAsync(p as ScheduledActionItem));
        RunNowCommand = new RelayCommand(async p => await RunNowAsync(p as ScheduledActionItem));
    }

    /// <summary>重新读取规则列表（资源限制页的规则增删后调用）。</summary>
    public void RefreshRules()
    {
        var previous = RuleIndex >= 0 && RuleIndex < Rules.Count ? Rules[RuleIndex].Id : null;

        Rules.Clear();
        if (_ruleProvider != null)
        {
            foreach (var rule in _ruleProvider()) Rules.Add(rule);
        }

        var index = previous == null ? -1 : Rules.ToList().FindIndex(r => r.Id == previous);
        RuleIndex = index >= 0 ? index : (Rules.Count > 0 ? 0 : -1);
    }

    public async Task RefreshAsync()
    {
        if (AppServices.Modules == null) return;

        RefreshRules();

        var result = await AppServices.Modules
            .DispatchAsync("scheduler", "list", null, CancellationToken.None)
            .ConfigureAwait(true);

        if (result.Data is not IReadOnlyList<ScheduledActionSnapshot> snapshots) return;

        Items.Clear();
        foreach (var snapshot in snapshots.Where(s => string.Equals(s.ModuleId, _moduleId, StringComparison.OrdinalIgnoreCase)))
        {
            Items.Add(BuildItem(snapshot));
        }

        OnPropertyChanged(nameof(HasItems));
    }

    // ---------------- 操作 ----------------

    private async Task AddAsync()
    {
        if (AppServices.Modules == null) return;

        try
        {
            var action = CurrentAction;
            if (action == null)
            {
                StatusMessage = "请先选择动作";
                return;
            }

            if (!ScheduleService.TryParseDailyTime(TimeText, out var timeOfDay))
            {
                StatusMessage = "时间格式应为 HH:mm，例如 03:00";
                return;
            }

            var mode = IsOnce ? "once" : IsWeekly ? "weekly" : "daily";
            var days = mode == "weekly"
                ? Days.Where(d => d.IsSelected).Select(d => d.Day).ToList()
                : new List<int>();

            if (mode == "weekly" && days.Count == 0)
            {
                StatusMessage = "请至少勾选一个星期";
                return;
            }

            var definition = new ScheduledActionDefinition
            {
                Id = Guid.NewGuid().ToString("N"),
                ModuleId = action.ModuleId,
                Command = action.Command,
                Mode = mode,
                DailyTime = timeOfDay.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                DaysOfWeek = days,
                Enabled = true
            };

            string? ruleName = null;
            if (action.NeedsRuleId)
            {
                var rule = RuleIndex >= 0 && RuleIndex < Rules.Count ? Rules[RuleIndex] : null;
                if (rule == null)
                {
                    StatusMessage = "请先选择一条规则";
                    return;
                }

                ruleName = rule.Name;
                definition.ArgsJson = JsonSerializer.Serialize(new { id = rule.Id, enabled = action.ToggleEnabled ?? true });
            }

            if (definition.Mode == "once")
            {
                var text = $"{DateText?.Trim()} {definition.DailyTime}";
                if (!DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var onceAt))
                {
                    StatusMessage = "日期格式应为 yyyy-MM-dd，例如 2026-12-20";
                    return;
                }

                if (onceAt <= DateTime.Now)
                {
                    StatusMessage = "指定时间点必须晚于当前时间";
                    return;
                }

                definition.OnceAt = onceAt;
            }

            var when = ScheduleTime.Describe(
                definition.Mode, definition.DailyTime, definition.OnceAt, definition.DaysOfWeek, 0);
            definition.Name = $"{(ruleName == null ? action.Display : $"{action.Display}：{ruleName}")}（{when}）";

            var args = JsonSerializer.SerializeToElement(definition, ConfigManager.Options);
            var result = await AppServices.Modules
                .DispatchAsync("scheduler", "add", args, CancellationToken.None)
                .ConfigureAwait(true);

            StatusMessage = result.Message;
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = $"添加失败：{ex.Message}";
        }
    }

    private async Task ToggleAsync(ScheduledActionItem? item)
    {
        if (AppServices.Modules == null || item == null) return;

        var args = JsonSerializer.SerializeToElement(new { id = item.Id, enabled = !item.Enabled });
        var result = await AppServices.Modules
            .DispatchAsync("scheduler", "toggle", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RemoveAsync(ScheduledActionItem? item)
    {
        if (AppServices.Modules == null || item == null) return;

        var args = JsonSerializer.SerializeToElement(new { id = item.Id });
        var result = await AppServices.Modules
            .DispatchAsync("scheduler", "remove", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RunNowAsync(ScheduledActionItem? item)
    {
        if (AppServices.Modules == null || item == null) return;

        var args = JsonSerializer.SerializeToElement(new { id = item.Id });
        var result = await AppServices.Modules
            .DispatchAsync("scheduler", "run-now", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
    }

    // ---------------- 显示文本 ----------------

    private ScheduledActionItem BuildItem(ScheduledActionSnapshot snapshot)
    {
        var entry = FindAction(snapshot);

        var actionText = entry?.Display ?? $"{snapshot.ModuleId}/{snapshot.Command}";
        if (entry?.NeedsRuleId == true) actionText = $"{actionText}：{DescribeRule(snapshot.ArgsJson)}";

        var scheduleText = ScheduleTime.Describe(
            snapshot.Mode, snapshot.DailyTime, snapshot.OnceAt, snapshot.DaysOfWeek, 0);

        string nextRunText;
        if (!snapshot.Enabled) nextRunText = "已停用";
        else if (snapshot.NextRun == null) nextRunText = "不再执行";
        else nextRunText = $"下次执行：{snapshot.NextRun.Value:MM-dd HH:mm}";

        return new ScheduledActionItem
        {
            Id = snapshot.Id,
            Name = snapshot.Name,
            ActionText = actionText,
            ScheduleText = scheduleText,
            NextRunText = nextRunText,
            Enabled = snapshot.Enabled
        };
    }

    /// <summary>
    /// 按命令与参数找到对应的动作。
    /// 同一个命令可能对应多个动作（启用规则 / 停用规则），要连参数里的 enabled 一起比对；
    /// 只按命令找的话，"停用规则"的定时任务会被显示成"启用规则"。
    /// </summary>
    private SchedulableAction? FindAction(ScheduledActionSnapshot snapshot)
    {
        TryReadArgs(snapshot.ArgsJson, out _, out var toggleEnabled);

        bool SameCommand(SchedulableAction a)
            => string.Equals(a.Command, snapshot.Command, StringComparison.OrdinalIgnoreCase);

        return Actions.FirstOrDefault(a => SameCommand(a) && (a.ToggleEnabled == null || a.ToggleEnabled == toggleEnabled))
               ?? Actions.FirstOrDefault(SameCommand);
    }

    /// <summary>把 toggle-rule 参数里的规则 id 换成规则名；找不到时显示 id。</summary>
    private string DescribeRule(string argsJson)
    {
        TryReadArgs(argsJson, out var id, out _);

        if (string.IsNullOrWhiteSpace(id)) return "未指定规则";

        var fromProvider = _ruleProvider?.Invoke().FirstOrDefault(r => r.Id == id);
        if (fromProvider != null) return fromProvider.Name;

        var fromConfig = AppServices.Config?.Current.Limiter.Rules
            .FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (fromConfig != null) return fromConfig.Name;

        return id;
    }

    /// <summary>读出参数里的规则 id 与 enabled；参数缺失或不是合法 JSON 时按"没有"处理。</summary>
    private static bool TryReadArgs(string? argsJson, out string? id, out bool? enabled)
    {
        id = null;
        enabled = null;
        if (string.IsNullOrWhiteSpace(argsJson)) return false;

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            if (doc.RootElement.TryGetProperty("id", out var idValue)
                && idValue.ValueKind == JsonValueKind.String)
            {
                id = idValue.GetString();
            }

            if (doc.RootElement.TryGetProperty("enabled", out var enabledValue)
                && enabledValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                enabled = enabledValue.GetBoolean();
            }

            return true;
        }
        catch (JsonException)
        {
            // 参数异常时按"没有"处理
            return false;
        }
    }
}
