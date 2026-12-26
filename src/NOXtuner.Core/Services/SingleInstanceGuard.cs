namespace NOXtuner.Core.Services;

/// <summary>
/// Lightweight single-instance guard using a named Mutex + EventWaitHandle.
/// Secondary launches signal the existing instance to restore its window and exit cleanly.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\NOXtuner_SingleInstance_Mutex";
    public const string DefaultActivateEventName = @"Local\NOXtuner_SingleInstance_Activate";

    private readonly string _activateEventName;
    private readonly Mutex? _mutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _waitRegistration;
    private bool _ownsMutex;
    private int _disposed;

    public bool IsPrimaryInstance => _ownsMutex;

    public event Action? ActivationRequested;

    public SingleInstanceGuard(
        string mutexName = DefaultMutexName,
        string activateEventName = DefaultActivateEventName)
    {
        _activateEventName = activateEventName;

        try
        {
            _mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
            if (createdNew)
            {
                _ownsMutex = true;
            }
            else
            {
                try
                {
                    // If previous process died unexpectedly, try acquiring without blocking
                    _ownsMutex = _mutex.WaitOne(0, exitContext: false);
                }
                catch (AbandonedMutexException)
                {
                    _ownsMutex = true;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Existing instance is running at a higher integrity level (e.g., elevated via Task Scheduler)
            _ownsMutex = false;
            _mutex = null;
        }

        if (_ownsMutex)
        {
            try
            {
                _activateEvent = new EventWaitHandle(
                    initialState: false,
                    mode: EventResetMode.AutoReset,
                    name: _activateEventName);

                _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
                    _activateEvent,
                    static (state, timedOut) =>
                    {
                        if (!timedOut && state is SingleInstanceGuard self && Volatile.Read(ref self._disposed) == 0)
                        {
                            self.ActivationRequested?.Invoke();
                        }
                    },
                    this,
                    Timeout.Infinite,
                    executeOnlyOnce: false);
            }
            catch
            {
                try { _activateEvent?.Dispose(); } catch { }
                _activateEvent = null;
                try { _mutex?.ReleaseMutex(); } catch { }
                try { _mutex?.Dispose(); } catch { }
                _mutex = null;
                _ownsMutex = false;
                throw;
            }
        }
    }

    public bool SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_activateEventName, out var existing))
            {
                using (existing)
                {
                    return existing.Set();
                }
            }
        }
        catch
        {
            // Existing instance may be shutting down or running with different integrity level
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            if (_waitRegistration != null)
            {
                var waitDone = new ManualResetEvent(false);
                if (_waitRegistration.Unregister(waitDone))
                {
                    if (waitDone.WaitOne(200))
                    {
                        waitDone.Dispose();
                    }
                    // If WaitOne timed out, do NOT dispose waitDone while ThreadPool still holds a reference to signal it
                }
                else
                {
                    waitDone.Dispose();
                }
            }
        }
        catch { }
        _waitRegistration = null;

        try
        {
            _activateEvent?.Dispose();
        }
        catch { }
        _activateEvent = null;

        if (_ownsMutex && _mutex != null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch { }
            _ownsMutex = false;
        }

        try
        {
            _mutex?.Dispose();
        }
        catch { }
    }
}
