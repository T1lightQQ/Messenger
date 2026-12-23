using System.Windows;
using Messenger.Client.Views;

namespace Messenger.Client;

/// <summary>
/// Точка входа приложения. Стартового окна нет: вход — <see cref="Views.LoginWindow"/>,
/// после входа открывается окно чата, окно входа закрывается (ТЗ 6.2.5).
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // «Приложение не падает» (ТЗ 6.2.4): неожиданное исключение показывается текстом,
        // а не окно аварийного завершения. Ожидаемые ошибки (вход, сеть) перехватывают
        // сами ViewModel (ТЗ 6.2.3).
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "MiniMessenger", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        new LoginWindow().Show();
    }
}