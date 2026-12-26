using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>系统控制页：会立即生效的操作统一走二次确认对话框。</summary>
public sealed partial class SystemControlPage : Page
{
    private readonly SystemControlViewModel _viewModel = new();

    public SystemControlPage()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Unloaded += (_, _) => _viewModel.Dispose();
    }

    private async void Shutdown_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("shutdown");

    private async void Restart_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("restart");

    private async void Logoff_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("logoff");

    private async void Sleep_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("sleep");

    private async void Hibernate_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("hibernate");

    private async void Lock_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("lock");

    private async Task ConfirmAndRunAsync(string action)
    {
        var title = SystemControlViewModel.ActionText(action);
        var countdown = SystemControlViewModel.SupportsCountdown(action);

        // 锁屏不会丢数据，直接执行。
        // 注销跟随「高危操作二次确认」开关；睡眠/休眠没有倒计时、点了就立刻执行，
        // 所以不管开关怎么设都先问一句，避免用户以为上面填的倒计时对它们也生效。
        var needConfirm = action switch
        {
            "lock" => false,
            "sleep" or "hibernate" => true,
            _ => AppServices.Config?.Current.General.ShowConfirmForDangerous ?? true
        };

        if (needConfirm && !await ConfirmPowerAsync(action, title, countdown)) return;

        await _viewModel.ExecutePowerAsync(action);
    }

    private async Task<bool> ConfirmPowerAsync(string action, string title, bool countdown)
    {
        var seconds = Math.Max(0, _viewModel.CountdownSeconds);

        if (countdown)
        {
            var message = seconds > 0
                ? $"系统将在 {seconds:F0} 秒后{title}，期间可用「取消关机倒计时」撤销。请先保存工作。"
                : $"系统将立即{title}，请先保存工作。";

            return await ShowDialogAsync($"确认{title}？", message, "确定");
        }

        var immediateMessage = action == "logoff"
            ? "注销会关闭当前用户的所有程序，未保存的工作会丢失。"
            : $"当前会话会立刻{title}。这个动作没有倒计时，也不能用「取消关机倒计时」撤销。";

        return await ShowDialogAsync($"确认{title}？", immediateMessage, $"立即{title}");
    }

    private async void RemoveTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not ScheduledTaskItem item) return;

        var confirmed = await ShowDialogAsync(
            "删除定时任务？",
            $"将删除任务「{item.Name}」（{item.ActionText}，{item.Detail}）。",
            "删除");

        if (confirmed) await _viewModel.RemoveTaskAsync(item.Id);
    }

    /// <summary>
    /// 弹出二次确认框，返回用户是否点了主按钮。
    /// 同一个 XamlRoot 同时只能开一个对话框：连点两次时 ShowAsync 会抛异常，这里兜住并提示原因。
    /// 确认框打不开时返回 false：不执行任何操作。
    /// </summary>
    private async Task<bool> ShowDialogAsync(string title, string message, string primaryText)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = message,
                PrimaryButtonText = primaryText,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            _viewModel.ReportStatus($"无法打开确认对话框：{ex.Message}");
            return false;
        }
    }
}
