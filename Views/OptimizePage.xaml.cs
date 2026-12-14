using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>优化清理页。</summary>
public sealed partial class OptimizePage : Page
{
    private readonly OptimizeViewModel _viewModel = new();

    public OptimizePage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        // 视图模型不能直接弹对话框，确认逻辑由页面提供
        _viewModel.ConfirmCleanAsync = ConfirmCleanAsync;

        Loaded += async (_, _) =>
        {
            try { await _viewModel.Schedule.RefreshAsync(); }
            catch { /* 定时任务读取失败不影响使用 */ }
        };

        Unloaded += (_, _) => _viewModel.Dispose();
    }

    /// <summary>清理前二次确认；受「设置 → 高危操作二次确认」开关控制。</summary>
    private async Task<bool> ConfirmCleanAsync()
    {
        if (!(AppServices.Config?.Current.General.ShowConfirmForDangerous ?? true)) return true;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认清理？",
            Content = $"将删除已勾选的 {_viewModel.SelectedCount} 个清理项中的文件，删除后无法恢复。",
            PrimaryButtonText = "开始清理",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
