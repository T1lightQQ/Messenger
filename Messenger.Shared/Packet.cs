using System.Text.Json;

namespace Messenger.Shared;

public sealed class Packet
{
    public string Type { get; set; } = "";

    public JsonElement? Data { get; set; }

    public static Packet Create(string type, object? data = null) => new()
    {
        Type = type,
        Data = data == null ? null : JsonSerializer.SerializeToElement(data, Protocol.Json),
    };

    public T GetData<T>() => Data!.Value.Deserialize<T>(Protocol.Json)!;
}
