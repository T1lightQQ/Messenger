using System.Collections.Concurrent;

namespace Messenger.Server.Services;

public sealed class PresenceService
{
    public const int OfflineTimeoutSeconds = 10;

    private readonly ConcurrentDictionary<int, DateTime> _lastAliveUtc = new();

    public bool IsOnline(int userId) =>
        _lastAliveUtc.TryGetValue(userId, out var last) &&
        (DateTime.UtcNow - last).TotalSeconds < OfflineTimeoutSeconds;

    public bool MarkAlive(int userId)
    {
        bool wasOnline = IsOnline(userId);
        _lastAliveUtc[userId] = DateTime.UtcNow;
        return !wasOnline;
    }

    public bool MarkOffline(int userId) => _lastAliveUtc.TryRemove(userId, out _);
}