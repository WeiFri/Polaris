using System;
using System.Runtime.InteropServices;

namespace SmartPCManager.Native;

/// <summary>
/// 视觉效果精简：通过 SystemParametersInfo 关闭/开启动画与 UI 特效。
/// 重要设计取舍：只使用 SPIF_SENDCHANGE（广播生效），不使用 SPIF_UPDATEINIFILE，
/// 因此不会写入注册表，设置为"当前会话生效"，重启后由系统默认配置恢复。
/// </summary>
public static class NativeVisualEffects
{
    public static bool SetReduced(bool reduce, out string error)
    {
        error = string.Empty;
        var flags = NativeMethods.SPIF_SENDCHANGE;
        var ok = true;

        // 1) 菜单/窗口动画
        var anim = new NativeMethods.ANIMATIONINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.ANIMATIONINFO>(),
            iMinAnimate = reduce ? 0 : 1
        };

        var ptr = Marshal.AllocHGlobal(anim.cbSize);
        try
        {
            Marshal.StructureToPtr(anim, ptr, false);
            ok &= NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETANIMATION, (uint)anim.cbSize, ptr, flags);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        // 2) 窗口内容区动画
        ok &= NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETCLIENTAREAANIMATION, reduce ? 0u : 1u, IntPtr.Zero, flags);

        // 3) UI 特效（字体平滑、阴影等）
        ok &= NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETUIEFFECTS, reduce ? 0u : 1u, IntPtr.Zero, flags);

        if (!ok) error = "部分视觉效果参数设置失败（可能需要重启资源管理器后生效）";
        return ok;
    }
}

/// <summary>回收站清空（Shell32）。</summary>
public static class NativeRecycleBin
{
    /// <summary>返回 true 表示已成功清空。</summary>
    public static bool Empty(out string error)
    {
        error = string.Empty;
        var hr = NativeMethods.SHEmptyRecycleBin(
            IntPtr.Zero, null,
            NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND);

        // S_OK = 0；S_FALSE(1) 表示回收站本来就是空的，同样视为成功
        if (hr == 0 || hr == 1) return true;

        error = $"SHEmptyRecycleBin 失败（HRESULT 0x{hr:X8}）";
        return false;
    }

    /// <summary>查询回收站中的文件数量与占用字节数。</summary>
    public static bool Query(out long fileCount, out long totalBytes)
    {
        fileCount = 0;
        totalBytes = 0;

        var info = new NativeMethods.SHQUERYRBINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>()
        };

        var hr = NativeMethods.SHQueryRecycleBin(null, ref info);
        if (hr != 0) return false;

        fileCount = info.i64NumItems;
        totalBytes = info.i64Size;
        return true;
    }
}
