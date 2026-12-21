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

    public async Task<UsageSnapshot> GetUsageAsync(string orgId, CancellationToken ct)
        => ParseUsage(await GetAsync($"/api/organizations/{orgId}/usage", ct));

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
        var buckets = new List<LimitBucket>();
        ExtraUsage? extra = null;
        foreach (var p in doc.RootElement.EnumerateObject())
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
            if (!v.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number) continue;
            var described = Describe(p.Name, u.GetDouble(), ParseTime(Str(v, "resets_at")));
            if (described is not null) buckets.Add(described);
        }
        buckets.Sort((a, b) => Order(a).CompareTo(Order(b)));
        return new UsageSnapshot { Buckets = buckets, Extra = extra };

        static int Order(LimitBucket b) => b.Kind switch
        {
            BucketKind.Session => 0,
            BucketKind.Weekly => 1,
            BucketKind.WeeklyModel when b.IsFable => 2,
            BucketKind.WeeklyModel => 3,
            _ => 4,
        };
    }

    private static LimitBucket? Describe(string key, double utilization, DateTimeOffset? resets)
    {
        utilization = Math.Clamp(utilization, 0, 100);
        if (key == "five_hour")
            return new(key, "Current session", "5-hour rolling window", utilization, resets, BucketKind.Session, false);
        if (key == "seven_day")
            return new(key, "Weekly · All models", "7-day rolling window", utilization, resets, BucketKind.Weekly, false);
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
                rest.Contains("fable", StringComparison.OrdinalIgnoreCase));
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
