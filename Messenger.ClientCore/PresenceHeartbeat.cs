using System.Net.Sockets;
using System.Text;
using Messenger.Shared;

namespace Messenger.ClientCore;

/// <summary>
/// UDP-heartbeat (ТЗ 6.1, 4.4): рассылает «MINIMSG ALIVE &lt;токен&gt;» раз в 3 секунды
/// до остановки. Первый датаграмм — сразу при Start (пользователь появляется в сети сразу
/// после входа: сервер считает «в сети» с первого корректного ALIVE). Потеря датаграмм
/// не критична (ТЗ 4.4) — отправка best effort.
/// </summary>
public sealed class PresenceHeartbeat : IDisposable
{
    /// <summary>Интервал heartbeat (ТЗ 6.1: раз в 3 секунды).</summary>
    public const int IntervalMs = 3000;

    private readonly string _host;
    private readonly string _token;
    private readonly int _intervalMs;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private Task? _loop;

    public PresenceHeartbeat(string host, string token, int intervalMs = IntervalMs)
    {
        _host = host;
        _token = token;
        _intervalMs = intervalMs;
    }

    /// <summary>Запускает heartbeat; повторный Start второй цикл не создаёт.</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_loop != null)
                return;
            _cts = new CancellationTokenSource();
            _udp = new UdpClient();
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    /// <summary>
    /// Останавливает heartbeat (ТЗ 6.1: «до остановки»). После остановки ALIVE нет,
    /// и сервер выведет пользователя в офлайн по таймауту 10 секунд (ТЗ 4.4).
    /// </summary>
    public void Stop()
    {
        lock (_sync)
        {
            _cts?.Cancel(); // CTS не диспоузим: цикл может ещё держать токен — отмены достаточно
            try { _udp?.Close(); } catch (Exception) { /* уже закрыт */ }
            _udp?.Dispose();
            _udp = null;
            _cts = null;
            _loop = null;
        }
    }

    public void Dispose() => Stop();

    private async Task RunAsync(CancellationToken ct)
    {
        byte[] packet = Encoding.UTF8.GetBytes($"{Protocol.UdpMagic}ALIVE {_token}");
        try
        {
            await SendOnceAsync(packet); // первый — сразу
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_intervalMs));
            while (await timer.WaitForNextTickAsync(ct))
                await SendOnceAsync(packet);
        }
        catch (OperationCanceledException) { /* остановлен */ }
        catch (ObjectDisposedException) { /* Stop закрыл сокет */ }
    }

    private async Task SendOnceAsync(byte[] packet)
    {
        UdpClient? udp = _udp;
        if (udp == null)
            return;
        try { await udp.SendAsync(packet, packet.Length, _host, Protocol.UdpPort); }
        catch (SocketException) { /* best effort: потеря датаграммы не критична (ТЗ 4.4) */ }
        catch (ObjectDisposedException) { /* остановлен */ }
    }
}