using System.Net.NetworkInformation;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Diagnostics;

/// <summary>
/// Lightweight background ICMP ping, jitter &amp; upload/download throughput monitor (every 2.5 s, zero UI-thread blocking).
/// </summary>
public sealed class NetworkPingService : IDisposable
{
    private readonly string _host;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _isOnline;
    private volatile bool _paused;
    private int _pingMs = -1;
    private int _jitterMs;
    private int _prevPingMs = -1;
    private double _downloadMbPerSec;
    private double _uploadMbPerSec;
    private long _prevRxBytes = -1;
    private long _prevTxBytes = -1;
    private DateTime _prevSampleUtc = DateTime.MinValue;
    private bool _disposed;

    public bool Paused
    {
        get => _paused;
        set
        {
            if (value && !_paused)
            {
                _prevRxBytes = -1;
                _prevTxBytes = -1;
                _prevSampleUtc = DateTime.MinValue;
                Volatile.Write(ref _downloadMbPerSec, 0.0);
                Volatile.Write(ref _uploadMbPerSec, 0.0);
            }
            _paused = value;
        }
    }

    public NetworkPingService(string host = "1.1.1.1")
    {
        _host = host;
        SampleThroughput();
        _ = Task.Run(LoopAsync);
    }

    public NetworkMetrics GetLatest() => new(
        Volatile.Read(ref _pingMs),
        Volatile.Read(ref _jitterMs),
        _isOnline,
        Volatile.Read(ref _downloadMbPerSec),
        Volatile.Read(ref _uploadMbPerSec));

    private void SampleThroughput()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }
                try
                {
                    var stats = ni.GetIPStatistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }
                catch { }
            }

            DateTime now = DateTime.UtcNow;
            if (_prevRxBytes >= 0 && _prevTxBytes >= 0 && _prevSampleUtc != DateTime.MinValue)
            {
                double dt = (now - _prevSampleUtc).TotalSeconds;
                if (dt >= 0.5)
                {
                    const double bytesPerMb = 1024.0 * 1024.0;
                    double dn = Math.Max(0.0, (rx - _prevRxBytes) / bytesPerMb / dt);
                    double up = Math.Max(0.0, (tx - _prevTxBytes) / bytesPerMb / dt);
                    Volatile.Write(ref _downloadMbPerSec, dn);
                    Volatile.Write(ref _uploadMbPerSec, up);
                }
            }
            _prevRxBytes = rx;
            _prevTxBytes = tx;
            _prevSampleUtc = now;
        }
        catch { }
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        using var ping = new Ping();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_paused)
                {
                    try
                    {
                        await Task.Delay(2500, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                SampleThroughput();
                try
                {
                    var reply = await ping.SendPingAsync(_host, TimeSpan.FromMilliseconds(1500), buffer: null, options: null, cancellationToken: ct);
                    if (reply.Status == IPStatus.Success)
                    {
                        int ms = (int)reply.RoundtripTime;
                        int prev = _prevPingMs;
                        int jitter = prev >= 0 ? Math.Abs(ms - prev) : 0;
                        _prevPingMs = ms;
                        Volatile.Write(ref _pingMs, ms);
                        Volatile.Write(ref _jitterMs, jitter);
                        _isOnline = true;
                    }
                    else
                    {
                        _isOnline = false;
                        Volatile.Write(ref _pingMs, -1);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    _isOnline = false;
                    Volatile.Write(ref _pingMs, -1);
                }

                try
                {
                    await Task.Delay(2500, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            try { _cts.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch { }
    }
}
