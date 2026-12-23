using System.Windows;
using Messenger.Client.Views;

namespace Messenger.Client;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "MiniMessenger", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        new LoginWindow().Show();
    }
}