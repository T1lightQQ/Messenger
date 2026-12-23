namespace Messenger.Server.Data;

/// <summary>
/// Пользователь мессенджера (ТЗ 3.1).
/// UserName: 3–32 символа (буквы, цифры, '_', '-'), без учёта регистра, уникальный индекс.
/// Минимальная длина и допустимые символы проверяет приложение при регистрации (этап 3).
/// Пароль не хранится в открытом виде — только PBKDF2-хеш и соль (ТЗ 3.2).
/// </summary>
public class User
{
    public int Id { get; set; }

    public string UserName { get; set; } = "";

    public string PasswordHash { get; set; } = "";

    public string PasswordSalt { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>Момент последнего «в сети» (UDP heartbeat); null — ещё не был (ТЗ 3.1).</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>Сообщения, отправленные этим пользователем (Cascade при удалении).</summary>
    public ICollection<Message> SentMessages { get; set; } = new List<Message>();
}