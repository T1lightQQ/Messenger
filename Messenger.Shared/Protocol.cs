using System.Text.Json;

namespace Messenger.Shared;

/// <summary>
/// Общие настройки протокола (ТЗ 4.1, занятие 6): все тексты — UTF-8;
/// JSON — camelCase, один и тот же набор настроек у сервера и клиента.
/// </summary>
public static class Protocol
{
    /// <summary>JsonSerializerDefaults.Web: camelCase при записи, регистр не важен при чтении.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Префикс UDP-датаграмм: каждая начинается с "MINIMSG " (protocol.pdf) —
    /// с завершающим пробелом: "MINIMSG DISCOVER", "MINIMSG HERE ...", "MINIMSG ALIVE ...".
    /// </summary>
    public const string UdpMagic = "MINIMSG ";

    /// <summary>Каналы и порты эталонного протокола (protocol.pdf, ТЗ 4.1).</summary>
    public const int HttpPort = 5080;
    public const int TcpPort = 5081;
    public const int UdpPort = 5082;

    /// <summary>Имя сервера: GET /api/health {"name"} и датаграмма "MINIMSG HERE &lt;имя&gt;|&lt;httpPort&gt;|&lt;tcpPort&gt;".</summary>
    public const string ServerName = "MiniMessenger";
}
