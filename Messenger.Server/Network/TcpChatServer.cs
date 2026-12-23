using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

public sealed class TcpChatServer
{
    public const int AuthTimeoutSeconds = 10;

    private const int WriteTimeoutSeconds = 5;

    private readonly AuthService _auth;
    private readonly UserService _users;
    private readonly MessageService _messages;
    private readonly Action<string> _log;
    private readonly CancellationToken _cancellationToken;

    private readonly ConcurrentDictionary<int, Connection> _connections = new();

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

    private sealed record AuthData(string Token);

    private sealed record PresencePacket(int UserId, string UserName, bool IsOnline);

    private sealed class Connection
    {
        public required int Id { get; init; }
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }
        public required SemaphoreSlim WriteLock { get; init; }
        public AuthUser? User { get; set; }
        public string Remote => Client.Client.RemoteEndPoint?.ToString() ?? "?";
    }

    public async Task RunAsync()
    {
        TcpListener listener = new(IPAddress.Any, Protocol.TcpPort);
        listener.Start();
        _log($"tcp: слушаю {Protocol.TcpPort}/TCP");
        _cancellationToken.Register(() =>
        {
            try { listener.Stop(); } catch (Exception) {  }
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
                    break;
                }

                Task task = Task.Run(() => HandleConnectionAsync(client));
                lock (_connectionTasks) _connectionTasks.Add(task);
            }
        }
        finally
        {
            listener.Stop();
            foreach (Connection conn in _connections.Values)
                CloseClient(conn);

            Task[] tasks;
            lock (_connectionTasks) tasks = _connectionTasks.ToArray();
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
            catch (Exception) {  }
            _log("tcp: остановлен");
        }
    }

    public async Task DeliverAsync(MessageDto message)
    {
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
            Task<string?> firstRead = FrameIO.ReadFrameAsync(conn.Stream);
            Task firstWinner = await Task.WhenAny(firstRead,
                Task.Delay(TimeSpan.FromSeconds(AuthTimeoutSeconds), CancellationToken.None));
            if (firstWinner != firstRead)
            {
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
                return;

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
        }
        catch (IOException ex)
        {
            _log($"tcp: {conn.Remote} — резкое отключение: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"tcp: {conn.Remote} — ошибка: {ex.Message}");
        }
        finally
        {
            _connections.TryRemove(conn.Id, out _);
            conn.WriteLock.Dispose();
            CloseClient(conn);
        }
    }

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
            try { token = data.Deserialize<AuthData>(Protocol.Json)?.Token; }
            catch (JsonException) { token = null; }
        }
        if (string.IsNullOrWhiteSpace(token))
            return await RejectAuthAsync(conn, "В пакете auth нет токена");

        AuthUser? user = await _auth.ValidateTokenAsync(token, _cancellationToken);
        if (user == null)
            return await RejectAuthAsync(conn, "Неверный токен");

        conn.User = user;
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
                await SendSafeAsync(conn, JsonSerializer.Serialize(Packet.Create("pong"), Protocol.Json));
                break;

            case "auth":
                await SendErrorAsync(conn, "Соединение уже аутентифицировано");
                break;

            default:
                await SendErrorAsync(conn, $"Неизвестный тип пакета: {packet.Type}");
                break;
        }
    }

    // Сервер принимает сообщение и передает его другим пользователям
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
            await DeliverAsync(saved);
        }
        catch (ApiException ex)
        {
            await SendErrorAsync(conn, ex.Message);
        }
    }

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

    private async Task<bool> SendSafeAsync(Connection conn, string json)
    {
        bool acquired;
        try
        {
            acquired = await conn.WriteLock.WaitAsync(TimeSpan.FromSeconds(WriteTimeoutSeconds), CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return false;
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
            _log($"tcp: {conn.Remote} — ошибка записи: {ex.Message}");
            CloseClient(conn);
            return false;
        }
        finally
        {
            try { conn.WriteLock.Release(); } catch (ObjectDisposedException) {  }
        }
    }

    private static void CloseClient(Connection conn)
    {
        try { conn.Client.Close(); } catch (Exception) {  }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task; } catch (Exception) {  }
    }
}
