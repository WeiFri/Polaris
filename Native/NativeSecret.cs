using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartPCManager.Native;

/// <summary>
/// Windows 数据保护 API（DPAPI）封装：CryptProtectData / CryptUnprotectData。
///
/// 用途：把 LLM 的 API Key 加密后存进 config.json。
/// 加密结果绑定当前 Windows 用户与当前机器，换一台机器或换一个用户都解不开，
/// 因此即使 config.json 被别人拷走，也拿不到明文密钥。
///
/// 局限要说明白：同一用户下的任何进程都能解密（这是 DPAPI 无熵模式的固有特性），
/// 它防的是"配置文件泄露"，不是"本机已被入侵"。
/// </summary>
public static class NativeSecret
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] plain)
    {
        if (plain == null || plain.Length == 0)
            throw new ArgumentException("待加密内容不能为空", nameof(plain));

        var inBlob = default(DATA_BLOB);
        try
        {
            inBlob.cbData = plain.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plain.Length);
            Marshal.Copy(plain, 0, inBlob.pbData, plain.Length);

            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptProtectData 调用失败");
            }

            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
        }
    }

    public static byte[] Unprotect(byte[] cipher)
    {
        if (cipher == null || cipher.Length == 0)
            throw new ArgumentException("待解密内容不能为空", nameof(cipher));

        var inBlob = default(DATA_BLOB);
        try
        {
            inBlob.cbData = cipher.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptUnprotectData 调用失败");
            }

            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
        }
    }
}

/// <summary>配置里敏感字段的加解密辅助（带前缀，便于识别与兼容旧配置）。</summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";

    /// <summary>加密为可写入 JSON 的字符串；空值返回空串。</summary>
    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(plainText);
        return Prefix + Convert.ToBase64String(NativeSecret.Protect(bytes));
    }

    /// <summary>解密；失败（换机器、换用户、字段损坏）时返回 false，不抛异常。</summary>
    public static bool TryUnprotect(string? stored, out string plainText)
    {
        plainText = string.Empty;
        if (string.IsNullOrEmpty(stored)) return false;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        try
        {
            var cipher = Convert.FromBase64String(stored.Substring(Prefix.Length));
            plainText = Encoding.UTF8.GetString(NativeSecret.Unprotect(cipher));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>界面回显用的脱敏形式（只露首尾各 4 位）。</summary>
    public static string Mask(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return string.Empty;
        if (secret.Length <= 8) return new string('*', secret.Length);
        return secret.Substring(0, 4) + "****" + secret.Substring(secret.Length - 4);
    }
}
