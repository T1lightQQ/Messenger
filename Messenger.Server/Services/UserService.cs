using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

public sealed class UserService(DbFactory dbFactory, PresenceService presence)
{
    public async Task<List<UserDto>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        var users = await db.Users.AsNoTracking()
            .OrderBy(u => u.UserName.ToLower())
            .ToListAsync(ct);

        return users
            .Select(u => new UserDto(u.Id, u.UserName, presence.IsOnline(u.Id), u.LastSeenAt))
            .ToList();
    }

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

    public async Task SetLastSeenAsync(int userId, DateTime lastSeenUtc, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSeenAt, lastSeenUtc), ct);
    }
}