using System.Net.Sockets;
using System.Text;
using Messenger.Shared;

namespace Messenger.ClientCore;

public sealed class PresenceHeartbeat : IDisposable
{
    public const int IntervalMs = 3000;

    private readonly string _host;
    private readonly string _token;
    private readonly int _intervalMs;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private Task? _loop;

    public PresenceHeartbeat(string host, string token, int intervalMs = IntervalMs)
    {
        _host = host;
        _token = token;
        _intervalMs = intervalMs;
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_loop != null)
                return;
            _cts = new CancellationTokenSource();
            _udp = new UdpClient();
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _cts?.Cancel();
            try { _udp?.Close(); } catch (Exception) {  }
            _udp?.Dispose();
            _udp = null;
            _cts = null;
            _loop = null;
        }
    }

    public void Dispose() => Stop();

    private async Task RunAsync(CancellationToken ct)
    {
        byte[] packet = Encoding.UTF8.GetBytes($"{Protocol.UdpMagic}ALIVE {_token}");
        try
        {
            await SendOnceAsync(packet);
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_intervalMs));
            while (await timer.WaitForNextTickAsync(ct))
                await SendOnceAsync(packet);
        }
        catch (OperationCanceledException) {  }
        catch (ObjectDisposedException) {  }
    }

    private async Task SendOnceAsync(byte[] packet)
    {
        UdpClient? udp = _udp;
        if (udp == null)
            return;
        try { await udp.SendAsync(packet, packet.Length, _host, Protocol.UdpPort); }
        catch (SocketException) {  }
        catch (ObjectDisposedException) {  }
    }
}