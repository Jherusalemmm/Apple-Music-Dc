using AppleMusicDC.Models;
using AppleMusicDC.Services;

namespace AppleMusicDC;

internal static class Program
{
    private const string EnsureTrayEventName = "AppleMusicDC_EnsureTray";

    [STAThread]
    private static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            StartupLogger.Log($"UnhandledException (terminating={e.IsTerminating}): {e.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            StartupLogger.Log($"UnobservedTaskException: {e.Exception}");
            e.SetObserved();
        };

        bool minimizedArg = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        using var singleInstanceMutex = new Mutex(true, "AppleMusicDC_SingleInstance", out bool isNew);
        if (!isNew)
        {
            if (!minimizedArg && EventWaitHandle.TryOpenExisting(EnsureTrayEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    _ = existingEvent.Set();
                }
                StartupLogger.Log("Second instance signaled existing tray.");
            }
            else
            {
                StartupLogger.Log($"Second instance exited silently (minimizedArg={minimizedArg}).");
            }
            return;
        }

        var settingsService = new SettingsService();
        AppSettings settings = settingsService.Load();

        using var coordinator = new PresenceCoordinator(settings);
        using var tray = new TrayIconManager(settings.Enabled, settings.StartWithWindows, () => settingsService.IsStartupEnabled());
        using var ensureTrayEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EnsureTrayEventName);
        RegisteredWaitHandle? ensureTrayWait = ThreadPool.RegisterWaitForSingleObject(
            ensureTrayEvent,
            (_, _) => tray.PostEnsureTrayIcon(),
            null,
            Timeout.Infinite,
            false);

        var uiLock = new object();

        tray.ToggleEnabledRequested += () =>
        {
            AppSettings snapshot;
            lock (uiLock)
            {
                settings.Enabled = !settings.Enabled;
                _ = settingsService.Save(settings, applyStartup: false);
                snapshot = CloneSettings(settings);
            }
            coordinator.UpdateSettings(snapshot);
            tray.UpdateStatus(coordinator.LatestState, snapshot.Enabled, snapshot.StartWithWindows);
        };

        tray.ToggleStartupRequested += () =>
        {
            AppSettings snapshot;
            lock (uiLock)
            {
                settings.StartWithWindows = !settings.StartWithWindows;
                bool applied = settingsService.Save(settings, applyStartup: true);
                if (!applied)
                    settings.StartWithWindows = settingsService.IsStartupEnabled();
                snapshot = CloneSettings(settings);
            }
            coordinator.UpdateSettings(snapshot);
            tray.UpdateStatus(coordinator.LatestState, snapshot.Enabled, snapshot.StartWithWindows);
        };

        tray.ExitRequested += tray.RequestQuit;

        coordinator.StateUpdated += state =>
        {
            bool enabled;
            bool startWithWindows;
            lock (uiLock)
            {
                enabled = settings.Enabled;
                startWithWindows = settings.StartWithWindows;
            }
            tray.UpdateStatus(state, enabled, startWithWindows);
        };

        coordinator.Start();
        StartupLogger.Log($"NativeAOT started (startWithWindows={settings.StartWithWindows}, exe={Environment.ProcessPath})");

        try
        {
            TrayIconManager.RunMessageLoop();
        }
        finally
        {
            try { _ = ensureTrayWait.Unregister(null); } catch { }
            try { tray.Dispose(); } catch { }
            try
            {
                coordinator.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                StartupLogger.Log($"NativeAOT StopAsync error: {ex.Message}");
            }
            try { singleInstanceMutex.ReleaseMutex(); } catch { }
        }
    }

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        Enabled = s.Enabled,
        StartWithWindows = s.StartWithWindows,
        StartMinimized = s.StartMinimized
    };
}
