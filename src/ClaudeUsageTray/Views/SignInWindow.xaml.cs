using ClaudeUsageTray.Interop;
using ClaudeUsageTray.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace ClaudeUsageTray.Views;

/// <summary>
/// Hosts claude.ai's own login page (Google, Apple, email or SSO) in WebView2. When the
/// session cookie appears we hand the cookies to the controller and close; the WebView2 is
/// released so its processes exit.
/// </summary>
public sealed partial class SignInWindow : Window
{
    private static readonly string[] AuthPaths = ["/login", "/logout", "/magic-link", "/oauth", "/auth", "/sso", "/verify"];

    private readonly string _provider;
    private readonly DispatcherQueueTimer _poll;
    private bool _done, _providerClicked;
    private int _clickAttempts;

    internal event Action<SessionData>? Completed;

    internal SignInWindow(string provider)
    {
        _provider = provider;
        InitializeComponent();
        SystemBackdrop = new GlassBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); } catch { }
        if (AppWindow.Presenter is OverlappedPresenter p) { p.IsMaximizable = false; p.IsMinimizable = false; }
        CenterOnScreen(500, 760);

        LoadingText.Text = provider switch
        {
            "google" => "Opening Google sign-in…",
            "apple" => "Opening Apple sign-in…",
            "reconnect" => "Reconnecting to claude.ai…",
            _ => "Opening claude.ai…",
        };

        _poll = DispatcherQueue.CreateTimer();
        _poll.Interval = TimeSpan.FromMilliseconds(1500);
        _poll.Tick += async (_, _) => await CheckSignedInAsync();

        Root.Loaded += async (_, _) => await InitAsync();
        Closed += (_, _) =>
        {
            _poll.Stop();
            try { Web.Close(); } catch { }
        };
    }

    private unsafe void CenterOnScreen(int wDip, int hDip)
    {
        Native.POINT pt;
        Native.GetCursorPos(&pt);
        var mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = (uint)sizeof(Native.MONITORINFO) };
        Native.GetMonitorInfo(mon, &mi);
        uint dx, dy;
        double scale = Native.GetDpiForMonitor(mon, 0, &dx, &dy) == 0 ? dx / 96.0 : 1;
        int w = (int)(wDip * scale), h = (int)Math.Min(hDip * scale, mi.rcWork.Height - 40 * scale);
        AppWindow.MoveAndResize(new RectInt32(mi.rcWork.Left + (mi.rcWork.Width - w) / 2, mi.rcWork.Top + (mi.rcWork.Height - h) / 2, w, h));
    }

    private async Task InitAsync()
    {
        try
        {
            var env = await BrowserFetcher.CreateEnvironmentAsync();
            await Web.EnsureCoreWebView2Async(env);
            var wv = Web.CoreWebView2;
            wv.Settings.AreDevToolsEnabled = false;
            wv.Settings.IsStatusBarEnabled = false;
            wv.Settings.IsPasswordAutosaveEnabled = true;
            wv.NavigationCompleted += async (_, _) => { Loading.Visibility = Visibility.Collapsed; await OnPageReadyAsync(); };
            wv.SourceChanged += async (_, _) => { UpdateHost(); await CheckSignedInAsync(); };
            wv.Navigate("https://claude.ai/login");
            _poll.Start();
        }
        catch (Exception ex)
        {
            LoadingText.Text = "Couldn't start the embedded browser (Microsoft Edge WebView2 Runtime).";
            StatusText.Text = ex.Message;
        }
    }

    private void UpdateHost()
    {
        if (Uri.TryCreate(Web.CoreWebView2?.Source, UriKind.Absolute, out var u)) HostText.Text = u.Host;
    }

    private async Task OnPageReadyAsync()
    {
        UpdateHost();
        if (await CheckSignedInAsync()) return;
        if (_providerClicked || _provider is "reconnect" or "") return;
        if (!Uri.TryCreate(Web.CoreWebView2.Source, UriKind.Absolute, out var u) || u.Host != "claude.ai") return;
        await ClickProviderAsync();
    }

    /// <summary>Presses the matching "Continue with …" button on claude.ai's login page for a one-click start.</summary>
    private async Task ClickProviderAsync()
    {
        string script = _provider == "email"
            ? "(() => { const i = document.querySelector('input[type=email]'); if (i) { i.focus(); return true; } return false; })()"
            : $$"""
              (() => {
                const want = 'continue with {{_provider}}';
                const b = [...document.querySelectorAll('button')].find(x => (x.innerText || '').trim().toLowerCase().startsWith(want));
                if (b) { b.click(); return true; }
                return false;
              })()
              """;
        while (!_providerClicked && !_done && _clickAttempts++ < 12)
        {
            try
            {
                var r = await Web.CoreWebView2.ExecuteScriptAsync(script);
                if (r == "true") { _providerClicked = true; break; }
            }
            catch { break; }
            await Task.Delay(400);
        }
    }

    private async Task<bool> CheckSignedInAsync()
    {
        if (_done || Web.CoreWebView2 is null) return _done;
        if (!Uri.TryCreate(Web.CoreWebView2.Source, UriKind.Absolute, out var u)) return false;
        if (!u.Host.Equals("claude.ai", StringComparison.OrdinalIgnoreCase)) return false;
        if (AuthPaths.Any(p => u.AbsolutePath.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return false;

        var cookies = await Web.CoreWebView2.CookieManager.GetCookiesAsync("https://claude.ai");
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in cookies) jar[c.Name] = c.Value;
        if (!jar.TryGetValue("sessionKey", out var key) || string.IsNullOrEmpty(key)) return false;

        _done = true;
        _poll.Stop();
        StatusText.Text = "Signed in. You can close this window.";
        var session = new SessionData { Cookies = jar, UserAgent = Web.CoreWebView2.Settings.UserAgent };
        DispatcherQueue.TryEnqueue(() =>
        {
            Completed?.Invoke(session);
            Close();
        });
        return true;
    }
}
