using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPCManager.ViewModels;

namespace SmartPCManager.Views;

/// <summary>AI 诊断与修复页。</summary>
public sealed partial class AiPage : Page
{
    private readonly AiViewModel _viewModel = new();

    public AiPage()
    {
        InitializeComponent();
        DataContext = _viewModel;

        Unloaded += (_, _) => _viewModel.Dispose();
    }

    /// <summary>PasswordBox 不支持绑定：只在用户输入时写回视图模型，页面不主动回填明文密钥。</summary>
    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs args)
        => _viewModel.ApiKeyInput = ApiKeyBox.Password;
}
