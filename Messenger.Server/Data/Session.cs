namespace Messenger.Server.Data;

/// <summary>
/// Сессия (токен) — ТЗ 3.1, занятие 6: токен выдаётся при входе по HTTP
/// и затем проверяется в TCP- и UDP-каналах.
/// Token: до 64 символов, уникальный индекс.
/// </summary>
public class Session
{
    public int Id { get; set; }

    public string Token { get; set; } = "";

    public int UserId { get; set; }

    /// <summary>При удалении пользователя его сессии удаляются (Cascade).</summary>
    public User User { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    /// <summary>Срок действия сессии (UTC).</summary>
    public DateTime ExpiresAt { get; set; }
}