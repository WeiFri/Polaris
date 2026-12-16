using SmartPCManager.Native;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// QoS 限速策略的安全护栏：远端地址必须是一个具体的主机地址，
/// 且系统建出的策略条件必须与请求完全一致，否则一条只打算限制一个网站的策略会限速整机出站流量。
/// </summary>
public class NativeQosSafetyTests
{
    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4/32")]
    [InlineData(" 203.0.113.7 ", "203.0.113.7/32")]
    [InlineData("2001:db8::1", "2001:db8::1/128")]
    [InlineData("10.0.0.0/8", "10.0.0.0/8")]
    [InlineData("not-an-ip", "not-an-ip")]
    public void NormalizeRemotePrefix_把裸地址写成完整前缀(string input, string expected)
    {
        Assert.Equal(expected, NativeQos.NormalizeRemotePrefix(input));
    }

    [Theory]
    [InlineData("1.2.3.4", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("0.0.0.0", false)]          // 未指定地址：可能被当成"任意地址"
    [InlineData("0.0.0.1", false)]          // 0.0.0.0/8
    [InlineData("127.0.0.1", false)]        // 回环
    [InlineData("169.254.1.1", false)]      // 链路本地
    [InlineData("224.0.0.1", false)]        // 组播
    [InlineData("239.255.255.250", false)]  // 组播（SSDP）
    [InlineData("255.255.255.255", false)]  // 广播
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("1.2.3.0/24", false)]       // 只支持单个主机地址
    [InlineData("", false)]
    [InlineData("abc", false)]
    public void IsSafeRemoteAddress_只放行具体的主机地址(string remoteIp, bool expected)
    {
        Assert.Equal(expected, NativeQos.IsSafeRemoteAddress(remoteIp));
    }

    [Theory]
    // 进程规则：只比对应用路径
    [InlineData(@"C:\apps\b.exe", null, @"C:\apps\b.exe", "", true)]
    [InlineData(@"C:\apps\b.exe", null, @"C:\APPS\B.EXE", "", true)]
    [InlineData(@"C:\apps\b.exe", null, "", "", false)]
    [InlineData(@"C:\apps\b.exe", null, @"C:\apps\other.exe", "", false)]
    // 网站规则：只比对远端地址
    [InlineData(null, "1.2.3.4", "", "1.2.3.4/32", true)]
    [InlineData(null, "1.2.3.4", "", "1.2.3.4", true)]
    [InlineData(null, "1.2.3.4", "", "1.2.3.0/24", false)]          // 被系统放宽成网段
    [InlineData(null, "1.2.3.4", "", "0.0.0.0/0", false)]           // 被系统放宽成任意地址
    [InlineData(null, "1.2.3.4", "", "1.2.3.4|5.6.7.8", false)]     // 多值
    [InlineData(null, "1.2.3.4", "", "1.2.3.5/32", false)]          // 地址不符
    [InlineData(null, "1.2.3.4", "", "", false)]                     // 远端条件丢失
    [InlineData(null, "1.2.3.4", @"C:\apps\b.exe", "1.2.3.4/32", false)] // 多了应用条件
    // 不限地址的规则
    [InlineData(null, null, "", "", true)]
    [InlineData(null, null, "", "1.2.3.4/32", false)]
    public void IsConditionMatch_读回的条件必须与请求一致(
        string? expectedAppPath,
        string? expectedRemoteIp,
        string? actualAppPath,
        string? actualRemotePrefix,
        bool expected)
    {
        Assert.Equal(expected, NativeQos.IsConditionMatch(expectedAppPath, expectedRemoteIp, actualAppPath, actualRemotePrefix));
    }

    [Theory]
    [InlineData("Polaris_abc123", "abc123", true)]           // 进程规则：前缀_规则ID
    [InlineData("Polaris_abc123_1", "abc123", true)]         // 网站规则：前缀_规则ID_序号
    [InlineData("Polaris_abc123_16", "abc123", true)]
    [InlineData("SmartPC_abc123", "abc123", true)]           // 旧版本前缀
    [InlineData("SmartPC_abc123_2", "abc123", true)]
    [InlineData("polaris_ABC123_1", "abc123", true)]         // 不区分大小写
    [InlineData("Polaris_abc1234", "abc123", false)]         // 只是前缀相同，不是同一条规则
    [InlineData("Polaris_abc123_1", "abc12", false)]
    [InlineData("Other_abc123", "abc123", false)]            // 不是本程序的策略
    [InlineData("Polaris_abc123", "abc'123", false)]         // 规则 ID 非法（带引号）
    [InlineData("Polaris_abc123", "abc*", false)]            // 规则 ID 非法（带通配符）
    [InlineData("", "abc123", false)]
    public void IsPolicyForRule_按规则ID认策略名(string policyName, string ruleId, bool expected)
    {
        Assert.Equal(expected, NativeQos.IsPolicyForRule(policyName, ruleId));
    }

    [Theory]
    [InlineData("abc'123")]
    [InlineData("abc*")]
    [InlineData("abc;Remove-NetQosPolicy")]
    [InlineData("")]
    public void RemovePoliciesForRule_规则ID非法时不碰系统直接失败(string ruleId)
    {
        // 规则 ID 非法时必须在启动 PowerShell 之前就拒绝，避免把通配符 / 引号带进命令
        var result = NativeQos.RemovePoliciesForRule(ruleId, null, out var removed);

        Assert.False(result.Success);
        Assert.Equal(0, removed);
    }
}
