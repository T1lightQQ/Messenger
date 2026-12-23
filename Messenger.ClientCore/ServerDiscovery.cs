using System.Net;
using System.Net.Sockets;
using System.Text;
using Messenger.Shared;

namespace Messenger.ClientCore;

public sealed record DiscoveredServer(string Name, int HttpPort, int TcpPort, IPAddress Address);

public static class ServerDiscovery
{
    public const int DefaultTimeoutMs = 2000;

    public static async Task<List<DiscoveredServer>> DiscoverAsync(int timeoutMs = DefaultTimeoutMs)
    {
        List<DiscoveredServer> found = new();
        using UdpClient udp = new() { EnableBroadcast = true };
        byte[] discover = Encoding.UTF8.GetBytes($"{Protocol.UdpMagic}DISCOVER");

        foreach (string target in new[] { "255.255.255.255", "127.0.0.1" })
        {
            try { await udp.SendAsync(discover, discover.Length, target, Protocol.UdpPort); }
            catch (SocketException) {  }
        }

        using CancellationTokenSource cts = new(timeoutMs);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(cts.Token);
                DiscoveredServer? server = ParseHere(result.Buffer, result.RemoteEndPoint.Address);
                if (server != null &&
                    !found.Any(s => s.Name == server.Name && s.HttpPort == server.HttpPort && s.TcpPort == server.TcpPort))
                {
                    found.Add(server);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) {  }
        }

        found.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        return found;
    }

    private static DiscoveredServer? ParseHere(byte[] buffer, IPAddress address)
    {
        string text = Encoding.UTF8.GetString(buffer);
        const string prefix = Protocol.UdpMagic + "HERE ";
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        string[] parts = text[prefix.Length..].Split('|');
        if (parts.Length != 3)
            return null;
        if (!int.TryParse(parts[1], out int httpPort) || !int.TryParse(parts[2], out int tcpPort))
            return null;

        return new DiscoveredServer(parts[0], httpPort, tcpPort, address);
    }
}