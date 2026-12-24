using System.Windows;
using AppleMusicDC.Models;
using AppleMusicDC.Services;

namespace AppleMusicDC;

public sealed partial class App : Application, IDisposable
{
    private const string ShowWindowEventName = "AppleMusicDC_ShowWindow";

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWait;
    private SettingsService _settingsService = null!;
    private AppSettings _settings = null!;
    private PresenceCoordinator? _coordinator;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private bool _isExiting;
    private bool _disposed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            StartupLogger.Log($"DispatcherUnhandledException: {args.Exception}");
            if (!_isExiting)
                args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            StartupLogger.Log($"UnhandledException (terminating={args.IsTerminating}): {args.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            StartupLogger.Log($"UnobservedTaskException: {args.Exception}");
            args.SetObserved();
        };

        bool minimizedArg = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, "AppleMusicDC_SingleInstance", out bool isNew);
        _ownsMutex = isNew;
        if (!isNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;

            if (!minimizedArg && EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    _ = existingEvent.Set();
                }
                StartupLogger.Log("Second instance signaled existing window.");
            }
            else
            {
                StartupLogger.Log($"Second instance exited silently (minimizedArg={minimizedArg}).");
            }

            Shutdown();
            return;
        }

        SessionEnding += (_, _) =>
        {
            StartupLogger.Log("SessionEnding received; initiating clean shutdown.");
            ExitApplication();
        };

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _showWindowWait = ThreadPool.RegisterWaitForSingleObject(
            _showWindowEvent,
            (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (_isExiting || _disposed)
                    return;
                _tray?.EnsureTrayIcon();
                ShowMainWindow();
            }),
            null,
            Timeout.Infinite,
            false);

        _settingsService = new SettingsService();
        _settings = _settingsService.Load();

        _coordinator = new PresenceCoordinator(_settings);
        _tray = new TrayIconManager();

        _tray.OpenRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isExiting || _disposed)
                return;
            ShowMainWindow();
        });
        _tray.ToggleEnabledRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isExiting || _disposed)
                return;
            TogglePresenceFromTray();
        });
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(() => ExitApplication());

        _coordinator.StateUpdated += state =>
        {
            if (_isExiting || _disposed)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isExiting || _disposed)
                    return;
                _tray?.UpdateStatus(state, _settings.Enabled);
                _mainWindow?.UpdateState(state);
            });
        };

        _coordinator.Start();

        var startMinimized = _settings.StartMinimized || minimizedArg;

        StartupLogger.Log($"Started (minimized={startMinimized}, startWithWindows={_settings.StartWithWindows}, exe={Environment.ProcessPath})");

        if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private void ShowMainWindow()
    {
        if (_isExiting || _disposed || _coordinator is null)
            return;

        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_settings, _settingsService, _coordinator, OnSettingsSaved);
            _mainWindow.Closing += (_, args) =>
            {
                if (!_isExiting)
                {
                    args.Cancel = true;
                    _mainWindow.Hide();
                }
            };
        }
        else
        {
            _mainWindow.SyncStartupStateFromSystem();
        }

        _mainWindow.UpdateState(_coordinator.LatestState);
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void OnSettingsSaved(AppSettings updated)
    {
        _settings = updated;
        if (_coordinator is not null)
            _tray?.UpdateStatus(_coordinator.LatestState, _settings.Enabled);
    }

    private void TogglePresenceFromTray()
    {
        _settings.Enabled = !_settings.Enabled;
        _settingsService.Save(_settings, applyStartup: false);
        _coordinator?.UpdateSettings(_settings);
        _mainWindow?.SyncEnabledCheckbox(_settings.Enabled);
        if (_coordinator is not null)
            _tray?.UpdateStatus(_coordinator.LatestState, _settings.Enabled);
    }

    private async void ExitApplication()
    {
        if (_isExiting)
            return;

        _isExiting = true;

        try { _mainWindow?.Hide(); } catch { }
        try { _tray?.Dispose(); } catch { }
        _tray = null;

        try
        {
            if (_coordinator is not null)
                await _coordinator.StopAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            StartupLogger.Log($"ExitApplication StopAsync error: {ex.Message}");
        }
        finally
        {
            try { _mainWindow?.Close(); } catch { }
            _mainWindow = null;
            Dispose();
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { _ = _showWindowWait?.Unregister(null); } catch { }
        try { _showWindowEvent?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _coordinator?.Dispose(); } catch { }
        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _singleInstanceMutex.Dispose(); } catch { }
        }
        _showWindowWait = null;
        _showWindowEvent = null;
        _tray = null;
        _coordinator = null;
        _singleInstanceMutex = null;
    }
}
