using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Wpf.Views;

/// <summary>云端控制页。</summary>
public sealed partial class CloudPage : UserControl
{
    private readonly CloudViewModel _viewModel = new();

    public CloudPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        // PasswordBox 不支持绑定：加载时保持为空，用户输入时写回视图模型，
        // 保存/清除成功后视图模型会把输入清空（见 OnViewModelPropertyChanged）
        Loaded += (_, _) => ApiKeyBox.Password = string.Empty;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        Unloaded += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CloudViewModel.ApiKeyInput) && _viewModel.ApiKeyInput.Length == 0)
        {
            // 同步清空密码框，避免下次输入时接在旧内容后面
            ApiKeyBox.Password = string.Empty;
        }
    }

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs args)
        => _viewModel.ApiKeyInput = ApiKeyBox.Password;
}
