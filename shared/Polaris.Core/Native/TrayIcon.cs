using System;
using System.Runtime.InteropServices;

namespace SmartPCManager.Native;

/// <summary>
/// 系统托盘（通知区域）图标：WinUI 3 版与 WPF 版共用同一份实现。
///
/// WinUI 3 与 WPF 都没有内置托盘组件，这里直接用 Win32 的 Shell_NotifyIcon：
/// 在界面线程上建一个只收消息的隐藏窗口，图标事件以窗口消息的形式回到界面线程，
/// 因此回调里可以直接操作窗口，不需要额外切线程。
///
/// 行为：
///   · 左键单击 / 双击图标 → <see cref="ShowRequested"/>
///   · 右键图标 → 弹出菜单「显示主窗口」「退出 Polaris」
///
/// 必须在界面线程上创建与销毁（两个版本的界面线程都有消息循环）。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const string WindowClassName = "Polaris.TrayWindow";
    private const int CallbackMessage = (int)NativeMethods.WM_USER + 1;
    private const int IconId = 1;
    private const int CommandShow = 1;
    private const int CommandExit = 2;

    // 必须一直持有委托引用，否则 GC 回收后窗口回调会直接崩溃
    private readonly NativeMethods.WndProc _wndProc;

    private IntPtr _hwnd;
    private IntPtr _icon;
    private bool _ownsIcon;
    private bool _disposed;

    /// <summary>用户要求显示主窗口（界面线程）。</summary>
    public event Action? ShowRequested;

    /// <summary>用户要求退出程序（界面线程）。</summary>
    public event Action? ExitRequested;

    /// <param name="tooltip">鼠标悬停提示，最长 127 个字符，超出部分自动截断。</param>
    /// <param name="iconPath">图标文件（.ico）路径；为空或加载失败时用系统默认应用图标。</param>
    public TrayIcon(string tooltip, string? iconPath)
    {
        _wndProc = WndProc;

        var hInstance = NativeMethods.GetModuleHandle(null);

        var windowClass = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = WindowClassName
        };

        // 同一进程里窗口类只需注册一次；重复注册返回 0（ERROR_CLASS_ALREADY_EXISTS），可以忽略
        NativeMethods.RegisterClassEx(ref windowClass);

        _hwnd = NativeMethods.CreateWindowEx(
            0, WindowClassName, string.Empty, 0,
            0, 0, 0, 0,
            NativeMethods.HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"创建托盘消息窗口失败（错误码 {Marshal.GetLastWin32Error()}）");
        }

        LoadIcon(iconPath);

        var data = CreateIconData(tooltip);

        if (!NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref data))
        {
            Cleanup();
            throw new InvalidOperationException("注册托盘图标失败");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            var data = CreateIconData(string.Empty);
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref data);
        }

        Cleanup();
    }

    private void LoadIcon(string? iconPath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            var width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
            var height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSMICON);

            // 先按托盘尺寸取；文件里没有这个尺寸的图层时再按系统默认尺寸取一次
            _icon = NativeMethods.LoadImage(
                IntPtr.Zero, iconPath!, NativeMethods.IMAGE_ICON, width, height, NativeMethods.LR_LOADFROMFILE);

            if (_icon == IntPtr.Zero)
            {
                _icon = NativeMethods.LoadImage(
                    IntPtr.Zero, iconPath!, NativeMethods.IMAGE_ICON, 0, 0,
                    NativeMethods.LR_LOADFROMFILE | NativeMethods.LR_DEFAULTSIZE);
            }

            _ownsIcon = _icon != IntPtr.Zero;
        }

        if (_icon == IntPtr.Zero)
        {
            _icon = NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION);
            _ownsIcon = false;
        }
    }

    private NativeMethods.NOTIFYICONDATA CreateIconData(string tooltip)
    {
        var tip = tooltip ?? string.Empty;
        if (tip.Length > 127) tip = tip[..127];

        return new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = IconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            szTip = tip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == CallbackMessage)
        {
            // 默认版本（未设置 NOTIFYICON_VERSION_4）下，lParam 就是鼠标消息，wParam 是图标 ID
            var code = (uint)(lParam.ToInt64() & 0xFFFF);

            switch (code)
            {
                case NativeMethods.WM_LBUTTONUP:
                case NativeMethods.WM_LBUTTONDBLCLK:
                    ShowRequested?.Invoke();
                    break;

                case NativeMethods.WM_RBUTTONUP:
                    ShowContextMenu();
                    break;
            }

            return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (IntPtr)CommandShow, "显示主窗口");
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, IntPtr.Zero, string.Empty);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (IntPtr)CommandExit, "退出 Polaris");

            // 必须先把消息窗口设成前台窗口，否则菜单弹出后点别处不会自动消失
            NativeMethods.SetForegroundWindow(_hwnd);
            NativeMethods.GetCursorPos(out var point);

            var command = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                point.X,
                point.Y,
                0,
                _hwnd,
                IntPtr.Zero);

            if (command == CommandShow)
            {
                ShowRequested?.Invoke();
            }
            else if (command == CommandExit)
            {
                ExitRequested?.Invoke();
            }
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
            NativeMethods.PostMessage(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void Cleanup()
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_ownsIcon && _icon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_icon);
        }

        _icon = IntPtr.Zero;
        _ownsIcon = false;

        NativeMethods.UnregisterClass(WindowClassName, NativeMethods.GetModuleHandle(null));
    }
}
