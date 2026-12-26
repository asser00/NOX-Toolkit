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
    private readonly object _throughputLock = new();
    private readonly Task _loopTask;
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
    private int _disposed;

    public bool Paused
    {
        get => _paused;
        set
        {
            lock (_throughputLock)
            {
                if (value && !_paused)
                {
                    _prevRxBytes = -1;
                    _prevTxBytes = -1;
                    _prevSampleUtc = DateTime.MinValue;
                    _prevPingMs = -1;
                    Volatile.Write(ref _jitterMs, 0);
                    Volatile.Write(ref _downloadMbPerSec, 0.0);
                    Volatile.Write(ref _uploadMbPerSec, 0.0);
                }
                _paused = value;
            }
        }
    }

    public NetworkPingService(string host = "1.1.1.1")
    {
        _host = host;
        // Run initial baseline + loop fully on background thread (zero UI-thread blocking)
        _loopTask = Task.Run(LoopAsync);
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

            lock (_throughputLock)
            {
                if (_paused) return;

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
        }
        catch { }
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            using var ping = new Ping();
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
                        int prev = Interlocked.Exchange(ref _prevPingMs, ms);
                        int jitter = prev >= 0 ? Math.Abs(ms - prev) : 0;
                        Volatile.Write(ref _pingMs, ms);
                        Volatile.Write(ref _jitterMs, jitter);
                        _isOnline = true;
                    }
                    else
                    {
                        _isOnline = false;
                        Interlocked.Exchange(ref _prevPingMs, -1);
                        Volatile.Write(ref _pingMs, -1);
                        Volatile.Write(ref _jitterMs, 0);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    _isOnline = false;
                    Interlocked.Exchange(ref _prevPingMs, -1);
                    Volatile.Write(ref _pingMs, -1);
                    Volatile.Write(ref _jitterMs, 0);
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
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        _ = _loopTask.ContinueWith(
            _ => { try { _cts.Dispose(); } catch { } },
            TaskScheduler.Default);
    }
}
