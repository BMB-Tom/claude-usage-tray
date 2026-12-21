using System.Diagnostics;
using System.Numerics;
using ClaudeUsageTray.Controls;
using ClaudeUsageTray.Interop;
using ClaudeUsageTray.Models;
using ClaudeUsageTray.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace ClaudeUsageTray.Views;

public sealed partial class FlyoutWindow : Window
{
    private const double WidthDip = 380;
    private const double MarginDip = 12;
    private const double MinHeightDip = 220;

    private enum Edge { Bottom, Top, Left, Right }

    private readonly UsageController _ctl;
    private readonly RingGauge _ring = new(118, 11);
    private readonly MeterBar _fableBar = new(7);
    private readonly MeterBar _extraBar = new(6);
    private readonly SegmentBar _shareBar = new(10);
    private readonly SegmentBar _breakdownBar = new(7);
    private readonly ActivityChart _activity = new();
    private readonly Dictionary<string, LimitRow> _rows = new();
    private readonly DispatcherQueueTimer _clock;
    private readonly DispatcherQueueTimer _trim;

    private bool _visible, _dirty = true, _settingsOpen, _allowClose, _suppressSettingEvents, _insightsAnimate;
    private long _lastHiddenAt;
    private double _heightDip = 560;
    private double _scale = 1;
    private Native.RECT _work;
    private Edge _edge = Edge.Bottom;

    // window height animation
    private double _animFrom, _animTo;
    private long _animStart;
    private bool _animating;

    internal nint Hwnd { get; }
    internal Func<Native.RECT?>? TrayRectProvider { get; set; }
    internal event Action<string>? SignInRequested;
    internal event Action? QuitRequested;
    internal event Action? UpdateRequested;
    internal event Action? CheckUpdatesRequested;

    private readonly UpdateService _updates;

    internal FlyoutWindow(UsageController controller, UpdateService updates)
    {
        _ctl = controller;
        _updates = updates;
        InitializeComponent();
        Hwnd = WindowNative.GetWindowHandle(this);
        SystemBackdrop = new GlassBackdrop();
        ConfigureWindow();

        SessionRingHost.Child = _ring;
        FableBarHost.Child = _fableBar;
        ExtraBarHost.Child = _extraBar;
        ShareBarHost.Child = _shareBar;
        BreakdownBarHost.Child = _breakdownBar;
        ActivityHost.Child = _activity;

        RangeHighlight.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(320) };
        RangeBar.SizeChanged += (_, _) => UpdateRangeHighlight();

        // The real layout is the source of truth for sizing and scrolling: whenever the content's
        // actual height changes (cards appear, text rewraps, insights expand), re-fit the window.
        ContentPanel.SizeChanged += (_, e) =>
        {
            UpdateScrollability();
            if (_visible && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5) ScheduleFit();
        };
        Scroller.SizeChanged += (_, _) => UpdateScrollability();

        WireEvents();

        _clock = DispatcherQueue.CreateTimer();
        _clock.Interval = TimeSpan.FromSeconds(20);
        _clock.Tick += (_, _) => UpdateTimes();

        _trim = DispatcherQueue.CreateTimer();
        _trim.Interval = TimeSpan.FromSeconds(4);
        _trim.IsRepeating = false;
        _trim.Tick += (_, _) => TrimMemory();

        VersionText.Text = $"v{typeof(App).Assembly.GetName().Version?.ToString(3)} · unofficial, not affiliated with Anthropic";
        Activated += OnActivated;
        AppWindow.Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            HideFlyout();
        };
    }

    private unsafe void ConfigureWindow()
    {
        var aw = AppWindow;
        aw.Title = "Claude Usage";
        aw.IsShownInSwitchers = false;
        try { aw.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); } catch { }
        if (aw.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(true, false);
        }

        var ex = (long)Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE);
        ex = (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, (nint)ex);

        int corner = Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(Hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, &corner, sizeof(int));
        uint border = Native.DWMWA_COLOR_NONE;
        Native.DwmSetWindowAttribute(Hwnd, Native.DWMWA_BORDER_COLOR, &border, sizeof(uint));
    }

    private void WireEvents()
    {
        RefreshButton.Click += async (_, _) => await _ctl.RefreshAsync(force: true);
        SettingsButton.Click += (_, _) => ToggleSettings();
        GoogleButton.Click += (_, _) => SignInRequested?.Invoke("google");
        AppleButton.Click += (_, _) => SignInRequested?.Invoke("apple");
        EmailButton.Click += (_, _) => SignInRequested?.Invoke("email");
        BannerAction.Click += (_, _) => SignInRequested?.Invoke("reconnect");
        InsightsButton.Click += (_, _) => ToggleInsights();
        Range24h.Click += (s, _) => SelectRange((string)((Button)s).Tag);
        Range7d.Click += (s, _) => SelectRange((string)((Button)s).Tag);
        Range30d.Click += (s, _) => SelectRange((string)((Button)s).Tag);
        SignOutButton.Click += async (_, _) =>
        {
            ToggleSettings();
            await _ctl.SignOutAsync();
        };
        QuitButton.Click += (_, _) => QuitRequested?.Invoke();
        UpdateButton.Click += (_, _) => UpdateRequested?.Invoke();
        CheckUpdatesButton.Click += (_, _) =>
        {
            if (_updates.State == UpdateState.Available) UpdateRequested?.Invoke();
            else CheckUpdatesRequested?.Invoke();
        };

        RefreshCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressSettingEvents || RefreshCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            _ctl.Settings.RefreshMinutes = int.Parse(tag);
            SettingsStore.Save(_ctl.Settings);
            _ctl.ApplyInterval();
        };
        StartupToggle.Toggled += (_, _) =>
        {
            if (_suppressSettingEvents) return;
            try { StartupRegistration.Set(StartupToggle.IsOn); } catch { }
        };
        AlertsToggle.Toggled += (_, _) =>
        {
            if (_suppressSettingEvents) return;
            _ctl.Settings.Notifications = AlertsToggle.IsOn;
            SettingsStore.Save(_ctl.Settings);
        };
    }

    // ------------------------------------------------------------------ show / hide

    /// <summary>Loads the XAML tree once, off-screen and without activation, so the first open is instant.</summary>
    internal void WarmUp()
    {
        AppWindow.MoveAndResize(new RectInt32(-32000, -32000, (int)WidthDip, (int)_heightDip));
        AppWindow.Show(false);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_visible) AppWindow.Hide();
        });
    }

    internal void Toggle()
    {
        if (_visible) HideFlyout();
        else if (Environment.TickCount64 - _lastHiddenAt > 400) ShowFlyout();
    }

    internal void ShowFlyout()
    {
        if (_visible)
        {
            Native.SetForegroundWindow(Hwnd);
            return;
        }
        _trim.Stop();
        ComputePlacement();
        if (_settingsOpen) CloseSettingsImmediate();
        if (_dirty) Render(animate: false);

        _heightDip = Math.Clamp(MeasureContent(), MinHeightDip, MaxHeightDip());
        ApplyBounds(_heightDip);
        Scroller.ChangeView(null, 0, null, disableAnimation: true); // always open at the top
        AppWindow.Show(true);
        Activate();
        Native.SetForegroundWindow(Hwnd);
        _visible = true;
        // Park focus on the scroller so no button opens with a keyboard focus ring + tooltip.
        Scroller.Focus(FocusState.Programmatic);

        PlayEntrance();
        StartAmbient();
        UpdateTimes();
        _clock.Start();

        _ = _ctl.RefreshAsync();
        if (InsightsPanel.Visibility == Visibility.Visible) _ = _ctl.RefreshChatModelsAsync();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => FitToContent(animate: true));
    }

    internal void HideFlyout()
    {
        if (!_visible) return;
        _visible = false;
        _lastHiddenAt = Environment.TickCount64;
        StopHeightAnimation();
        AppWindow.Hide();
        StopAmbient();
        _clock.Stop();
        _trim.Interval = TimeSpan.FromSeconds(4);
        _trim.Start();
    }

    internal void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _visible)
            HideFlyout();
    }

    /// <summary>Trims once things settle: after the headless browser's idle close (10 s) when hidden.</summary>
    internal void ScheduleTrim()
    {
        if (_visible) return;
        _trim.Stop();
        _trim.Interval = TimeSpan.FromSeconds(12);
        _trim.Start();
    }

    private static void TrimMemory()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        Native.EmptyWorkingSet(Native.GetCurrentProcess());
    }

    // ------------------------------------------------------------------ placement & sizing

    private unsafe void ComputePlacement()
    {
        Native.POINT pt;
        Native.GetCursorPos(&pt);
        if (TrayRectProvider?.Invoke() is { } icon && icon.Width > 0)
        {
            pt.X = icon.Left + icon.Width / 2;
            pt.Y = icon.Top + icon.Height / 2;
        }
        var mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = (uint)sizeof(Native.MONITORINFO) };
        Native.GetMonitorInfo(mon, &mi);
        _work = mi.rcWork;

        uint dx, dy;
        _scale = Native.GetDpiForMonitor(mon, 0, &dx, &dy) == 0 ? dx / 96.0 : Native.GetDpiForWindow(Hwnd) / 96.0;
        if (_scale <= 0) _scale = 1;

        _edge = mi.rcWork.Top > mi.rcMonitor.Top ? Edge.Top
            : mi.rcWork.Left > mi.rcMonitor.Left ? Edge.Left
            : mi.rcWork.Right < mi.rcMonitor.Right ? Edge.Right
            : Edge.Bottom;
    }

    private double MaxHeightDip() => Math.Max(MinHeightDip, _work.Height / _scale - MarginDip * 2);

    /// <summary>What the window frame takes from the client area, in DIPs (outer size minus client size).</summary>
    private (double Width, double Height) ChromeDip()
    {
        var outer = AppWindow.Size;
        var client = AppWindow.ClientSize;
        return (Math.Max(0, outer.Width - client.Width) / _scale, Math.Max(0, outer.Height - client.Height) / _scale);
    }

    /// <summary>Outer window height (DIPs) that shows all content without scrolling.</summary>
    private double MeasureContent()
    {
        var (chromeW, chromeH) = ChromeDip();
        // Measure at the width the content really gets. Measuring at the full window width made text
        // wrap onto fewer lines than on screen, so the window came out too short and scrolling stayed off.
        double width = Scroller.ActualWidth > 0 ? Scroller.ActualWidth : WidthDip - chromeW;
        ContentPanel.Measure(new Size(width, double.PositiveInfinity));
        var h = ContentPanel.DesiredSize.Height;
        if (h < 60) return _heightDip;
        return h + chromeH;
    }

    /// <summary>Scrolling (and the scroll indicator) only when the content is taller than the viewport.</summary>
    private void UpdateScrollability()
    {
        bool overflow = ContentPanel.ActualHeight > Scroller.ActualHeight + 0.5;
        var mode = overflow ? ScrollMode.Enabled : ScrollMode.Disabled;
        if (Scroller.VerticalScrollMode != mode) Scroller.VerticalScrollMode = mode;
        var bar = overflow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (Scroller.VerticalScrollBarVisibility != bar) Scroller.VerticalScrollBarVisibility = bar;
        if (!overflow && Scroller.VerticalOffset > 0) Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ApplyBounds(double heightDip)
    {
        int w = (int)Math.Round(WidthDip * _scale);
        // Round up so a fractional DIP height never leaves a sliver of overflow (and a stray scrollbar).
        int h = (int)Math.Ceiling(Math.Min(heightDip, MaxHeightDip()) * _scale - 0.01);
        int m = (int)Math.Round(MarginDip * _scale);
        int x = _edge == Edge.Left ? _work.Left + m : _work.Right - w - m;
        int y = _edge == Edge.Top ? _work.Top + m : _work.Bottom - h - m;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    private void FitToContent(bool animate)
    {
        if (!_visible) return;
        double target = Math.Clamp(MeasureContent(), MinHeightDip, MaxHeightDip());
        if (Math.Abs(target - (_animating ? _animTo : _heightDip)) < 1) return;
        if (!animate)
        {
            StopHeightAnimation();
            _heightDip = target;
            ApplyBounds(target);
            return;
        }
        _animFrom = _heightDip;
        _animTo = target;
        _animStart = Stopwatch.GetTimestamp();
        if (!_animating)
        {
            _animating = true;
            CompositionTarget.Rendering += OnHeightFrame;
        }
    }

    private void OnHeightFrame(object? sender, object e)
    {
        double t = Stopwatch.GetElapsedTime(_animStart).TotalMilliseconds / 380.0;
        double k = 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
        _heightDip = _animFrom + (_animTo - _animFrom) * k;
        ApplyBounds(_heightDip);
        if (t >= 1) StopHeightAnimation();
    }

    private void StopHeightAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnHeightFrame;
        _heightDip = _animTo;
        if (_visible) ApplyBounds(_heightDip);
    }

    private void ScheduleFit() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => FitToContent(animate: true));

    // ------------------------------------------------------------------ motion

    private void PlayEntrance()
    {
        int i = 0;
        Anim.Enter(Header, dy: 10, delayMs: 0, durationMs: 520);
        foreach (var el in CurrentSections())
            Anim.Enter(el, dy: 22, delayMs: 50 + 45 * i++, durationMs: 640);

        if (_ctl.Usage?.Session is { } s)
        {
            var (a, b) = Palette.ForBucket(s);
            _ring.Replay(a, b, Elapsed(s));
        }
        int d = 140;
        foreach (var row in _rows.Values) { row.Replay(d); d += 70; }
        if (_ctl.Usage?.Fable is { } f)
        {
            var (fa, fb) = Palette.ForBucket(f);
            _fableBar.Replay(fa, fb, d);
        }
    }

    private IEnumerable<UIElement> CurrentSections()
    {
        Panel panel = _settingsOpen ? SettingsView : _ctl.IsSignedIn ? UsageView : SignedOutView;
        foreach (var child in panel.Children)
            if (child.Visibility == Visibility.Visible) yield return child;
    }

    private void StartAmbient()
    {
        Anim.Drift(OrbA, new Vector3(46, 34, 0), 14);
        Anim.Drift(OrbB, new Vector3(-52, -40, 0), 17);
        Anim.Drift(OrbC, new Vector3(-30, 44, 0), 11);
    }

    private void StopAmbient()
    {
        Anim.Stop(OrbA, "Translation");
        Anim.Stop(OrbB, "Translation");
        Anim.Stop(OrbC, "Translation");
    }

    internal void SetRefreshing(bool on)
    {
        if (on && !_ctl.IsSignedIn) return;
        Anim.Spin(RefreshIcon, on);
    }

    // ------------------------------------------------------------------ settings

    private void ToggleSettings()
    {
        _settingsOpen = !_settingsOpen;
        SettingsIcon.Glyph = _settingsOpen ? "\uE72B" : "\uE713";
        ToolTipService.SetToolTip(SettingsButton, _settingsOpen ? "Back" : "Settings");
        if (_settingsOpen)
        {
            PopulateSettings();
            SignedOutView.Visibility = Visibility.Collapsed;
            UsageView.Visibility = Visibility.Collapsed;
            SettingsView.Visibility = Visibility.Visible;
            int i = 0;
            foreach (var el in CurrentSections()) Anim.Enter(el, dy: 0, dx: 26, delayMs: 35 * i++, durationMs: 480);
        }
        else
        {
            SettingsView.Visibility = Visibility.Collapsed;
            Render(animate: false);
            int i = 0;
            foreach (var el in CurrentSections()) Anim.Enter(el, dy: 0, dx: -26, delayMs: 35 * i++, durationMs: 480);
        }
        ScheduleFit();
    }

    private void CloseSettingsImmediate()
    {
        _settingsOpen = false;
        SettingsIcon.Glyph = "\uE713";
        SettingsView.Visibility = Visibility.Collapsed;
        _dirty = true;
    }

    private void PopulateSettings()
    {
        _suppressSettingEvents = true;
        try
        {
            var minutes = _ctl.Settings.RefreshMinutes.ToString();
            RefreshCombo.SelectedItem = RefreshCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == minutes)
                ?? RefreshCombo.Items[2];
            StartupToggle.IsOn = StartupRegistration.IsEnabled();
            AlertsToggle.IsOn = _ctl.Settings.Notifications;
        }
        finally { _suppressSettingEvents = false; }

        RenderUpdateSetting();
        var acc = _ctl.Account;
        AccountCard.Visibility = _ctl.IsSignedIn ? Visibility.Visible : Visibility.Collapsed;
        AccountName.Text = acc?.Email ?? acc?.Name ?? "Signed in";
        AccountDetail.Text = acc is null ? "" : $"{acc.Plan} plan{(string.IsNullOrEmpty(acc.OrganizationName) ? "" : $" · {acc.OrganizationName}")}";
    }

    // ------------------------------------------------------------------ updates

    /// <summary>Banner under the header plus the Settings row; cheap enough to call on every change.</summary>
    internal void RenderUpdate()
    {
        var u = _updates;
        var info = u.Available;
        bool busy = u.State is UpdateState.Downloading or UpdateState.Installing;
        bool show = info is not null && (u.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Installing
                                         || (u.State == UpdateState.Failed && info is not null));
        bool wasShown = UpdateCard.Visibility == Visibility.Visible;
        UpdateCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && info is not null)
        {
            UpdateTitle.Text = u.State switch
            {
                UpdateState.Downloading => $"Downloading {info.Display}…",
                UpdateState.Installing => $"Installing {info.Display}…",
                UpdateState.Failed => "Update didn't finish",
                _ => $"Version {info.Display} is available",
            };
            UpdateDetail.Text = u.State switch
            {
                UpdateState.Downloading => $"{u.Progress:P0} of {Format.Bytes(info.AssetSize)}",
                UpdateState.Installing => "Claude Usage Tray will restart in a moment",
                UpdateState.Failed => u.Error ?? "Try again in a moment.",
                _ => $"You have {UpdateService.CurrentDisplay}. Updating takes a few seconds.",
            };
            UpdateProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            UpdateProgress.IsIndeterminate = u.State == UpdateState.Installing;
            UpdateProgress.Value = u.Progress;
            UpdateButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            UpdateButton.Content = u.State == UpdateState.Failed ? "Retry" : "Update";
            if (!wasShown && _visible) Anim.Enter(UpdateCard, dy: 14, durationMs: 520);
        }
        if (show != wasShown) ScheduleFit();
        if (_settingsOpen) RenderUpdateSetting();
    }

    private void RenderUpdateSetting()
    {
        var u = _updates;
        UpdateStatusText.Text = u.State switch
        {
            UpdateState.Checking => "Checking GitHub…",
            UpdateState.Available when u.Available is { } a => $"Version {a.Display} is available",
            UpdateState.Downloading => $"Downloading… {u.Progress:P0}",
            UpdateState.Installing => "Installing…",
            UpdateState.Failed => u.Error ?? "Couldn't check for updates",
            UpdateState.UpToDate => $"Version {UpdateService.CurrentDisplay} · up to date" + (u.LastChecked is { } t ? $" · checked {Format.Ago(t)}" : ""),
            _ => $"Version {UpdateService.CurrentDisplay}",
        };
        CheckUpdatesButton.Content = u.State == UpdateState.Available ? "Update" : "Check now";
        CheckUpdatesButton.IsEnabled = u.State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing);
    }

    // ------------------------------------------------------------------ rendering

    internal void Render(bool animate = true)
    {
        if (!_visible && animate)
        {
            _dirty = true;
            ScheduleTrim(); // background refresh while hidden: give the memory back afterwards
            return;
        }
        _dirty = false;

        // Account may only just have arrived; the chats call is cached and guarded, so this is cheap.
        if (_visible && InsightsPanel.Visibility == Visibility.Visible) _ = _ctl.RefreshChatModelsAsync();

        bool signedIn = _ctl.IsSignedIn;
        var acc = _ctl.Account;
        SubtitleText.Text = !signedIn ? "Not signed in"
            : acc is null ? "Connecting…"
            : acc.Email ?? acc.Name ?? acc.OrganizationName ?? "Signed in";
        PlanBadge.Visibility = acc is null ? Visibility.Collapsed : Visibility.Visible;
        PlanText.Text = acc?.Plan ?? "";
        RefreshButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;

        if (_settingsOpen) { PopulateSettings(); ScheduleFit(); return; }

        SignedOutView.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        UsageView.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;

        if (!signedIn)
        {
            SignedOutReasonText.Text = _ctl.SignedOutReason ?? "";
            SignedOutReasonText.Visibility = string.IsNullOrEmpty(_ctl.SignedOutReason) ? Visibility.Collapsed : Visibility.Visible;
            ScheduleFit();
            return;
        }

        RenderBanner();
        RenderSession(animate);
        RenderLimits(animate);
        RenderBreakdown(animate);
        RenderFable(animate);
        RenderExtra(animate);
        if (InsightsPanel.Visibility == Visibility.Visible) RenderInsights(animate && _insightsAnimate);
        _insightsAnimate = false;
        UpdateTimes();
        ScheduleFit();
    }

    private void RenderBanner()
    {
        if (_ctl.NeedsReconnect || _ctl.Error is not null)
        {
            Banner.Visibility = Visibility.Visible;
            BannerText.Text = _ctl.Error ?? "claude.ai needs you to reconnect.";
            BannerAction.Visibility = _ctl.NeedsReconnect ? Visibility.Visible : Visibility.Collapsed;
        }
        else Banner.Visibility = Visibility.Collapsed;
    }

    private static double? Elapsed(LimitBucket b)
    {
        if (b.ResetsAt is not { } reset) return null;
        TimeSpan? window = b.Window ?? b.Kind switch
        {
            BucketKind.Session => TimeSpan.FromHours(5),
            BucketKind.Weekly or BucketKind.WeeklyModel => TimeSpan.FromDays(7),
            _ => null,
        };
        if (window is not { } w) return null;
        var left = reset - DateTimeOffset.Now;
        return Math.Clamp(1 - left / w, 0, 1);
    }

    private void RenderSession(bool animate)
    {
        var s = _ctl.Usage?.Session;
        if (s is null)
        {
            if (_ctl.Usage is null)
            {
                _ring.Clear();
                SessionResetText.Text = _ctl.IsRefreshing ? "Loading…" : "–";
                SessionResetClock.Text = "";
                PaceChip.Visibility = Visibility.Collapsed;
                SessionCard.Visibility = Visibility.Visible;
            }
            else SessionCard.Visibility = Visibility.Collapsed;
            return;
        }
        SessionCard.Visibility = Visibility.Visible;
        var (a, b) = Palette.ForBucket(s);
        _ring.SetValue(s.Utilization, a, b, Elapsed(s), animate);

        if (Elapsed(s) is { } e)
        {
            double used = s.Utilization / 100;
            PaceChip.Visibility = Visibility.Visible;
            (string text, Color dot) = used >= 0.999 ? ("Limit reached", Palette.Hex(0xFFFF5F6D))
                : used > e + 0.12 ? ("Ahead of pace", Palette.Hex(0xFFFFC371))
                : ("Within pace", Palette.Hex(0xFF5EEAD4));
            PaceText.Text = text;
            PaceDot.Fill = new SolidColorBrush(dot);
        }
        else PaceChip.Visibility = Visibility.Collapsed;
    }

    private void RenderLimits(bool animate)
    {
        var buckets = _ctl.Usage?.Buckets.Where(b => b.Kind != BucketKind.Session && !b.IsFable).ToList() ?? [];
        LimitsCard.Visibility = buckets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var key in _rows.Keys.Except(buckets.Select(b => b.Key)).ToList())
        {
            LimitsPanel.Children.Remove(_rows[key].Root);
            _rows.Remove(key);
        }
        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            if (!_rows.TryGetValue(b.Key, out var row))
            {
                row = new LimitRow();
                _rows[b.Key] = row;
                LimitsPanel.Children.Insert(Math.Min(i, LimitsPanel.Children.Count), row.Root);
            }
            row.Update(b, Elapsed(b), animate, 60 * i);
        }
    }

    private void RenderFable(bool animate)
    {
        var bucket = _ctl.Usage?.Fable;
        var local = _ctl.Local.Fable;
        FableCard.Visibility = _ctl.Usage is null && local is null ? Visibility.Collapsed : Visibility.Visible;
        FableModelText.Text = local is not null ? local.Display.Replace("Fable", "").Trim() is { Length: > 0 } v ? $"v{v}" : "" : "";

        if (bucket is not null)
        {
            var (a, b) = Palette.ForBucket(bucket);
            FableBarHost.Visibility = Visibility.Visible;
            _fableBar.SetValue(bucket.Utilization, a, b, Elapsed(bucket), animate);
            FablePct.Text = Format.Percent(bucket.Utilization);
            FablePct.Foreground = new SolidColorBrush(bucket.Utilization >= 90 ? Palette.Hex(0xFFFF8A80) : Palette.Hex(0xFFE9D5FF));
        }
        else
        {
            FableBarHost.Visibility = Visibility.Collapsed;
            FablePct.Text = "";
        }

        // Fable's cap is a slice of the all-models weekly allowance; say how big, and how much is gone.
        if (bucket is { AllowanceOfWeekly: { } allow, UsedOfWeekly: { } used })
        {
            FableShareText.Text = $"Fable can use up to {allow:0}% of your weekly limit, and has used {used:0}% of it so far.";
            FableShareText.Visibility = Visibility.Visible;
        }
        else FableShareText.Visibility = Visibility.Collapsed;

        bool hasLocal = local is { Requests: > 0 };
        FableLocalLabel.Text = $"CLAUDE CODE ON THIS PC · {RangeLabel().ToUpperInvariant()}";
        FableLocalLabel.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        FableLocalTiles.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        FableLocalNote.Text = $"No Fable requests from Claude Code on this PC in the {RangeLabel()}.";
        FableLocalNote.Visibility = hasLocal ? Visibility.Collapsed : Visibility.Visible;

        FableRequests.Text = local is null ? "0" : local.Requests.ToString("N0");
        FableTokens.Text = local is null ? "0" : Format.Tokens(local.OutputTokens);
        FableEffort.Text = local?.TopEffort is { } te ? ModelNames.Effort(te.Effort) : "–";
    }

    private static Color ProductColor(string key, int index) => key switch
    {
        "claude_code" => Palette.Hex(0xFFFF8A65),
        "chat" => Palette.Hex(0xFF60A5FA),
        "cowork" => Palette.Hex(0xFF5EEAD4),
        "other" => Palette.Hex(0xFF94A3B8),
        _ => Palette.ForModel(key, index + 3),
    };

    private void RenderBreakdown(bool animate)
    {
        var rows = (_ctl.Usage?.WeeklyBreakdown ?? []).Where(r => r.Percent > 0).ToList();
        BreakdownPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0) return;
        _breakdownBar.SetSegments(rows.Select((r, i) => (r.Percent, ProductColor(r.Key, i))).ToList(), animate, 120);
        BreakdownLegend.Children.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var value = r.PercentOfLimit is { } ofLimit ? $"{r.Percent:0}% · {ofLimit:0}% of limit" : $"{r.Percent:0}%";
            BreakdownLegend.Children.Add(LegendRow(ProductColor(r.Key, i), r.Name, value));
        }
    }

    private void RenderExtra(bool animate)
    {
        var x = _ctl.Usage?.Extra;
        if (x is not { Enabled: true })
        {
            ExtraCard.Visibility = Visibility.Collapsed;
            return;
        }
        ExtraCard.Visibility = Visibility.Visible;
        double pct = x.Utilization ?? (x.MonthlyLimit is > 0 && x.UsedCredits is { } u ? u / x.MonthlyLimit.Value * 100 : 0);
        ExtraPct.Text = Format.Percent(pct);
        var (a, b) = Palette.ForLevel(pct);
        _extraBar.SetValue(pct, a, b, null, animate);
        var cur = string.IsNullOrEmpty(x.Currency) ? "USD" : x.Currency!.ToUpperInvariant();
        ExtraCaption.Text = x.MonthlyLimit is { } lim && x.UsedCredits is { } used
            ? $"{Money(used, cur)} of {Money(lim, cur)} spent on usage beyond your plan"
            : "Usage beyond your plan limits is enabled";

        static string Money(double minorUnits, string currency) =>
            currency == "USD" ? (minorUnits / 100).ToString("$#,0.00") : $"{minorUnits / 100:#,0.00} {currency}";
    }

    internal void UpdateTimes()
    {
        if (_ctl.Usage?.Session is { ResetsAt: { } r })
        {
            SessionResetText.Text = $"Resets {Format.ResetPhrase(r)}";
            SessionResetClock.Text = $"at {Format.ResetClock(r)}";
        }
        else if (_ctl.Usage?.Session is not null)
        {
            SessionResetText.Text = "Not started";
            SessionResetClock.Text = "Window begins with your next message";
        }
        foreach (var row in _rows.Values) row.UpdateCaption();
        if (_ctl.Usage?.Fable is { } f)
            FableCaption.Text = f.ResetsAt is { } fr ? $"Weekly Fable limit · resets {Format.ResetPhrase(fr)} · {Format.ResetClock(fr)}" : "Weekly Fable limit";
        else if (_ctl.Usage is not null)
            FableCaption.Text = "Your plan has no separate Fable limit; Fable counts toward your weekly all-models limit.";
        else
            FableCaption.Text = "";
        FableCaption.Visibility = FableCaption.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdatedText.Text = _ctl.IsRefreshing ? "Refreshing…"
            : _ctl.LastUpdated is { } t ? $"Updated {Format.Ago(t)}" : "";
    }

    private string RangeLabel() => _ctl.Settings.InsightsRange switch
    {
        "24h" => "last 24 hours",
        "30d" => "last 30 days",
        _ => "last 7 days",
    };

    // ------------------------------------------------------------------ insights

    private void ToggleInsights()
    {
        bool expand = InsightsPanel.Visibility != Visibility.Visible;
        _ctl.Settings.InsightsExpanded = expand;
        SettingsStore.Save(_ctl.Settings);
        Anim.Rotate(Chevron, expand ? 180 : 0);

        if (expand)
        {
            InsightsPanel.Visibility = Visibility.Visible;
            RenderInsights(animate: true);
            int i = 0;
            foreach (var el in InsightsPanel.Children)
                if (el.Visibility == Visibility.Visible)
                    Anim.Enter(el, dy: 28, delayMs: 60 + 55 * i++, durationMs: 650);
            ScheduleFit();
            _ = _ctl.RefreshChatModelsAsync();
        }
        else
        {
            Anim.FadeTo(InsightsPanel, 0, 140);
            _collapseTimer ??= CreateCollapseTimer();
            _collapseTimer.Start();
        }
    }

    private DispatcherQueueTimer? _collapseTimer;

    private DispatcherQueueTimer CreateCollapseTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(120);
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            if (_ctl.Settings.InsightsExpanded) return; // re-expanded meanwhile
            InsightsPanel.Visibility = Visibility.Collapsed;
            Anim.FadeTo(InsightsPanel, 1, 1);
            FitToContent(animate: true);
        };
        return t;
    }

    internal void RestoreInsightsState()
    {
        if (_ctl.Settings.InsightsExpanded && _ctl.IsSignedIn)
        {
            InsightsPanel.Visibility = Visibility.Visible;
            Anim.Rotate(Chevron, 180, 1);
            _insightsAnimate = true;
        }
    }

    private void SelectRange(string range)
    {
        _ctl.SetRange(range);
        UpdateRangeHighlight();
        RenderInsights(animate: true);
        UpdateTimes();
        RenderFable(animate: false);
        ScheduleFit();
    }

    private void UpdateRangeHighlight()
    {
        int idx = _ctl.Settings.InsightsRange switch { "24h" => 0, "30d" => 2, _ => 1 };
        double col = (RangeBar.ActualWidth - 6) / 3;
        RangeHighlight.Width = Math.Max(0, col);
        RangeHighlight.HorizontalAlignment = HorizontalAlignment.Left;
        RangeHighlight.Translation = new Vector3((float)(idx * col), 0, 0);
        Range24h.Opacity = idx == 0 ? 1 : 0.6;
        Range7d.Opacity = idx == 1 ? 1 : 0.6;
        Range30d.Opacity = idx == 2 ? 1 : 0.6;
    }

    private void RenderInsights(bool animate)
    {
        UpdateRangeHighlight();
        var local = _ctl.Local;
        bool hasLocal = local.Available && local.Models.Count > 0;

        InsightsEmpty.Visibility = hasLocal ? Visibility.Collapsed : Visibility.Visible;
        InsightsEmptyText.Text = !local.Available
            ? "No Claude Code session logs were found on this PC (~/.claude/projects). Model and effort insights appear once you use Claude Code here."
            : $"No Claude Code activity in the {RangeLabel()}.";
        TopModelCard.Visibility = EffortCard.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        ActivityCard.Visibility = local.Available ? Visibility.Visible : Visibility.Collapsed;

        if (hasLocal)
        {
            var top = local.Models[0];
            TopModelName.Text = top.Display;
            TopModelName.Foreground = top.IsFable ? (Brush)Application.Current.Resources["FableBrush"] : new SolidColorBrush(Colors.White);
            TopModelShare.Text = $"{top.Share:P0} of requests";
            TopModelDetail.Text = $"{top.Requests:N0} requests · {Format.Tokens(top.OutputTokens)} output tokens · mostly {ModelNames.Effort(top.TopEffort?.Effort)} effort";

            var shown = local.Models.Take(5).ToList();
            var segments = shown.Select((m, i) => (m.Share, Palette.ForModel(m.ModelId, i))).ToList();
            double rest = 1 - shown.Sum(m => m.Share);
            if (rest > 0.005) segments.Add((rest, Palette.Hex(0xFF64748B)));
            _shareBar.SetSegments(segments, animate);

            ShareLegend.Children.Clear();
            for (int i = 0; i < shown.Count; i++)
                ShareLegend.Children.Add(LegendRow(Palette.ForModel(shown[i].ModelId, i), shown[i].Display,
                    $"{shown[i].Requests:N0} · {shown[i].Share:P0}"));

            EffortRows.Children.Clear();
            var efforts = new SortedSet<string>(Comparer<string>.Create((x, y) =>
            {
                int c = ModelNames.EffortRank(x).CompareTo(ModelNames.EffortRank(y));
                return c != 0 ? c : string.CompareOrdinal(x, y);
            }));
            int idx = 0;
            foreach (var m in shown)
            {
                foreach (var e in m.Efforts) efforts.Add(e.Effort);
                EffortRows.Children.Add(EffortRow(m, animate, 80 * idx++));
            }
            EffortLegend.Children.Clear();
            foreach (var e in efforts)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                sp.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Palette.ForEffort(e)), VerticalAlignment = VerticalAlignment.Center });
                sp.Children.Add(new TextBlock { Text = ModelNames.Effort(e), FontSize = 11, Opacity = 0.6 });
                EffortLegend.Children.Add(sp);
            }
        }

        if (local.Available)
        {
            _activity.SetData(local.DailyRequests, animate);
            ActivityTotal.Text = $"{local.DailyRequests.Sum():N0} requests";
        }

        var chats = _ctl.ChatModels;
        ChatsCard.Visibility = chats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatRows.Children.Clear();
        int total = Math.Max(1, chats.Sum(c => c.Conversations));
        int ci = 0;
        foreach (var c in chats.Take(5))
        {
            var bar = new MeterBar(5);
            var color = c.Model.StartsWith("Fable") ? Palette.FableA : Palette.ForModel(c.Model.ToLowerInvariant(), ci);
            var row = new StackPanel { Spacing = 3 };
            var head = new Grid();
            head.Children.Add(new TextBlock { Text = c.Model, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            head.Children.Add(new TextBlock { Text = $"{c.Conversations} chats", FontSize = 11.5, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Right });
            row.Children.Add(head);
            row.Children.Add(bar);
            ChatRows.Children.Add(row);
            bar.SetValue(c.Conversations * 100.0 / total, color, Lighten(color), null, animate, 60 * ci);
            ci++;
        }
    }

    private static Color Lighten(Color c) => Color.FromArgb(c.A, (byte)(c.R + (255 - c.R) / 3), (byte)(c.G + (255 - c.G) / 3), (byte)(c.B + (255 - c.B) / 3));

    private static UIElement LegendRow(Color color, string name, string value)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = name, FontSize = 12.5 };
        var val = new TextBlock { Text = value, FontSize = 12, Opacity = 0.6 };
        Grid.SetColumn(label, 1);
        Grid.SetColumn(val, 2);
        g.Children.Add(dot);
        g.Children.Add(label);
        g.Children.Add(val);
        return g;
    }

    private static UIElement EffortRow(ModelStat m, bool animate, int delay)
    {
        var root = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new TextBlock { Text = m.Display, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        if (m.IsFable) name.Foreground = (Brush)Application.Current.Resources["FableBrush"];
        head.Children.Add(name);

        if (m.TopEffort is { } top)
        {
            var c = Palette.ForEffort(top.Effort);
            var pill = new Border
            {
                Padding = new Thickness(8, 1, 8, 2),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(0x30, c.R, c.G, c.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, c.R, c.G, c.B)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"{ModelNames.Effort(top.Effort)} · {top.Count * 100.0 / Math.Max(1, m.Requests):0}%",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Lighten(c)),
                },
            };
            Grid.SetColumn(pill, 1);
            head.Children.Add(pill);
        }
        root.Children.Add(head);

        var bar = new SegmentBar(7);
        root.Children.Add(bar);
        var ordered = m.Efforts.OrderBy(e => ModelNames.EffortRank(e.Effort)).ToList();
        bar.SetSegments(ordered.Select(e => ((double)e.Count, Palette.ForEffort(e.Effort))).ToList(), animate, delay);

        root.Children.Add(new TextBlock
        {
            Text = string.Join("  ·  ", ordered.Select(e => $"{ModelNames.Effort(e.Effort)} {e.Count * 100.0 / Math.Max(1, m.Requests):0}%")),
            FontSize = 11,
            Opacity = 0.5,
            TextWrapping = TextWrapping.Wrap,
        });
        return root;
    }

    // ------------------------------------------------------------------ limit row

    private sealed class LimitRow
    {
        public readonly StackPanel Root = new() { Spacing = 5 };
        private readonly TextBlock _title = new() { FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _pct = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly TextBlock _caption = new() { FontSize = 11, Opacity = 0.52 };
        private readonly MeterBar _bar = new(6);
        private LimitBucket? _bucket;

        public LimitRow()
        {
            var head = new Grid();
            head.Children.Add(_title);
            head.Children.Add(_pct);
            Root.Children.Add(head);
            Root.Children.Add(_bar);
            Root.Children.Add(_caption);
        }

        public void Update(LimitBucket b, double? pace, bool animate, int delay)
        {
            _bucket = b;
            _title.Text = b.Title;
            _pct.Text = Format.Percent(b.Utilization);
            _pct.Foreground = new SolidColorBrush(b.Utilization >= 90 ? Palette.Hex(0xFFFF8A80) : b.Utilization >= 70 ? Palette.Hex(0xFFFFD28A) : Colors.White);
            var (from, to) = Palette.ForBucket(b);
            _bar.SetValue(b.Utilization, from, to, pace, animate, delay);
            UpdateCaption();
        }

        public void Replay(int delay)
        {
            if (_bucket is null) return;
            var (from, to) = Palette.ForBucket(_bucket);
            _bar.Replay(from, to, delay);
        }

        public void UpdateCaption()
        {
            if (_bucket is null) return;
            _caption.Text = _bucket.ResetsAt is { } r
                ? $"Resets {Format.ResetPhrase(r)} · {Format.ResetClock(r)}"
                : _bucket.Utilization > 0 ? _bucket.Caption : $"{_bucket.Caption} · not started";
        }
    }
}
