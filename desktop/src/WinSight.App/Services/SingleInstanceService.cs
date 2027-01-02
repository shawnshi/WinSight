using System.Security.Cryptography;
using System.Text;

namespace WinSight.App.Services;

public sealed class SingleInstanceService : IDisposable
{
    public const string GlobalShutdownEventName = @"Local\WinSight_Shutdown";

    private readonly Mutex mutex;
    private readonly EventWaitHandle showEvent;
    private readonly EventWaitHandle toggleEvent;
    private readonly EventWaitHandle shutdownEvent;
    private readonly ManualResetEvent stopEvent = new(false);
    private readonly Thread listenerThread;
    private bool disposed;

    public event Action? ShowRequested;
    public event Action? ToggleRequested;
    public event Action? ShutdownRequested;

    private SingleInstanceService(Mutex mutex, EventWaitHandle showEvent, EventWaitHandle toggleEvent, EventWaitHandle shutdownEvent)
    {
        this.mutex = mutex;
        this.showEvent = showEvent;
        this.toggleEvent = toggleEvent;
        this.shutdownEvent = shutdownEvent;

        listenerThread = new Thread(ListenForSignals)
        {
            IsBackground = true,
            Name = "WinSight_SingleInstanceListener"
        };
        listenerThread.Start();
    }

    public static string ComputeDataDirHash(string dataDir)
    {
        var normalized = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes)[..12];
    }

    public static bool TrySignalShutdown(string? shutdownEventName = GlobalShutdownEventName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(shutdownEventName))
            return false;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(shutdownEventName, out var evt))
                return false;
            using (evt)
            {
                return evt.Set();
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool TryAcquire(
        string dataDir,
        bool isToggle,
        out SingleInstanceService? service,
        string? shutdownEventName = null)
    {
        var hash = ComputeDataDirHash(dataDir);
        var mutexName = $"WinSight_NativePreview_{hash}";
        var showEventName = $"WinSight_NativePreview_{hash}_Show";
        var toggleEventName = $"WinSight_NativePreview_{hash}_Toggle";

        var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        var toggleEvt = new EventWaitHandle(false, EventResetMode.AutoReset, toggleEventName);
        string effectiveShutdownName;
        if (!string.IsNullOrWhiteSpace(shutdownEventName))
        {
            effectiveShutdownName = shutdownEventName;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var defaultDataDir = WinSight.Core.WinSightPaths.ResolveDefaultDataDirectory(localAppData);
            effectiveShutdownName = string.Equals(ComputeDataDirHash(dataDir), ComputeDataDirHash(defaultDataDir), StringComparison.Ordinal)
                ? GlobalShutdownEventName
                : $"WinSight_NativePreview_{hash}_Shutdown";
        }
        var shutdownEvt = new EventWaitHandle(false, EventResetMode.AutoReset, effectiveShutdownName);

        // Do not swallow exceptions during mutex creation; true failures must not disguise as a secondary instance.
        Mutex mutex;
        try
        {
            mutex = new Mutex(true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                try
                {
                    if (isToggle) toggleEvt.Set();
                    else showEvt.Set();
                }
                catch
                {
                    // Signal error on secondary instance does not crash primary
                }
                finally
                {
                    showEvt.Dispose();
                    toggleEvt.Dispose();
                    shutdownEvt.Dispose();
                }

                service = null;
                return false;
            }
        }
        catch
        {
            showEvt.Dispose();
            toggleEvt.Dispose();
            shutdownEvt.Dispose();
            throw;
        }

        try { shutdownEvt.Reset(); } catch { }
        service = new SingleInstanceService(mutex, showEvt, toggleEvt, shutdownEvt);
        return true;
    }

    private void ListenForSignals()
    {
        var handles = new WaitHandle[] { stopEvent, showEvent, toggleEvent, shutdownEvent };
        while (true)
        {
            int index;
            try
            {
                index = WaitHandle.WaitAny(handles);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            if (index == 0 || disposed)
            {
                // stopEvent signaled
                break;
            }
            if (index == 1)
            {
                ShowRequested?.Invoke();
            }
            else if (index == 2)
            {
                ToggleRequested?.Invoke();
            }
            else if (index == 3)
            {
                ShutdownRequested?.Invoke();
                break;
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        // Wake up listener thread cleanly before disposing handles
        stopEvent.Set();
        if (listenerThread.IsAlive)
        {
            listenerThread.Join(2000);
        }

        try { mutex.ReleaseMutex(); } catch { }
        mutex.Dispose();

        stopEvent.Dispose();
        showEvent.Dispose();
        toggleEvent.Dispose();
        shutdownEvent.Dispose();
    }
}
