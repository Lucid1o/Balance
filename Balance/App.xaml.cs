using System.Threading;
using System.Windows;
using Balance.Audio;
using Balance.Services;
using Balance.UI;

namespace Balance;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private ThemeManager? _themeManager;
    private PersistenceService? _persistence;
    private DuckingEngine? _engine;
    private GlobalHotkeyService? _hotkey;
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\BalanceAudioDuckingSingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Balance is already running. Check your system tray.", "Balance",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) => SafeRestore();
        DispatcherUnhandledException += (_, args) =>
        {
            SafeRestore();
            args.Handled = false;
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeRestore();
        SessionEnding += (_, _) => SafeRestore();

        _persistence = new PersistenceService();
        var settings = _persistence.LoadSettings();

        // Remove stale misclassified overrides from the old hard-coded prompt flow (Steam shown as Music).
        bool cleaned = false;
        if (settings.UserCategories.TryGetValue("steam", out var steamCat) && steamCat == Models.AppCategory.Music)
        {
            settings.UserCategories.Remove("steam");
            cleaned = true;
        }
        if (cleaned)
            _persistence.SaveSettings(settings);

        var classifier = new AppClassifier(settings, _persistence);

        _themeManager = new ThemeManager();
        _engine = new DuckingEngine(settings, _persistence, classifier);

        _tray = new TrayIconService(
            onOpen: () => Dispatcher.BeginInvoke(ShowMainWindow),
            onToggleEnabled: () => Dispatcher.BeginInvoke(() =>
            {
                if (_engine is null)
                    return;
                bool next = !_engine.IsEnabled;
                _engine.IsEnabled = next;
                _tray?.UpdateState(next);
                _mainWindow?.SyncEnabledStateFromTray(next);
            }),
            onQuit: () => Dispatcher.BeginInvoke(() =>
            {
                _mainWindow?.PrepareForQuit();
                Shutdown();
            }));

        _tray.UpdateState(settings.IsEnabled);

        _mainWindow = new MainWindow(_engine, _themeManager, _tray, settings);
        MainWindow = _mainWindow;
        _mainWindow.Show();

        _hotkey = new GlobalHotkeyService(() => Dispatcher.BeginInvoke(() => _engine?.SwapMainSource()));

        _engine.Start();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
            return;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
    }

    private void SafeRestore()
    {
        try { _engine?.RestoreAllAndSave(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SafeRestore();

        try { _hotkey?.Dispose(); } catch { }
        try { _engine?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _themeManager?.Dispose(); } catch { }

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
