using ClaudeUsageTray.Interop;
using ClaudeUsageTray.Services;
using ClaudeUsageTray.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeUsageTray;

public partial class App : Application
{
    private const int CmdOpen = 1, CmdRefresh = 2, CmdStartup = 3, CmdAlerts = 4, CmdSignOut = 5, CmdSignIn = 6, CmdQuit = 9;

    private readonly string[] _args;
    private UsageController _ctl = null!;
    private FlyoutWindow _flyout = null!;
    private TrayIcon _tray = null!;
    private SignInWindow? _signIn;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private EventWaitHandle? _quitSignal;
    private RegisteredWaitHandle? _quitWait;
    private bool _quitting;
    private DispatcherQueue _queue = null!;

    public App(string[] args)
    {
        _args = args;
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            Log.Error("Unhandled", e.Exception);
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Launch();
        }
        catch (Exception ex)
        {
            Log.Error("Startup failed", ex);
            Exit();
        }
    }

    private void Launch()
    {
        Log.Info($"Starting v{typeof(App).Assembly.GetName().Version} args=[{string.Join(' ', _args)}]");
        _queue = DispatcherQueue.GetForCurrentThread();
        Native.TryEnableDarkMenus();

        _ctl = new UsageController();
        if (_args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase))) _ctl.EnableDemo();
        _flyout = new FlyoutWindow(_ctl);
        _tray = new TrayIcon(_flyout.Hwnd);
        _flyout.TrayRectProvider = _tray.GetIconRect;

        _tray.Invoked += () => _flyout.Toggle();
        _tray.BalloonClicked += () => _flyout.ShowFlyout();
        _tray.ContextMenuRequested += ShowTrayMenu;
        _flyout.SignInRequested += OpenSignIn;
        _flyout.QuitRequested += Quit;

        _ctl.Changed += () =>
        {
            UpdateTray();
            _flyout.Render();
        };
        _ctl.RefreshingChanged += () =>
        {
            _flyout.SetRefreshing(_ctl.IsRefreshing);
            _flyout.UpdateTimes();
        };
        _ctl.Alert += (title, text, warning) => _tray.ShowBalloon(title, text, warning);

        UpdateTray(initial: true);
        _flyout.WarmUp();
        _ctl.Start(_queue, _flyout.Hwnd);
        _flyout.RestoreInsightsState(); // after Start: needs the saved session to be loaded
        Log.Info("Started");

        // A second launch signals us to open the flyout.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => _queue.TryEnqueue(() => _flyout.ShowFlyout()), null, -1, false);
        // `ClaudeUsageTray.exe --quit` (and the installer/uninstaller) ask us to exit cleanly.
        _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.QuitEventName);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quitSignal, (_, _) => _queue.TryEnqueue(Quit), null, -1, true);

        bool autostart = _args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        var signInArg = _args.FirstOrDefault(a => a.StartsWith("--sign-in", StringComparison.OrdinalIgnoreCase));
        if (signInArg is not null)
        {
            // --sign-in[=google|apple|email]: jump straight to the sign-in window.
            OpenSignIn(signInArg.Contains('=') ? signInArg[(signInArg.IndexOf('=') + 1)..].ToLowerInvariant() : "");
        }
        else if (!autostart)
        {
            // Keep a reference: an unreferenced DispatcherQueueTimer can be collected before it fires.
            _startupTimer = _queue.CreateTimer();
            _startupTimer.Interval = TimeSpan.FromMilliseconds(350);
            _startupTimer.IsRepeating = false;
            _startupTimer.Tick += (_, _) => { _startupTimer = null; _flyout.ShowFlyout(); };
            _startupTimer.Start();
        }
    }

    private DispatcherQueueTimer? _startupTimer;

    private void UpdateTray(bool initial = false)
    {
        int size = IconRenderer.SmallIconSize();
        bool light = SystemTheme.TaskbarIsLight();
        nint icon;
        string tip;
        var session = _ctl.Usage?.Session;
        if (!_ctl.IsSignedIn)
        {
            icon = IconRenderer.CreateRingIcon(size, -1, default, default, light);
            tip = "Claude Usage · not signed in";
        }
        else if (session is null)
        {
            icon = IconRenderer.CreateRingIcon(size, 0, default, default, light);
            tip = _ctl.Error is null ? "Claude Usage · loading…" : $"Claude Usage · {_ctl.Error}";
        }
        else
        {
            var (a, b) = Palette.ForLevel(session.Utilization);
            icon = IconRenderer.CreateRingIcon(size, session.Utilization / 100, Palette.Rgb(a), Palette.Rgb(b), light);
            var lines = new List<string> { $"Claude · Session {Format.Percent(session.Utilization)}" + (session.ResetsAt is { } r ? $" (resets {Format.ResetPhrase(r)})" : "") };
            if (_ctl.Usage?.Weekly is { } w) lines.Add($"Weekly {Format.Percent(w.Utilization)}");
            if (_ctl.Usage?.Fable is { } f) lines.Add($"Fable {Format.Percent(f.Utilization)}");
            tip = string.Join("\n", lines);
        }
        if (initial) _tray.Show(icon, tip);
        else _tray.Update(icon, tip);
    }

    private void ShowTrayMenu(int x, int y)
    {
        nint menu = Native.CreatePopupMenu();
        Native.AppendMenu(menu, Native.MF_STRING | Native.MF_DEFAULT, CmdOpen, "Open Claude Usage");
        Native.AppendMenu(menu, Native.MF_STRING | (_ctl.IsSignedIn ? 0 : Native.MF_GRAYED), CmdRefresh, "Refresh now");
        Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenu(menu, Native.MF_STRING | (StartupRegistration.IsEnabled() ? Native.MF_CHECKED : 0), CmdStartup, "Start with Windows");
        Native.AppendMenu(menu, Native.MF_STRING | (_ctl.Settings.Notifications ? Native.MF_CHECKED : 0), CmdAlerts, "Limit alerts");
        Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null);
        if (_ctl.IsSignedIn) Native.AppendMenu(menu, Native.MF_STRING, CmdSignOut, "Sign out");
        else Native.AppendMenu(menu, Native.MF_STRING, CmdSignIn, "Sign in…");
        Native.AppendMenu(menu, Native.MF_STRING, CmdQuit, "Quit");

        Native.SetForegroundWindow(_flyout.Hwnd);
        int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_NONOTIFY | Native.TPM_BOTTOMALIGN, x, y, _flyout.Hwnd, 0);
        Native.PostMessage(_flyout.Hwnd, Native.WM_NULL, 0, 0);
        Native.DestroyMenu(menu);

        switch (cmd)
        {
            case CmdOpen: _flyout.ShowFlyout(); break;
            case CmdRefresh: _ = _ctl.RefreshAsync(force: true); break;
            case CmdStartup:
                try { StartupRegistration.Set(!StartupRegistration.IsEnabled()); } catch { }
                break;
            case CmdAlerts:
                _ctl.Settings.Notifications = !_ctl.Settings.Notifications;
                SettingsStore.Save(_ctl.Settings);
                break;
            case CmdSignOut: _ = _ctl.SignOutAsync(); break;
            case CmdSignIn: OpenSignIn(""); break;
            case CmdQuit: Quit(); break;
        }
    }

    private void OpenSignIn(string provider)
    {
        _flyout.HideFlyout();
        if (_signIn is not null)
        {
            _signIn.Activate();
            return;
        }
        _signIn = new SignInWindow(provider);
        _signIn.Completed += session =>
        {
            _ctl.CompleteSignIn(session);
            _flyout.RestoreInsightsState();
            _flyout.ShowFlyout();
        };
        _signIn.Closed += (_, _) =>
        {
            _signIn = null;
            GC.Collect();
        };
        _signIn.Activate();
    }

    private void Quit()
    {
        if (_quitting) return; // menu Quit and the quit signal can race
        _quitting = true;
        _showWait?.Unregister(null);
        _showSignal?.Dispose();
        _quitWait?.Unregister(null);
        _quitSignal?.Dispose();
        _signIn?.Close();
        _ctl.Shutdown();
        _tray.Dispose();
        _flyout.CloseForExit();
        Exit();
    }
}
