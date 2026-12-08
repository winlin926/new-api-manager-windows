namespace NewApiManager.Infrastructure;

internal sealed class SingleInstanceCoordinator : IDisposable
{
    private const string InstanceMutexName = @"Local\NewApiManager.Wpf.Instance.v1";
    private const string ActivateEventName = @"Local\NewApiManager.Activate.v1";

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _registeredWait;

    public bool TryAcquireOrSignalExisting(Action onActivateSignal)
    {
        ArgumentNullException.ThrowIfNull(onActivateSignal);

        if (!TryAcquireInstanceMutex())
        {
            TrySignalExistingInstance();
            return false;
        }

        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, _) => onActivateSignal(),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch
        {
            // Activation wakeup is best-effort and must never prevent app startup.
        }

        return true;
    }

    public void Dispose()
    {
        _registeredWait?.Unregister(null);
        _registeredWait = null;

        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_ownsMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released on shutdown.
            }
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;
        _ownsMutex = false;
    }

    private bool TryAcquireInstanceMutex()
    {
        Mutex? mutex;
        var createdNew = false;
        try
        {
            mutex = Mutex.OpenExisting(InstanceMutexName);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            mutex = new Mutex(true, InstanceMutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        if (!createdNew)
        {
            var acquired = false;
            try
            {
                acquired = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }
        }

        _instanceMutex = mutex;
        _ownsMutex = true;
        return true;
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
            existingEvent.Set();
        }
        catch
        {
            // Existing instance might be shutting down or starting up.
        }
    }
}
