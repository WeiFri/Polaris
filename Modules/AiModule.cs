using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Core;
using SmartPCManager.Native;
using SmartPCManager.Services;

namespace SmartPCManager.Modules;

/// <summary>
/// 模块 6：AI 诊断与修复。
///
/// 设计边界（安全关键）：
/// - 本地诊断完全确定，不联网；
/// - 模型只负责"补充判断与排序"，它给出的修复动作必须落在 RepairActions 固定表内，
///   且这张表已经按本机配置过滤过（没启用的清理项、已经做过的优化都不会出现在候选里）；
/// - 是否允许"自动执行"由本机策略 Ai.FixPolicy 决定，并且模块侧会再校验一次，
///   不依赖界面是否正确传参；
/// - 本模块不在云端远程白名单内，云端无法触发诊断、修复或读取 API Key。
/// </summary>
public sealed class AiModule : ModuleBase
{
    private readonly SemaphoreSlim _busy = new(1, 1);

    private AiDiagnosticService? _service;
    private LlmClient? _llm;

    public override string Id => "ai";
    public override string Name => "AI 诊断与修复";
    public override string Description => "本地规则诊断、大模型分析与白名单化修复";
    public override ModuleCategory Category => ModuleCategory.Extension;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("diagnose", "本地诊断（不联网）"),
        ModuleCommand.Create("analyze", "诊断并调用大模型分析"),
        ModuleCommand.Create("list-actions", "列出当前可用的修复动作"),
        ModuleCommand.Create("fix", "执行修复动作", isDangerous: true),
        ModuleCommand.Create("test-connection", "测试大模型连通性")
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        _service = new AiDiagnosticService(Context.ConfigManager, Context.Monitor, Context.Log);
        _llm = new LlmClient();
        return Task.CompletedTask;
    }

    protected override ValueTask OnDisposeAsync()
    {
        _llm?.Dispose();
        _llm = null;
        _service = null;
        _busy.Dispose();
        return ValueTask.CompletedTask;
    }

    protected override async Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        switch (command)
        {
            case "diagnose":
                return await RunExclusiveAsync("diagnose", DiagnoseCoreAsync, ct).ConfigureAwait(false);

            case "analyze":
                return await RunExclusiveAsync("analyze", AnalyzeCoreAsync, ct).ConfigureAwait(false);

            case "list-actions":
            {
                var actions = RepairActions.GetAvailable(Context.Config);
                return CommandResult.Ok($"当前可用 {actions.Count} 个修复动作", actions);
            }

            case "fix":
                return await RunExclusiveAsync("fix", p => FixCoreAsync(args, p, ct), ct).ConfigureAwait(false);

            case "test-connection":
                return await RunExclusiveAsync("test-connection", TestConnectionCoreAsync, ct).ConfigureAwait(false);

            default:
                return CommandResult.Fail($"未知命令：{command}");
        }
    }

    // ---------------- 命令实现 ----------------

    private async Task<CommandResult> DiagnoseCoreAsync(IProgress<string> progress, CancellationToken ct)
    {
        var report = await _service!.DiagnoseAsync(progress, ct).ConfigureAwait(false);
        return CommandResult.Ok($"诊断完成，得到 {report.LocalFindings.Count} 条结论", report);
    }

    private async Task<CommandResult> AnalyzeCoreAsync(IProgress<string> progress, CancellationToken ct)
    {
        var ai = Context.Config.Ai;

        if (!ai.Enabled)
            return CommandResult.Fail("AI 分析未启用，请先在 AI 页面打开开关");

        if (!SecretProtector.TryUnprotect(ai.ApiKeyProtected, out var apiKey))
            return CommandResult.Fail("未配置 API Key，或已保存的密钥无法在本机解密");

        var report = await _service!.DiagnoseAsync(progress, ct).ConfigureAwait(false);
        var analyzed = await _service.AnalyzeAsync(report, _llm!, apiKey, progress, ct).ConfigureAwait(false);

        if (analyzed.AiError != null)
            return CommandResult.Fail(analyzed.AiError, analyzed);

        return CommandResult.Ok(
            $"分析完成，模型补充 {analyzed.AiFindings?.Count ?? 0} 条结论", analyzed);
    }

    private async Task<CommandResult> FixCoreAsync(
        JsonElement? args,
        IProgress<string> progress,
        CancellationToken ct)
    {
        var ids = GetStringArray(args, "actionIds");
        if (ids.Length == 0) return CommandResult.Fail("未指定任何修复动作");

        var auto = GetBool(args, "auto", false);
        var policy = Context.Config.Ai.FixPolicy;

        var available = RepairActions.GetAvailable(Context.Config)
            .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var results = new List<object>();
        var summary = new StringBuilder();
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();

            if (!available.TryGetValue(id, out var action))
            {
                skipped++;
                results.Add(new { id, title = id, ok = false, skipped = true, message = "动作不在本机可用列表内" });
                summary.Append($"{id}：不在可用列表内；");
                continue;
            }

            // 策略在模块侧再校验一次，不信任调用方传入的 auto
            if (auto && !action.IsAutoAllowed(policy))
            {
                skipped++;
                results.Add(new
                {
                    id,
                    title = action.Title,
                    ok = false,
                    skipped = true,
                    message = $"当前修复策略（{policy}）不允许自动执行 {action.Risk} 风险动作"
                });
                summary.Append($"{action.Title}：按策略跳过；");
                continue;
            }

            progress.Report($"正在执行：{action.Title}");

            CommandResult result;
            using (var doc = action.ArgsJson != null ? JsonDocument.Parse(action.ArgsJson) : null)
            {
                JsonElement? targetArgs = doc?.RootElement;
                result = await Context
                    .Dispatch(action.TargetModule, action.TargetCommand, targetArgs, ct)
                    .ConfigureAwait(false);
            }

            if (result.Success) succeeded++; else failed++;

            results.Add(new
            {
                id,
                title = action.Title,
                risk = action.Risk,
                ok = result.Success,
                skipped = false,
                message = result.Message
            });

            summary.Append($"{action.Title}：{result.Message}；");
            Context.Log.Info(Id, $"修复动作 {action.Id} → {(result.Success ? "成功" : "失败")} {result.Message}");
        }

        Report("fix", 100, "修复执行完成", completed: true);

        return CommandResult.Ok(
            $"执行 {succeeded} 项成功，{failed} 项失败，{skipped} 项跳过",
            new { succeeded, failed, skipped, results, summary = summary.ToString().TrimEnd('；') });
    }

    private async Task<CommandResult> TestConnectionCoreAsync(IProgress<string> progress, CancellationToken ct)
    {
        var ai = Context.Config.Ai;

        if (!SecretProtector.TryUnprotect(ai.ApiKeyProtected, out var apiKey))
            return CommandResult.Fail("未配置 API Key，或已保存的密钥无法在本机解密");

        progress.Report("正在连接大模型…");

        var reply = await _llm!.ChatAsync(
            ai,
            apiKey,
            "你是一个连通性测试端点，只需回复 OK。",
            "请只回复 OK",
            ct).ConfigureAwait(false);

        return CommandResult.Ok(
            $"连通正常（模型 {reply.Model}，输入 {reply.PromptTokens} / 输出 {reply.CompletionTokens} tokens）",
            new { reply.Model, reply.PromptTokens, reply.CompletionTokens });
    }

    // ---------------- 互斥与进度 ----------------

    private async Task<CommandResult> RunExclusiveAsync(
        string operation,
        Func<IProgress<string>, CancellationToken, Task<CommandResult>> body,
        CancellationToken ct)
    {
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
            return CommandResult.Fail("已有 AI 操作正在进行，请等待其完成或取消");

        try
        {
            var progress = new InlineProgress<string>(message => Report(operation, 50, message));
            Report(operation, 0, "开始执行");

            var result = await body(progress, ct).ConfigureAwait(false);

            Report(operation, 100, result.Message, completed: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            Report(operation, 0, "操作已取消", cancelled: true);
            return CommandResult.Fail("操作已取消");
        }
        finally
        {
            _busy.Release();
        }
    }

    private async Task<CommandResult> RunExclusiveAsync(
        string operation,
        Func<IProgress<string>, Task<CommandResult>> body,
        CancellationToken ct)
        => await RunExclusiveAsync(operation, (p, _) => body(p), ct).ConfigureAwait(false);
}
