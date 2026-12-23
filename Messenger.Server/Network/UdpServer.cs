using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

public sealed class UdpServer
{
    private const int SweepIntervalSeconds = 1;

    private readonly AuthService _auth;
    private readonly PresenceService _presence;
    private readonly UserService _users;
    private readonly TcpChatServer _tcp;
    private readonly Action<string> _log;
    private readonly CancellationToken _cancellationToken;

    private readonly ConcurrentDictionary<int, AliveState> _aliveStates = new();

    private sealed record AliveState(string Token, string UserName, DateTime LastAliveUtc);

    public UdpServer(AuthService auth, PresenceService presence, UserService users,
        TcpChatServer tcp, Action<string> log, CancellationToken cancellationToken)
    {
        _auth = auth;
        _presence = presence;
        _users = users;
        _tcp = tcp;
        _log = log;
        _cancellationToken = cancellationToken;
    }

    public async Task RunAsync()
    {
        using UdpClient udp = new(new IPEndPoint(IPAddress.Any, Protocol.UdpPort));
        using CancellationTokenRegistration cancelRegistration =
            _cancellationToken.Register(() => { try { udp.Close(); } catch (Exception) {  } });

        _log($"udp: слушаю {Protocol.UdpPort}/UDP");
        Task receive = ReceiveLoopAsync(udp);
        Task sweep = SweepLoopAsync();
        await Task.WhenAll(receive, sweep);
        _log("udp: остановлен");
    }

    private async Task ReceiveLoopAsync(UdpClient udp)
    {
        while (!_cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(_cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            try
            {
                await HandleDatagramAsync(udp, result);
            }
            catch (Exception ex)
            {
                _log($"udp: ошибка обработки датаграммы от {result.RemoteEndPoint}: {ex.Message}");
            }
        }
    }

    private async Task HandleDatagramAsync(UdpClient udp, UdpReceiveResult result)
    {
        string text = Encoding.UTF8.GetString(result.Buffer);
        if (!text.StartsWith(Protocol.UdpMagic, StringComparison.Ordinal))
            return;
        string payload = text[Protocol.UdpMagic.Length..].Trim();

        if (payload.Equals("DISCOVER", StringComparison.Ordinal))
        {
            string here = $"{Protocol.UdpMagic}HERE {Protocol.ServerName}|{Protocol.HttpPort}|{Protocol.TcpPort}";
            byte[] bytes = Encoding.UTF8.GetBytes(here);
            await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint);
            _log($"udp: DISCOVER от {result.RemoteEndPoint} → отправлен HERE");
            return;
        }

        if (payload.StartsWith("ALIVE", StringComparison.Ordinal))
            await HandleAliveAsync(payload["ALIVE".Length..].Trim(), result.RemoteEndPoint);
    }

    private async Task HandleAliveAsync(string token, EndPoint sender)
    {
        if (token.Length == 0)
        {
            _log($"udp: ALIVE без токена от {sender} — проигнорирован");
            return;
        }

        AuthUser? user = await _auth.ValidateTokenAsync(token, _cancellationToken);
        if (user == null)
        {
            _log($"udp: ALIVE с недействительным токеном от {sender} — проигнорирован");
            return;
        }

        bool justOnline = _presence.MarkAlive(user.Id);
        _aliveStates[user.Id] = new AliveState(token, user.UserName, DateTime.UtcNow);
        if (justOnline)
        {
            await _tcp.BroadcastPresenceAsync(user.Id, user.UserName, isOnline: true);
            _log($"udp: {user.UserName} ({sender}) — в сети");
        }
    }

    private async Task SweepLoopAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(SweepIntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(_cancellationToken))
            {
                DateTime now = DateTime.UtcNow;
                foreach ((int userId, AliveState state) in _aliveStates.ToArray())
                {
                    bool timedOut =
                        (now - state.LastAliveUtc).TotalSeconds >= PresenceService.OfflineTimeoutSeconds;
                    bool loggedOut = !timedOut &&
                        await _auth.ValidateTokenAsync(state.Token, _cancellationToken) == null;
                    if (!timedOut && !loggedOut)
                        continue;

                    _aliveStates.TryRemove(userId, out _);
                    _presence.MarkOffline(userId);
                    await _users.SetLastSeenAsync(userId, now, _cancellationToken);
                    await _tcp.BroadcastPresenceAsync(userId, state.UserName, isOnline: false);
                    _log($"udp: {state.UserName} — не в сети ({(timedOut
                        ? $"нет ALIVE {PresenceService.OfflineTimeoutSeconds} с"
                        : "logout")})");
                }
            }
        }
        catch (OperationCanceledException) {  }
    }
}