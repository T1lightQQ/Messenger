namespace Messenger.Server.Services;

/// <summary>
/// Ошибка бизнес-логики с HTTP-кодом состояния (ТЗ 5.3, занятие 6):
/// в HTTP — ответ с кодом <see cref="StatusCode"/> и телом {"error": message};
/// в TCP — пакет {"type":"error","data":{"error": message}}.
/// </summary>
public sealed class ApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}