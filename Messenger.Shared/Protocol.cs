using System.Text.Json;

namespace Messenger.Shared;

public static class Protocol
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string UdpMagic = "MINIMSG ";

    public const int HttpPort = 5080;
    public const int TcpPort = 5081;
    public const int UdpPort = 5082;

    public const string ServerName = "MiniMessenger";
}
