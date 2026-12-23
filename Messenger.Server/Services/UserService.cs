using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

/// <summary>
/// Список пользователей для GET /api/users (ТЗ 4.2): по алфавиту, с признаком «в сети».
/// Сервис не знает про HTTP и сокеты — принимает и возвращает DTO.
/// </summary>
public sealed class UserService(DbFactory dbFactory, PresenceService presence)
{
    public async Task<List<UserDto>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        // ORDER BY lower(UserName) — алфавит без учёта регистра (логины — ASCII).
        var users = await db.Users.AsNoTracking()
            .OrderBy(u => u.UserName.ToLower())
            .ToListAsync(ct);

        return users
            .Select(u => new UserDto(u.Id, u.UserName, presence.IsOnline(u.Id), u.LastSeenAt))
            .ToList();
    }

    /// <summary>
    /// Один пользователь как UserDto — для пакета auth_ok в TCP-канале (ТЗ 4.3):
    /// с признаком «в сети» и lastSeenAt. Null, если пользователь уже удалён.
    /// </summary>
    public async Task<UserDto?> GetByIdAsync(int userId, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        User? user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .FirstOrDefaultAsync(ct);

        return user == null
            ? null
            : new UserDto(user.Id, user.UserName, presence.IsOnline(user.Id), user.LastSeenAt);
    }

    /// <summary>
    /// Записать LastSeenAt (ТЗ 4.4: при уходе пользователя). Вызывается из UdpServer,
    /// когда пользователь уходит в офлайн (таймаут heartbeat или logout).
    /// </summary>
    public async Task SetLastSeenAsync(int userId, DateTime lastSeenUtc, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSeenAt, lastSeenUtc), ct);
    }
}