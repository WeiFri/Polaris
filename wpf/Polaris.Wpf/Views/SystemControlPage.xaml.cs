using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;
using SmartPCManager.Wpf.Dialogs;

namespace SmartPCManager.Wpf.Views;

/// <summary>系统控制页：高危操作统一走二次确认对话框。</summary>
public sealed partial class SystemControlPage : UserControl
{
    private readonly SystemControlViewModel _viewModel = new();

    public SystemControlPage()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Unloaded += (_, _) => _viewModel.Dispose();
    }

    // ---- 高危操作（需确认） ----
    private async void Shutdown_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("shutdown", "关机", requireConfirm: true);

    private async void Restart_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("restart", "重启", requireConfirm: true);

    private async void Logoff_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("logoff", "注销", requireConfirm: true);

    // ---- 低风险操作 ----
    private async void Sleep_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("sleep", "睡眠", requireConfirm: false);

    private async void Hibernate_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("hibernate", "休眠", requireConfirm: false);

    private async void Lock_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("lock", "锁屏", requireConfirm: false);

    private async Task ConfirmAndRunAsync(string action, string title, bool requireConfirm)
    {
        var needConfirm = requireConfirm &&
                          (AppServices.Config?.Current.General.ShowConfirmForDangerous ?? true);

        if (needConfirm)
        {
            var seconds = Math.Max(0, _viewModel.CountdownSeconds);

            var message = seconds > 0
                ? $"系统将在 {seconds:F0} 秒后{title}，期间可用「取消关机倒计时」撤销。请先保存工作。"
                : $"系统将立即{title}，请先保存工作。";

            if (!ConfirmDialog.Show(Window.GetWindow(this), $"确认{title}？", message)) return;
        }

        await _viewModel.ExecutePowerAsync(action);
    }

    private async void RemoveTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ScheduledTaskItem item)
        {
            await _viewModel.RemoveTaskAsync(item.Id);
        }
    }
}
