using System.Text.Json;

namespace Messenger.Shared;

/// <summary>
/// Конверт TCP-пакета (ТЗ 4.3, занятие 6): {"type": "&lt;тип&gt;", "data": {...}}.
/// data может отсутствовать или быть null для пакетов без данных.
/// </summary>
public sealed class Packet
{
    /// <summary>Тип пакета: auth, auth_ok, auth_error, send, message, presence, error, ping, pong.</summary>
    public string Type { get; set; } = "";

    /// <summary>Данные пакета; разбираются по типу через <see cref="GetData{T}"/>.</summary>
    public JsonElement? Data { get; set; }

    public static Packet Create(string type, object? data = null) => new()
    {
        Type = type,
        Data = data == null ? null : JsonSerializer.SerializeToElement(data, Protocol.Json),
    };

    public T GetData<T>() => Data!.Value.Deserialize<T>(Protocol.Json)!;
}
