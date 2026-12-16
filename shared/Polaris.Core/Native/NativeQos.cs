using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
/// - ActiveStore：当前生效的策略集，能建、能查、能删，但不持久，重启后消失。
///   个别机器上建出的策略读回时没有条件与限速值，会被下面的读回比对拦下并删除（不会留在后台限速）。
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
    /// <remarks>
    /// 创建后会立刻读回系统实际建出的策略条件并与请求比对：远端地址被系统改写成
    /// 任意地址 / 网段 / 多地址时（只打算限制一个网站的策略会变成限速整机出站流量），
    /// 自动删除该策略并返回失败，不会让误伤整机网络的策略留在后台。
    /// </remarks>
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

        // 0.0.0.0 / :: / 回环 / 链路本地 / 组播地址不能作为限速目标：
        // 它们要么匹配不到真实流量，要么在部分系统上被当成"任意地址"，把整机出站流量限死
        if (!string.IsNullOrWhiteSpace(remoteIp) && !IsSafeRemoteAddress(remoteIp!))
            return new QosResult(false, $"远端地址 {remoteIp} 不能作为限速目标（未指定 / 回环 / 链路本地 / 组播地址）");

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
        var result = RemovePolicies(new[] { policyName }, out var removed);
        existed = result.Success && removed > 0;
        return result;
    }

    /// <summary>
    /// 删除指定的一批策略（两个存储都查；本来就不存在的策略不算失败）。
    /// </summary>
    /// <remarks>
    /// 存储读不出来（权限不足、网络路径不可用）时返回失败，而不是当成"没找到"：
    /// 否则策略还在系统里继续限速，调用方却以为已经解除。
    /// </remarks>
    public static QosResult RemovePolicies(IReadOnlyCollection<string> policyNames, out int removed)
    {
        removed = 0;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");
        if (policyNames.Count == 0) return new QosResult(true, "没有需要移除的策略");

        var names = new List<string>(policyNames.Count);

        foreach (var name in policyNames)
        {
            if (!IsValidPolicyName(name)) return new QosResult(false, $"策略名非法：{name}");
            names.Add(name);
        }

        // 策略名很多时拆成多次调用，避免单条命令行超过 Windows 的长度上限
        const int chunkSize = 200;
        string? error = null;
        var chunks = 0;

        for (var offset = 0; offset < names.Count; offset += chunkSize)
        {
            var clauses = names.Skip(offset).Take(chunkSize).Select(n => $"$_.Name -eq '{Escape(n)}'");
            var result = RemoveByFilter(string.Join(" -or ", clauses), out var count);

            removed += count;
            chunks++;

            if (!result.Success) error ??= result.Message;
        }

        if (error != null) return new QosResult(false, error);
        return new QosResult(true, $"已移除 {removed} 条 QoS 策略");
    }

    /// <summary>
    /// 删除属于某条规则的全部策略：按规则 ID 匹配策略名（<c>Polaris_规则ID</c>、<c>Polaris_规则ID_序号</c>
    /// 以及旧版本前缀 <c>SmartPC_</c>），并把调用方已知的策略名一并带上。
    /// </summary>
    /// <param name="ruleId">规则 ID（与策略名里的片段一致）。</param>
    /// <param name="knownNames">调用方内存里记录的策略名；可为空。</param>
    /// <remarks>
    /// 旧版本或上一次运行留下的策略不在调用方的内存记录里，只按记录删会漏掉——
    /// 结果就是"规则提示不可用，网站却还在被限速，而且应用内解除不掉"。
    /// </remarks>
    public static QosResult RemovePoliciesForRule(string ruleId, IReadOnlyCollection<string>? knownNames, out int removed)
    {
        removed = 0;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");
        if (!IsValidPolicyName(ruleId)) return new QosResult(false, "规则 ID 非法，无法按规则清理策略");

        var clauses = new List<string>();

        foreach (var prefix in new[] { PolicyPrefix, LegacyPolicyPrefix })
        {
            clauses.Add($"$_.Name -eq '{prefix}{ruleId}'");
            clauses.Add($"$_.Name -like '{prefix}{ruleId}_*'");
        }

        if (knownNames != null)
        {
            foreach (var name in knownNames)
            {
                if (IsValidPolicyName(name)) clauses.Add($"$_.Name -eq '{Escape(name)}'");
            }
        }

        return RemoveByFilter(string.Join(" -or ", clauses), out removed);
    }

    /// <summary>
    /// 策略名是否属于指定规则。进程规则是 <c>前缀_规则ID</c>，网站规则是 <c>前缀_规则ID_序号</c>；
    /// 本程序前缀与旧版本前缀都认。
    /// </summary>
    public static bool IsPolicyForRule(string policyName, string ruleId)
    {
        if (string.IsNullOrWhiteSpace(policyName) || !IsValidPolicyName(ruleId)) return false;

        foreach (var prefix in new[] { PolicyPrefix, LegacyPolicyPrefix })
        {
            var head = prefix + ruleId;

            if (policyName.Equals(head, StringComparison.OrdinalIgnoreCase)) return true;
            if (policyName.StartsWith(head + "_", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>列出本程序创建的全部策略名（含旧版本遗留的策略；两个存储都查）。</summary>
    public static IReadOnlyList<string> ListPolicies()
        => TryListPolicies(out var names, out _) ? names : Array.Empty<string>();

    /// <summary>
    /// 列出本程序创建的全部策略名；任一存储读不出来时返回 false 并给出原因
    /// （读不出来就不能下"没有遗留策略"的结论）。
    /// </summary>
    public static bool TryListPolicies(out IReadOnlyList<string> names, out string? error)
    {
        names = Array.Empty<string>();
        error = null;

        var script =
            OutputEncodingPrefix +
            "$ErrorActionPreference='Stop';" +
            "$names = @(); $enumFailed = 0; $enumErr = '';" +
            "foreach ($store in @('', '" + ActiveStoreName + "')) {" +
            "  try {" +
            "    if ($store) { $all = Get-NetQosPolicy -PolicyStore $store -ErrorAction Stop } else { $all = Get-NetQosPolicy -ErrorAction Stop };" +
            "    $names += @($all | Where-Object { " + NameFilter + " } | ForEach-Object { $_.Name })" +
            "  } catch { $enumFailed++; if (-not $enumErr) { $enumErr = (($_.Exception.Message -split '[\\r\\n]+')[0]) } }" +
            "};" +
            "'ENUMFAIL=' + $enumFailed; 'ENUMERR=' + $enumErr;" +
            "$names | Sort-Object -Unique";

        var (exitCode, output, stderr) = Execute(script);
        if (exitCode != 0)
        {
            error = SummarizeError(stderr);
            return false;
        }

        if (ReadCounter(output, "ENUMFAIL=") > 0)
        {
            error = $"无法读取 QoS 策略存储（{ReadValue(output, "ENUMERR=")}），可能还有遗留策略没被发现";
            return false;
        }

        var list = new List<string>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim();

            if (name.Length == 0) continue;
            if (name.StartsWith("ENUMFAIL=", StringComparison.Ordinal)) continue;
            if (name.StartsWith("ENUMERR=", StringComparison.Ordinal)) continue;

            list.Add(name);
        }

        names = list;
        return true;
    }

    /// <summary>删除本程序创建的全部策略（两个存储都清），返回删除数量。</summary>
    public static QosResult RemoveAllPolicies(out int removed) => RemoveByFilter(NameFilter, out removed);

    /// <summary>
    /// 在两个存储里删除名字满足 <paramref name="nameFilter"/> 的全部策略（一次 PowerShell 调用）。
    /// </summary>
    /// <remarks>
    /// 三种失败都如实上报，不混进"成功"里：
    /// 存储读不出来（策略可能还在）、系统拒绝删除、PowerShell 本身执行失败。
    /// </remarks>
    private static QosResult RemoveByFilter(string nameFilter, out int removed)
    {
        removed = 0;

        if (!IsAdministrator) return new QosResult(false, "需要管理员权限才能删除 QoS 策略");

        var script = new StringBuilder();
        script.Append(OutputEncodingPrefix);
        script.Append("$ErrorActionPreference='Stop';");
        script.Append("$removed = 0; $failed = 0; $enumFailed = 0; $enumErr = ''; $removeErr = '';");
        script.Append("foreach ($store in @('', '").Append(ActiveStoreName).Append("')) {");
        script.Append("  $all = $null;");
        script.Append("  try { if ($store) { $all = Get-NetQosPolicy -PolicyStore $store -ErrorAction Stop } else { $all = Get-NetQosPolicy -ErrorAction Stop } }");
        script.Append("  catch { $enumFailed++; if (-not $enumErr) { $enumErr = (($_.Exception.Message -split '[\\r\\n]+')[0]) } };");
        script.Append("  foreach ($p in @($all | Where-Object { ").Append(nameFilter).Append(" })) {");
        script.Append("    try {");
        script.Append("      if ($store) { Remove-NetQosPolicy -Name $p.Name -PolicyStore $store -Confirm:$false -ErrorAction Stop | Out-Null }");
        script.Append("      else { Remove-NetQosPolicy -Name $p.Name -Confirm:$false -ErrorAction Stop | Out-Null };");
        script.Append("      $removed++");
        script.Append("    } catch { $failed++; if (-not $removeErr) { $removeErr = (($_.Exception.Message -split '[\\r\\n]+')[0]) } }");
        script.Append("  }");
        script.Append("};");
        script.Append("'REMOVED=' + $removed; 'FAILED=' + $failed; 'ENUMFAIL=' + $enumFailed; 'ENUMERR=' + $enumErr; 'REMOVEERR=' + $removeErr");

        var (exitCode, output, error) = Execute(script.ToString());

        if (exitCode != 0) return new QosResult(false, SummarizeError(error));

        removed = ReadCounter(output, "REMOVED=");
        var failed = ReadCounter(output, "FAILED=");
        var enumFailed = ReadCounter(output, "ENUMFAIL=");

        if (failed == 0 && enumFailed == 0) return new QosResult(true, $"已移除 {removed} 条 QoS 策略");

        var parts = new List<string> { $"已移除 {removed} 条 QoS 策略" };

        if (failed > 0) parts.Add($"另有 {failed} 条被系统拒绝删除（{ReadValue(output, "REMOVEERR=")}）");
        if (enumFailed > 0) parts.Add($"有 {enumFailed} 个策略存储无法读取，可能仍有策略残留（{ReadValue(output, "ENUMERR=")}）");

        return new QosResult(false, string.Join("，", parts));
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

    /// <summary>
    /// 在指定存储里创建策略；创建前先清掉两个存储里的同名旧策略，
    /// 创建后读回系统实际建出的条件并与请求比对，不符就删除并返回失败。
    /// </summary>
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

        // 远端地址一律显式写成"地址/前缀长度"：裸地址怎么解释由系统决定，
        // 一旦被当成网段或任意地址，一条只打算限制一个网站的策略就会限速整机出站流量
        if (!string.IsNullOrWhiteSpace(remoteIp))
            script.Append(" -IPDstPrefixMatchCondition '").Append(Escape(NormalizeRemotePrefix(remoteIp!))).Append('\'');

        script.Append(" -ThrottleRateActionBitsPerSecond ").Append(bitsPerSecond);

        if (store.Length > 0)
            script.Append(" -PolicyStore '").Append(Escape(store)).Append('\'');

        script.Append(" | Out-Null;");

        // 建完立刻读回实际条件（与创建放在同一次调用里，不额外多启动一次 PowerShell）
        script.Append("$q = $null; try { $q = Get-NetQosPolicy -Name '").Append(name).Append('\'');
        if (store.Length > 0)
            script.Append(" -PolicyStore '").Append(Escape(store)).Append('\'');
        script.Append(" -ErrorAction SilentlyContinue } catch { };");
        script.Append("if (-not $q) { 'MISSING' } else { " +
                      "'DST=' + (@($q.IPDstPrefixMatchCondition) -join '|'); " +
                      "'APP=' + (@($q.AppPathNameMatchCondition) -join '|') }");

        var (exitCode, output, error) = Execute(script.ToString());

        if (exitCode != 0) return new QosResult(false, SummarizeError(error));

        if (!TryReadConditions(output, out var actualApp, out var actualPrefix))
        {
            RemovePolicy(policyName, out _);
            return new QosResult(false, $"策略 {policyName} 创建后无法读回，已删除");
        }

        if (!IsConditionMatch(appPath, remoteIp, actualApp, actualPrefix))
        {
            RemovePolicy(policyName, out _);
            return new QosResult(false,
                $"系统建出的策略条件与请求不符（远端 {DescribeValue(actualPrefix)}，应用 {DescribeValue(actualApp)}），已自动删除");
        }

        return store == ActiveStoreName
            ? new QosResult(true, $"已创建限速策略 {policyName}（临时存储，重启后需重新同步）", store)
            : new QosResult(true, $"已创建限速策略 {policyName}");
    }

    /// <summary>
    /// 把远端地址统一写成"地址/前缀长度"（IPv4 补 /32，IPv6 补 /128）。
    /// 带前缀的输入原样返回。
    /// </summary>
    public static string NormalizeRemotePrefix(string remoteIp)
    {
        var value = remoteIp.Trim();
        if (value.Contains('/')) return value;
        if (!IPAddress.TryParse(value, out var ip)) return value;

        return ip.AddressFamily == AddressFamily.InterNetwork ? value + "/32" : value + "/128";
    }

    /// <summary>
    /// 远端地址能不能作为限速目标。
    /// 未指定地址（0.0.0.0 / ::）、回环、链路本地、组播、广播都不能：
    /// 它们要么匹配不到真实流量，要么在部分系统上被当成"任意地址"，把整机出站流量限死。
    /// 本程序只支持单个主机地址，不接受网段。
    /// </summary>
    public static bool IsSafeRemoteAddress(string remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp)) return false;

        var value = remoteIp.Trim();
        if (value.Contains('/')) return false;
        if (!IPAddress.TryParse(value, out var ip)) return false;

        if (IPAddress.IsLoopback(ip)) return false;
        if (ip.Equals(IPAddress.IPv6Any)) return false;              // ::

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();

            if (bytes[0] == 0) return false;                       // 0.0.0.0/8
            if (bytes[0] == 169 && bytes[1] == 254) return false;  // 链路本地
            if (bytes[0] >= 224) return false;                     // 组播 + 广播

            return true;
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return false;

        if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast) return false;

        var v6 = ip.GetAddressBytes();
        if (v6[0] == 0xFE && (v6[1] & 0xC0) == 0xC0) return false;  // 站点本地 fec0::/10

        return true;
    }

    /// <summary>
    /// 系统实际建出的策略条件是否就是请求的条件（应用路径与远端地址分别比对）。
    /// 读回的远端前缀必须是"请求的那一个地址 + 完整前缀长度"，多值、网段、任意地址都算不符。
    /// </summary>
    public static bool IsConditionMatch(
        string? expectedAppPath,
        string? expectedRemoteIp,
        string? actualAppPath,
        string? actualRemotePrefix)
    {
        var wantApp = NormalizeAppPath(expectedAppPath);
        var gotApp = NormalizeAppPath(actualAppPath);

        if (wantApp == null)
        {
            if (gotApp != null) return false;
        }
        else if (gotApp == null || !string.Equals(wantApp, gotApp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var wantIp = string.IsNullOrWhiteSpace(expectedRemoteIp) ? null : expectedRemoteIp!.Trim();
        var gotPrefix = string.IsNullOrWhiteSpace(actualRemotePrefix) ? null : actualRemotePrefix!.Trim();

        if (wantIp == null) return gotPrefix == null;

        return gotPrefix != null && IsSameSingleHost(wantIp, gotPrefix);
    }

    private static string? NormalizeAppPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var trimmed = value.Trim().Trim('"').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool IsSameSingleHost(string wantIp, string gotPrefix)
    {
        // 多个地址（读回时用 '|' 连接）不是我们要的单机条件
        if (gotPrefix.Contains('|') || gotPrefix.Contains(',')) return false;

        var slash = gotPrefix.IndexOf('/');
        var addressPart = slash >= 0 ? gotPrefix[..slash].Trim() : gotPrefix;
        var lengthPart = slash >= 0 ? gotPrefix[(slash + 1)..].Trim() : null;

        if (!IPAddress.TryParse(wantIp, out var want) || !IPAddress.TryParse(addressPart, out var got)) return false;
        if (!want.Equals(got)) return false;

        if (lengthPart == null) return true;  // 裸地址就是单机

        var full = want.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        return int.TryParse(lengthPart, out var length) && length == full;
    }

    /// <summary>解析读回脚本输出的 DST= / APP= 两行。</summary>
    private static bool TryReadConditions(string output, out string? appPath, out string? remotePrefix)
    {
        appPath = null;
        remotePrefix = null;
        var found = false;

        foreach (var line in output.Split('\n'))
        {
            var text = line.Trim();

            if (text.StartsWith("DST=", StringComparison.Ordinal))
            {
                remotePrefix = text[4..];
                found = true;
            }
            else if (text.StartsWith("APP=", StringComparison.Ordinal))
            {
                appPath = text[4..];
                found = true;
            }
        }

        return found;
    }

    private static string DescribeValue(string? value) => string.IsNullOrWhiteSpace(value) ? "无" : value!;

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

    /// <summary>从脚本输出里读出 "前缀+内容" 形式的一行（取第一行）。</summary>
    private static string ReadValue(string output, string prefix)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)) return trimmed[prefix.Length..].Trim();
        }

        return string.Empty;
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
