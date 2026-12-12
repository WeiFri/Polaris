using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace SmartPCManager.Native;

/// <summary>QoS 策略操作结果。</summary>
public sealed record QosResult(bool Success, string Message);

/// <summary>
/// Windows QoS 策略（NetQos）封装，用于限制**出站**带宽。
///
/// 重要限制（界面与文档都已注明）：
/// - 需要管理员权限；
/// - 策略写入系统策略存储（注册表策略区 HKLM\SOFTWARE\Policies\Microsoft\Windows\QoS），
///   属于"会写系统策略"的操作，因此本功能默认关闭，需用户手动开启；
/// - 只限制出站流量，不限制入站；
/// - 不支持按域名匹配，只能按可执行文件路径或远端 IP 匹配。
///
/// 实现方式：调用系统自带的 powershell.exe 执行 NetQos 模块 cmdlet。
///
/// cmdlet 参数要点（与 Microsoft Learn 的 New-NetQosPolicy 文档一致）：
/// - 应用匹配用 -AppPathNameMatchCondition（别名 AppPathName），值是可执行文件路径；
/// - 远端地址用 -IPDstPrefixMatchCondition（单个字符串，可写 1.2.3.4 或 192.168.1.0/24），
///   没有 "RemoteAddress/RemoteIPAddress" 这类参数，且不接受数组，
///   因此**一个远端 IP 对应一条策略**，多条策略由调用方（LimiterService）按序号命名管理；
/// - 不指定 -NetworkProfile 时策略可能只在域网络生效，因此显式传 All；
/// - 限速只对新建连接生效，已建立的长连接需重连后才会被限制。
/// </summary>
public static class NativeQos
{
    /// <summary>本程序创建的策略统一前缀，便于批量查询与清理。</summary>
    public const string PolicyPrefix = "Polaris_";

    /// <summary>
    /// 改名前使用的旧前缀。查询与清理时一并匹配，避免旧版本创建的策略变成孤儿、
    /// 在后台继续限速。
    /// </summary>
    private const string LegacyPolicyPrefix = "SmartPC_";

    /// <summary>强制 PowerShell 以 UTF-8 输出，避免中文错误信息在重定向时乱码。</summary>
    private const string OutputEncodingPrefix = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;";

    public static bool IsAdministrator => NativePower.IsAdministrator();

    /// <summary>创建（或覆盖）一条限速策略。</summary>
    /// <param name="policyName">策略名（仅允许字母数字下划线）。</param>
    /// <param name="appPath">可执行文件完整路径；为 null 表示不限应用（配合远端 IP 使用）。</param>
    /// <param name="remoteIp">单个远端 IP（或带前缀的网段）；为 null 表示不限地址。</param>
    /// <param name="bitsPerSecond">出站速率上限（bit/s）。</param>
    public static QosResult CreateThrottlePolicy(
        string policyName,
        string? appPath,
        string? remoteIp,
        long bitsPerSecond)
    {
        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能创建 QoS 策略");
        if (!IsValidPolicyName(policyName)) return new QosResult(false, "策略名非法");
        if (bitsPerSecond <= 0) return new QosResult(false, "速率必须大于 0");
        if (string.IsNullOrWhiteSpace(appPath) && string.IsNullOrWhiteSpace(remoteIp))
            return new QosResult(false, "必须指定应用路径或远端 IP");

        // 先删除同名旧策略，避免重复创建报错
        RemovePolicy(policyName, out _);

        var script = new StringBuilder();
        script.Append(OutputEncodingPrefix);
        script.Append("$ErrorActionPreference='Stop';");
        script.Append("New-NetQosPolicy -Name '").Append(Escape(policyName)).Append('\'');
        script.Append(" -NetworkProfile All");

        if (!string.IsNullOrWhiteSpace(appPath))
            script.Append(" -AppPathNameMatchCondition '").Append(Escape(appPath!)).Append('\'');

        if (!string.IsNullOrWhiteSpace(remoteIp))
            script.Append(" -IPDstPrefixMatchCondition '").Append(Escape(remoteIp!)).Append('\'');

        script.Append(" -ThrottleRateActionBitsPerSecond ").Append(bitsPerSecond);
        script.Append(" | Out-Null;");

        return Run(script.ToString(), $"已创建限速策略 {policyName}");
    }

    /// <summary>删除指定策略（不存在时视为成功）。</summary>
    public static QosResult RemovePolicy(string policyName, out bool existed)
    {
        existed = false;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");
        if (!IsValidPolicyName(policyName)) return new QosResult(false, "策略名非法");

        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            $"$p = Get-NetQosPolicy -Name '{Escape(policyName)}' -ErrorAction SilentlyContinue;" +
            "if ($p) { Remove-NetQosPolicy -Name '" + Escape(policyName) + "' -Confirm:$false | Out-Null; 'EXISTED' } else { 'MISSING' }";

        var (exitCode, output, error) = Execute(script);

        if (exitCode != 0)
            return new QosResult(false, SummarizeError(error));

        existed = output.Contains("EXISTED", StringComparison.Ordinal);
        return new QosResult(true, existed ? $"已删除策略 {policyName}" : $"策略 {policyName} 不存在");
    }

    /// <summary>列出本程序创建的全部策略名（含旧版本遗留的策略）。</summary>
    public static IReadOnlyList<string> ListPolicies()
    {
        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            "Get-NetQosPolicy | Where-Object { " +
            $"$_.Name -like '{PolicyPrefix}*' -or $_.Name -like '{LegacyPolicyPrefix}*' }} | " +
            "ForEach-Object { $_.Name }";

        var (exitCode, output, _) = Execute(script);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(output)) return Array.Empty<string>();

        var list = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim();
            if (name.Length > 0) list.Add(name);
        }

        return list;
    }

    /// <summary>删除本程序创建的全部策略，返回删除数量。</summary>
    public static QosResult RemoveAllPolicies(out int removed)
    {
        removed = 0;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");

        var names = ListPolicies();
        foreach (var name in names)
        {
            var result = RemovePolicy(name, out var existed);
            if (result.Success && existed) removed++;
        }

        return new QosResult(true, $"已移除 {removed} 条 QoS 策略");
    }

    /// <summary>策略名只允许字母、数字、下划线，杜绝注入与路径穿越。</summary>
    public static bool IsValidPolicyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) return false;

        foreach (var c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '_') return false;
        }

        return true;
    }

    /// <summary>转义 PowerShell 单引号字符串，并剔除控制字符，防止命令注入。</summary>
    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length + 8);

        foreach (var c in value)
        {
            if (c == '\'') builder.Append("''");
            else if (!char.IsControl(c)) builder.Append(c);
        }

        return builder.ToString();
    }

    private static QosResult Run(string script, string successMessage)
    {
        var (exitCode, _, error) = Execute(script);

        return exitCode == 0
            ? new QosResult(true, successMessage)
            : new QosResult(false, SummarizeError(error));
    }

    /// <summary>
    /// PowerShell 的错误输出是一大段多行文本（位置、类别、堆栈），直接塞进界面和回执里没法看。
    /// 这里只取第一行有内容的话，足够说明"被拒绝/参数不对"。
    /// </summary>
    private static string SummarizeError(string error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "QoS 策略操作失败";

        foreach (var line in error.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 200 ? trimmed[..200] + "…" : trimmed;
        }

        return "QoS 策略操作失败";
    }

    private static (int ExitCode, string Output, string Error) Execute(string script)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);

        try
        {
            using var process = Process.Start(psi);
            if (process == null) return (-1, string.Empty, "无法启动 powershell.exe");

            // 两个流都异步读取：若先同步读完 stdout 再读 stderr，
            // stderr 缓冲区写满时子进程会阻塞，造成死锁。
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch { /* 忽略 */ }
                return (-1, string.Empty, "PowerShell 执行超时");
            }

            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();

            return (process.ExitCode, output, error);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, $"调用 PowerShell 失败：{ex.Message}");
        }
    }
}
