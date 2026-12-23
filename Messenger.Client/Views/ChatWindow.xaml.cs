using System.ComponentModel;
using System.Windows;
using Messenger.Client.ViewModels;
using Messenger.ClientCore;
using Messenger.Shared;

namespace Messenger.Client.Views;

/// <summary>
/// Окно чата (ТЗ 6.2). При закрытии: e.Cancel = true → дождаться ShutdownAsync
/// (закрыть TCP, остановить heartbeat, выполнить logout) → Close() — процесс
/// завершается полностью, иначе он «висит», а сервер узнаёт об уходе только
/// по таймауту (ТЗ 6.2 надёжность.2).
/// </summary>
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

    /// <summary>InitializeAsync перехватывает все исключения сам (ТЗ 6.2.3).</summary>
    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
        => await _viewModel.InitializeAsync();

    private async void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (_shutdownCompleted)
            return;
        e.Cancel = true; // первое закрытие — выполняем полную последовательность завершения
        try { await _viewModel.ShutdownAsync(); }
        catch { /* даже если logout не прошёл — процесс должен завершиться */ }
        _shutdownCompleted = true;
        Close(); // второй проход — уже разрешён
    }
}