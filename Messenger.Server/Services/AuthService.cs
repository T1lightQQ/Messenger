using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

/// <summary>
/// Регистрация, вход, выход и проверка токена (ТЗ 5.1, занятие 6).
/// Токен — Convert.ToHexString(RandomNumberGenerator.GetBytes(32)): 64 hex-символа,
/// криптостойкий (Guid.NewGuid/Random не подходят — протокол 4.2).
/// Сессия хранится в таблице Sessions; проверенные токены кешируются в ConcurrentDictionary,
/// чтобы не ходить в БД на каждый heartbeat; при выходе запись удаляется из БД и из кеша.
/// </summary>
public sealed class AuthService(DbFactory dbFactory, PresenceService presence)
{
    /// <summary>Срок действия сессии. Протокол срок не задаёт — выбраны 7 дней.</summary>
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);

    /// <summary>Логин: 3–32 символа, буквы/цифры/_/- (ТЗ 3.1, 4.1).</summary>
    private static readonly Regex UserNamePattern = new("^[A-Za-z0-9_-]{3,32}$", RegexOptions.Compiled);

    private const int MinPasswordLength = 4; // ТЗ 4.1: пароль — от 4 символов

    /// <summary>Токен → пользователь + срок действия сессии (кеш в памяти, занятие 6).</summary>
    private readonly ConcurrentDictionary<string, CachedToken> _tokenCache = new();

    private sealed record CachedToken(AuthUser User, DateTime ExpiresAtUtc);

    /// <summary>
    /// Регистрация: проверка формата логина и пароля, уникальность логина без учёта регистра,
    /// хеш пароля с солью (ТЗ 3.2). Ответ — UserDto (без хеша пароля, ТЗ 3.4).
    /// </summary>
    public async Task<UserDto> RegisterAsync(RegisterRequest request, CancellationToken ct = default)
    {
        string userName = request.UserName ?? "";
        if (!UserNamePattern.IsMatch(userName))
            throw new ApiException(400, "Логин должен быть 3–32 символа: буквы, цифры, '_' или '-'");
        string password = request.Password ?? "";
        if (password.Length < MinPasswordLength)
            throw new ApiException(400, $"Пароль должен быть не короче {MinPasswordLength} символов");

        await using var db = dbFactory.Create();
        // Уникальность без учёта регистра (ТЗ 3.1); итоговый страж — уникальный индекс в БД.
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

        // Новый пользователь ещё не может быть в сети: сессий и heartbeat'ов нет.
        return ToDto(user, isOnline: false);
    }

    /// <summary>
    /// Вход: поиск пользователя без учёта регистра, проверка пароля (PBKDF2 + FixedTimeEquals),
    /// создание сессии с токеном и сроком действия (ТЗ 5.1). Ошибка входа — 401 без подробностей.
    /// </summary>
    public async Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        string lowerName = (request.UserName ?? "").ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == lowerName, ct);

        // Одна ошибка на оба случая — не раскрываем, какие логины существуют в системе.
        if (user == null || !PasswordHasher.Verify(request.Password ?? "", user.PasswordHash, user.PasswordSalt))
            throw new ApiException(401, "Неверный логин или пароль");

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); // 64 символа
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

    /// <summary>
    /// Выход: удалить сессию из БД и из кеша токенов (ТЗ 4.2).
    /// Уход в офлайн (presence-рассылка, LastSeenAt) обрабатывает UdpServer:
    /// обход раз в секунду видит, что токен больше недействителен (ТЗ 4.4: «или пользователь
    /// выполнил logout») — authService не зависит от сетевого слоя.
    /// </summary>
    public async Task LogoutAsync(string token, CancellationToken ct = default)
    {
        await using var db = dbFactory.Create();
        await db.Sessions.Where(s => s.Token == token).ExecuteDeleteAsync(ct);
        _tokenCache.TryRemove(token, out _);
    }

    /// <summary>
    /// Проверка токена: сначала кеш (без похода в БД), затем таблица Sessions;
    /// истёкшая сессия считается недействительной. null — токен неверен или истёк.
    /// </summary>
    public async Task<AuthUser?> ValidateTokenAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        if (_tokenCache.TryGetValue(token, out var cached))
        {
            if (cached.ExpiresAtUtc > DateTime.UtcNow) return cached.User;
            _tokenCache.TryRemove(token, out _); // срок вышел — убираем из кеша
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