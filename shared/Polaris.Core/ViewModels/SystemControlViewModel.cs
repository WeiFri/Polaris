using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;
using SmartPCManager.Services;

namespace SmartPCManager.ViewModels;

public sealed class ScheduledTaskItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    /// <summary>动作命令名（shutdown 等），仅内部使用；界面显示 <see cref="ActionText"/>。</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>动作的中文名。</summary>
    public string ActionText { get; init; } = string.Empty;

    public string Mode { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public string NextRunText { get; init; } = string.Empty;
}

/// <summary>下拉选项：Value 是模块命令名，Display 是界面显示的中文。</summary>
public sealed record OptionItem(string Value, string Display);

/// <summary>系统控制页视图模型：电源操作 + 指定时间关机 + 定时任务管理。</summary>
public sealed class SystemControlViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// 「定时关机」快捷卡片使用的固定任务 Id。
    /// 固定 Id 的好处：设定会覆盖旧值（模块的 schedule-add 遇到同 Id 会先删后加），
    /// 取消时也能精确定位，而且重启程序后仍然认得出来。
    /// </summary>
    public const string QuickTaskId = "quick-shutdown";

    private readonly EventHandler<ConfigChangedEventArgs> _configHandler;
    private IUiTimer? _quickTimer;

    private double _countdownSeconds = 60;
    private bool _forceClose;
    private string _statusMessage = "就绪";

    private string _taskName = "定时关机";
    private string _taskAction = "shutdown";
    private string _taskMode = "countdown";
    private double _delaySeconds = 3600;
    private string _dailyTime = "23:00";
    private string _onceAtText = string.Empty;

    // ---- 指定时间关机（快捷卡片）----
    private DateTimeOffset _quickDate;
    private TimeSpan _quickTime;
    private string _quickAction = "shutdown";
    private string _quickStatus = "未设定定时任务";
    private bool _hasQuickTask;
    private DateTime? _quickNextRun;
    private string _quickActionName = string.Empty;

    public ObservableCollection<ScheduledTaskItem> Tasks { get; } = new();
    public ObservableCollection<string> ActionLogs { get; } = new();

    /// <summary>是否已有定时任务（界面用它切换空状态提示与列标题）。</summary>
    public bool HasTasks => Tasks.Count > 0;

    /// <summary>是否已有操作记录（界面用它切换空状态提示）。</summary>
    public bool HasLogs => ActionLogs.Count > 0;

    public double CountdownSeconds
    {
        get => _countdownSeconds;
        set
        {
            if (SetProperty(ref _countdownSeconds, value)) OnPropertyChanged(nameof(CountdownText));
        }
    }
    public bool ForceClose { get => _forceClose; set => SetProperty(ref _forceClose, value); }

    /// <summary>倒计时可读文本（例如"5 分钟"）。</summary>
    public string CountdownText => _countdownSeconds <= 0
        ? "立即执行"
        : _countdownSeconds < 60
            ? $"{_countdownSeconds:F0} 秒后执行"
            : $"{_countdownSeconds / 60:F1} 分钟后执行";
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public string TaskName { get => _taskName; set => SetProperty(ref _taskName, value); }

    public string TaskAction
    {
        get => _taskAction;
        set
        {
            if (!SetProperty(ref _taskAction, value)) return;

            // 任务名还是默认的"定时关机/定时重启…"时跟着动作一起改；用户自己填过名字就不动
            if (IsDefaultTaskName(TaskName)) TaskName = $"定时{DescribeAction(value)}";
        }
    }

    public string TaskMode
    {
        get => _taskMode;
        set
        {
            if (SetProperty(ref _taskMode, value))
            {
                OnPropertyChanged(nameof(IsCountdownMode));
                OnPropertyChanged(nameof(IsDailyMode));
                OnPropertyChanged(nameof(IsWeeklyMode));
                OnPropertyChanged(nameof(IsClockMode));
                OnPropertyChanged(nameof(IsOnceMode));
            }
        }
    }

    // 四种模式互斥：界面只显示当前模式对应的输入框，避免填错字段
    public bool IsCountdownMode => _taskMode == "countdown";
    public bool IsDailyMode => _taskMode == "daily";
    public bool IsWeeklyMode => _taskMode == "weekly";
    public bool IsOnceMode => _taskMode == "once";

    /// <summary>每天定点与每周指定日共用同一个"执行时间"输入框。</summary>
    public bool IsClockMode => _taskMode is "daily" or "weekly";

    /// <summary>每周模式可勾选的星期（周一到周日，默认勾选今天）。</summary>
    public IReadOnlyList<DayOption> Days { get; } = DayOption.CreateDefault();

    public double DelaySeconds { get => _delaySeconds; set => SetProperty(ref _delaySeconds, value); }
    public string DailyTime { get => _dailyTime; set => SetProperty(ref _dailyTime, value); }
    public string OnceAtText { get => _onceAtText; set => SetProperty(ref _onceAtText, value); }

    // ---- 指定时间关机属性 ----
    public DateTimeOffset QuickDate { get => _quickDate; set => SetProperty(ref _quickDate, value); }
    public TimeSpan QuickTime { get => _quickTime; set => SetProperty(ref _quickTime, value); }
    public string QuickAction { get => _quickAction; set => SetProperty(ref _quickAction, value); }
    public string QuickStatus { get => _quickStatus; private set => SetProperty(ref _quickStatus, value); }
    public bool HasQuickTask { get => _hasQuickTask; private set => SetProperty(ref _hasQuickTask, value); }

    public IReadOnlyList<OptionItem> ActionOptions { get; } = new[]
    {
        new OptionItem("shutdown", "关机"),
        new OptionItem("restart", "重启"),
        new OptionItem("hibernate", "休眠"),
        new OptionItem("sleep", "睡眠"),
        new OptionItem("logoff", "注销"),
        new OptionItem("lock", "锁屏")
    };

    public IReadOnlyList<OptionItem> ModeOptions { get; } = new[]
    {
        new OptionItem("countdown", "倒计时"),
        new OptionItem("daily", "每天定点"),
        new OptionItem("weekly", "每周指定日"),
        new OptionItem("once", "指定时间")
    };

    public RelayCommand AbortCommand { get; }
    public RelayCommand RunAsAdminCommand { get; }
    public RelayCommand AddTaskCommand { get; }
    public RelayCommand RemoveTaskCommand { get; }
    public RelayCommand RefreshTasksCommand { get; }
    public RelayCommand SetCountdownCommand { get; }
    public RelayCommand SetQuickShutdownCommand { get; }
    public RelayCommand CancelQuickShutdownCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public SystemControlViewModel()
    {
        AbortCommand = new RelayCommand(async () => await AbortAsync());
        RunAsAdminCommand = new RelayCommand(async () => await RunAsAdminAsync());
        AddTaskCommand = new RelayCommand(async () => await AddTaskAsync());
        RemoveTaskCommand = new RelayCommand(async parameter => await RemoveTaskAsync(parameter as string));
        RefreshTasksCommand = new RelayCommand(async () => await RefreshTasksAsync());
        SetQuickShutdownCommand = new RelayCommand(async () => await SetQuickShutdownAsync());
        CancelQuickShutdownCommand = new RelayCommand(async () => await CancelQuickShutdownAsync());
        ClearLogsCommand = new RelayCommand(() => ActionLogs.Clear());

        // 倒计时快捷按钮：参数为秒数文本
        SetCountdownCommand = new RelayCommand(parameter =>
        {
            if (int.TryParse(parameter as string, out var seconds)) CountdownSeconds = seconds;
        });

        var config = AppServices.Config?.Current;
        if (config != null)
        {
            CountdownSeconds = config.SystemControl.DefaultCountdownSeconds;
            ForceClose = config.SystemControl.ForceCloseApps;
        }

        // 默认时间：当前时间 1 小时后，分钟向上取整到 5 分钟
        var baseTime = DateTime.Now.AddHours(1);
        var minutesToAdd = (5 - baseTime.Minute % 5) % 5;
        var target = new DateTime(baseTime.Year, baseTime.Month, baseTime.Day, baseTime.Hour, baseTime.Minute, 0)
            .AddMinutes(minutesToAdd);
        _quickDate = new DateTimeOffset(target.Date);
        _quickTime = target.TimeOfDay;

        _configHandler = (_, _) => _ = RefreshTasksAsync();
        if (AppServices.Config != null) AppServices.Config.ConfigChanged += _configHandler;

        // 任务列表增减时同步"有无任务"状态（界面用它切换空状态提示与列标题）
        Tasks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasTasks));
        ActionLogs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLogs));

        InitQuickTimer();
        _ = RefreshTasksAsync();
    }

    /// <summary>界面层（例如确认对话框打不开时）把原因写到状态栏。</summary>
    public void ReportStatus(string message) => StatusMessage = message;

    /// <summary>执行电源动作（UI 层负责二次确认）。</summary>
    public async Task ExecutePowerAsync(string action)
    {
        if (AppServices.Modules == null) return;

        var args = JsonSerializer.SerializeToElement(new
        {
            // 倒计时只对关机/重启有效：Windows 只给这两种动作提供系统级倒计时，
            // 其余动作（注销/睡眠/休眠/锁屏）点击后立即执行。传 0 让模块回执如实写"已执行"。
            timeout = SupportsCountdown(action) ? (int)Math.Clamp(CountdownSeconds, 0, 86400) : 0,
            force = ForceClose
        });

        // 越界的输入收回到合法范围并写回界面
        CountdownSeconds = Math.Clamp(CountdownSeconds, 0, 86400);

        var result = await AppServices.Modules
            .DispatchAsync("system-control", action, args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"{DescribeAction(action)}：{result.Message}");
    }

    private async Task AbortAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("system-control", "abort", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"取消关机倒计时：{result.Message}");
    }

    private async Task RunAsAdminAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("system-control", "run-as-admin", null, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"提权：{result.Message}");
    }

    // ---------------- 指定时间关机 ----------------

    private async Task SetQuickShutdownAsync()
    {
        if (AppServices.Modules == null) return;

        // DateTimeOffset.Date 得到不带时区的日期分量，加上时间分量后与 DateTime.Now 可直接比较
        var target = QuickDate.Date + QuickTime;

        if (target <= DateTime.Now.AddSeconds(30))
        {
            QuickStatus = "指定的时间已过或太近，请选择未来的时间";
            return;
        }

        var action = QuickAction;
        var definition = new ScheduledTaskDefinition
        {
            Id = QuickTaskId,
            Name = $"定时{DescribeAction(action)} {target:MM-dd HH:mm}",
            Action = action,
            Mode = "once",
            DelaySeconds = 3600,
            DailyTime = "23:00",
            OnceAt = target,
            Enabled = true
        };

        var args = JsonSerializer.SerializeToElement(definition, ConfigManager.Options);
        var result = await AppServices.Modules
            .DispatchAsync("system-control", "schedule-add", args, CancellationToken.None)
            .ConfigureAwait(true);

        AddLog($"定时{DescribeAction(action)}：{result.Message}");

        if (!result.Success)
        {
            QuickStatus = $"设定失败：{result.Message}";
            return;
        }

        await RefreshTasksAsync().ConfigureAwait(true);
    }

    private async Task CancelQuickShutdownAsync()
    {
        if (AppServices.Modules == null) return;

        if (!HasQuickTask)
        {
            QuickStatus = "当前没有已设定的定时任务";
            return;
        }

        var args = JsonSerializer.SerializeToElement(new { id = QuickTaskId });
        var result = await AppServices.Modules
            .DispatchAsync("system-control", "schedule-remove", args, CancellationToken.None)
            .ConfigureAwait(true);

        AddLog($"取消定时任务：{result.Message}");
        await RefreshTasksAsync().ConfigureAwait(true);

        if (!result.Success) QuickStatus = $"取消失败：{result.Message}";
    }

    /// <summary>
    /// 每 30 秒刷新一次"还剩多久"的文字。只做一次字符串格式化，不触发任何采样，
    /// 对资源占用没有可测量的影响。
    /// </summary>
    private void InitQuickTimer()
    {
        var dispatcher = AppServices.UiDispatcher;
        if (dispatcher == null) return;

        _quickTimer = dispatcher.CreateTimer();
        _quickTimer.Interval = TimeSpan.FromSeconds(30);
        _quickTimer.Tick += (_, _) => UpdateQuickStatus();
        _quickTimer.Start();
    }

    private void UpdateQuickStatus()
    {
        if (_quickNextRun == null)
        {
            HasQuickTask = false;
            QuickStatus = "未设定定时任务";
            return;
        }

        var remain = _quickNextRun.Value - DateTime.Now;
        if (remain <= TimeSpan.Zero)
        {
            HasQuickTask = false;
            QuickStatus = "定时任务已到点执行或已过期";
            return;
        }

        HasQuickTask = true;
        QuickStatus = $"已设定：{_quickNextRun:yyyy-MM-dd HH:mm} {_quickActionName}（约 {FormatRemain(remain)} 后）";
    }

    private static string FormatRemain(TimeSpan remain)
    {
        if (remain.TotalMinutes < 1) return "不到 1 分钟";
        if (remain.TotalHours < 1) return $"{(int)remain.TotalMinutes} 分钟";

        var hours = (int)remain.TotalHours;
        return remain.Days > 0
            ? $"{remain.Days} 天 {hours - remain.Days * 24} 小时"
            : $"{hours} 小时 {remain.Minutes} 分钟";
    }

    private static string DescribeAction(string action) => action switch
    {
        "shutdown" => "关机",
        "restart" => "重启",
        "hibernate" => "休眠",
        "sleep" => "睡眠",
        "logoff" => "注销",
        "lock" => "锁屏",
        _ => action
    };

    /// <summary>动作的中文名（界面确认框、任务列表共用）。</summary>
    public static string ActionText(string action) => DescribeAction(action);

    /// <summary>
    /// 该动作是否支持倒计时。只有关机/重启能由系统倒计时并用「取消关机倒计时」撤销，
    /// 注销/睡眠/休眠/锁屏点击后立即执行。
    /// </summary>
    public static bool SupportsCountdown(string action) => action is "shutdown" or "restart";

    private bool IsDefaultTaskName(string? name)
        => name != null && ActionOptions.Any(o => string.Equals(name.Trim(), $"定时{o.Display}", StringComparison.Ordinal));

    // ---------------- 定时任务 ----------------

    private async Task AddTaskAsync()
    {
        if (AppServices.Modules == null) return;

        if (string.IsNullOrWhiteSpace(TaskName))
        {
            StatusMessage = "请填写任务名称";
            return;
        }

        DateTime? onceAt = null;
        if (TaskMode == "once")
        {
            if (!DateTime.TryParse(OnceAtText, out var parsed))
            {
                StatusMessage = "时间格式无效，请使用 2026-12-31 23:00 形式";
                return;
            }

            if (parsed <= DateTime.Now)
            {
                StatusMessage = "指定时间必须晚于当前时间";
                return;
            }

            onceAt = parsed;
        }
        else if (IsClockMode && !ScheduleTime.TryParseTimeOfDay(DailyTime, out _))
        {
            StatusMessage = "执行时间格式应为 HH:mm，例如 23:00";
            return;
        }

        var days = IsWeeklyMode
            ? Days.Where(d => d.IsSelected).Select(d => d.Day).ToList()
            : new List<int>();

        if (IsWeeklyMode && days.Count == 0)
        {
            StatusMessage = "请至少勾选一个星期";
            return;
        }

        // 越界的输入收回到合法范围并写回界面：否则界面上显示的和实际生效的不一样
        DelaySeconds = Math.Clamp(DelaySeconds, 1, 604800);

        var definition = new ScheduledTaskDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = TaskName.Trim(),
            Action = TaskAction,
            Mode = TaskMode,
            DelaySeconds = (int)DelaySeconds,
            DailyTime = DailyTime,
            DaysOfWeek = days,
            OnceAt = onceAt,
            Enabled = true
        };

        var args = JsonSerializer.SerializeToElement(definition, ConfigManager.Options);
        var result = await AppServices.Modules
            .DispatchAsync("system-control", "schedule-add", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"新增任务：{result.Message}");
        await RefreshTasksAsync().ConfigureAwait(true);
    }

    public async Task RemoveTaskAsync(string? id)
    {
        if (AppServices.Modules == null || string.IsNullOrWhiteSpace(id)) return;

        var args = JsonSerializer.SerializeToElement(new { id });
        var result = await AppServices.Modules
            .DispatchAsync("system-control", "schedule-remove", args, CancellationToken.None)
            .ConfigureAwait(true);

        StatusMessage = result.Message;
        AddLog($"删除任务：{result.Message}");
        await RefreshTasksAsync().ConfigureAwait(true);
    }

    public async Task RefreshTasksAsync()
    {
        if (AppServices.Modules == null) return;

        var result = await AppServices.Modules
            .DispatchAsync("system-control", "schedule-list", null, CancellationToken.None)
            .ConfigureAwait(true);

        if (!result.Success || result.Data == null)
        {
            StatusMessage = $"读取定时任务失败：{result.Message}";
            return;
        }

        try
        {
            // 模块返回的是匿名对象列表，这里通过 JSON 中转为强类型 DTO
            var json = JsonSerializer.Serialize(result.Data, ConfigManager.Options);
            var list = JsonSerializer.Deserialize<List<TaskInfoDto>>(json, ConfigManager.Options) ?? new List<TaskInfoDto>();

            var quick = list.FirstOrDefault(t => t.Id == QuickTaskId);

            AppServices.RunOnUi(() =>
            {
                Tasks.Clear();
                foreach (var t in list)
                {
                    Tasks.Add(new ScheduledTaskItem
                    {
                        Id = t.Id,
                        Name = t.Name,
                        Action = t.Action,
                        ActionText = DescribeAction(t.Action),
                        Mode = t.Mode,
                        Detail = Describe(t),
                        NextRunText = t.NextRun?.ToString("yyyy-MM-dd HH:mm:ss") ?? "已结束/未启用"
                    });
                }

                _quickNextRun = quick?.NextRun;
                _quickActionName = quick != null ? DescribeAction(quick.Action) : string.Empty;
                UpdateQuickStatus();
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取定时任务失败：{ex.Message}";
        }
    }

    private static string Describe(TaskInfoDto t)
        => ScheduleTime.Describe(t.Mode, t.DailyTime, t.OnceAt, t.DaysOfWeek, t.DelaySeconds);

    /// <summary>操作记录最多保留 200 条：任务多了以后一直堆下去既占内存也翻不动。</summary>
    private const int MaxLogEntries = 200;

    private void AddLog(string message)
        => AppServices.RunOnUi(() =>
        {
            ActionLogs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            while (ActionLogs.Count > MaxLogEntries) ActionLogs.RemoveAt(ActionLogs.Count - 1);
        });

    public void Dispose()
    {
        if (_quickTimer != null)
        {
            _quickTimer.Stop();
            _quickTimer = null;
        }

        if (AppServices.Config != null) AppServices.Config.ConfigChanged -= _configHandler;
    }

    private sealed class TaskInfoDto
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public int DelaySeconds { get; set; }
        public string DailyTime { get; set; } = string.Empty;
        public List<int> DaysOfWeek { get; set; } = new();
        public DateTime? OnceAt { get; set; }
        public bool Enabled { get; set; }
        public DateTime? NextRun { get; set; }
    }
}
