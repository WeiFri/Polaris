using SmartPCManager.Core;

namespace SmartPCManager.Wpf.Platform;

/// <summary>WPF 剪贴板（System.Windows.Clipboard 的适配）。只能在界面线程调用。</summary>
internal sealed class WpfClipboard : IUiClipboard
{
    public void SetText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            System.Windows.Clipboard.Clear();
            return;
        }

        System.Windows.Clipboard.SetText(text);
    }
}
