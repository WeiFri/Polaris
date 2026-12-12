using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Core;

namespace SmartPCManager.Modules;

/// <summary>
/// 模块 3：配置管理。
/// 统一承载"读取 / 导入 / 导出 / 恢复默认 / 增量补丁"能力，
/// UI 与云端都通过命令操作配置，配置变更后由 ConfigManager 广播给所有模块。
/// </summary>
public sealed class ConfigModule : ModuleBase
{
    public override string Id => "config";
    public override string Name => "配置管理";
    public override string Description => "配置读取、导入、导出、恢复默认与远程补丁";
    public override ModuleCategory Category => ModuleCategory.Configuration;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("get-config", "获取当前完整配置（JSON）"),
        ModuleCommand.Create("apply-patch", "应用增量配置补丁（JSON 对象）"),
        ModuleCommand.Create("import", "从本地 JSON 文件导入配置"),
        ModuleCommand.Create("export", "导出当前配置到本地 JSON 文件"),
        ModuleCommand.Create("reset", "恢复默认配置", isDangerous: true)
    };

    protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        switch (command)
        {
            case "get-config":
            {
                // 脱敏：云端 API Key 不通过命令结果外泄（远程指令日志、UI、导出结果都可能看到它）
                var redacted = Context.ConfigManager.CloneCurrent();
                if (!string.IsNullOrEmpty(redacted.Cloud.ApiKey)) redacted.Cloud.ApiKey = MaskSecret(redacted.Cloud.ApiKey);

                // 大模型密钥整段清空：它本来就是本机 DPAPI 密文，云端拿到也没有任何用处，
                // 但"把凭据密文发出去"本身就不该发生，所以直接不给。
                redacted.Ai.ApiKeyProtected = string.Empty;

                return Task.FromResult(CommandResult.Ok("OK",
                    JsonSerializer.Serialize(redacted, ConfigManager.Options)));
            }

            case "apply-patch":
            {
                // 支持 { "patch": {...} } 或直接传补丁对象
                var patch = args;
                if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object
                    && args.Value.TryGetProperty("patch", out var inner))
                {
                    patch = inner;
                }

                if (patch is not { ValueKind: JsonValueKind.Object })
                    return Task.FromResult(CommandResult.Fail("补丁必须是 JSON 对象"));

                try
                {
                    Context.ConfigManager.ApplyPatch(patch.Value);
                    return Task.FromResult(CommandResult.Ok("配置补丁已应用并生效"));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(CommandResult.Fail($"应用补丁失败：{ex.Message}"));
                }
            }

            case "import":
            {
                var path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path)) return Task.FromResult(CommandResult.Fail("缺少 path 参数"));

                try
                {
                    Context.ConfigManager.Import(path);
                    return Task.FromResult(CommandResult.Ok($"已导入配置：{Path.GetFileName(path)}"));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(CommandResult.Fail($"导入失败：{ex.Message}"));
                }
            }

            case "export":
            {
                var path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path)) return Task.FromResult(CommandResult.Fail("缺少 path 参数"));

                try
                {
                    Context.ConfigManager.Export(path);
                    return Task.FromResult(CommandResult.Ok($"已导出配置：{path}"));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(CommandResult.Fail($"导出失败：{ex.Message}"));
                }
            }

            case "reset":
                Context.ConfigManager.ResetToDefault();
                return Task.FromResult(CommandResult.Ok("已恢复默认配置"));

            default:
                return Task.FromResult(CommandResult.Fail($"未知命令：{command}"));
        }
    }

    /// <summary>保留末 4 位以便核对，其余用 * 遮盖。</summary>
    private static string MaskSecret(string value)
        => value.Length <= 4 ? "****" : new string('*', value.Length - 4) + value[^4..];
}
