using System.Configuration;
using System.Data;
using System.Windows;

namespace NewApiManager.Wpf;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private const string InstanceMutexName = @"Local\NewApiManager.Wpf.Instance.v1";
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

    protected override void OnStartup(StartupEventArgs eventArgs)
    {
        if (!TryAcquireInstanceMutex())
        {
            MessageBox.Show(
                "New API 管理器已经在运行。",
                "New API 管理器",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(eventArgs);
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
            // Held by another user session or an elevated process; treat it as a running instance.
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
                // A previous instance crashed without releasing the mutex; take over ownership.
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }
        }

        _instanceMutex = mutex;
        _ownsInstanceMutex = true;
        return true;
    }

    protected override void OnExit(ExitEventArgs eventArgs)
    {
        if (_ownsInstanceMutex && _instanceMutex is not null)
        {
            _instanceMutex.ReleaseMutex();
        }

        _instanceMutex?.Dispose();
        base.OnExit(eventArgs);
    }
}
