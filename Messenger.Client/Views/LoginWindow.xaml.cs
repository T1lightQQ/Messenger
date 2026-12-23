using System.Windows;
using System.Windows.Controls;
using Messenger.Client.ViewModels;

namespace Messenger.Client.Views;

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

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        => _viewModel.Password = ((PasswordBox)sender).Password;

    private void OnLoginSucceeded(LoginResult result)
    {
        ChatWindow chat = new(result.Api, result.User, result.Host);
        chat.Show();
        Close();
    }
}