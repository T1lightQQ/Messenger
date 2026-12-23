namespace Messenger.Shared;

public record RegisterRequest(string UserName, string Password);

public record LoginRequest(string UserName, string Password);

public record LoginResponse(string Token, UserDto User);

public record SendMessageRequest(int? RecipientId, string Text);

public record UserDto(int Id, string UserName, bool IsOnline, DateTime? LastSeenAt);

public record MessageDto(int Id, int SenderId, string SenderName, int? RecipientId, string Text, DateTime SentAt);

public record ErrorDto(string Error);
