using System.Collections.Concurrent;

namespace Messenger.Server.Services;

/// <summary>
/// Кто в сети (ТЗ 4.4, занятие 6): хранит время последнего сигнала «я в сети» для каждого пользователя.
/// Единственный источник сигнала — UDP-heartbeat'ы MINIMSG ALIVE (этап 5): одно TCP-соединение
/// пользователя в сеть не ставит. Пользователь считается в сети, если сигнал был
/// не дольше <see cref="OfflineTimeoutSeconds"/> назад. Об изменениях статуса по TCP
/// рассылает presence-пакеты UdpServer.
/// </summary>
public sealed class PresenceService
{
    /// <summary>Сколько секунд без сигнала считать пользователя не в сети (протокол: 10 секунд).</summary>
    public const int OfflineTimeoutSeconds = 10;

    private readonly ConcurrentDictionary<int, DateTime> _lastAliveUtc = new();

    /// <summary>Пользователь сейчас в сети? (ленивая проверка по времени последнего сигнала)</summary>
    public bool IsOnline(int userId) =>
        _lastAliveUtc.TryGetValue(userId, out var last) &&
        (DateTime.UtcNow - last).TotalSeconds < OfflineTimeoutSeconds;

    /// <summary>Записать сигнал «я в сети»; возвращает true, если пользователь только что вошёл.</summary>
    public bool MarkAlive(int userId)
    {
        bool wasOnline = IsOnline(userId);
        _lastAliveUtc[userId] = DateTime.UtcNow;
        return !wasOnline;
    }

    /// <summary>Отметить уход (logout); возвращает true, если сигнал от пользователя был.</summary>
    public bool MarkOffline(int userId) => _lastAliveUtc.TryRemove(userId, out _);
}