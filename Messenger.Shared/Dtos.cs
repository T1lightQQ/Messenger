namespace Messenger.Shared;

// DTO и запросы эталонного протокола MiniMessenger (protocol.pdf, ТЗ 4.2–4.3).
// JSON — camelCase (Protocol.Json); время — UTC в формате ISO 8601.

/// <summary>Запрос регистрации: POST /api/auth/register.</summary>
public record RegisterRequest(string UserName, string Password);

/// <summary>Запрос входа: POST /api/auth/login.</summary>
public record LoginRequest(string UserName, string Password);

/// <summary>Ответ на вход: {"token","user"}.</summary>
public record LoginResponse(string Token, UserDto User);

/// <summary>Запрос отправки сообщения: TCP-пакет send / POST /api/messages.
/// recipientId == null — общий чат.</summary>
public record SendMessageRequest(int? RecipientId, string Text);

/// <summary>Пользователь без пароля: {"id","userName","isOnline","lastSeenAt"}.</summary>
public record UserDto(int Id, string UserName, bool IsOnline, DateTime? LastSeenAt);

/// <summary>Сообщение: {"id","senderId","senderName","recipientId","text","sentAt"};
/// recipientId == null — общий чат.</summary>
public record MessageDto(int Id, int SenderId, string SenderName, int? RecipientId, string Text, DateTime SentAt);

/// <summary>Ошибка: {"error"} — все ошибки HTTP-ответов и TCP-пакетов error.</summary>
public record ErrorDto(string Error);
