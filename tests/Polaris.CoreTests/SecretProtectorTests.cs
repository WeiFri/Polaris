using SmartPCManager.Native;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// DPAPI 密钥保护：密文格式、往返、失败时绝不泄漏明文、界面脱敏。
/// 这些性质是"配置可以放心上传/备份"的前提。
/// </summary>
public sealed class SecretProtectorTests
{
    [Fact]
    public void Protect_RoundTripsThroughDpapi()
    {
        const string secret = "sk-mock-1234567890";
        var stored = SecretProtector.Protect(secret);

        Assert.StartsWith("dpapi:", stored);
        Assert.DoesNotContain(secret, stored);

        Assert.True(SecretProtector.TryUnprotect(stored, out var plain));
        Assert.Equal(secret, plain);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Protect_EmptyValue_ReturnsEmptyString(string? input)
        => Assert.Equal(string.Empty, SecretProtector.Protect(input));

    [Fact]
    public void Protect_SameInput_ProducesDifferentCiphertexts()
    {
        // DPAPI 每次都用随机会话密钥，两次加密结果不同，但都能解回原文
        var a = SecretProtector.Protect("same-secret");
        var b = SecretProtector.Protect("same-secret");

        Assert.NotEqual(a, b);
        Assert.True(SecretProtector.TryUnprotect(a, out var pa));
        Assert.True(SecretProtector.TryUnprotect(b, out var pb));
        Assert.Equal(pa, pb);
    }

    [Fact]
    public void Protect_HandlesUnicodeAndLongValues()
    {
        var secret = "密钥-🔑-" + new string('x', 4000);
        var stored = SecretProtector.Protect(secret);

        Assert.True(SecretProtector.TryUnprotect(stored, out var plain));
        Assert.Equal(secret, plain);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain-text-without-prefix")]
    [InlineData("DAPI:abc")]            // 前缀大小写敏感
    [InlineData("dpapi:")]
    [InlineData("dpapi:not base64!!")]
    [InlineData("dpapi:AAAA")]          // 合法 base64，但不是 DPAPI 数据块
    public void TryUnprotect_InvalidInput_ReturnsFalseAndNoPlaintext(string? stored)
    {
        Assert.False(SecretProtector.TryUnprotect(stored, out var plain));
        Assert.Equal(string.Empty, plain);
    }

    [Fact]
    public void TryUnprotect_TamperedCiphertext_ReturnsFalse()
    {
        const string secret = "sk-mock-1234567890";
        var stored = SecretProtector.Protect(secret);
        var body = stored["dpapi:".Length..];

        // 翻转中间一个字符：要么 base64 非法，要么 DPAPI 校验失败，两种都必须安全返回 false
        var idx = body.Length / 2;
        var tampered = body[idx] == 'A' ? 'B' : 'A';
        var corrupted = "dpapi:" + body[..idx] + tampered + body[(idx + 1)..];

        Assert.False(SecretProtector.TryUnprotect(corrupted, out var plain));
        Assert.Equal(string.Empty, plain);

        // 原始密文不受影响
        Assert.True(SecretProtector.TryUnprotect(stored, out var original));
        Assert.Equal(secret, original);
    }

    [Theory]
    [InlineData("sk-mock-1234567890", "sk-m****7890")]
    [InlineData("123456789", "1234****6789")]
    [InlineData("12345678", "********")]
    [InlineData("abc", "***")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Mask_ShowsOnlyFirstAndLastFour(string? secret, string expected)
        => Assert.Equal(expected, SecretProtector.Mask(secret));

    [Fact]
    public void Mask_DoesNotLeakMiddleOfSecret()
    {
        var masked = SecretProtector.Mask("sk-mock-1234567890");

        Assert.DoesNotContain("mock", masked);
        Assert.DoesNotContain("12345", masked);
    }
}
