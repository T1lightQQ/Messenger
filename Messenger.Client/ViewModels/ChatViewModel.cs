using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Threading;
using Messenger.Client.Commands;
using Messenger.Client.Models;
using Messenger.ClientCore;
using Messenger.Shared;

namespace Messenger.Client.ViewModels;

public sealed class ChatViewModel : INotifyPropertyChanged
{
    private const int ReconnectDelayMs = 3000;

    private static readonly TimeSpan SyncUsersInterval = TimeSpan.FromSeconds(5);

    private readonly ApiClient _api;
    private readonly string _host;
    private readonly int _selfId;
    private readonly Dispatcher _dispatcher;

    private ChatConnection? _connection;
    private PresenceHeartbeat? _heartbeat;
    private DispatcherTimer? _syncTimer;
    private bool _isShuttingDown;
    private CancellationTokenSource? _reconnectCts;

    private ConversationItem? _selectedConversation;
    private string _inputText = "";
    private string _connectionStatus = "Подключение к серверу...";
    private string _errorText = "";

    public ObservableCollection<ConversationItem> Conversations { get; } = new();
    public ObservableCollection<MessageItem> Messages { get; } = new();

    public ConversationItem? SelectedConversation
    {
        get => _selectedConversation;
        set
        {
            if (SetField(ref _selectedConversation, value) && value != null)
                _ = LoadHistoryAsync(value);
        }
    }

    public string InputText { get => _inputText; set => SetField(ref _inputText, value); }

    public string ConnectionStatus { get => _connectionStatus; set => SetField(ref _connectionStatus, value); }

    public string ErrorText { get => _errorText; set => SetField(ref _errorText, value); }

    public AsyncRelayCommand SendCommand { get; }

    public ChatViewModel(ApiClient api, UserDto self, string host)
    {
        _api = api;
        _host = host;
        _selfId = self.Id;
        _dispatcher = Dispatcher.CurrentDispatcher;
        SendCommand = new AsyncRelayCommand(SendAsync);
    }

    public async Task InitializeAsync()
    {
        _heartbeat = new PresenceHeartbeat(_host, _api.Token!);
        _heartbeat.Start();

        try { await LoadUsersAsync(); }
        catch (Exception ex) { SetStatusOnUi($"Не удалось загрузить список пользователей: {ex.Message}"); }

        _syncTimer = new DispatcherTimer { Interval = SyncUsersInterval };
        _syncTimer.Tick += (_, _) => _ = SyncUsersAsync();
        _syncTimer.Start();

        _reconnectCts = new CancellationTokenSource();
        Log("supervisor: started");
        _ = RunConnectionSupervisorAsync(_reconnectCts.Token);
    }

    public async Task ShutdownAsync()
    {
        _isShuttingDown = true;
        _reconnectCts?.Cancel();
        _syncTimer?.Stop();
        _syncTimer = null;
        _connection?.Dispose();
        if (_heartbeat != null)
        {
            _heartbeat.Stop();
            _heartbeat.Dispose();
            _heartbeat = null;
        }
        try { await _api.LogoutAsync(); }
        catch (Exception) {  }
        _api.Dispose();
    }

    private async Task LoadUsersAsync()
    {
        List<UserDto> users = await _api.GetUsersAsync();
        _ = _dispatcher.InvokeAsync(() =>
        {
            Conversations.Clear();
            Messages.Clear();
            ConversationItem common = new(true, null, "Общий чат");
            Conversations.Add(common);
            foreach (UserDto user in users.Where(u => u.Id != _selfId).OrderBy(u => u.UserName, StringComparer.Ordinal))
                Conversations.Add(new ConversationItem(false, user.Id, user.UserName) { IsOnline = user.IsOnline });
            SelectedConversation = common;
        });
    }

    private async Task SyncUsersAsync()
    {
        if (_isShuttingDown)
            return;
        try
        {
            List<UserDto> users = await _api.GetUsersAsync();
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (_isShuttingDown)
                    return;
                foreach (UserDto user in users.Where(u => u.Id != _selfId))
                {
                    ConversationItem? existing = Conversations.FirstOrDefault(c => c.UserId == user.Id);
                    if (existing == null)
                        Conversations.Add(new ConversationItem(false, user.Id, user.UserName) { IsOnline = user.IsOnline });
                    else
                        existing.IsOnline = user.IsOnline;
                }
            });
        }
        catch (Exception)
        {
        }
    }

    private async Task ConnectCoreAsync()
    {
        _connection?.Dispose();
        _connection = null;
        ChatConnection connection = await ChatConnection.ConnectAsync(_host, Protocol.TcpPort, _api.Token!);
        _connection = connection;
        connection.MessageReceived += OnMessageReceived;
        connection.PresenceChanged += OnPresenceChanged;
        connection.Disconnected += OnDisconnected;
        SetStatusOnUi("Подключено к серверу");
    }

    private async Task RunConnectionSupervisorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_isShuttingDown)
        {
            if (_connection is { IsConnected: true })
            {
                if (!await DelayAsync(ReconnectDelayMs, ct))
                    break;
                continue;
            }

            try
            {
                await ConnectCoreAsync();
                await ReloadHistoryAsync();
                Log("reconnect: ok");
            }
            catch (Exception ex)
            {
                Log($"reconnect: fail: {ex.Message}");
                if (ct.IsCancellationRequested || _isShuttingDown)
                    break;
                SetStatusOnUi($"Сервер недоступен. Переподключение каждые {ReconnectDelayMs / 1000} секунды... ({ex.Message})");
            }

            if (!await DelayAsync(ReconnectDelayMs, ct))
                break;
        }
    }

    private static async Task<bool> DelayAsync(int milliseconds, CancellationToken ct)
    {
        try { await Task.Delay(milliseconds, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniMessenger");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "client.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch (Exception) {  }
    }

    private async Task ReloadHistoryAsync()
    {
        ConversationItem? current = _selectedConversation;
        if (current != null)
            await LoadHistoryCoreAsync(current);
    }

    private void OnDisconnected(string? reason)
    {
        Log($"disconnect: {reason}");
        _dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown)
                return;
            ConnectionStatus = $"Соединение потеряно ({reason}). Переподключение через {ReconnectDelayMs / 1000} секунды...";
        });
    }

    private void OnMessageReceived(MessageDto message)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown)
                return;

            ConversationItem? target = message.RecipientId == null
                ? Conversations.FirstOrDefault(c => c.IsCommon)
                : Conversations.FirstOrDefault(c => c.UserId ==
                    (message.SenderId == _selfId ? message.RecipientId : message.SenderId));
            if (target == null && message.RecipientId != null && message.SenderId != _selfId)
            {
                target = new ConversationItem(false, message.SenderId, message.SenderName) { IsOnline = true };
                Conversations.Add(target);
            }
            if (target == null)
                return;

            if (ReferenceEquals(target, _selectedConversation))
            {
                if (!Messages.Any(m => m.Id == message.Id))
                    Messages.Add(MessageItem.FromDto(message, _selfId));
            }
            else
            {
                target.UnreadCount++;
            }
        });
    }

    private void OnPresenceChanged(PresenceInfo presence)
    {
        _dispatcher.InvokeAsync(() =>
        {
            ConversationItem? conversation = Conversations.FirstOrDefault(c => c.UserId == presence.UserId);
            if (conversation != null)
                conversation.IsOnline = presence.IsOnline;
        });
    }

    private async Task LoadHistoryAsync(ConversationItem conversation)
    {
        conversation.UnreadCount = 0;
        await LoadHistoryCoreAsync(conversation);
    }

    private async Task LoadHistoryCoreAsync(ConversationItem conversation)
    {
        try
        {
            List<MessageDto> history = conversation.IsCommon
                ? await _api.GetHistoryAsync()
                : await _api.GetHistoryAsync(withUserId: conversation.UserId);
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_selectedConversation, conversation))
                    return;
                Messages.Clear();
                foreach (MessageDto message in history)
                    Messages.Add(MessageItem.FromDto(message, _selfId));
                ErrorText = "";
            });
        }
        catch (Exception ex)
        {
            SetStatusOnUi($"Не удалось загрузить историю: {ex.Message}");
        }
    }

    // Отправка сообщения
    private async Task SendAsync()
    {
        ConversationItem? conversation = SelectedConversation;
        ChatConnection? connection = _connection;
        if (connection == null || !connection.IsConnected)
        {
            ErrorText = "Нет соединения с сервером — сообщение не отправлено";
            return;
        }

        try
        {
            int? recipientId = conversation != null && !conversation.IsCommon ? conversation.UserId : null;
            await connection.SendMessageAsync(new SendMessageRequest(recipientId, InputText));
            InputText = "";
            ErrorText = "";
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
    }

    private void SetStatusOnUi(string status) => _dispatcher.InvokeAsync(() => ConnectionStatus = status);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
