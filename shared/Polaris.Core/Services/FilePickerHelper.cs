using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SmartPCManager.Services;

/// <summary>
/// 文件选择器辅助类。非打包（unpackaged）应用必须显式绑定窗口句柄，
/// 否则会抛出 COM 异常（0x8007007E）。
/// </summary>
public static class FilePickerHelper
{
    public static async Task<string?> PickOpenJsonAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".json");

        Initialize(picker);

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static async Task<string?> PickSaveJsonAsync(string suggestedFileName)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedFileName
        };
        picker.FileTypeChoices.Add("JSON 配置文件", new[] { ".json" });

        Initialize(picker);

        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private static void Initialize(object picker)
    {
        // 窗口句柄由界面工程注入（WinUI 用 WindowNative，WPF 用 WindowInteropHelper）
        var hwnd = AppServices.MainWindowHandle;
        if (hwnd == IntPtr.Zero) return;

        InitializeWithWindow.Initialize(picker, hwnd);
    }
}
