using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>资源限制页：规则管理 + QoS 带宽开关 + 状态刷新。</summary>
public sealed partial class LimiterPage : Page
{
    private readonly LimiterViewModel _viewModel = new();
    private readonly DispatcherTimer _refreshTimer = new();

    public LimiterPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        // 每 5 秒刷新一次规则运行状态（已挂进程数、QoS 是否生效）
        _refreshTimer.Interval = TimeSpan.FromSeconds(5);
        _refreshTimer.Tick += async (_, _) =>
        {
            try { await _viewModel.RefreshAsync(); }
            catch { /* 刷新失败不影响使用 */ }
        };

        Loaded += async (_, _) =>
        {
            await _viewModel.RefreshAsync();

            try { await _viewModel.Schedule.RefreshAsync(); }
            catch { /* 定时任务读取失败不影响使用 */ }

            _refreshTimer.Start();
        };

        Unloaded += (_, _) => _refreshTimer.Stop();
    }

    private void EditRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is LimiterRuleStatus status)
        {
            _viewModel.BeginEdit(status);
        }
    }

    private async void ToggleRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is LimiterRuleStatus status)
        {
            await _viewModel.ToggleRuleAsync(status.RuleId);
        }
    }

    private async void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not LimiterRuleStatus status) return;

        if (!await ConfirmAsync(
                "删除规则？",
                $"将删除规则「{status.Name}」并立即解除它对进程的限制。引用它的定时任务会失效，请到「定时任务」里删除或重新设置。",
                "删除"))
        {
            return;
        }

        await _viewModel.RemoveRuleAsync(status.RuleId);
    }

    private async void RemoveAllQos_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                "移除全部 QoS 策略？",
                "将删除本程序创建的所有限速策略（含旧版本遗留的策略，需要管理员权限），其他程序的 QoS 策略不受影响。",
                "移除"))
        {
            return;
        }

        await _viewModel.RemoveAllQosAsync();
    }

    private async void ReleaseAll_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                "解除全部限制？",
                "将清零所有 CPU 速率限制、恢复进程原始优先级与亲和性，并移除本程序创建的全部 QoS 策略（含旧版本遗留的策略，需要管理员权限）。规则本身会保留。",
                "解除"))
        {
            return;
        }

        await _viewModel.ReleaseAllAsync();
    }

    /// <summary>
    /// 弹出二次确认框，返回用户是否点了主按钮。
    /// 同一个 XamlRoot 同时只能开一个对话框：连点两次时 ShowAsync 会抛异常，这里兜住并提示原因。
    /// </summary>
    private async Task<bool> ConfirmAsync(string title, string message, string primaryText)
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
