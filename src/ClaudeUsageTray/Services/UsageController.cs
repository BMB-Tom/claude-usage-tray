using ClaudeUsageTray.Models;
using Microsoft.UI.Dispatching;

namespace ClaudeUsageTray.Services;

/// <summary>Owns all state and background work; the UI only renders what it exposes.</summary>
internal sealed class UsageController
{
    private static readonly int[] AlertLevels = [80, 95];

    private readonly LocalStatsService _local = new();
    private readonly Dictionary<string, (DateTimeOffset? Reset, int Level)> _alerted = new();
    private DispatcherQueue? _queue;
    private DispatcherQueueTimer? _timer;
    private DispatcherQueueTimer? _saveDebounce;
    private ClaudeApi? _api;
    private SessionData? _session;
    private CancellationTokenSource? _cts;
    private bool _seededAlerts;
    private DateTimeOffset _chatsFetched = DateTimeOffset.MinValue;

    public BrowserFetcher Browser { get; } = new();
    public AppSettings Settings { get; } = SettingsStore.Load();

    public AccountInfo? Account { get; private set; }
    public UsageSnapshot? Usage { get; private set; }
    public LocalSummary Local { get; private set; } = LocalSummary.Empty;
    public IReadOnlyList<ChatModelCount> ChatModels { get; private set; } = [];
    public string? Error { get; private set; }
    public bool NeedsReconnect { get; private set; }
    public bool IsRefreshing { get; private set; }
    public DateTimeOffset? LastUpdated { get; private set; }
    public bool IsSignedIn => _session is not null || _demo;
    private bool _demo;

    /// <summary>
    /// --demo: renders sample limits (no network, no stored session touched) while insights still use
    /// your real local Claude Code logs. Handy for screenshots and UI work.
    /// </summary>
    public void EnableDemo() => _demo = true;

    private static UsageSnapshot DemoUsage()
    {
        var now = DateTimeOffset.Now;
        return new UsageSnapshot
        {
            Buckets =
            [
                new("five_hour", "Current session", "5-hour rolling window", 46, now.AddHours(2).AddMinutes(14), BucketKind.Session, false),
                new("seven_day", "Weekly · All models", "7-day rolling window", 31, now.AddDays(3).AddHours(5), BucketKind.Weekly, false),
                new("seven_day_fable", "Weekly · Fable", "7-day rolling window", 64, now.AddDays(3).AddHours(5), BucketKind.WeeklyModel, true)
                {
                    Window = TimeSpan.FromDays(7), UsedOfWeekly = 32, AllowanceOfWeekly = 50,
                },
                new("seven_day_opus", "Weekly · Opus", "7-day rolling window", 78, now.AddDays(3).AddHours(5), BucketKind.WeeklyModel, false),
                new("seven_day_sonnet", "Weekly · Sonnet", "7-day rolling window", 12, now.AddDays(3).AddHours(5), BucketKind.WeeklyModel, false),
            ],
            Extra = new ExtraUsage(true, 5000, 1180, 23.6, "usd"),
            WeeklyBreakdown =
            [
                new("claude_code", "Claude Code", 72, 22), new("chat", "Chats", 21, 7), new("cowork", "Cowork", 7, 2),
            ],
        };
    }
    public string? SignedOutReason { get; private set; }

    public event Action? Changed;
    public event Action? RefreshingChanged;
    public event Action<string, string, bool>? Alert;

    public TimeSpan Range => Settings.InsightsRange switch
    {
        "24h" => TimeSpan.FromDays(1),
        "30d" => TimeSpan.FromDays(30),
        _ => TimeSpan.FromDays(7),
    };

    public void Start(DispatcherQueue queue, nint hostHwnd)
    {
        _queue = queue;
        Browser.Attach(hostHwnd, queue);

        _session = SessionStore.Load();
        if (_session is not null) CreateApi(_session);

        _timer = queue.CreateTimer();
        _timer.IsRepeating = true;
        ApplyInterval();
        _timer.Tick += (_, _) => _ = RefreshAsync();
        _timer.Start();

        _saveDebounce = queue.CreateTimer();
        _saveDebounce.Interval = TimeSpan.FromSeconds(2);
        _saveDebounce.IsRepeating = false;
        _saveDebounce.Tick += (_, _) => { if (_session is not null) SessionStore.Save(_session); };

        _ = RefreshAsync();
    }

    public void ApplyInterval()
    {
        if (_timer is null) return;
        _timer.Interval = TimeSpan.FromMinutes(Math.Clamp(Settings.RefreshMinutes, 1, 60));
    }

    private void CreateApi(SessionData session)
    {
        _api?.Dispose();
        _api = new ClaudeApi(session, Browser);
        _api.SessionChanged += () => { _saveDebounce?.Stop(); _saveDebounce?.Start(); };
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (IsRefreshing) return;
        if (!force && LastUpdated is { } last && DateTimeOffset.Now - last < TimeSpan.FromSeconds(20)) return;

        IsRefreshing = true;
        RefreshingChanged?.Invoke();
        _cts?.Cancel();
        _cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = _cts.Token;

        var localTask = _local.RefreshAsync();
        try
        {
            if (_demo)
            {
                Account = new AccountInfo("Demo", "demo@example.com", "demo", "Demo organization", "Max 20x");
                Usage = DemoUsage();
                LastUpdated = DateTimeOffset.Now;
                ChatModels = [new("Opus 5.5", 14), new("Fable 5.2", 9), new("Sonnet 5.5", 5)];
            }
            else if (_api is not null && _session is not null)
            {
                try
                {
                    Account ??= await _api.GetAccountAsync(ct);
                    Usage = await _api.GetUsageAsync(Account.OrganizationId, ct);
                    LastUpdated = DateTimeOffset.Now;
                    Error = null;
                    NeedsReconnect = false;
                    CheckAlerts();
                }
                catch (SessionExpiredException ex)
                {
                    SignOutLocal(ex.Message);
                }
                catch (ChallengeException ex)
                {
                    NeedsReconnect = true;
                    Error = ex.Message;
                }
                catch (OperationCanceledException)
                {
                    Error = "claude.ai took too long to respond.";
                }
                catch (Exception ex) when (ex is HttpRequestException or ApiException or System.Text.Json.JsonException)
                {
                    Log.Error("Refresh", ex);
                    Error = ex switch
                    {
                        HttpRequestException => "You appear to be offline. Showing the last known values.",
                        System.Text.Json.JsonException => "claude.ai sent an unexpected response. Showing the last known values.",
                        _ => ex.Message,
                    };
                }
            }

            try { await localTask; } catch { /* stats are best effort */ }
            Local = _local.Summarize(Range);
        }
        finally
        {
            IsRefreshing = false;
            RefreshingChanged?.Invoke();
            Changed?.Invoke();
        }
    }

    /// <summary>Claude.ai conversation models for the insights panel (fetched lazily, cached 10 min).</summary>
    public async Task RefreshChatModelsAsync()
    {
        if (_demo || _chatsBusy) return;
        if (_api is null || Account is null) return;
        if (DateTimeOffset.Now - _chatsFetched < TimeSpan.FromMinutes(10)) { RecountChats(); return; }
        _chatsBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _cachedChats = await _api.GetRecentChatsAsync(Account.OrganizationId, cts.Token);
            _chatsFetched = DateTimeOffset.Now;
            RecountChats();
            Changed?.Invoke();
        }
        catch (Exception ex) { Log.Error("Chats", ex); /* optional section */ }
        finally { _chatsBusy = false; }
    }

    private bool _chatsBusy;
    private IReadOnlyList<(string? Model, DateTimeOffset Updated)> _cachedChats = [];

    private void RecountChats()
    {
        var from = DateTimeOffset.Now - Range;
        ChatModels = _cachedChats
            .Where(c => c.Updated >= from)
            .GroupBy(c => ModelNames.Display(c.Model))
            .Select(g => new ChatModelCount(g.Key, g.Count()))
            .OrderByDescending(x => x.Conversations)
            .ToList();
    }

    public void SetRange(string range)
    {
        if (Settings.InsightsRange == range) return;
        Settings.InsightsRange = range;
        SettingsStore.Save(Settings);
        Local = _local.Summarize(Range);
        RecountChats();
        Changed?.Invoke();
    }

    public void CompleteSignIn(SessionData session)
    {
        session.SignedInAt = DateTimeOffset.Now;
        SessionStore.Save(session);
        _session = session;
        CreateApi(session);
        Account = null;
        Usage = null;
        Error = null;
        NeedsReconnect = false;
        SignedOutReason = null;
        _seededAlerts = false;
        _ = RefreshAsync(force: true);
    }

    public async Task SignOutAsync()
    {
        SignOutLocal(null);
        Changed?.Invoke();
        await Browser.ClearProfileAsync();
    }

    private void SignOutLocal(string? reason)
    {
        SessionStore.Clear();
        _api?.Dispose();
        _api = null;
        _session = null;
        _demo = false;
        Account = null;
        Usage = null;
        ChatModels = [];
        _cachedChats = [];
        _chatsFetched = DateTimeOffset.MinValue;
        Error = null;
        NeedsReconnect = false;
        SignedOutReason = reason;
    }

    private void CheckAlerts()
    {
        if (Usage is null) return;
        foreach (var b in Usage.Buckets)
        {
            int level = AlertLevels.LastOrDefault(l => b.Utilization >= l);
            _alerted.TryGetValue(b.Key, out var prev);
            if (prev.Reset != b.ResetsAt) prev = (b.ResetsAt, 0); // new window
            if (level > prev.Level && _seededAlerts && Settings.Notifications)
            {
                var when = b.ResetsAt is { } r ? $" Resets {Format.ResetPhrase(r)}." : "";
                Alert?.Invoke($"{b.Title} at {b.Utilization:0}%", $"You've used {b.Utilization:0}% of this limit.{when}", level >= 95);
            }
            _alerted[b.Key] = (b.ResetsAt, Math.Max(level, prev.Level));
        }
        _seededAlerts = true;
    }

    public void Shutdown()
    {
        _timer?.Stop();
        _cts?.Cancel();
        if (_session is not null) SessionStore.Save(_session);
        Browser.Close();
        _api?.Dispose();
    }
}
