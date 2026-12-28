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
    private static readonly Guid DxgKrnlProviderGuid = new("802ec45a-1e99-4b83-9920-87c98277ba9d");
    private static readonly Guid DwmCoreProviderGuid = new("9E9BBA3C-2E38-40CB-99F4-9E8280E8F2F1");

    // Microsoft-Windows-DxgKrnl event IDs for Present / Flip / Blit (covers OpenGL, Vulkan, DX11, DX12, UWP)
    private const int DxgKrnlBlitInfoId = 166;
    private const int DxgKrnlFlipInfoId = 168;
    private const int DxgKrnlPresentHistoryStartId = 171;
    private const int DxgKrnlPresentInfoId = 184;

    private readonly FrameTimeAnalyzer _analyzer = new(1024);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly object _stateLock = new();

    private TraceEventSession? _session;
    private Task? _processingTask;
    private CancellationTokenSource? _cts;
    private volatile bool _etwActive;
    private bool _disposed;
    private volatile int _foregroundPid;
    private string _foregroundProcessName = string.Empty;
    private string _statusMessage = "Initializing...";
    private long _lastFgCheckMs = -1000;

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
            if (_disposed || _session != null)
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
                    if (TraceEventSession.GetActiveSession(SessionName) is { } existing)
                    {
                        existing.Stop(noThrow: true);
                        existing.Dispose();
                    }
                }
                catch
                {
                    // Ignore
                }

                var session = new TraceEventSession(SessionName)
                {
                    StopOnDispose = true,
                    BufferSizeMB = 4
                };
                _session = session;

                session.EnableProvider(DxgiProviderGuid, TraceEventLevel.Informational, 0x1);
                session.EnableProvider(D3D9ProviderGuid, TraceEventLevel.Informational, 0x1);
                // DxgKrnl Base keyword (0x1) captures OpenGL (Minecraft javaw), Vulkan, DX11/DX12 Flip & Blit presents!
                session.EnableProvider(DxgKrnlProviderGuid, TraceEventLevel.Informational, 0x1);

                _cts = new CancellationTokenSource();
                _etwActive = true;
                _statusMessage = "ETW Active (Anti-Cheat Safe)";

                _processingTask = Task.Factory.StartNew(
                    () => ProcessEvents(session, _cts.Token),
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

    private void ProcessEvents(TraceEventSession session, CancellationToken ct)
    {
        try
        {
            using var reg = ct.Register(() =>
            {
                try { session.Stop(noThrow: true); } catch { }
            });
            using var source = session.Source;
            source.Dynamic.All += OnDynamicEvent;
            source.Process();
        }
        catch (Exception ex)
        {
            _statusMessage = $"ETW stopped: {ex.Message}";
        }
        finally
        {
            _etwActive = false;
            CancellationTokenSource? ctsToDispose = null;
            lock (_stateLock)
            {
                if (ReferenceEquals(_session, session))
                {
                    try { session.Dispose(); } catch { }
                    _session = null;
                    _processingTask = null;
                    ctsToDispose = _cts;
                    _cts = null;
                }
            }
            try { ctsToDispose?.Dispose(); } catch { }
        }
    }

    private void OnDynamicEvent(TraceEvent data)
    {
        int pid = data.ProcessID;
        if (pid <= 0 || pid == _ownProcessId)
        {
            return;
        }

        int fgPid = _foregroundPid;
        if (fgPid <= 0 || pid != fgPid)
        {
            return;
        }

        bool isPresentEvent = false;
        if (data.ProviderGuid == DxgKrnlProviderGuid)
        {
            int id = (int)data.ID;
            isPresentEvent = id is DxgKrnlPresentInfoId or DxgKrnlFlipInfoId or DxgKrnlBlitInfoId or DxgKrnlPresentHistoryStartId;
            if (!isPresentEvent)
            {
                string evName = data.EventName;
                isPresentEvent = (evName.Contains("Present", StringComparison.OrdinalIgnoreCase) ||
                                  evName.Contains("Flip", StringComparison.OrdinalIgnoreCase)) &&
                                 !evName.Contains("Stop", StringComparison.OrdinalIgnoreCase) &&
                                 !evName.Contains("End", StringComparison.OrdinalIgnoreCase) &&
                                 !evName.Contains("Complete", StringComparison.OrdinalIgnoreCase);
            }
        }
        else
        {
            // DXGI / D3D9 Present Start events
            string eventName = data.EventName;
            isPresentEvent = eventName.Contains("Present", StringComparison.OrdinalIgnoreCase) &&
                             !eventName.Contains("Stop", StringComparison.OrdinalIgnoreCase) &&
                             !eventName.Contains("End", StringComparison.OrdinalIgnoreCase);
        }

        if (isPresentEvent)
        {
            _analyzer.RecordTimestampMs(data.TimeStampRelativeMSec, _clock.Elapsed.TotalMilliseconds);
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
            if (pid <= 0 || pid == _ownProcessId)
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

            // UWP / Microsoft Store games (e.g. Minecraft Bedrock, Forza, Xbox Game Pass) are hosted inside ApplicationFrameHost.exe;
            // resolve the real child CoreWindow PID so ETW Present events match the actual game!
            if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                int childPid = FindHostedUwpChildPid(hwnd, pid);
                if (childPid > 0 && childPid != _ownProcessId)
                {
                    pid = childPid;
                    try
                    {
                        using var childProc = Process.GetProcessById(childPid);
                        procName = childProc.ProcessName;
                    }
                    catch
                    {
                        procName = $"PID {childPid}";
                    }
                }
            }

            if (pid == _foregroundPid)
            {
                return;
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
        TraceEventSession? session;
        Task? task;
        CancellationTokenSource? cts;

        lock (_stateLock)
        {
            session = _session;
            task = _processingTask;
            cts = _cts;

            _session = null;
            _processingTask = null;
            _cts = null;
            _etwActive = false;
        }

        // Release _stateLock BEFORE stopping/waiting so ProcessEvents()'s finally block can never deadlock!
        try { cts?.Cancel(); } catch { }
        try { session?.Stop(noThrow: true); } catch { }

        if (task != null)
        {
            try { task.Wait(1000); } catch { }
        }

        try { session?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        DisposeSessionInternal();
    }

    private static int FindHostedUwpChildPid(IntPtr parentHwnd, int hostPid)
    {
        int foundPid = 0;
        EnumChildWindows(parentHwnd, (childHwnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(childHwnd, out uint cpid);
            if (cpid > 4 && (int)cpid != hostPid)
            {
                foundPid = (int)cpid;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return foundPid;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
}
