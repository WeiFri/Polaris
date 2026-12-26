using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>设置页：配置导入/导出/恢复默认（带确认）、通用设置与关于信息。</summary>
public sealed partial class SettingsPage : Page
{
    private readonly SettingsViewModel _viewModel = new();

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = _viewModel;
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
        => await _viewModel.ImportAsync();

    private async void Export_Click(object sender, RoutedEventArgs e)
        => await _viewModel.ExportAsync();

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "恢复默认配置？",
                Content = "当前所有设置（含定时任务、白名单、自定义清理项）都会被默认值覆盖，建议先导出备份。",
                PrimaryButtonText = "恢复默认",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex)
        {
            // 同一个 XamlRoot 同时只能开一个对话框：连点两次时 ShowAsync 会抛异常
            _viewModel.ReportStatus($"无法打开确认对话框：{ex.Message}");
            return;
        }

        _viewModel.ResetToDefault();
    }
}
