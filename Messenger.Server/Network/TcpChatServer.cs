using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

/// <summary>
/// TCP-канал (ТЗ 4.3, порт 5081): кадры FrameIO + конверт {"type","data"}.
/// Правила (ТЗ 4.3):
/// 1. первый пакет — auth с токеном, не позже 10 с; до аутентификации клиент сообщений не получает;
/// 2. ошибка в пакете → пакет error, соединение живо;
/// 3. запись в сокет — под SemaphoreSlim на соединение и с таймаутом: «зависший» клиент отключается;
/// 4. одно соединение — одна задача, try/catch/finally (в finally — убрать соединение из списков);
/// 5. доставка: recipientId == null — все аутентифицированные соединения; личное — все соединения
///    отправителя и получателя (включая соединение самого отправителя — как подтверждение с id и sentAt).
/// Сетевой код не содержит SQL (ТЗ 2): данные берутся только из сервисов.
/// </summary>
public sealed class TcpChatServer
{
    /// <summary>Сколько ждём первый пакет auth (ТЗ 4.3, правило 1: «молчит дольше 10 секунд — отключает»).</summary>
    public const int AuthTimeoutSeconds = 10;

    /// <summary>Таймаут записи в сокет (ТЗ 4.3, правило 3): «зависший» клиент отключается, а не ждёт вечно.</summary>
    private const int WriteTimeoutSeconds = 5;

    private readonly AuthService _auth;
    private readonly UserService _users;
    private readonly MessageService _messages;
    private readonly Action<string> _log;
    private readonly CancellationToken _cancellationToken;

    /// <summary>Активные соединения (включая неаутентифицированные): ключ — номер соединения.</summary>
    private readonly ConcurrentDictionary<int, Connection> _connections = new();

    /// <summary>Задачи соединений — при остановке ждём их завершения (ТЗ 5.4: Ctrl+C — циклы завершаются).</summary>
    private readonly List<Task> _connectionTasks = new();

    private int _nextConnectionId;

    public TcpChatServer(AuthService auth, UserService users, MessageService messages,
        Action<string> log, CancellationToken cancellationToken)
    {
        _auth = auth;
        _users = users;
        _messages = messages;
        _log = log;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Данные пакета auth: {"token": "..."} (протокол 4.3).</summary>
    private sealed record AuthData(string Token);

    /// <summary>Данные пакета presence: {"userId","userName","isOnline"} (ТЗ 4.3, 4.4).</summary>
    private sealed record PresencePacket(int UserId, string UserName, bool IsOnline);

    private sealed class Connection
    {
        public required int Id { get; init; }
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }
        /// <summary>Блокировка записи на соединение + таймаут (ТЗ 4.3, правило 3).</summary>
        public required SemaphoreSlim WriteLock { get; init; }
        public AuthUser? User { get; set; }
        public string Remote => Client.Client.RemoteEndPoint?.ToString() ?? "?";
    }

    /// <summary>
    /// Цикл приёма соединений. Слушаем все интерфейсы (ТЗ 8.5: клиент соседского компьютера
    /// подключается к нашему серверу). При отмене (Ctrl+C) останавлиаем слушатель и закрываем
    /// все соединения — задачи соединений завершаются штатно (ТЗ 5.4).
    /// </summary>
    public async Task RunAsync()
    {
        TcpListener listener = new(IPAddress.Any, Protocol.TcpPort);
        listener.Start();
        _log($"tcp: слушаю {Protocol.TcpPort}/TCP");
        _cancellationToken.Register(() =>
        {
            try { listener.Stop(); } catch (Exception) { /* уже остановлен */ }
        });

        try
        {
            while (!_cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(_cancellationToken);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    break; // сервер останавливается
                }

                // Одно соединение — одна задача (ТЗ 4.3, правило 4).
                Task task = Task.Run(() => HandleConnectionAsync(client));
                lock (_connectionTasks) _connectionTasks.Add(task);
            }
        }
        finally
        {
            listener.Stop();
            // Закрываем активные соединения, чтобы блокированные чтения завершились.
            foreach (Connection conn in _connections.Values)
                CloseClient(conn);

            Task[] tasks;
            lock (_connectionTasks) tasks = _connectionTasks.ToArray();
            try
            {
                // Небольшой запас времени, чтобы задачи соединений успели завершиться и записать лог.
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
            catch (Exception) { /* зависшее соединение не держит остановку */ }
            _log("tcp: остановлен");
        }
    }

    /// <summary>
    /// Рассылает сообщение соединениям (ТЗ 4.3 «Доставка»). Тот же метод вызывается из HTTP-канала
    /// (ТЗ 5.7: сообщение, принятое по HTTP, тоже рассылается по TCP) — см. BroadcastAsync в Program.cs.
    /// Рассылка параллельная (Task.WhenAll): медленный клиент не тормозит быстрых (ТЗ 5.6).
    /// </summary>
    public async Task DeliverAsync(MessageDto message)
    {
        // Правило 1: сообщения получают только аутентифицированные соединения (User != null).
        List<Connection> targets = _connections.Values
            .Where(c => c.User != null && (message.RecipientId == null
                || c.User.Id == message.SenderId
                || c.User.Id == message.RecipientId))
            .ToList();
        if (targets.Count == 0)
            return;

        string json = JsonSerializer.Serialize(Packet.Create("message", message), Protocol.Json);
        await Task.WhenAll(targets.Select(conn => SendSafeAsync(conn, json)));
    }

    /// <summary>Обслуживание одного соединения: auth (первый пакет, ≤10 с) → цикл пакетов.</summary>
    private async Task HandleConnectionAsync(TcpClient client)
    {
        Connection conn = new()
        {
            Id = Interlocked.Increment(ref _nextConnectionId),
            Client = client,
            Stream = client.GetStream(),
            WriteLock = new SemaphoreSlim(1, 1),
        };
        _connections[conn.Id] = conn;
        _log($"tcp: клиент подключился {conn.Remote}");

        try
        {
            // Правило 1 (ТЗ 4.3): первый пакет — auth не позже 10 с; молчит дольше — отключаем.
            Task<string?> firstRead = FrameIO.ReadFrameAsync(conn.Stream);
            Task firstWinner = await Task.WhenAny(firstRead,
                Task.Delay(TimeSpan.FromSeconds(AuthTimeoutSeconds), CancellationToken.None));
            if (firstWinner != firstRead)
            {
                // Поток закроется в finally; исключение чтения не оставляем ненаблюдаемым.
                _ = ObserveAsync(firstRead);
                _log($"tcp: {conn.Remote} — таймаут аутентификации ({AuthTimeoutSeconds} с), отключён");
                return;
            }

            string? firstFrame = await firstRead;
            if (firstFrame == null)
            {
                _log($"tcp: {conn.Remote} отключился до аутентификации");
                return;
            }
            if (!await TryAuthenticateAsync(conn, firstFrame))
                return; // auth_error отправлен; соединение закроется в finally

            _log($"tcp: {conn.Remote} — аутентифицирован: {conn.User!.UserName}");

            while (!_cancellationToken.IsCancellationRequested)
            {
                string? frame = await FrameIO.ReadFrameAsync(conn.Stream);
                if (frame == null)
                {
                    _log($"tcp: {conn.Remote} ({conn.User.UserName}) отключился");
                    break;
                }
                await ProcessPacketAsync(conn, frame);
            }
        }
        catch (ObjectDisposedException)
        {
            // Поток закрыт при остановке сервера — штатная ситуация.
        }
        catch (IOException ex)
        {
            // Клиент закрыл сокет/«умер» — сервер продолжает работать (ТЗ 4.3, правило 4).
            _log($"tcp: {conn.Remote} — резкое отключение: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            // Сервер останавливается.
        }
        catch (Exception ex)
        {
            _log($"tcp: {conn.Remote} — ошибка: {ex.Message}");
        }
        finally
        {
            // ТЗ 4.3, правило 4: в finally убираем соединение из списков.
            _connections.TryRemove(conn.Id, out _);
            conn.WriteLock.Dispose();
            CloseClient(conn);
        }
    }

    /// <summary>
    /// Первый пакет: auth {"token"}. успех — auth_ok с UserDto (ТЗ 4.3).
    /// Неудача — auth_error с ErrorDto и закрытие соединения (протокол: «токен неверный;
    /// сервер закрывает соединение»); сюда же относится первый пакет не того типа или без токена.
    /// </summary>
    private async Task<bool> TryAuthenticateAsync(Connection conn, string firstFrame)
    {
        Packet? packet;
        try
        {
            packet = JsonSerializer.Deserialize<Packet>(firstFrame, Protocol.Json);
        }
        catch (JsonException)
        {
            packet = null;
        }

        if (packet == null || packet.Type != "auth")
            return await RejectAuthAsync(conn, "Ожидался первый пакет auth");

        string? token = null;
        if (packet.Data is { } data)
        {
            // Опции сериализации обязательны: дефолтные регистрозависимы, а в кадре «token» строчными.
            try { token = data.Deserialize<AuthData>(Protocol.Json)?.Token; }
            catch (JsonException) { token = null; }
        }
        if (string.IsNullOrWhiteSpace(token))
            return await RejectAuthAsync(conn, "В пакете auth нет токена");

        AuthUser? user = await _auth.ValidateTokenAsync(token, _cancellationToken);
        if (user == null)
            return await RejectAuthAsync(conn, "Неверный токен");

        conn.User = user;
        // auth_ok — полный UserDto (id, userName, isOnline, lastSeenAt): данные берём из сервисов,
        // сетевой слой SQL не содержит (ТЗ 2, правило слоёв).
        UserDto dto = await _users.GetByIdAsync(user.Id, _cancellationToken)
            ?? new UserDto(user.Id, user.UserName, false, null);
        await SendSafeAsync(conn, JsonSerializer.Serialize(Packet.Create("auth_ok", dto), Protocol.Json));
        return true;
    }

    private async Task<bool> RejectAuthAsync(Connection conn, string error)
    {
        _log($"tcp: {conn.Remote} — auth_error: {error}");
        await SendSafeAsync(conn, JsonSerializer.Serialize(
            Packet.Create("auth_error", new ErrorDto(error)), Protocol.Json));
        return false;
    }

    /// <summary>Обработка пакета после аутентификации. Ошибка пакета → error, соединение живо (ТЗ 4.3, правило 2).</summary>
    private async Task ProcessPacketAsync(Connection conn, string frame)
    {
        Packet? packet;
        try
        {
            packet = JsonSerializer.Deserialize<Packet>(frame, Protocol.Json);
        }
        catch (JsonException)
        {
            packet = null;
        }

        if (packet == null || string.IsNullOrEmpty(packet.Type))
        {
            await SendErrorAsync(conn, "Некорректный пакет");
            return;
        }

        switch (packet.Type)
        {
            case "send":
                await HandleSendAsync(conn, packet);
                break;

            case "ping":
                // ТЗ 4.3: клиент шлёт ping раз в 15 с, сервер отвечает pong.
                await SendSafeAsync(conn, JsonSerializer.Serialize(Packet.Create("pong"), Protocol.Json));
                break;

            case "auth":
                // Повторная аутентификация в протоколе не предусмотрена.
                await SendErrorAsync(conn, "Соединение уже аутентифицировано");
                break;

            default:
                // Правило 5 (ТЗ 4.3): новая возможность = новый тип пакета; неизвестный тип — ошибка,
                // соединение не рвётся (старый код не ломается).
                await SendErrorAsync(conn, $"Неизвестный тип пакета: {packet.Type}");
                break;
        }
    }

    /// <summary>Пакет send: сохранить через MessageService → разослать (ТЗ 4.3 «Доставка»).</summary>
    private async Task HandleSendAsync(Connection conn, Packet packet)
    {
        if (packet.Data == null)
        {
            await SendErrorAsync(conn, "В пакете send нет данных");
            return;
        }

        SendMessageRequest request;
        try
        {
            request = packet.GetData<SendMessageRequest>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException)
        {
            await SendErrorAsync(conn, "Некорректные данные пакета send");
            return;
        }

        try
        {
            MessageDto saved = await _messages.SaveAsync(conn.User!, request, _cancellationToken);
            // Разослать — включая соединение отправителя: своё сообщение приходит как подтверждение
            // с id и sentAt из БД (ТЗ 4.3, строка message).
            await DeliverAsync(saved);
        }
        catch (ApiException ex)
        {
            // ТЗ 5.3: ошибка бизнес-логики → пакет {"type":"error","data":{"error":...}}, соединение живо.
            await SendErrorAsync(conn, ex.Message);
        }
    }

    /// <summary>
    /// Рассылает всем аутентифицированным соединениям пакет presence (ТЗ 4.4: об изменении
    /// статуса сообщает всем). Вызывается из UdpServer (heartbeat: вошёл/ушёл).
    /// Неаутентифицированные соединения не получают (ТЗ 4.3, правило 1).
    /// </summary>
    public async Task BroadcastPresenceAsync(int userId, string userName, bool isOnline)
    {
        string json = JsonSerializer.Serialize(
            Packet.Create("presence", new PresencePacket(userId, userName, isOnline)), Protocol.Json);
        List<Connection> targets = _connections.Values.Where(c => c.User != null).ToList();
        if (targets.Count == 0)
            return;
        await Task.WhenAll(targets.Select(conn => SendSafeAsync(conn, json)));
    }

    private Task SendErrorAsync(Connection conn, string message) =>
        SendSafeAsync(conn, JsonSerializer.Serialize(
            Packet.Create("error", new ErrorDto(message)), Protocol.Json));

    /// <summary>
    /// Запись кадра в сокет: под блокировкой на соединение и с таймаутом (ТЗ 4.3, правило 3).
    /// «Зависший» клиент (не читает сокет) отключается, а не держит рассылку вечно.
    /// Никогда не бросает исключение: сбой записи закрывает только это соединение.
    /// </summary>
    private async Task<bool> SendSafeAsync(Connection conn, string json)
    {
        bool acquired;
        try
        {
            acquired = await conn.WriteLock.WaitAsync(TimeSpan.FromSeconds(WriteTimeoutSeconds), CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return false; // соединение закрывается в это время
        }

        if (!acquired)
        {
            _log($"tcp: {conn.Remote} — таймаут записи ({WriteTimeoutSeconds} с), отключён как зависший");
            CloseClient(conn);
            return false;
        }

        try
        {
            await FrameIO.WriteFrameAsync(conn.Stream, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Клиент больше не читает или сокет закрыт — ронять рассылку нельзя, закрываем только его.
            _log($"tcp: {conn.Remote} — ошибка записи: {ex.Message}");
            CloseClient(conn);
            return false;
        }
        finally
        {
            try { conn.WriteLock.Release(); } catch (ObjectDisposedException) { /* заблокирован disposal */ }
        }
    }

    private static void CloseClient(Connection conn)
    {
        try { conn.Client.Close(); } catch (Exception) { /* уже закрыт */ }
    }

    /// <summary>Гасит исключение отложенного чтения (поток уже закрыт — оно ожидаемо).</summary>
    private static async Task ObserveAsync(Task task)
    {
        try { await task; } catch (Exception) { /* ожидание: соединение закрыто */ }
    }
}