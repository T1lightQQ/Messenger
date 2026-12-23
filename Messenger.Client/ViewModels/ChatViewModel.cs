using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Messenger.Client.Commands;
using Messenger.Client.Models;
using Messenger.ClientCore;
using Messenger.Shared;

namespace Messenger.Client.ViewModels;

/// <summary>
/// Модель окна чата (ТЗ 6.2, занятие 7 шаги 3–4): слева «Общий чат» и пользователи
/// с индикаторами «в сети»; справа лента выбранного разговора (автор, время в местном
/// часовом поясе, свои сообщения визуально отличаются); при выборе разговора — история
/// по HTTP; отправка по TCP (кнопка/Enter); входящие сообщения и статусы — только через
/// Dispatcher; счётчик непрочитанных у неактивных разговоров; строка состояния связи;
/// переподключение раз в 3 секунды + перезагрузка истории; корректное завершение
/// (ShutdownAsync). Никаких блокирующих ожиданий в UI-коде (ТЗ 6.2.3).
/// </summary>
public sealed class ChatViewModel : INotifyPropertyChanged
{
    /// <summary>Интервал переподключения (ТЗ 6.2 надёжность.1: раз в 3 секунды).</summary>
    private const int ReconnectDelayMs = 3000;

    /// <summary>Интервал синхронизации списка пользователей (новые онлайн-пользователи).</summary>
    private static readonly TimeSpan SyncUsersInterval = TimeSpan.FromSeconds(5);

    private readonly ApiClient _api;
    private readonly string _host;
    private readonly int _selfId;
    private readonly Dispatcher _dispatcher;

    private ChatConnection? _connection;
    private PresenceHeartbeat? _heartbeat;
    private DispatcherTimer? _syncTimer;
    private bool _isShuttingDown;
    private bool _reconnecting;

    private ConversationItem? _selectedConversation;
    private string _inputText = "";
    private string _connectionStatus = "Подключение к серверу...";
    private string _errorText = "";

    public ObservableCollection<ConversationItem> Conversations { get; } = new();
    public ObservableCollection<MessageItem> Messages { get; } = new();

    /// <summary>При выборе разговора загружается история по HTTP (ТЗ 6.2.3).</summary>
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

    /// <summary>Строка состояния: есть ли связь с сервером (ТЗ 6.2.8).</summary>
    public string ConnectionStatus { get => _connectionStatus; set => SetField(ref _connectionStatus, value); }

    /// <summary>Ошибка отправки — текстом в окне, приложение не падает (принцип ТЗ 6.2.4).</summary>
    public string ErrorText { get => _errorText; set => SetField(ref _errorText, value); }

    public AsyncRelayCommand SendCommand { get; }

    public ChatViewModel(ApiClient api, UserDto self, string host)
    {
        _api = api;
        _host = host;
        _selfId = self.Id;
        _dispatcher = Dispatcher.CurrentDispatcher; // модель создаётся в UI-потоке
        SendCommand = new AsyncRelayCommand(SendAsync);
    }

    /// <summary>
    /// Инициализация окна (из события Loaded): список пользователей, heartbeat,
    /// первое подключение. Все исключения перехватываются сами — обработчик async void
    /// не должен ронять приложение (ТЗ 6.2.3).
    /// </summary>
    public async Task InitializeAsync()
    {
        // Присутствие не зависит от TCP (ТЗ 4.4): heartbeat работает до завершения.
        _heartbeat = new PresenceHeartbeat(_host, _api.Token!);
        _heartbeat.Start();

        try { await LoadUsersAsync(); }
        catch (Exception ex) { SetStatusOnUi($"Не удалось загрузить список пользователей: {ex.Message}"); }

        // Периодическая синхронизация списка пользователей: новые зарегистрировавшиеся
        // пользователи должны появляться в списке диалогов у уже вошедших (иначе их личный
        // пакет терялся — см. OnMessageReceived). Недеструктивная: только добавляет
        // отсутствующих и обновляет «в сети», не трогая выбор и непрочитанные.
        _syncTimer = new DispatcherTimer { Interval = SyncUsersInterval };
        _syncTimer.Tick += (_, _) => _ = SyncUsersAsync();
        _syncTimer.Start();

        _ = ConnectWithReconnectAsync();
    }

    /// <summary>
    /// Завершение работы окна (ТЗ 6.2 надёжность.2): закрыть TCP, остановить heartbeat,
    /// выполнить logout — процесс завершается полностью, и сервер узнаёт об уходе сразу,
    /// а не по таймауту.
    /// </summary>
    public async Task ShutdownAsync()
    {
        _isShuttingDown = true;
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
        catch (Exception) { /* best effort: процесс всё равно завершится */ }
        _api.Dispose();
    }

    private async Task LoadUsersAsync()
    {
        List<UserDto> users = await _api.GetUsersAsync();
        _ = _dispatcher.InvokeAsync(() =>
        {
            // «Общий чат» всегда первый; себя в списке диалогов нет (ТЗ 6.2.1).
            Conversations.Clear();
            Messages.Clear();
            ConversationItem common = new(true, null, "Общий чат");
            Conversations.Add(common);
            foreach (UserDto user in users.Where(u => u.Id != _selfId).OrderBy(u => u.UserName, StringComparer.Ordinal))
                Conversations.Add(new ConversationItem(false, user.Id, user.UserName) { IsOnline = user.IsOnline });
            SelectedConversation = common; // история загрузится при выборе
        });
    }

    /// <summary>
    /// Недеструктивная синхронизация списка диалогов с сервером: добавляет пользователей,
    /// появившихся после начальной загрузки, и обновляет их статус «в сети». Выбор разговора,
    /// лента и счётчики непрочитанных не сбрасываются (в отличие от начальной LoadUsersAsync).
    /// </summary>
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
            // Сервер недоступен — синхронизация best effort; о связи скажет статус.
        }
    }

    private async Task ConnectWithReconnectAsync()
    {
        try
        {
            await ConnectCoreAsync();
            return;
        }
        catch (Exception ex)
        {
            SetStatusOnUi($"Соединение не установлено ({ex.Message}). Переподключение каждые {ReconnectDelayMs / 1000} секунды...");
        }
        await RunReconnectAsync();
    }

    private async Task ConnectCoreAsync()
    {
        _connection?.Dispose();
        ChatConnection connection = await ChatConnection.ConnectAsync(_host, Protocol.TcpPort, _api.Token!);
        connection.MessageReceived += OnMessageReceived;
        connection.PresenceChanged += OnPresenceChanged;
        connection.Disconnected += OnDisconnected;
        _connection = connection;
        SetStatusOnUi("Подключено к серверу");
    }

    /// <summary>
    /// Автоматическое переподключение раз в 3 секунды; после восстановления —
    /// перезагрузка истории: пока клиента не было, могли прийти сообщения (ТЗ 6.2 надёжность.1).
    /// </summary>
    private async Task RunReconnectAsync()
    {
        if (_reconnecting)
            return;
        _reconnecting = true;
        try
        {
            while (!_isShuttingDown)
            {
                await Task.Delay(ReconnectDelayMs);
                if (_isShuttingDown)
                    return;
                try
                {
                    await ConnectCoreAsync();
                    await ReloadHistoryAsync();
                    return;
                }
                catch (Exception)
                {
                    SetStatusOnUi($"Сервер недоступен. Переподключение каждые {ReconnectDelayMs / 1000} секунды...");
                }
            }
        }
        finally { _reconnecting = false; }
    }

    private async Task ReloadHistoryAsync()
    {
        ConversationItem? current = _selectedConversation;
        if (current != null)
            await LoadHistoryCoreAsync(current);
    }

    private void OnDisconnected(string? reason)
    {
        // Событие из задачи чтения — обновление только через Dispatcher (ТЗ 6.2.6).
        _dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown)
                return;
            ConnectionStatus = $"Соединение потеряно ({reason}). Переподключение через {ReconnectDelayMs / 1000} секунды...";
            _ = RunReconnectAsync();
        });
    }

    private void OnMessageReceived(MessageDto message)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown)
                return;

            // Разговор-цель: общий — «Общий чат»; личный — диалог с собеседником
            // (своё сообщение — с получателем, входящее — с отправителем).
            ConversationItem? target = message.RecipientId == null
                ? Conversations.FirstOrDefault(c => c.IsCommon)
                : Conversations.FirstOrDefault(c => c.UserId ==
                    (message.SenderId == _selfId ? message.RecipientId : message.SenderId));
            if (target == null && message.RecipientId != null && message.SenderId != _selfId)
            {
                // Личное сообщение от пользователя, зарегистрировавшегося после начальной
                // загрузки списка: создаём диалог по данным пакета (SenderName), чтобы
                // сообщение не потерялось и собеседник появился в списке диалогов.
                target = new ConversationItem(false, message.SenderId, message.SenderName) { IsOnline = true };
                Conversations.Add(target);
            }
            if (target == null)
                return;

            if (ReferenceEquals(target, _selectedConversation))
            {
                // Защита от дублей по Id (история + TCP, ТЗ 6.2.5): своё сообщение при отправке
                // не добавляется — ждём пакет message от сервера с id и sentAt из БД.
                if (!Messages.Any(m => m.Id == message.Id))
                    Messages.Add(MessageItem.FromDto(message, _selfId));
            }
            else
            {
                target.UnreadCount++; // счётчик непрочитанных у неактивных разговоров (ТЗ 6.2.7)
            }
        });
    }

    private void OnPresenceChanged(PresenceInfo presence)
    {
        _dispatcher.InvokeAsync(() =>
        {
            ConversationItem? conversation = Conversations.FirstOrDefault(c => c.UserId == presence.UserId);
            if (conversation != null)
                conversation.IsOnline = presence.IsOnline; // статусы — через Dispatcher (ТЗ 6.2.6)
        });
    }

    private async Task LoadHistoryAsync(ConversationItem conversation)
    {
        conversation.UnreadCount = 0; // выбранный разговор «прочитан» (ТЗ 6.2.7)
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
                    return; // пользователь уже переключился на другой разговор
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
            // Отправка по TCP (ТЗ 6.2.4): своё сообщение при отправке не добавляется —
            // ждём пакет message от сервера с id и sentAt (ТЗ 6.2.5).
            int? recipientId = conversation != null && !conversation.IsCommon ? conversation.UserId : null;
            await connection.SendMessageAsync(new SendMessageRequest(recipientId, InputText));
            InputText = "";
            ErrorText = "";
        }
        catch (Exception ex)
        {
            // Локальная валидация (пустой/слишком длинный текст) или ошибка записи —
            // текстом в окне, приложение не падает.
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