using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

/// <summary>
/// UDP-канал: поиск сервера и присутствие (ТЗ 4.4, порт 5082).
/// Текстовые датаграммы, начинающиеся с «MINIMSG » (Protocol.UdpMagic); остальные игнорируются:
/// — «MINIMSG DISCOVER» → ответ отправителю «MINIMSG HERE &lt;имя&gt;|&lt;httpPort&gt;|&lt;tcpPort&gt;»
///   юникастом на адрес отправителя: клиент берёт адрес сервера из RemoteEndPoint ответа;
/// — «MINIMSG ALIVE &lt;токен&gt;» → пользователь в сети с первого корректного ALIVE (клиент
///   шлёт их каждые 3 с).
/// Уход (ТЗ 4.4): нет ALIVE 10 секунд ИЛИ выполнен logout. Проверка — раз в секунду (PeriodicTimer);
/// об изменении статуса всем по TCP рассылаются пакеты presence, при уходе по таймауту
/// дополнительно пишется LastSeenAt в БД.
/// Logout обнаруживается по недействительности токена: после logout сессия удалена, и обход
/// раз в секунду видит, что ValidateTokenAsync вернул null. Так сетевой слой не связан
/// с внутренностями AuthService и с HTTP-каналом.
/// Сетевой код не содержит SQL (ТЗ 2): данные берутся только из сервисов.
/// </summary>
public sealed class UdpServer
{
    /// <summary>Частота обхода: ТЗ 4.4 — «проверка раз в секунду (PeriodicTimer)».</summary>
    private const int SweepIntervalSeconds = 1;

    private readonly AuthService _auth;
    private readonly PresenceService _presence;
    private readonly UserService _users;
    private readonly TcpChatServer _tcp;
    private readonly Action<string> _log;
    private readonly CancellationToken _cancellationToken;

    /// <summary>
    /// Кто сейчас рассылает ALIVE: userId → состояние heartbeat (ТЗ 4.4: «хранит время
    /// последнего сигнала каждого пользователя»). Если один пользователь залогинен с двух
    /// устройств, хранится токен последнего; выход с другого устройства обнаружится,
    /// когда этот токен станет недействителен, а heartbeat продолжит приходить от активного.
    /// </summary>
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
        // Отмена: закрываем сокет, чтобы ReceiveAsync завершился (и по токену, и по исключению сокета).
        using CancellationTokenRegistration cancelRegistration =
            _cancellationToken.Register(() => { try { udp.Close(); } catch (Exception) { /* уже закрыт */ } });

        _log($"udp: слушаю {Protocol.UdpPort}/UDP");
        Task receive = ReceiveLoopAsync(udp);
        Task sweep = SweepLoopAsync();
        await Task.WhenAll(receive, sweep);
        _log("udp: остановлен");
    }

    /// <summary>
    /// Приём датаграмм. Датаграммы крошечные, обработка быстрая (проверка токена — по кешу),
    /// поэтому обрабатываем последовательно: так порядок ALIVE и обхода предсказуем.
    /// </summary>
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
            catch (SocketException) { break; } // сокет закрыт отменой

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
        // ТЗ 4.4: каждая датаграмма начинается с «MINIMSG », остальные сервер игнорирует.
        if (!text.StartsWith(Protocol.UdpMagic, StringComparison.Ordinal))
            return;
        string payload = text[Protocol.UdpMagic.Length..].Trim();

        if (payload.Equals("DISCOVER", StringComparison.Ordinal))
        {
            // Ответ — юникастом на адрес отправителя (не широковещательно): у компьютера
            // несколько адаптеров, «видимый» клиенту адрес сервером не знать (ТЗ 4.4).
            string here = $"{Protocol.UdpMagic}HERE {Protocol.ServerName}|{Protocol.HttpPort}|{Protocol.TcpPort}";
            byte[] bytes = Encoding.UTF8.GetBytes(here);
            await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint);
            _log($"udp: DISCOVER от {result.RemoteEndPoint} → отправлен HERE");
            return;
        }

        if (payload.StartsWith("ALIVE", StringComparison.Ordinal))
            await HandleAliveAsync(payload["ALIVE".Length..].Trim(), result.RemoteEndPoint);
        // Прочих команд после магии протокол не предусматривает — игнорируем.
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
            // Токен уже недействителен (logout или истёк срок). Отслеживаемый пользователь
            // уйдёт в офлайн обходом (там токен проверяется), неотслеживаемого не поднимаем.
            _log($"udp: ALIVE с недействительным токеном от {sender} — проигнорирован");
            return;
        }

        bool justOnline = _presence.MarkAlive(user.Id); // true — пользователь только что вошёл в сеть
        _aliveStates[user.Id] = new AliveState(token, user.UserName, DateTime.UtcNow);
        if (justOnline)
        {
            // ТЗ 4.4: об изменении статуса сервер сообщает всем по TCP пакетом presence.
            await _tcp.BroadcastPresenceAsync(user.Id, user.UserName, isOnline: true);
            _log($"udp: {user.UserName} ({sender}) — в сети");
        }
        // Регулярные heartbeat не логируем: каждые 3 с на клиента заполнили бы лог.
    }

    /// <summary>
    /// Обход раз в секунду (ТЗ 4.4): уход по таймауту (10 с без ALIVE) или по logout
    /// (токен стал недействителен). Для онлайн-пользователей это проверка по кешу токенов
    /// (без похода в БД); после logout — один поход в БД, и пользователь из обхода убывает.
    /// </summary>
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
                    // ТЗ 4.4: при уходе по таймауту дополнительно записывается LastSeenAt в БД.
                    // При logout пишем тоже: пользователь был в сети вплоть до этого момента.
                    await _users.SetLastSeenAsync(userId, now, _cancellationToken);
                    await _tcp.BroadcastPresenceAsync(userId, state.UserName, isOnline: false);
                    _log($"udp: {state.UserName} — не в сети ({(timedOut
                        ? $"нет ALIVE {PresenceService.OfflineTimeoutSeconds} с"
                        : "logout")})");
                }
            }
        }
        catch (OperationCanceledException) { /* остановка сервера */ }
    }
}