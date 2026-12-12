using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Services;

namespace SmartPCManager.Core;

/// <summary>
/// 同步进度上报：回调在调用线程上立刻执行。
///
/// 模块内部统一用它而不是 <see cref="Progress{T}"/>：后者会把回调投递到线程池或同步上下文，
/// 顺序不保证，会出现"操作已经结束、迟到的进度才到"并把界面上的最终结果文案覆盖掉的问题。
/// 事件总线会吞掉订阅方异常，所以同步上报不会把模块带崩。
/// </summary>
public sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public InlineProgress(Action<T> handler) => _handler = handler;

    public void Report(T value) => _handler(value);
}

/// <summary>模块生命周期状态。</summary>
public enum ModuleState
{
    NotInitialized,
    Initializing,
    Stopped,
    Starting,
    Running,
    Stopping,
    Faulted
}

/// <summary>模块分类，决定模块管理器的初始化/启动顺序。</summary>
public enum ModuleCategory
{
    Optimization = 0,
    SystemControl = 1,
    Configuration = 2,
    Cloud = 3,
    Extension = 4
}

/// <summary>模块对外暴露的一条可执行命令（UI 与云端都通过它调用模块能力）。</summary>
public sealed class ModuleCommand
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    /// <summary>是否需要管理员权限才能生效。</summary>
    public bool RequiresAdmin { get; init; }

    /// <summary>是否为高危操作（关机、重启、结束进程等），UI 需二次确认。</summary>
    public bool IsDangerous { get; init; }

    public static ModuleCommand Create(string name, string description, bool requiresAdmin = false, bool isDangerous = false)
        => new() { Name = name, Description = description, RequiresAdmin = requiresAdmin, IsDangerous = isDangerous };
}

/// <summary>命令执行结果。</summary>
public sealed class CommandResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public object? Data { get; init; }

    public static CommandResult Ok(string message = "OK", object? data = null)
        => new() { Success = true, Message = message, Data = data };

    public static CommandResult Fail(string message, object? data = null)
        => new() { Success = false, Message = message, Data = data };
}

/// <summary>进度上报（通过事件总线推送到 UI）。</summary>
public sealed record ProgressReport(string ModuleId, string Operation, double Percent, string Message)
{
    public bool IsCompleted { get; init; }
    public bool IsCancelled { get; init; }
}

public sealed record ModuleStateChangedEvent(string ModuleId, ModuleState State);

/// <summary>
/// 模块运行上下文：由模块管理器注入，模块只依赖它，不直接依赖 UI 或全局静态对象。
/// </summary>
public sealed class ModuleContext
{
    public ConfigManager ConfigManager { get; init; } = null!;
    public IEventBus Events { get; init; } = null!;
    public ILogSink Log { get; init; } = null!;
    public ResourceMonitorService Monitor { get; init; } = null!;
    public string BaseDirectory { get; init; } = AppPaths.BaseDirectory;
    public CancellationToken AppShutdownToken { get; init; }

    /// <summary>跨模块命令调度（由 ModuleManager 绑定），避免模块之间直接互相引用。</summary>
    public Func<string, string, JsonElement?, CancellationToken, Task<CommandResult>> Dispatch { get; set; }
        = (_, _, _, _) => Task.FromResult(CommandResult.Fail("命令调度器未绑定"));

    public AppConfig Config => ConfigManager.Current;
}

/// <summary>
/// 统一模块接口。新增功能只需实现该接口（或继承 ModuleBase），
/// 并保证有无参构造函数，程序启动时会自动发现并集成，无需修改主程序代码。
/// </summary>
public interface IModule : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    ModuleCategory Category { get; }
    ModuleState State { get; }

    Task InitializeAsync(ModuleContext context, CancellationToken ct);
    Task StartAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task ReloadConfigAsync(AppConfig config, CancellationToken ct);

    IReadOnlyList<ModuleCommand> GetCommands();
    Task<CommandResult> ExecuteAsync(string commandName, JsonElement? args, CancellationToken ct);
}

/// <summary>模块基类：实现生命周期骨架、统一异常处理、参数读取与进度上报。</summary>
public abstract class ModuleBase : IModule
{
    private ModuleContext? _context;
    private ModuleState _state = ModuleState.NotInitialized;

    protected ModuleContext Context => _context ?? throw new InvalidOperationException($"模块 {Id} 尚未初始化");

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ModuleCategory Category { get; }

    public ModuleState State
    {
        get => _state;
        protected set
        {
            if (_state == value) return;
            _state = value;
            _context?.Events.Publish(new ModuleStateChangedEvent(Id, value));
        }
    }

    public async Task InitializeAsync(ModuleContext context, CancellationToken ct)
    {
        _context = context;
        State = ModuleState.Initializing;
        try
        {
            await OnInitializeAsync(ct).ConfigureAwait(false);
            State = ModuleState.Stopped;
        }
        catch
        {
            State = ModuleState.Faulted;
            throw;
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (State == ModuleState.Running || State == ModuleState.Starting) return;
        State = ModuleState.Starting;
        try
        {
            await OnStartAsync(ct).ConfigureAwait(false);
            State = ModuleState.Running;
        }
        catch
        {
            State = ModuleState.Faulted;
            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (State != ModuleState.Running) return;
        State = ModuleState.Stopping;
        try
        {
            await OnStopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            State = ModuleState.Stopped;
        }
    }

    public Task ReloadConfigAsync(AppConfig config, CancellationToken ct) => OnReloadConfigAsync(config, ct);

    public abstract IReadOnlyList<ModuleCommand> GetCommands();

    public async Task<CommandResult> ExecuteAsync(string commandName, JsonElement? args, CancellationToken ct)
    {
        var known = GetCommands().Any(c => string.Equals(c.Name, commandName, StringComparison.OrdinalIgnoreCase));
        if (!known) return CommandResult.Fail($"模块 {Id} 不支持命令：{commandName}");

        try
        {
            return await OnExecuteAsync(commandName.ToLowerInvariant(), args, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult.Fail("操作已取消");
        }
        catch (Exception ex)
        {
            Context.Log.Error(Id, $"命令 {commandName} 执行失败", ex);
            return CommandResult.Fail($"执行失败：{ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* 忽略停止异常 */ }
        await OnDisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    // ---- 子类可重写的钩子 ----
    protected virtual Task OnInitializeAsync(CancellationToken ct) => Task.CompletedTask;
    protected virtual Task OnStartAsync(CancellationToken ct) => Task.CompletedTask;
    protected virtual Task OnStopAsync(CancellationToken ct) => Task.CompletedTask;
    protected virtual Task OnReloadConfigAsync(AppConfig config, CancellationToken ct) => Task.CompletedTask;
    protected abstract Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct);
    protected virtual ValueTask OnDisposeAsync() => ValueTask.CompletedTask;

    // ---- 通用辅助 ----
    protected void Report(string operation, double percent, string message, bool completed = false, bool cancelled = false)
        => Context.Events.Publish(new ProgressReport(Id, operation, percent, message)
        {
            IsCompleted = completed,
            IsCancelled = cancelled
        });

    protected static bool GetBool(JsonElement? args, string name, bool fallback = false)
    {
        if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object && args.Value.TryGetProperty(name, out var v))
        {
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => Math.Abs(v.GetDouble()) > double.Epsilon,
                JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
                _ => fallback
            };
        }
        return fallback;
    }

    protected static int GetInt(JsonElement? args, string name, int fallback = 0)
    {
        if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object && args.Value.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        }
        return fallback;
    }

    protected static string? GetString(JsonElement? args, string name)
    {
        if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object && args.Value.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }
        return null;
    }

    protected static string[] GetStringArray(JsonElement? args, string name)
    {
        if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object && args.Value.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Array)
        {
            return v.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
        }
        return Array.Empty<string>();
    }
}
