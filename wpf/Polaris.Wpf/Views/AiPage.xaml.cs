using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>AI 诊断与修复页。</summary>
public sealed partial class AiPage : UserControl
{
    private readonly AiViewModel _viewModel = new();

    public AiPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        Unloaded += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
        };
    }

    /// <summary>PasswordBox 不支持绑定：只在用户输入时写回视图模型，页面不主动回填明文密钥。</summary>
    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs args)
        => _viewModel.ApiKeyInput = ApiKeyBox.Password;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 保存成功后视图模型会把输入清空，这里同步清空密码框，
        // 否则下次输入的新密钥会接在旧内容后面，变成一个错误的密钥。
        if (e.PropertyName == nameof(AiViewModel.ApiKeyInput) && _viewModel.ApiKeyInput.Length == 0)
            ApiKeyBox.Password = string.Empty;
    }
}
