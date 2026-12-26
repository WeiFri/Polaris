using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SmartPCManager.Services;
using SmartPCManager.ViewModels;
using SmartPCManager.Wpf.Dialogs;

namespace SmartPCManager.Wpf.Views;

/// <summary>资源限制页：规则管理 + QoS 带宽开关 + 状态刷新。</summary>
public sealed partial class LimiterPage : UserControl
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

        var confirmed = Confirm(
            "删除规则？",
            $"将删除规则「{status.Name}」并立即解除它对进程的限制。引用它的定时任务会失效，请到「定时任务」里删除或重新设置。",
            "删除");

        if (!confirmed) return;

        await _viewModel.RemoveRuleAsync(status.RuleId);
    }

    private async void RemoveAllQos_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = Confirm(
            "移除全部 QoS 策略？",
            "将删除本程序创建的所有限速策略（含旧版本遗留的策略，需要管理员权限），其他程序的 QoS 策略不受影响。",
            "移除");

        if (!confirmed) return;

        await _viewModel.RemoveAllQosAsync();
    }

    private async void ReleaseAll_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = Confirm(
            "解除全部限制？",
            "将清零所有 CPU 速率限制、恢复进程原始优先级与亲和性，并移除本程序创建的全部 QoS 策略（含旧版本遗留的策略，需要管理员权限）。规则本身会保留。",
            "解除");

        if (!confirmed) return;

        await _viewModel.ReleaseAllAsync();
    }

    /// <summary>弹出二次确认框；对话框打不开（例如主窗口正在关闭）时返回 false，不执行任何操作。</summary>
    private bool Confirm(string title, string message, string okText)
    {
        try
        {
            return ConfirmDialog.Show(Window.GetWindow(this), title, message, okText);
        }
        catch (Exception ex)
        {
            _viewModel.ReportStatus($"无法打开确认对话框：{ex.Message}");
            return false;
        }
    }
}
