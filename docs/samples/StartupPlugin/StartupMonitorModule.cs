using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Core;

namespace SmartPCManager.Plugin.Startup;

/// <summary>
/// 示例插件模块：列出当前用户的启动文件夹内容（只读）。
/// 演示"实现 IModule → 开启插件开关 → 被自动发现 → 出现在插件管理页"的完整链路。
///
/// 注意：插件模块**不能**被云端远程调用。
/// RemotePolicy 对未知模块（含所有第三方插件）一律拒绝，插件只在本地可用。
/// </summary>
public sealed class StartupMonitorModule : ModuleBase
{
    public override string Id => "startup";
    public override string Name => "启动项管理（示例插件）";
    public override string Description => "列出启动文件夹中的自启动项（只读示例）";
    public override ModuleCategory Category => ModuleCategory.Extension;

    public override IReadOnlyList<ModuleCommand> GetCommands() => new[]
    {
        ModuleCommand.Create("list-startup", "列出当前用户启动文件夹中的启动项"),
        ModuleCommand.Create("open-startup-folder", "打开启动文件夹")
    };

    protected override Task OnInitializeAsync(CancellationToken ct)
    {
        Context.Log.Info(Id, "示例插件已初始化");
        return Task.CompletedTask;
    }

    protected override Task<CommandResult> OnExecuteAsync(string command, JsonElement? args, CancellationToken ct)
    {
        var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);

        switch (command)
        {
            case "list-startup":
            {
                var items = Directory.Exists(startupDir)
                    ? Directory.GetFiles(startupDir).Select(f => Path.GetFileName(f) ?? f).ToArray()
                    : Array.Empty<string>();

                Context.Log.Info(Id, $"发现 {items.Length} 个启动项");
                return Task.FromResult(CommandResult.Ok($"共 {items.Length} 个启动项", items));
            }

            case "open-startup-folder":
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = startupDir,
                    UseShellExecute = true
                });

                return Task.FromResult(CommandResult.Ok("已打开启动文件夹"));
            }

            default:
                return Task.FromResult(CommandResult.Fail($"未知命令：{command}"));
        }
    }
}
