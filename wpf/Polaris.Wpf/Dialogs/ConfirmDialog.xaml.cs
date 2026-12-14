using System.Windows;

namespace SmartPCManager.Wpf.Dialogs;

/// <summary>
/// 二次确认对话框（WPF 版对应 WinUI 3 版的 ContentDialog）。
/// 默认按钮是「取消」，避免误触高危操作。
/// </summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog()
    {
        InitializeComponent();
    }

    /// <summary>显示确认框；返回 true 表示用户点了确认。</summary>
    public static bool Show(Window? owner, string title, string message,
        string okText = "确定", string cancelText = "取消")
    {
        var dialog = new ConfirmDialog
        {
            Owner = owner,
            Title = title
        };

        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.OkButton.Content = okText;
        dialog.CancelButton.Content = cancelText;

        return dialog.ShowDialog() == true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
