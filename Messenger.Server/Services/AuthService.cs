using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

public sealed class AuthService(DbFactory dbFactory, PresenceService presence)
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);

    private static readonly Regex UserNamePattern = new("^[A-Za-z0-9_-]{3,32}$", RegexOptions.Compiled);

    private const int MinPasswordLength = 4;

    private readonly ConcurrentDictionary<string, CachedToken> _tokenCache = new();

    private sealed record CachedToken(AuthUser User, DateTime ExpiresAtUtc);

    // Регистрация пользователя
    public async Task<UserDto> RegisterAsync(RegisterRequest request, CancellationToken ct = default)
    {
        string userName = request.UserName ?? "";
        if (!UserNamePattern.IsMatch(userName))
            throw new ApiException(400, "Логин должен быть 3–32 символа: буквы, цифры, '_' или '-'");
        string password = request.Password ?? "";
        if (password.Length < MinPasswordLength)
            throw new ApiException(400, $"Пароль должен быть не короче {MinPasswordLength} символов");

        await using var db = dbFactory.Create();
        string lowerName = userName.ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.UserName.ToLower() == lowerName, ct))
            throw new ApiException(409, "Такой логин уже занят");

        var (hash, salt) = PasswordHasher.Hash(password);
        var user = new User
        {
            UserName = userName,
            PasswordHash = hash,
            PasswordSalt = salt,
            CreatedAt = DateTime.UtcNow,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        return ToDto(user, isOnline: false);
    }

    // Вход пользователя в систему
    public async Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        string lowerName = (request.UserName ?? "").ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == lowerName, ct);

        if (user == null || !PasswordHasher.Verify(request.Password ?? "", user.PasswordHash, user.PasswordSalt))
            throw new ApiException(401, "Неверный логин или пароль");

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        DateTime now = DateTime.UtcNow;
        var session = new Session
        {
            Token = token,
            UserId = user.Id,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime),
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);

        var authUser = new AuthUser(user.Id, user.UserName);
        _tokenCache[token] = new CachedToken(authUser, session.ExpiresAt);
        return new LoginResponse(token, ToDto(user, presence.IsOnline(user.Id)));
    }

    // Выход пользователя из системы
    public async Task LogoutAsync(string token, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        await db.Sessions.Where(s => s.Token == token).ExecuteDeleteAsync(ct);
        _tokenCache.TryRemove(token, out _);
    }

    public async Task<AuthUser?> ValidateTokenAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        if (_tokenCache.TryGetValue(token, out var cached))
        {
            if (cached.ExpiresAtUtc > DateTime.UtcNow) return cached.User;
            _tokenCache.TryRemove(token, out _);
            return null;
        }

        await using var db = dbFactory.Create();
        DateTime now = DateTime.UtcNow;
        var found = await (from s in db.Sessions
                           join u in db.Users on s.UserId equals u.Id
                           where s.Token == token && s.ExpiresAt > now
                           select new { s.ExpiresAt, u.Id, u.UserName }).FirstOrDefaultAsync(ct);
        if (found == null) return null;

        var authUser = new AuthUser(found.Id, found.UserName);
        _tokenCache[token] = new CachedToken(authUser, found.ExpiresAt);
        return authUser;
    }

    private static UserDto ToDto(User user, bool isOnline) =>
        new(user.Id, user.UserName, isOnline, user.LastSeenAt);
}
