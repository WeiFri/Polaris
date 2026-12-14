using SmartPCManager.Core;
using Windows.ApplicationModel.DataTransfer;

namespace SmartPCManager.Platform;

/// <summary>WinUI 3 剪贴板（WinRT DataPackage）。</summary>
internal sealed class WinRtClipboard : IUiClipboard
{
    public void SetText(string text)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
