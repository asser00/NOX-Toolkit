using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.FrameTiming;

public sealed class EtwFrameRateMonitor : IDisposable
{
    private const string SessionName = "NOXtuner_ETW_FrameMonitor";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DwmCoreProviderGuid = new("9E9BBA3C-2E38-40CB-99F4-9E8280E8F2F1");

    private readonly FrameTimeAnalyzer _analyzer = new(240);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly object _stateLock = new();

    private TraceEventSession? _session;
    private Task? _processingTask;
    private CancellationTokenSource? _cts;
    private volatile bool _etwActive;
    private volatile int _foregroundPid;
    private string _foregroundProcessName = string.Empty;
    private string _statusMessage = "Initializing...";
    private long _lastFgCheckMs;

    public bool IsActive => _etwActive;
    public string StatusMessage => _statusMessage;
    public string ForegroundProcessName => _foregroundProcessName;
    public int ForegroundProcessId => _foregroundPid;

    public static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_session != null)
            {
                return;
            }

            if (!IsElevated())
            {
                _etwActive = false;
                _statusMessage = "ETW FPS requires Admin (Hardware monitoring active)";
                return;
            }

            try
            {
                // Clean up any orphaned session from a crashed run
                try
                {
                    TraceEventSession.GetActiveSession(SessionName)?.Dispose();
                }
                catch
                {
                    // Ignore
                }

                var session = new TraceEventSession(SessionName)
                {
                    StopOnDispose = true
                };

                session.EnableProvider(DxgiProviderGuid, TraceEventLevel.Informational, 0x1);
                session.EnableProvider(D3D9ProviderGuid, TraceEventLevel.Informational, 0x1);
                session.EnableProvider(DwmCoreProviderGuid, TraceEventLevel.Informational, 0x2);

                _session = session;
                _cts = new CancellationTokenSource();
                _etwActive = true;
                _statusMessage = "ETW Active (Anti-Cheat Safe)";

                _processingTask = Task.Factory.StartNew(
                    () => ProcessEvents(session),
                    _cts.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            catch (UnauthorizedAccessException)
            {
                _etwActive = false;
                _statusMessage = "ETW access denied — click 'Restart as Admin' for live FPS";
                DisposeSessionInternal();
            }
            catch (Exception ex)
            {
                _etwActive = false;
                _statusMessage = $"ETW unavailable: {ex.Message}";
                DisposeSessionInternal();
            }
        }
    }

    public FrameMetrics GetLatestMetrics()
    {
        UpdateForegroundProcessIfNeeded();
        return _analyzer.ComputeMetrics(_clock.Elapsed.TotalMilliseconds, _etwActive, _statusMessage, graphSamples: 60);
    }

    private void ProcessEvents(TraceEventSession session)
    {
        try
        {
            using var source = session.Source;
            source.Dynamic.All += OnDynamicEvent;
            source.Process();
        }
        catch (Exception ex)
        {
            _etwActive = false;
            _statusMessage = $"ETW stopped: {ex.Message}";
        }
    }

    private void OnDynamicEvent(TraceEvent data)
    {
        // Match Present/Start events from DXGI, D3D9, or DWM
        string eventName = data.EventName;
        if (!eventName.Contains("Present", StringComparison.OrdinalIgnoreCase) ||
            eventName.Contains("Stop", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int pid = data.ProcessID;
        if (pid <= 0 || pid == _ownProcessId)
        {
            return;
        }

        int fgPid = _foregroundPid;
        if (fgPid > 0 && pid == fgPid)
        {
            _analyzer.RecordTimestampMs(data.TimeStampRelativeMSec);
        }
    }

    private void UpdateForegroundProcessIfNeeded()
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - Interlocked.Read(ref _lastFgCheckMs) < 350)
        {
            return;
        }

        Interlocked.Exchange(ref _lastFgCheckMs, now);

        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint pidU);
            int pid = (int)pidU;
            if (pid <= 0 || pid == _ownProcessId || pid == _foregroundPid)
            {
                return;
            }

            string procName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById(pid);
                procName = proc.ProcessName;
            }
            catch
            {
                procName = $"PID {pid}";
            }

            _foregroundPid = pid;
            _foregroundProcessName = procName;
            _analyzer.SetTargetProcess(pid, procName);
        }
        catch
        {
            // Ignore transient window query errors
        }
    }

    private void DisposeSessionInternal()
    {
        try
        {
            _cts?.Cancel();
        }
        catch { }

        try
        {
            _session?.Stop(noThrow: true);
            _session?.Dispose();
        }
        catch { }

        _session = null;
        _cts?.Dispose();
        _cts = null;
        _etwActive = false;
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            DisposeSessionInternal();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
