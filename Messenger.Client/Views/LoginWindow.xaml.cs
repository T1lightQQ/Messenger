using System.Windows;
using System.Windows.Controls;
using Messenger.Client.ViewModels;

namespace Messenger.Client.Views;

/// <summary>
/// Окно входа (ТЗ 6.2.1–6.2.5). Пароль PasswordBox не привязывается через Binding —
/// передаётся во ViewModel из code-behind. После входа открывается окно чата,
/// окно входа закрывается.
/// </summary>
public partial class LoginWindow : Window
{
    private readonly LoginViewModel _viewModel;

    public LoginWindow()
    {
        InitializeComponent();
        _viewModel = new LoginViewModel();
        _viewModel.LoginSucceeded += OnLoginSucceeded;
        DataContext = _viewModel;
    }

    /// <summary>Пароль передаётся во ViewModel из code-behind (ТЗ 6.2.1).</summary>
    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        => _viewModel.Password = ((PasswordBox)sender).Password;

    private void OnLoginSucceeded(LoginResult result)
    {
        // После входа открывается окно чата, окно входа закрывается (ТЗ 6.2.5).
        ChatWindow chat = new(result.Api, result.User, result.Host);
        chat.Show();
        Close();
    }
}