using System.Net;
using System.Net.Sockets;
using System.Text;
using Messenger.Shared;

namespace Messenger.ClientCore;

/// <summary>
/// Сервер, найденный в сети (ТЗ 6.1): имя, http-порт, tcp-порт.
/// </summary>
/// <param name="Address">Адрес сервера глазами клиента: берётся из адреса отправителя
/// ответа HERE (ТЗ 4.4: «адрес сервера клиент берёт из адреса отправителя ответа HERE»).</param>
public sealed record DiscoveredServer(string Name, int HttpPort, int TcpPort, IPAddress Address);

/// <summary>
/// Поиск серверов в сети по UDP (ТЗ 6.1, 4.4): посылает «MINIMSG DISCOVER» на broadcast
/// (255.255.255.255) и loopback (127.0.0.1), всё окно таймаута собирает ответы
/// «MINIMSG HERE &lt;имя&gt;|&lt;httpPort&gt;|&lt;tcpPort&gt;» (занятие 2: «2 секунды собирает ответы»),
/// дубликаты (один сервер, два маршрута доставки) отсекает по имени и портам.
/// </summary>
public static class ServerDiscovery
{
    /// <summary>Окно сбора ответов по умолчанию (занятие 2: 2 секунды).</summary>
    public const int DefaultTimeoutMs = 2000;

    public static async Task<List<DiscoveredServer>> DiscoverAsync(int timeoutMs = DefaultTimeoutMs)
    {
        List<DiscoveredServer> found = new();
        using UdpClient udp = new() { EnableBroadcast = true };
        byte[] discover = Encoding.UTF8.GetBytes($"{Protocol.UdpMagic}DISCOVER");

        // ТЗ 6.1: DISCOVER на broadcast и loopback (локальный сервер виден обоими маршрутами).
        foreach (string target in new[] { "255.255.255.255", "127.0.0.1" })
        {
            try { await udp.SendAsync(discover, discover.Length, target, Protocol.UdpPort); }
            catch (SocketException) { /* не все сети принимают broadcast — loopback прикроет локальный сервер */ }
        }

        // Окно сбора — всё до таймаута: ReceiveAsync по истечении бросает OperationCanceledException.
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
            catch (SocketException) { /* например ICMP «порт недостижим» на broadcast — игнорируем */ }
        }

        found.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        return found;
    }

    /// <summary>Разбирает «MINIMSG HERE &lt;имя&gt;|&lt;httpPort&gt;|&lt;tcpPort&gt;» (ТЗ 4.4); не HERE — null.</summary>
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