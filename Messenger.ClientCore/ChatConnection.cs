using System.Net.Sockets;
using System.Text.Json;
using Messenger.Shared;

namespace Messenger.ClientCore;

/// <summary>Данные presence-пакета: {"userId","userName","isOnline"} (ТЗ 4.3, 4.4).</summary>
public sealed record PresenceInfo(int UserId, string UserName, bool IsOnline);

/// <summary>
/// TCP-соединение с сервером (ТЗ 6.1, 4.3): ConnectAsync(host, port, token) — auth → auth_ok;
/// фоновое чтение сокета; события MessageReceived, PresenceChanged, Disconnected;
/// SendMessageAsync; ping раз в 15 секунд. ViewModel работает с понятными методами и событиями,
/// не зная про кадры и сокеты (ТЗ 6.1).
/// </summary>
public sealed class ChatConnection : IDisposable
{
    /// <summary>Интервал ping клиента (ТЗ 6.1: «ping раз в 15 секунд»).</summary>
    public const int PingIntervalSeconds = 15;

    /// <summary>Максимальная длина сообщения (ТЗ 4.1: 1–2000 символов).</summary>
    public const int MaxTextLength = 2000;

    private const int ConnectTimeoutMs = 5000;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveTask;
    private Task? _pingTask;
    private int _connected; // 0/1 через Interlocked: Disconnected срабатывает ровно один раз

    /// <summary>Пришло сообщение (в т.ч. своё — как подтверждение с id и sentAt, ТЗ 4.3).</summary>
    public event Action<MessageDto>? MessageReceived;

    /// <summary>Изменился статус пользователя (вошёл/вышел, ТЗ 4.4).</summary>
    public event Action<PresenceInfo>? PresenceChanged;

    /// <summary>Соединение потеряно (неожиданно): текст — для строки состояния (ТЗ 6.2).
    /// При намеренном Close/Dispose не срабатывает: приложение закрывается штатно.</summary>
    public event Action<string?>? Disconnected;

    /// <summary>Свои данные из auth_ok (UserDto): нужны для «своих сообщений» и защиты от дублей (ТЗ 6.2).</summary>
    public UserDto? Self { get; private set; }

    public bool IsConnected => Volatile.Read(ref _connected) == 1;

    private ChatConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    public static async Task<ChatConnection> ConnectAsync(string host, int port, string token, CancellationToken ct = default)
    {
        TcpClient client = new();
        try
        {
            await client.ConnectAsync(host, port, ct);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or ObjectDisposedException)
        {
            client.Close();
            throw new InvalidOperationException($"Сервер недоступен ({host}:{port}): {ex.Message}");
        }

        ChatConnection connection = new(client);
        try
        {
            await connection.SendRawAsync(Packet.Create("auth", new { token }));

            // Ответ на auth — не позже 5 секунд (занятие 7: ConnectAsync — auth → auth_ok).
            Task<string?> read = FrameIO.ReadFrameAsync(connection._stream);
            Task winner = await Task.WhenAny(read, Task.Delay(ConnectTimeoutMs, CancellationToken.None));
            if (winner != read)
                throw new InvalidOperationException("Сервер не ответил на auth за 5 секунд");
            string? frame = await read;
            if (frame == null)
                throw new InvalidOperationException("Сервер закрыл соединение во время аутентификации");

            Packet? packet;
            try { packet = JsonSerializer.Deserialize<Packet>(frame, Protocol.Json); }
            catch (JsonException) { packet = null; }

            if (packet?.Type == "auth_ok")
            {
                connection.Self = packet.GetData<UserDto>();
                Interlocked.Exchange(ref connection._connected, 1);
                connection._receiveTask = Task.Run(connection.ReceiveLoopAsync);
                connection._pingTask = Task.Run(connection.PingLoopAsync);
                return connection;
            }
            if (packet?.Type == "auth_error")
            {
                string error = "Неверный токен";
                try { error = packet.GetData<ErrorDto>().Error; }
                catch (Exception) { /* оставим текст по умолчанию */ }
                throw new InvalidOperationException($"Не удалось аутентифицироваться: {error}");
            }
            throw new InvalidOperationException($"Ожидался auth_ok, получен пакет «{packet?.Type ?? "не разобран"}»");
        }
        catch
        {
            connection.Close();
            throw;
        }
    }

    /// <summary>
    /// Отправка сообщения (ТЗ 6.1). Пустой и слишком длинный текст — понятное исключение,
    /// зеркалящее правила сервера (ТЗ 4.1): ответ придёт пакетом message с id и sentAt из БД.
    /// </summary>
    public async Task SendMessageAsync(SendMessageRequest request)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Нет соединения с сервером");
        string text = request.Text ?? "";
        if (text.Length == 0)
            throw new InvalidOperationException("Пустое сообщение");
        if (text.Length > MaxTextLength)
            throw new InvalidOperationException($"Сообщение слишком длинное: максимум {MaxTextLength} символов");
        await SendRawAsync(Packet.Create("send", request));
    }

    /// <summary>
    /// Закрывает соединение (ТЗ 6.2 надёжность.2: при закрытии окна — закрыть TCP).
    /// Событие Disconnected не срабатывает: приложение завершается намеренно.
    /// </summary>
    public void Close()
    {
        // Сначала помечаем соединение отключённым: ожидающее чтение бросит IOException,
        // а OnDisconnected уже увидит 0 и событие не вызовет (намеренное закрытие).
        Interlocked.Exchange(ref _connected, 0);
        _cts.Cancel();
        try { _client.Close(); } catch (Exception) { /* уже закрыто */ }
    }

    public void Dispose()
    {
        Close();
        _cts.Dispose();
        _writeLock.Dispose();
    }

    private async Task SendRawAsync(Packet packet)
    {
        string json = JsonSerializer.Serialize(packet, Protocol.Json);
        await _writeLock.WaitAsync(_cts.Token);
        try { await FrameIO.WriteFrameAsync(_stream, json); }
        finally { _writeLock.Release(); }
    }

    /// <summary>
    /// Фоновое чтение сокета (ТЗ 6.1). События приходят из задачи чтения — UI-поток
    /// подписывается и маршализует через Dispatcher (ТЗ 6.2).
    /// </summary>
    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? frame = await FrameIO.ReadFrameAsync(_stream);
                if (frame == null)
                {
                    OnDisconnected("сервер закрыл соединение");
                    return;
                }
                HandlePacket(frame);
            }
        }
        catch (IOException ex) { OnDisconnected($"соединение потеряно: {ex.Message}"); }
        catch (OperationCanceledException) { /* намеренное закрытие */ }
        catch (ObjectDisposedException) { /* намеренное закрытие */ }
        catch (Exception ex) { OnDisconnected($"ошибка соединения: {ex.Message}"); }
    }

    private void HandlePacket(string frame)
    {
        Packet? packet;
        try { packet = JsonSerializer.Deserialize<Packet>(frame, Protocol.Json); }
        catch (JsonException) { return; }
        if (packet == null)
            return;

        switch (packet.Type)
        {
            case "message":
                try { MessageReceived?.Invoke(packet.GetData<MessageDto>()); }
                catch (Exception) { /* некорректные данные — игнорируем */ }
                break;

            case "presence":
                try { PresenceChanged?.Invoke(packet.GetData<PresenceInfo>()); }
                catch (Exception) { /* некорректные данные — игнорируем */ }
                break;

            // "error" (ошибка обработки пакета, ТЗ 4.3) соединение не рвёт; SendMessageAsync
            // заранее проверяет текст по правилам сервера, прочие ошибки (например «получатель
            // не найден») в списке событий ТЗ 6.1 не значатся. "pong" и прочее — игнорируем.
        }
    }

    /// <summary>
    /// Ping раз в 15 секунд (ТЗ 6.1): держит соединение и «псевдосоединение» NAT/брандмауэра
    /// открытым (ТЗ 4.4 п.5).
    /// </summary>
    private async Task PingLoopAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(PingIntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                if (!IsConnected)
                    return;
                await SendRawAsync(Packet.Create("ping"));
            }
        }
        catch (OperationCanceledException) { /* намеренное закрытие */ }
        catch (Exception) { OnDisconnected("ошибка отправки ping"); }
    }

    private void OnDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _connected, 0) != 1)
            return; // уже отключены или закрыты намеренно
        Disconnected?.Invoke(reason);
    }
}