namespace Messenger.Server.Services;

/// <summary>
/// Аутентифицированный пользователь — результат проверки токена (AuthService.ValidateTokenAsync).
/// В сервисы передаётся этот снимок, а не сущность БД: сервисы не зависят от DbContext и соккетов.
/// </summary>
public sealed record AuthUser(int Id, string UserName);