using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Messenger.Client.ViewModels;
using Messenger.ClientCore;
using Messenger.Shared;

namespace Messenger.Client.Views;

public partial class ChatWindow : Window
{
    private readonly ChatViewModel _viewModel;
    private bool _shutdownCompleted;

    public ChatWindow(ApiClient api, UserDto self, string host)
    {
        InitializeComponent();
        _viewModel = new ChatViewModel(api, self, host);
        DataContext = _viewModel;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
        => await _viewModel.InitializeAsync();

    private async void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        _shutdownCompleted = true;
        e.Cancel = true;

        try { await _viewModel.ShutdownAsync(); }
        catch {  }

        _ = Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background);
    }
}