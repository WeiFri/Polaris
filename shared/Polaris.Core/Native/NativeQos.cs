using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace SmartPCManager.Native;

/// <summary>
/// QoS 策略操作结果。
/// </summary>
/// <param name="Store">
/// 策略实际写入的存储名：<see cref="NativeQos.ActiveStoreName"/> 表示临时存储；
/// null 表示默认（持久）存储，或本次操作不涉及存储。
/// </param>
public sealed record QosResult(bool Success, string Message, string? Store = null);

/// <summary>
/// Windows QoS 策略（NetQos）封装，用于限制**出站**带宽。
///
/// 重要限制（界面与文档都已注明）：
/// - 需要管理员权限；
/// - 策略写入系统 QoS 策略存储，属于"会写系统策略"的操作，因此本功能默认关闭，需用户手动开启；
/// - 只限制出站流量，不限制入站；
/// - 不支持按域名匹配，只能按可执行文件路径或远端 IP 匹配。
///
/// 策略存储（本机实测结论）：
/// - 默认（持久）存储：不传 -PolicyStore 时 cmdlet 写入的位置，策略重启后仍在。
///   但部分机器上系统会拒绝写入（New-NetQosPolicy 返回"拒绝访问"，系统错误 5），
///   个别机器连查询都失败（"找不到网络路径"）。
/// - ActiveStore：当前生效的策略集，能建、能查、能删、确实限速，但不持久，重启后消失。
///
/// 因此创建策略时先试默认存储，被拒绝就改写 ActiveStore，并把成功的存储记下来，
/// 后续创建优先用它，省掉每次都先失败一遍。查询与删除始终覆盖两个存储，
/// 这样无论策略落在哪里、是不是旧版本建的，都能被找到并清掉。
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

    /// <summary>临时策略存储名：立即生效，但不持久，重启后消失。</summary>
    public const string ActiveStoreName = "ActiveStore";

    /// <summary>默认（持久）存储：不传 -PolicyStore 时 cmdlet 用的就是它。</summary>
    private const string DefaultStore = "";

    /// <summary>
    /// 改名前使用的旧前缀。查询与清理时一并匹配，避免旧版本创建的策略变成孤儿、
    /// 在后台继续限速。
    /// </summary>
    private const string LegacyPolicyPrefix = "SmartPC_";

    /// <summary>强制 PowerShell 以 UTF-8 输出，避免中文错误信息在重定向时乱码。</summary>
    private const string OutputEncodingPrefix = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;";

    /// <summary>按前缀筛出本程序（含旧版本）策略的 PowerShell 条件。</summary>
    private const string NameFilter =
        "$_.Name -like '" + PolicyPrefix + "*' -or $_.Name -like '" + LegacyPolicyPrefix + "*'";

    private static readonly object StoreLock = new();

    /// <summary>上一次成功写入的存储；null 表示还没试过。</summary>
    private static string? _preferredStore;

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

        var errors = new List<string>();

        foreach (var store in GetStoreOrder())
        {
            var result = CreateInStore(store, policyName, appPath, remoteIp, bitsPerSecond);

            if (result.Success)
            {
                RememberStore(store);
                return result;
            }

            errors.Add($"{DescribeStore(store)}：{result.Message}");
        }

        return new QosResult(false, $"系统拒绝写入 QoS 策略（{string.Join("；", errors)}）");
    }

    /// <summary>删除指定策略（两个存储都查，不存在时视为成功）。</summary>
    public static QosResult RemovePolicy(string policyName, out bool existed)
    {
        existed = false;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");
        if (!IsValidPolicyName(policyName)) return new QosResult(false, "策略名非法");

        var name = Escape(policyName);

        // 两个存储各查一遍再删：查到才删，删失败单独计数，避免"没删掉却报成功"。
        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            "$removed = 0; $failed = 0;" +
            "try { $p = Get-NetQosPolicy -Name '" + name + "' -ErrorAction SilentlyContinue } catch { $p = $null };" +
            "if ($p) { try { Remove-NetQosPolicy -Name '" + name + "' -Confirm:$false -ErrorAction Stop | Out-Null; $removed++ } catch { $failed++ } };" +
            "try { $p = Get-NetQosPolicy -Name '" + name + "' -PolicyStore '" + ActiveStoreName + "' -ErrorAction SilentlyContinue } catch { $p = $null };" +
            "if ($p) { try { Remove-NetQosPolicy -Name '" + name + "' -PolicyStore '" + ActiveStoreName + "' -Confirm:$false -ErrorAction Stop | Out-Null; $removed++ } catch { $failed++ } };" +
            "if ($failed -gt 0) { 'FAILED' } elseif ($removed -gt 0) { 'EXISTED' } else { 'MISSING' }";

        var (exitCode, output, error) = Execute(script);

        if (exitCode != 0) return new QosResult(false, SummarizeError(error));
        if (output.Contains("FAILED", StringComparison.Ordinal))
            return new QosResult(false, $"系统拒绝删除策略 {policyName}");

        existed = output.Contains("EXISTED", StringComparison.Ordinal);
        return new QosResult(true, existed ? $"已删除策略 {policyName}" : $"策略 {policyName} 不存在");
    }

    /// <summary>列出本程序创建的全部策略名（含旧版本遗留的策略；两个存储都查）。</summary>
    public static IReadOnlyList<string> ListPolicies()
    {
        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            "$names = @();" +
            "try { $names += @(Get-NetQosPolicy -ErrorAction SilentlyContinue | Where-Object { " + NameFilter + " } | ForEach-Object { $_.Name }) } catch { };" +
            "try { $names += @(Get-NetQosPolicy -PolicyStore '" + ActiveStoreName + "' -ErrorAction SilentlyContinue | Where-Object { " + NameFilter + " } | ForEach-Object { $_.Name }) } catch { };" +
            "$names | Sort-Object -Unique";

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

    /// <summary>删除本程序创建的全部策略（两个存储都清），返回删除数量。</summary>
    public static QosResult RemoveAllPolicies(out int removed)
    {
        removed = 0;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");

        // 一次 PowerShell 调用清完两个存储：网站规则可能对应十几条策略，逐条调用会很慢。
        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            "$removed = 0; $failed = 0;" +
            "foreach ($store in @('', '" + ActiveStoreName + "')) {" +
            "  $all = $null;" +
            "  try { if ($store) { $all = Get-NetQosPolicy -PolicyStore $store -ErrorAction SilentlyContinue } else { $all = Get-NetQosPolicy -ErrorAction SilentlyContinue } } catch { };" +
            "  foreach ($p in @($all | Where-Object { " + NameFilter + " })) {" +
            "    try {" +
            "      if ($store) { Remove-NetQosPolicy -Name $p.Name -PolicyStore $store -Confirm:$false -ErrorAction Stop | Out-Null }" +
            "      else { Remove-NetQosPolicy -Name $p.Name -Confirm:$false -ErrorAction Stop | Out-Null };" +
            "      $removed++" +
            "    } catch { $failed++ }" +
            "  }" +
            "};" +
            "'REMOVED=' + $removed; 'FAILED=' + $failed";

        var (exitCode, output, error) = Execute(script);

        if (exitCode != 0) return new QosResult(false, SummarizeError(error));

        removed = ReadCounter(output, "REMOVED=");
        var failed = ReadCounter(output, "FAILED=");

        if (failed > 0)
            return new QosResult(false, $"已移除 {removed} 条 QoS 策略，另有 {failed} 条被系统拒绝删除");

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

    /// <summary>在指定存储里创建策略；创建前先清掉两个存储里的同名旧策略。</summary>
    private static QosResult CreateInStore(
        string store,
        string policyName,
        string? appPath,
        string? remoteIp,
        long bitsPerSecond)
    {
        var name = Escape(policyName);

        var script = new StringBuilder();
        script.Append(OutputEncodingPrefix);
        script.Append("$ErrorActionPreference='Stop';");

        // 同名旧策略先删：避免"已存在"报错，也避免旧策略留在后台继续限速。
        // 清理失败不拦创建（另一个存储可能本来就不让写）。
        script.Append("try { Remove-NetQosPolicy -Name '").Append(name)
            .Append("' -PolicyStore '").Append(ActiveStoreName)
            .Append("' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null } catch { };");
        script.Append("try { Remove-NetQosPolicy -Name '").Append(name)
            .Append("' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null } catch { };");

        script.Append("New-NetQosPolicy -Name '").Append(name).Append('\'');
        script.Append(" -NetworkProfile All");

        if (!string.IsNullOrWhiteSpace(appPath))
            script.Append(" -AppPathNameMatchCondition '").Append(Escape(appPath!)).Append('\'');

        if (!string.IsNullOrWhiteSpace(remoteIp))
            script.Append(" -IPDstPrefixMatchCondition '").Append(Escape(remoteIp!)).Append('\'');

        script.Append(" -ThrottleRateActionBitsPerSecond ").Append(bitsPerSecond);

        if (store.Length > 0)
            script.Append(" -PolicyStore '").Append(Escape(store)).Append('\'');

        script.Append(" | Out-Null;");

        var (exitCode, _, error) = Execute(script.ToString());

        if (exitCode != 0) return new QosResult(false, SummarizeError(error));

        return store == ActiveStoreName
            ? new QosResult(true, $"已创建限速策略 {policyName}（临时存储，重启后需重新同步）", store)
            : new QosResult(true, $"已创建限速策略 {policyName}");
    }

    /// <summary>存储尝试顺序：上次成功的优先，另一个兜底。</summary>
    private static string[] GetStoreOrder()
    {
        lock (StoreLock)
        {
            return _preferredStore == ActiveStoreName
                ? new[] { ActiveStoreName, DefaultStore }
                : new[] { DefaultStore, ActiveStoreName };
        }
    }

    private static void RememberStore(string store)
    {
        lock (StoreLock) _preferredStore = store;
    }

    private static string DescribeStore(string store) => store.Length == 0 ? "默认存储" : store;

    /// <summary>从脚本输出里读出 "前缀+数字" 形式的计数。</summary>
    private static int ReadCounter(string output, string prefix)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(trimmed[prefix.Length..], out var value))
                return value;
        }

        return 0;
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
            if (trimmed.Length == 0) continue;

            trimmed = StripCmdletPrefix(trimmed);
            return trimmed.Length > 200 ? trimmed[..200] + "…" : trimmed;
        }

        return "QoS 策略操作失败";
    }

    /// <summary>错误首行形如 "New-NetQosPolicy : 拒绝访问。"，去掉命令名前缀更好读。</summary>
    private static string StripCmdletPrefix(string line)
    {
        foreach (var cmdlet in new[] { "New-NetQosPolicy", "Remove-NetQosPolicy", "Get-NetQosPolicy" })
        {
            var prefix = cmdlet + " : ";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].Trim();
        }

        return line;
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
