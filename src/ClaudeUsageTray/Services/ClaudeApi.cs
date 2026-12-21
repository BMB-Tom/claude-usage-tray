using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ClaudeUsageTray.Models;

namespace ClaudeUsageTray.Services;

public sealed class SessionExpiredException(string message) : Exception(message);
public sealed class ChallengeException(string message) : Exception(message);
public sealed class ApiException(string message) : Exception(message);

/// <summary>
/// Talks to the same claude.ai endpoints the web app uses for Settings → Usage.
/// Requests go out over a plain HttpClient carrying the signed-in session cookies; if Cloudflare
/// insists on a browser check we transparently fall back to a hidden WebView2 for that request.
/// </summary>
internal sealed class ClaudeApi : IDisposable
{
    private const string Base = "https://claude.ai";
    private readonly HttpClient _http;
    private readonly BrowserFetcher _browser;
    private SessionData _session;
    private bool _preferBrowser;

    public event Action? SessionChanged;

    public ClaudeApi(SessionData session, BrowserFetcher browser)
    {
        _session = session;
        _browser = browser;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        })
        { Timeout = TimeSpan.FromSeconds(20) };
    }

    public SessionData Session => _session;

    public void UseSession(SessionData session)
    {
        _session = session;
        _preferBrowser = false;
    }

    // ------------------------------------------------------------------ endpoints

    public async Task<AccountInfo> GetAccountAsync(CancellationToken ct)
    {
        var orgsJson = await GetAsync("/api/organizations", ct);
        using var orgs = JsonDocument.Parse(orgsJson);
        if (orgs.RootElement.ValueKind != JsonValueKind.Array || orgs.RootElement.GetArrayLength() == 0)
            throw new ApiException("No Claude organization found for this account.");

        _session.Cookies.TryGetValue("lastActiveOrg", out var lastActive);
        JsonElement? chosen = null;
        foreach (var o in orgs.RootElement.EnumerateArray())
        {
            var id = Str(o, "uuid");
            if (id is null) continue;
            if (id == _session.OrganizationId || id == lastActive) { chosen = o; break; }
            if (chosen is null && HasCapability(o, "chat")) chosen = o;
        }
        var org = chosen ?? orgs.RootElement[0];
        var orgId = Str(org, "uuid")!;
        string plan = DetectPlan(org);
        string? orgName = Str(org, "name");

        string? name = null, email = null;
        try
        {
            var accJson = await GetAsync("/api/account", ct);
            using var acc = JsonDocument.Parse(accJson);
            var root = acc.RootElement.TryGetProperty("account", out var inner) ? inner : acc.RootElement;
            email = Str(root, "email_address") ?? Str(root, "email");
            name = Str(root, "display_name") ?? Str(root, "full_name") ?? Str(root, "name");
        }
        catch (Exception ex) when (ex is ApiException or JsonException or HttpRequestException) { /* optional */ }

        if (_session.OrganizationId != orgId)
        {
            _session.OrganizationId = orgId;
            SessionChanged?.Invoke();
        }
        return new AccountInfo(name, email, orgId, orgName, plan);
    }

    /// <summary>--diagnostics: keep the raw usage payload in the data folder, to adapt to API changes.</summary>
    public static bool SaveRawUsage { get; set; }

    public async Task<UsageSnapshot> GetUsageAsync(string orgId, CancellationToken ct)
    {
        var json = await GetAsync($"/api/organizations/{orgId}/usage", ct);
        if (SaveRawUsage)
        {
            try { File.WriteAllText(Path.Combine(AppPaths.DataDir, "usage-raw.json"), json); }
            catch { /* diagnostics only */ }
        }
        return ParseUsage(json);
    }

    public async Task<IReadOnlyList<(string? Model, DateTimeOffset Updated)>> GetRecentChatsAsync(string orgId, CancellationToken ct)
    {
        var json = await GetAsync($"/api/organizations/{orgId}/chat_conversations?limit=200", ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<(string?, DateTimeOffset)>();
        var arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("data", out var d) ? d : default;
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var c in arr.EnumerateArray())
        {
            var updated = ParseTime(Str(c, "updated_at") ?? Str(c, "created_at")) ?? DateTimeOffset.MinValue;
            list.Add((Str(c, "model"), updated));
        }
        return list;
    }

    // ------------------------------------------------------------------ parsing

    internal static UsageSnapshot ParseUsage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var buckets = new List<LimitBucket>();
        ExtraUsage? extra = null;

        // Current payloads list every limit, including per-model ones such as Fable, in "limits".
        if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
        {
            var shares = ParseScopedShares(root);
            int index = 0;
            foreach (var l in limits.EnumerateArray())
            {
                if (l.ValueKind == JsonValueKind.Object && DescribeLimit(l, shares.GetValueOrDefault(index)) is { } b
                    && buckets.All(x => x.Key != b.Key))
                    buckets.Add(b);
                index++;
            }
        }

        // Older payloads (and anything "limits" doesn't cover): one object per window. When "limits" is
        // present, only the well-known window keys are trusted; the rest are unannounced codename fields.
        bool haveLimits = buckets.Count > 0;
        foreach (var p in root.EnumerateObject())
        {
            var v = p.Value;
            if (v.ValueKind != JsonValueKind.Object) continue;
            if (p.Name == "extra_usage")
            {
                extra = new ExtraUsage(
                    v.TryGetProperty("is_enabled", out var en) && en.ValueKind == JsonValueKind.True,
                    Num(v, "monthly_limit"), Num(v, "used_credits"), Num(v, "utilization"), Str(v, "currency"));
                continue;
            }
            if (buckets.Any(x => x.Key == p.Name)) continue;
            if (haveLimits && p.Name is not ("five_hour" or "seven_day") && !p.Name.StartsWith("seven_day_", StringComparison.Ordinal)) continue;
            if ((Num(v, "utilization_precise") ?? Num(v, "utilization")) is not { } u) continue;
            var described = Describe(p.Name, u, ParseTime(Str(v, "resets_at")));
            if (described is not null) buckets.Add(described);
        }

        buckets.Sort((a, b) => Order(a).CompareTo(Order(b)));
        return new UsageSnapshot { Buckets = buckets, Extra = extra, WeeklyBreakdown = ParseBreakdown(root) };

        static int Order(LimitBucket b) => b.Kind switch
        {
            BucketKind.Session => 0,
            BucketKind.Weekly => 1,
            BucketKind.WeeklyModel when b.IsFable => 2,
            BucketKind.WeeklyModel => 3,
            _ => 4,
        };
    }

    private static readonly TimeSpan SessionWindow = TimeSpan.FromHours(5);
    private static readonly TimeSpan WeekWindow = TimeSpan.FromDays(7);

    /// <summary>One entry of "limits": { kind, group, percent(_precise), resets_at, scope{model|surface}, scope_key }.</summary>
    private static LimitBucket? DescribeLimit(JsonElement l, (double Used, double Allowance)? share)
    {
        if ((Num(l, "percent_precise") ?? Num(l, "percent")) is not { } pct) return null;
        pct = Math.Clamp(pct, 0, 100);
        var kind = Str(l, "kind") ?? "";
        var group = Str(l, "group") ?? "";
        var resets = ParseTime(Str(l, "resets_at"));
        var scopeKey = Str(l, "scope_key");
        string? scopeName = null;
        if (l.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.Object)
            scopeName = ScopeName(scope, "model") ?? ScopeName(scope, "surface");
        bool fable = scopeKey?.Contains("fable", StringComparison.OrdinalIgnoreCase) == true
                     || scopeName?.Contains("fable", StringComparison.OrdinalIgnoreCase) == true;
        var label = scopeName ?? (scopeKey is null ? null : Title(scopeKey));

        if (kind == "session" || (group == "session" && label is null))
            return new("five_hour", "Current session", "5-hour rolling window", pct, resets, BucketKind.Session, false) { Window = SessionWindow };
        if (kind == "weekly_all" || (group == "weekly" && label is null))
            return new("seven_day", "Weekly · All models", "7-day rolling window", pct, resets, BucketKind.Weekly, false) { Window = WeekWindow };
        if (group == "weekly" || kind.StartsWith("weekly", StringComparison.Ordinal))
        {
            var key = "seven_day_" + (scopeKey ?? Slug(label ?? kind));
            return new(key, $"Weekly · {label ?? "Scoped"}", "7-day rolling window", pct, resets, BucketKind.WeeklyModel, fable)
            {
                Window = WeekWindow,
                UsedOfWeekly = share?.Used,
                AllowanceOfWeekly = share?.Allowance,
            };
        }
        // An unfamiliar window (say, daily): show it, without guessing its length.
        var title = Title(kind.Length > 0 ? kind : group) + (label is null ? "" : $" · {label}");
        return new($"{kind}_{scopeKey ?? Slug(label ?? "")}".TrimEnd('_'), title, "Rolling window", pct, resets, BucketKind.Other, fable);

        static string? ScopeName(JsonElement scope, string name) =>
            scope.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.Object ? Str(s, "display_name") ?? Str(s, "id") : null;
        static string Slug(string s) => new(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
    }

    /// <summary>"weekly_scoped_shares": [{ limit_index, used_percent_of_weekly, allowance_percent_of_weekly }].</summary>
    private static Dictionary<int, (double Used, double Allowance)?> ParseScopedShares(JsonElement root)
    {
        var map = new Dictionary<int, (double, double)?>();
        if (!root.TryGetProperty("weekly_scoped_shares", out var arr) || arr.ValueKind != JsonValueKind.Array) return map;
        foreach (var s in arr.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || Num(s, "limit_index") is not { } i) continue;
            if (Num(s, "used_percent_of_weekly") is { } used && Num(s, "allowance_percent_of_weekly") is { } allow)
                map[(int)i] = (used, allow);
        }
        return map;
    }

    /// <summary>"seven_day_breakdown": { rows: [{ key, display_name, percent, percent_of_limit }] }.</summary>
    private static IReadOnlyList<UsageShare> ParseBreakdown(JsonElement root)
    {
        if (!root.TryGetProperty("seven_day_breakdown", out var b) || b.ValueKind != JsonValueKind.Object
            || !b.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return [];
        var list = new List<UsageShare>();
        foreach (var r in rows.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object || Num(r, "percent") is not { } pct) continue;
            var key = Str(r, "key") ?? "";
            list.Add(new UsageShare(key, Str(r, "display_name") ?? Title(key), pct, Num(r, "percent_of_limit")));
        }
        return list;
    }

    private static LimitBucket? Describe(string key, double utilization, DateTimeOffset? resets)
    {
        utilization = Math.Clamp(utilization, 0, 100);
        if (key == "five_hour")
            return new(key, "Current session", "5-hour rolling window", utilization, resets, BucketKind.Session, false) { Window = SessionWindow };
        if (key == "seven_day")
            return new(key, "Weekly · All models", "7-day rolling window", utilization, resets, BucketKind.Weekly, false) { Window = WeekWindow };
        if (key.StartsWith("seven_day_", StringComparison.Ordinal))
        {
            var rest = key["seven_day_".Length..];
            var title = rest switch
            {
                "oauth_apps" => "Connected apps",
                "cowork" => "Cowork",
                _ => Title(rest),
            };
            return new(key, $"Weekly · {title}", "7-day rolling window", utilization, resets, BucketKind.WeeklyModel,
                rest.Contains("fable", StringComparison.OrdinalIgnoreCase)) { Window = WeekWindow };
        }
        if (key.Contains("fable", StringComparison.OrdinalIgnoreCase))
            return new(key, "Fable", "Rolling window", utilization, resets, BucketKind.WeeklyModel, true);
        if (key.Contains("hour") || key.Contains("day") || key.Contains("week"))
            return new(key, Title(key), "Rolling window", utilization, resets, BucketKind.Other, false);
        return null; // unknown codename fields are ignored
    }

    private static string Title(string snake) =>
        string.Join(' ', snake.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    private static string DetectPlan(JsonElement org)
    {
        var tier = (Str(org, "rate_limit_tier") ?? "").ToLowerInvariant();
        var caps = org.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array
            ? string.Join(' ', c.EnumerateArray().Select(x => x.GetString())).ToLowerInvariant()
            : "";
        if (tier.Contains("max_20x")) return "Max 20x";
        if (tier.Contains("max_5x")) return "Max 5x";
        if (tier.Contains("max") || caps.Contains("claude_max")) return "Max";
        if (caps.Contains("enterprise") || tier.Contains("enterprise")) return "Enterprise";
        if (caps.Contains("raven") || tier.Contains("team")) return "Team";
        if (tier.Contains("pro") || caps.Contains("claude_pro")) return "Pro";
        return "Free";
    }

    private static bool HasCapability(JsonElement org, string cap) =>
        org.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array &&
        c.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == cap);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static DateTimeOffset? ParseTime(string? s) =>
        s is not null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ------------------------------------------------------------------ transport

    private async Task<string> GetAsync(string path, CancellationToken ct)
    {
        var logPath = path.Split('?')[0];
        if (!_preferBrowser)
        {
            try
            {
                var b = await GetViaHttpAsync(path, ct);
                Log.Info($"GET {logPath} via http: {b.Length} chars");
                return b;
            }
            catch (ChallengeException)
            {
                Log.Info($"GET {logPath} via http: Cloudflare challenge, switching to browser transport");
                _preferBrowser = true;
            }
            catch (Exception ex)
            {
                Log.Info($"GET {logPath} via http failed: {ex.GetType().Name}: {ex.Message}");
                throw;
            }
        }
        var body = await _browser.GetJsonAsync(Base + path, ct);
        Log.Info($"GET {logPath} via browser: {body.Length} chars");
        // The browser may have refreshed Cloudflare cookies; adopt them for the next HttpClient attempt.
        await HarvestBrowserCookiesAsync();
        return body;
    }

    private async Task HarvestBrowserCookiesAsync()
    {
        try
        {
            var cookies = await _browser.GetCookiesAsync();
            if (cookies.Count == 0 || !cookies.ContainsKey("sessionKey")) return;
            bool changed = false;
            foreach (var (k, v) in cookies)
            {
                if (!_session.Cookies.TryGetValue(k, out var old) || old != v) { _session.Cookies[k] = v; changed = true; }
            }
            if (changed) SessionChanged?.Invoke();
        }
        catch { }
    }

    private async Task<string> GetViaHttpAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Base + path);
        req.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", _session.Cookies.Select(kv => $"{kv.Key}={kv.Value}")));
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrEmpty(_session.UserAgent)
            ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 Edg/140.0.0.0"
            : _session.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("anthropic-client-platform", "web_claude_ai");
        req.Headers.Referrer = new Uri(Base + "/settings/usage");

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        AbsorbSetCookies(res);
        var body = await res.Content.ReadAsStringAsync(ct);
        var mediaType = res.Content.Headers.ContentType?.MediaType ?? "";
        bool isHtml = mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith('<');

        if (res.IsSuccessStatusCode && !isHtml) return body;

        bool challengeStatus = res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests;
        if (challengeStatus && (isHtml || res.Headers.Contains("cf-mitigated")))
            throw new ChallengeException("claude.ai asked for a browser check.");

        if (res.StatusCode == HttpStatusCode.Unauthorized ||
            (res.StatusCode == HttpStatusCode.Forbidden && LooksLikeAuthError(body)))
            throw new SessionExpiredException("Your Claude session has expired. Please sign in again.");

        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ApiException("claude.ai is rate limiting requests. Retrying later.");

        throw new ApiException($"claude.ai returned {(int)res.StatusCode}.");
    }

    internal static bool LooksLikeAuthError(string body) =>
        body.Contains("authentication_error", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("session_invalid", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("invalid_session", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("invalid authorization", StringComparison.OrdinalIgnoreCase);

    private void AbsorbSetCookies(HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("Set-Cookie", out var values)) return;
        bool changed = false;
        foreach (var raw in values)
        {
            var first = raw.Split(';', 2)[0];
            int eq = first.IndexOf('=');
            if (eq <= 0) continue;
            var name = first[..eq].Trim();
            var value = first[(eq + 1)..].Trim();
            bool expired = raw.Contains("Max-Age=0", StringComparison.OrdinalIgnoreCase) || value.Length == 0;
            if (expired)
            {
                if (name != "sessionKey" && _session.Cookies.Remove(name)) changed = true;
            }
            else if (!_session.Cookies.TryGetValue(name, out var old) || old != value)
            {
                _session.Cookies[name] = value;
                changed = true;
            }
        }
        if (changed) SessionChanged?.Invoke();
    }

    public void Dispose() => _http.Dispose();
}
