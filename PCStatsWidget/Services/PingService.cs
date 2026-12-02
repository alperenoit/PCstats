using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PCStatsWidget.Services;

public sealed class PingService : IDisposable
{
    private readonly Ping _ping = new Ping();
    private readonly string[] _targets = new string[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" };
    private readonly string[] _targetNames = new string[] { "Cloudflare (1.1.1.1)", "Google (8.8.8.8)", "Quad9 (9.9.9.9)" };
    private int _currentTargetIndex;

    public long LastPingMs { get; private set; } = -1;
    public string CurrentTargetName => _targetNames[_currentTargetIndex];
    public string CurrentTargetAddress => _targets[_currentTargetIndex];

    public void CycleTarget()
    {
        _currentTargetIndex = (_currentTargetIndex + 1) % _targets.Length;
    }

    public async Task<long> MeasurePingAsync()
    {
        string host = _targets[_currentTargetIndex];

        // 1. Öncelik: Standart ICMP Echo Ping
        try
        {
            PingReply reply = await _ping.SendPingAsync(host, 1000);
            if (reply.Status == IPStatus.Success)
            {
                LastPingMs = reply.RoundtripTime;
                return LastPingMs;
            }
        }
        catch
        {
            // ICMP engelliyse TCP Ping yedeğine geç
        }

        // 2. Öncelik: ICMP kapalı ağlar (yurt/kurumsal firewall) için TCP 443 Handshake gecikmesi
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            using var cts = new CancellationTokenSource(1200);
            long startTicks = Stopwatch.GetTimestamp();
            await socket.ConnectAsync(host, 443, cts.Token);
            long elapsedMs = (long)Math.Round(((double)(Stopwatch.GetTimestamp() - startTicks) * 1000.0) / Stopwatch.Frequency);
            LastPingMs = Math.Max(1L, elapsedMs);
            return LastPingMs;
        }
        catch
        {
            LastPingMs = -1;
            return -1;
        }
    }

    public void Dispose()
    {
        _ping.Dispose();
    }
}
