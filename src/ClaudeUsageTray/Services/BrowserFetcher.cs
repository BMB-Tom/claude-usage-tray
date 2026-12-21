using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace ClaudeUsageTray.Services;

/// <summary>
/// Headless WebView2 (no XAML control) parented to the hidden flyout window. claude.ai sits behind
/// Cloudflare, which rejects plain HTTP clients, so API calls are made with fetch() from inside a
/// real claude.ai page and handed back over postMessage (no size limits, no page rendering).
/// Requests are serialized, and the browser is torn down shortly after the last one so that no
/// msedgewebview2 processes linger between refreshes.
/// </summary>
internal sealed class BrowserFetcher
{
    private const string Origin = "https://claude.ai";
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<(int Status, string Body)>> _pending = new();
    private nint _parent;
    private CoreWebView2Environment? _env;
    private CoreWebView2Controller? _controller;
    private DispatcherQueueTimer? _idle;
    private bool _originReady;
    private int _nextId;

    public void Attach(nint parentHwnd, DispatcherQueue queue)
    {
        _parent = parentHwnd;
        _idle = queue.CreateTimer();
        _idle.Interval = IdleTimeout;
        _idle.IsRepeating = false;
        _idle.Tick += (_, _) =>
        {
            if (_gate.CurrentCount == 1) Close();
            else _idle.Start();
        };
    }

    public static Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        AppPaths.Ensure();
        return CoreWebView2Environment.CreateWithOptionsAsync("", AppPaths.WebViewDataDir, new CoreWebView2EnvironmentOptions()).AsTask();
    }

    private async Task<CoreWebView2> EnsureAsync()
    {
        _idle?.Stop();
        if (_controller is not null) return _controller.CoreWebView2;
        if (_parent == 0) throw new InvalidOperationException("Browser host not attached.");

        _env ??= await CreateEnvironmentAsync();
        _controller = await _env.CreateCoreWebView2ControllerAsync(
            CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)_parent));
        _controller.IsVisible = false;
        var wv = _controller.CoreWebView2;
        wv.Settings.AreDevToolsEnabled = false;
        wv.Settings.IsStatusBarEnabled = false;
        wv.Settings.IsWebMessageEnabled = true;
        wv.Settings.AreDefaultScriptDialogsEnabled = false;
        wv.WebMessageReceived += OnWebMessage;
        _originReady = false;
        return wv;
    }

    public async Task<string> GetJsonAsync(string url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var wv = await EnsureAsync();
            for (int attempt = 0; ; attempt++)
            {
                if (!_originReady) await OpenOriginAsync(wv, ct);
                var (status, body) = await FetchAsync(wv, url, ct);
                var trimmed = body.TrimStart();
                bool isJson = trimmed.StartsWith('{') || trimmed.StartsWith('[');

                if (status is >= 200 and < 300 && isJson) return trimmed;
                if (!isJson && attempt == 0 && status is 403 or 503 or 429)
                {
                    // Cloudflare wants a fresh check: reload a claude.ai page and try once more.
                    _originReady = false;
                    continue;
                }
                if (status == 401 || (status == 403 && ClaudeApi.LooksLikeAuthError(trimmed)))
                    throw new SessionExpiredException("Your Claude session has expired. Please sign in again.");
                if (!isJson && status is 403 or 503)
                    throw new ChallengeException("claude.ai needs you to confirm you're human. Choose Reconnect.");
                throw new ApiException(status <= 0 ? "Couldn't reach claude.ai." : $"claude.ai returned {status}.");
            }
        }
        finally
        {
            _gate.Release();
            ScheduleClose();
        }
    }

    /// <summary>Loads a lightweight claude.ai document so scripts run with the site's origin and cookies.</summary>
    private async Task OpenOriginAsync(CoreWebView2 wv, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var nav = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs e) => nav.TrySetResult(e.IsSuccess);
        wv.NavigationCompleted += OnCompleted;
        try
        {
            wv.Navigate(Origin + "/api/organizations");
            while (DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                var done = await Task.WhenAny(nav.Task, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, ct));
                ct.ThrowIfCancellationRequested();
                if (done != nav.Task) break;

                // A JSON document means we're past any Cloudflare interstitial.
                var raw = await wv.ExecuteScriptAsync("(document.contentType || '') + '|' + location.host");
                var info = Unquote(raw);
                if (info.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) && info.EndsWith("|claude.ai"))
                {
                    _originReady = true;
                    return;
                }
                nav = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            throw new ChallengeException("claude.ai needs you to confirm you're human. Choose Reconnect.");
        }
        finally
        {
            wv.NavigationCompleted -= OnCompleted;
        }
    }

    private async Task<(int Status, string Body)> FetchAsync(CoreWebView2 wv, string url, CancellationToken ct)
    {
        int id = ++_nextId;
        var tcs = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var safeUrl = url.Replace("\\", "\\\\").Replace("'", "\\'");
            var script = $$"""
                (async () => {
                  try {
                    const r = await fetch('{{safeUrl}}', { credentials: 'include', headers: { 'accept': 'application/json' } });
                    const t = await r.text();
                    chrome.webview.postMessage(JSON.stringify({ id: {{id}}, status: r.status, body: t }));
                  } catch (e) {
                    chrome.webview.postMessage(JSON.stringify({ id: {{id}}, status: -1, body: String(e) }));
                  }
                })();
                """;
            await wv.ExecuteScriptAsync(script);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        catch (TimeoutException)
        {
            _originReady = false;
            throw new ApiException("claude.ai took too long to respond.");
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private void OnWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (!sender.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var root = doc.RootElement;
            int id = root.GetProperty("id").GetInt32();
            if (_pending.TryGetValue(id, out var tcs))
                tcs.TrySetResult((root.GetProperty("status").GetInt32(), root.GetProperty("body").GetString() ?? ""));
        }
        catch (Exception ex) { Log.Error("WebMessage", ex); }
    }

    private static string Unquote(string jsonString)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonString);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }

    public async Task<Dictionary<string, string>> GetCookiesAsync()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_controller is null) return result;
        var cookies = await _controller.CoreWebView2.CookieManager.GetCookiesAsync(Origin);
        foreach (var c in cookies) result[c.Name] = c.Value;
        return result;
    }

    /// <summary>Signs the embedded browser profile out (removes every cookie it holds).</summary>
    public async Task ClearProfileAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var wv = await EnsureAsync();
            wv.CookieManager.DeleteAllCookies();
            await wv.Profile.ClearBrowsingDataAsync();
            _originReady = false;
        }
        catch (Exception ex) { Log.Error("Clear profile", ex); }
        finally
        {
            _gate.Release();
            ScheduleClose();
        }
    }

    private void ScheduleClose()
    {
        if (_idle is null) { Close(); return; }
        _idle.Stop();
        _idle.Start();
    }

    public void Close()
    {
        _idle?.Stop();
        foreach (var p in _pending.Values) p.TrySetCanceled();
        _pending.Clear();
        try
        {
            if (_controller is not null)
            {
                _controller.CoreWebView2.WebMessageReceived -= OnWebMessage;
                _controller.Close();
            }
        }
        catch { }
        _controller = null;
        _env = null; // released so the msedgewebview2 processes exit
        _originReady = false;
    }
}
