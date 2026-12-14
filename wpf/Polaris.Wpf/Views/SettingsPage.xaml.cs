using System.Windows;
using System.Windows.Controls;
using SmartPCManager.ViewModels;
using SmartPCManager.Wpf.Dialogs;

namespace SmartPCManager.Wpf.Views;

/// <summary>设置页：配置导入/导出/恢复默认（带确认）与通用设置。</summary>
public sealed partial class SettingsPage : UserControl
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

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = ConfirmDialog.Show(
            Window.GetWindow(this),
            "恢复默认配置？",
            "当前所有设置（含定时任务、白名单、自定义清理项）都会被默认值覆盖，建议先导出备份。",
            "恢复默认");

        if (!confirmed) return;

        _viewModel.ResetToDefault();
    }
}
