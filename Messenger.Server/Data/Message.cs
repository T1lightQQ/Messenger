namespace Messenger.Server.Data;

/// <summary>
/// Сообщение (ТЗ 3.1). Text: до 2000 символов, непустой (проверка приложения).
/// RecipientId == null — сообщение общего чата.
/// </summary>
public class Message
{
    public int Id { get; set; }

    public string Text { get; set; } = "";

    public DateTime SentAt { get; set; }

    public int SenderId { get; set; }

    /// <summary>Отправитель; при удалении пользователя его сообщения удаляются (Cascade).</summary>
    public User Sender { get; set; } = null!;

    public int? RecipientId { get; set; }

    /// <summary>Получатель личного сообщения; null — общий чат.
    /// Удаление пользователя, которому кто-то писал, запрещено (Restrict).</summary>
    public User? Recipient { get; set; }
}