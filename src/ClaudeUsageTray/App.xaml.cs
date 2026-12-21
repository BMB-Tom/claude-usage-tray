using ClaudeUsageTray.Interop;
using ClaudeUsageTray.Services;
using ClaudeUsageTray.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeUsageTray;

public partial class App : Application
{
    private const int CmdOpen = 1, CmdRefresh = 2, CmdStartup = 3, CmdAlerts = 4, CmdSignOut = 5, CmdSignIn = 6, CmdUpdate = 7, CmdQuit = 9;

    private readonly string[] _args;
    private UsageController _ctl = null!;
    private FlyoutWindow _flyout = null!;
    private TrayIcon _tray = null!;
    private readonly UpdateService _updates = new();
    private readonly Notifier _notifier = new();
    private SignInWindow? _signIn;
    private readonly List<(EventWaitHandle Signal, RegisteredWaitHandle Wait)> _signals = [];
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

    private bool HasArg(string flag) => _args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private void Launch()
    {
        Log.Info($"Starting v{UpdateService.CurrentDisplay} args=[{string.Join(' ', _args)}]");
        _queue = DispatcherQueue.GetForCurrentThread();
        Native.TryEnableDarkMenus();

        // Notifications first: if a notification click launched us, its arguments are waiting.
        _notifier.Invoked += OnNotification;
        _notifier.Register(_queue);
        var launchedBy = Notifier.TakeLaunchArguments();

        _ctl = new UsageController();
        if (HasArg("--demo")) _ctl.EnableDemo();
        ClaudeApi.SaveRawUsage = HasArg("--diagnostics");
        _flyout = new FlyoutWindow(_ctl, _updates);
        _tray = new TrayIcon(_flyout.Hwnd);
        _flyout.TrayRectProvider = _tray.GetIconRect;

        _tray.Invoked += () => _flyout.Toggle();
        _tray.BalloonClicked += () => _flyout.ShowFlyout();
        _tray.ContextMenuRequested += ShowTrayMenu;
        _flyout.SignInRequested += OpenSignIn;
        _flyout.QuitRequested += Quit;
        _flyout.UpdateRequested += () => _ = InstallUpdateAsync();
        _flyout.CheckUpdatesRequested += () => _ = _updates.CheckAsync(userInitiated: true);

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
        _ctl.Alert += (title, text, warning) =>
        {
            if (!_notifier.ShowAlert(title, text)) _tray.ShowBalloon(title, text, warning);
        };
        _updates.Found += OnUpdateFound;
        _updates.Changed += OnUpdateChanged;

        UpdateTray(initial: true);
        _flyout.WarmUp();
        _ctl.Start(_queue, _flyout.Hwnd);
        _flyout.RestoreInsightsState(); // after Start: needs the saved session to be loaded
        _updates.Start(_queue);
        AnnounceIfUpdated();
        Log.Info("Started");

        // Second launches signal us: open the flyout, quit (also used by setup), or update.
        Listen(Program.ShowEventName, () => _flyout.ShowFlyout());
        Listen(Program.QuitEventName, Quit);
        Listen(Program.UpdateEventName, () => _ = InstallUpdateAsync());

        bool autostart = HasArg("--autostart");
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

        if (launchedBy is not null) OnNotification(launchedBy);
        else if (HasArg("--update")) _ = InstallUpdateAsync();
    }

    private DispatcherQueueTimer? _startupTimer;

    private void Listen(string eventName, Action action)
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        var wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => _queue.TryEnqueue(() => action()), null, -1, false);
        _signals.Add((signal, wait));
    }

    // ------------------------------------------------------------------ updates

    /// <summary>First run of a new version (typically right after an in-app update): say so once.</summary>
    private void AnnounceIfUpdated()
    {
        var current = UpdateService.CurrentDisplay;
        var previous = _ctl.Settings.LastRunVersion;
        if (previous == current) return;
        _ctl.Settings.LastRunVersion = current;
        SettingsStore.Save(_ctl.Settings);
        if (previous is null || !Version.TryParse(previous, out var prev) || prev >= UpdateService.Current) return;
        Log.Info($"Updated from {previous} to {current}");
        _notifier.ShowAlert("Claude Usage Tray updated", $"You're now on version {current}. Click the tray ring to open it.");
    }

    private void OnNotification(IDictionary<string, string> args)
    {
        args.TryGetValue(Notifier.ActionKey, out var action);
        _flyout.ShowFlyout();
        if (action == Notifier.ActionInstallUpdate) _ = InstallUpdateAsync();
    }

    private void OnUpdateFound(UpdateInfo info)
    {
        _flyout.RenderUpdate();
        if (_ctl.Settings.LastNotifiedUpdate == info.Tag) return; // one notification per release
        _ctl.Settings.LastNotifiedUpdate = info.Tag;
        SettingsStore.Save(_ctl.Settings);
        bool shown = _notifier.ShowUpdateAvailable(info);
        if (!shown) _tray.ShowBalloon("Update available", $"Claude Usage Tray {info.Display} is ready. Open the app to update.", false);
        Log.Info($"Update {info.Display} announced via {(shown ? "app notification" : "tray balloon")}");
    }

    private UpdateState _lastUpdateState;

    private void OnUpdateChanged()
    {
        _flyout.RenderUpdate();
        if (_updates.State != _lastUpdateState) UpdateTray(); // tooltip mentions an available update
        // A check pulls in the HTTPS stack; once it's done, give that memory back (no-op while the flyout is open).
        if (_lastUpdateState == UpdateState.Checking && _updates.State != UpdateState.Checking) _flyout.ScheduleTrim();
        _lastUpdateState = _updates.State;
        if (_updates.State == UpdateState.Downloading)
            _notifier.UpdateProgress(_updates.Progress, "Downloading…");
        else if (_updates.State == UpdateState.Installing)
            _notifier.UpdateProgress(1, "Installing · the app restarts in a moment", force: true);
    }

    private async Task InstallUpdateAsync()
    {
        if (_updates.State is UpdateState.Downloading or UpdateState.Installing) return;
        var info = _updates.Available ?? await _updates.CheckAsync(userInitiated: true);
        if (info is null)
        {
            if (_updates.State == UpdateState.UpToDate) Log.Info("Update requested: already up to date");
            return;
        }
        _notifier.ShowUpdateProgress(info);
        await _updates.InstallAsync();
        if (_updates.State == UpdateState.Failed)
        {
            _notifier.RemoveUpdateNotifications();
            if (!_notifier.ShowAlert("Update didn't finish", _updates.Error ?? "Try again from the app."))
                _tray.ShowBalloon("Update didn't finish", _updates.Error ?? "Try again from the app.", true);
        }
    }

    // ------------------------------------------------------------------ tray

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
        if (_updates.Available is { } u) tip += $"\nUpdate {u.Display} available";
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
        bool busy = _updates.State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing;
        Native.AppendMenu(menu, Native.MF_STRING | (busy ? Native.MF_GRAYED : 0), CmdUpdate,
            _updates.Available is { } u ? $"Install update {u.Display}" : "Check for updates");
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
            case CmdUpdate:
                if (_updates.Available is not null) _ = InstallUpdateAsync();
                else _ = CheckFromMenuAsync();
                break;
            case CmdSignOut: _ = _ctl.SignOutAsync(); break;
            case CmdSignIn: OpenSignIn(""); break;
            case CmdQuit: Quit(); break;
        }
    }

    private async Task CheckFromMenuAsync()
    {
        await _updates.CheckAsync(userInitiated: true);
        // Found already announced a newer version; otherwise say what happened.
        if (_updates.State == UpdateState.UpToDate)
            _ = _notifier.ShowAlert("You're up to date", $"Claude Usage Tray {UpdateService.CurrentDisplay} is the latest version.")
                || ShowBalloon("You're up to date", $"Claude Usage Tray {UpdateService.CurrentDisplay} is the latest version.");
        else if (_updates.State == UpdateState.Failed)
            _ = _notifier.ShowAlert("Couldn't check for updates", _updates.Error ?? "")
                || ShowBalloon("Couldn't check for updates", _updates.Error ?? "");
    }

    private bool ShowBalloon(string title, string text)
    {
        _tray.ShowBalloon(title, text, false);
        return true;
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
        foreach (var (signal, wait) in _signals)
        {
            wait.Unregister(null);
            signal.Dispose();
        }
        _signals.Clear();
        _signIn?.Close();
        _ctl.Shutdown();
        _updates.Dispose();
        // Release the notification COM server so a later click on one of our notifications starts a new copy.
        try { if (_notifier.IsRegistered) Microsoft.Windows.AppNotifications.AppNotificationManager.Default.Unregister(); } catch { }
        _tray.Dispose();
        _flyout.CloseForExit();
        Exit();
    }
}
