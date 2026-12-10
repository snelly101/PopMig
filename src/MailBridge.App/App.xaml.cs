using System.Windows;
using System.Windows.Threading;
using MailBridge.App.Services;
using MailBridge.App.ViewModels;
using MailBridge.Hosting;
using MailBridge.Ipc;

namespace MailBridge.App;

/// <summary>
/// MailBridge.UI.exe. One instance per Windows user. Started at sign-in with --startup (minimised to the
/// notification area) or from the Start menu. It makes sure the per-user agent is running and shows only
/// what the agent reports; it never opens the state database itself.
/// </summary>
public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _activateWait;
    /// <summary>Set by "MailBridge.exe --shutdown": stop for this user on purpose, without asking and without relaunching the agent.</summary>
    private EventWaitHandle? _shutdownSignal;
    private RegisteredWaitHandle? _shutdownWait;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private ShellViewModel? _shell;
    private DispatcherTimer? _timer;
    private AgentGateway? _gateway;
    private AppPaths _paths = null!;
    private bool _exiting;

    private sealed class DeferredNotifier : INotifier
    {
        public INotifier? Target { get; set; }
        public void Notify(string title, string message, NotificationKind kind) => Target?.Notify(title, message, kind);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var startup = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        _paths = new AppPaths();

        // Single instance per user: a second launch asks the first to show its window and exits.
        var key = AppPaths.UserKey();
        _single = new Mutex(true, "SnelsonServer.MailBridge.UI." + key, out var first);
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, "SnelsonServer.MailBridge.UI.Activate." + key);
        if (!first)
        {
            if (!startup) _activate.Set();
            _single.Dispose();
            _single = null;
            Shutdown(0);
            return;
        }

        var uiState = new FileUiStateStore(Path.Combine(_paths.UserData, "ui-state.json"));
        // The installation starts MailBridge for every user at sign-in. For a user who has never configured it,
        // or who switched "start at sign-in" off, that start ends here without doing anything.
        if (startup && (!File.Exists(_paths.Database) || !uiState.Load().StartAtSignIn))
        {
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        var theme = LoadResources(this, "System");

        var notifier = new DeferredNotifier();
        // Created before the agent can be started, and asked by the gateway before every start: once the command
        // line has signalled a deliberate shutdown, a stopped agent is never brought back by this application.
        _shutdownSignal = SessionSignals.CreateUiShutdownEvent();
        var shutdownSignal = _shutdownSignal;
        _gateway = new AgentGateway(ct => AgentClient.ConnectAsync(2000, null, ct), new ProcessAgentLauncher(Path.Combine(AppContext.BaseDirectory, "MailBridge.Agent.exe")),
            null, () => shutdownSignal != null && IsSet(shutdownSignal));
        var services = new AppServices(_gateway, new DialogService(() => _window), new FilePicker(() => _window), new SignInService(_paths, () => _window),
            new SystemClock(), new ShellService(), notifier, theme, uiState);
        _shell = new ShellViewModel(services);
        // The local migration state was removed: the agent has stopped for good, so the application closes without asking.
        _shell.ExitRequested += () => Dispatcher.BeginInvoke(CloseAfterStateRemoval);
        _window = new MainWindow(_shell, HideToTray);
        MainWindow = _window;
        _tray = new TrayIcon(_shell, ShowWindow, page => { ShowWindow(); _ = _shell.NavigateAsync(page); }, ExitAsync);
        notifier.Target = _tray;

        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        if (_shutdownSignal != null)
            _shutdownWait = ThreadPool.RegisterWaitForSingleObject(_shutdownSignal, (_, _) => Dispatcher.BeginInvoke(() => { _ = StopOnSignalAsync(); }), null, Timeout.Infinite, executeOnlyOnce: true);
        if (!startup) ShowWindow();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) =>
        {
            if (_shell != null && !_exiting) await _shell.TickAsync(_window is { IsVisible: true, WindowState: not WindowState.Minimized });
        };
        await _shell.InitialiseAsync();
        _timer.Start();
    }

    /// <summary>
    /// Selects the control theme, then merges the brand colours and the shared styles, in that order. Used by
    /// start-up and by the rendering tests so both load exactly the same resources.
    /// </summary>
    public static ThemeService LoadResources(Application app, string mode)
    {
        var theme = new ThemeService();
        theme.Apply(mode);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MailBridge.UI;component/Themes/Styles.xaml") });
        return theme;
    }

    private void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Closing the window keeps MailBridge running in the notification area; the engineer is told once.</summary>
    private void HideToTray()
    {
        _window?.Hide();
        if (_shell != null && _shell.ShouldShowCloseNotice())
            _tray?.Notify(ShellViewModel.ProductName, ShellViewModel.CloseNotice, NotificationKind.Info);
    }

    /// <summary>Exit from the notification-area menu: confirm, stop the agent, then leave.</summary>
    private async Task ExitAsync()
    {
        if (_shell == null || _exiting) return;
        if (!await _shell.ConfirmExitAsync()) return;
        _exiting = true;
        _timer?.Stop();
        _window?.AllowClose();
        _window?.Close();
        Shutdown(0);
    }

    /// <summary>
    /// After confirmed local state removal. The agent has already stopped itself and is not started again; the
    /// notification icon is removed and the application exits. Nothing is asked: the engineer confirmed by typing.
    /// </summary>
    private void CloseAfterStateRemoval()
    {
        if (_exiting) return;
        _exiting = true;
        _timer?.Stop();
        _tray?.Dispose();
        _tray = null;
        _window?.AllowClose();
        _window?.Close();
        Shutdown(0);
    }

    private static bool IsSet(EventWaitHandle signal)
    {
        try { return signal.WaitOne(0); }
        catch (ObjectDisposedException) { return true; }   // only disposed while exiting
    }

    /// <summary>
    /// "MailBridge.exe --shutdown" (an upgrade, or an engineer): no question is asked. The agent is not started
    /// again, it is asked to stop, the notification icon is removed and the application exits.
    /// </summary>
    private async Task StopOnSignalAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _timer?.Stop();
        if (_gateway != null) await _gateway.StopAgentAsync(TimeSpan.FromSeconds(10));
        _tray?.Dispose();
        _tray = null;
        _window?.AllowClose();
        _window?.Close();
        Shutdown(0);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Type, message and stack only: view models never hold passwords or tokens, so none can end up here.
        try
        {
            Directory.CreateDirectory(_paths.Logs);
            File.AppendAllText(Path.Combine(_paths.Logs, "ui-errors.log"), $"{DateTimeOffset.Now:u} {e.Exception.GetType().FullName}: {e.Exception.Message}{Environment.NewLine}{e.Exception.StackTrace}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        MessageBox.Show("MailBridge's window met an unexpected problem and may not show everything correctly. Migration in the background is not affected.\n\n" +
                        e.Exception.Message + "\n\nDetails were written to ui-errors.log in the log folder.",
            ShellViewModel.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWait?.Unregister(null);
        _shutdownWait?.Unregister(null);
        _tray?.Dispose();
        _activate?.Dispose();
        _shutdownSignal?.Dispose();
        if (_single != null) { try { _single.ReleaseMutex(); } catch (ApplicationException) { } _single.Dispose(); }
        if (_gateway != null) _ = _gateway.DisposeAsync();
        base.OnExit(e);
    }
}
