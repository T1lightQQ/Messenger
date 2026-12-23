using System.Net.Sockets;
using System.Text.Json;
using Messenger.Shared;

namespace Messenger.ClientCore;

public sealed record PresenceInfo(int UserId, string UserName, bool IsOnline);

public sealed class ChatConnection : IDisposable
{
    public const int PingIntervalSeconds = 15;

    public const int MaxTextLength = 2000;

    private const int ConnectTimeoutMs = 5000;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveTask;
    private Task? _pingTask;
    private int _connected;

    public event Action<MessageDto>? MessageReceived;

    public event Action<PresenceInfo>? PresenceChanged;

    public event Action<string?>? Disconnected;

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
                catch (Exception) {  }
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

    public void Close()
    {
        Interlocked.Exchange(ref _connected, 0);
        _cts.Cancel();
        try { _client.Close(); } catch (Exception) {  }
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
        catch (OperationCanceledException) {  }
        catch (ObjectDisposedException) {  }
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
                catch (Exception) {  }
                break;

            case "presence":
                try { PresenceChanged?.Invoke(packet.GetData<PresenceInfo>()); }
                catch (Exception) {  }
                break;

        }
    }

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
        catch (OperationCanceledException) {  }
        catch (Exception) { OnDisconnected("ошибка отправки ping"); }
    }

    private void OnDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _connected, 0) != 1)
            return;
        Disconnected?.Invoke(reason);
    }
}