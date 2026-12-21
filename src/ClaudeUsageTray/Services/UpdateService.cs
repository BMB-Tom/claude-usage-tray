using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace ClaudeUsageTray.Services;

/// <summary>A newer release on GitHub and the setup exe for this machine's architecture.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string AssetName, string AssetUrl, long AssetSize, string? Sha256)
{
    public string Display => Version.ToString(3);
}

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Installing, Failed }

/// <summary>
/// Looks for a newer release of this repository on GitHub (shortly after start, then every 6 hours)
/// and installs it on request. Install = download the release's setup exe, check its size and
/// SHA-256 against what GitHub reports, and run it silently. Setup asks this app to quit
/// (Local\ClaudeUsageTray.Quit), replaces the files and starts the new version.
/// </summary>
public sealed class UpdateService : IDisposable
{
    public const string Repo = "BMB-Tom/claude-usage-tray";
    public const string ReleasesUrl = $"https://github.com/{Repo}/releases";
    private const string LatestApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    public static Version Current { get; } = Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));
    public static string CurrentDisplay => Current.ToString(3);
    private static string Arch => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    private readonly HttpClient _http;
    private DispatcherQueueTimer? _timer;
    private string? _etag;
    private UpdateInfo? _etagResult;

    public UpdateInfo? Available { get; private set; }
    public UpdateState State { get; private set; }
    /// <summary>Download progress, 0..1.</summary>
    public double Progress { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? LastChecked { get; private set; }

    /// <summary>State or progress changed (raised on the UI thread).</summary>
    public event Action? Changed;
    /// <summary>A check found a release newer than this build.</summary>
    public event Action<UpdateInfo>? Found;

    public UpdateService()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClaudeUsageTray", CurrentDisplay));
    }

    public void Start(DispatcherQueue queue)
    {
        _timer = queue.CreateTimer();
        _timer.Interval = FirstCheck;
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            if (_timer.Interval == FirstCheck) CleanupDownloads();
            _timer.Interval = Interval;
            _ = CheckAsync();
        };
        _timer.Start();
    }

    public async Task<UpdateInfo?> CheckAsync(bool userInitiated = false)
    {
        if (State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing) return Available;
        Error = null;
        SetState(UpdateState.Checking);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (_etag is not null) req.Headers.TryAddWithoutValidation("If-None-Match", _etag);

            using var res = await _http.SendAsync(req);
            UpdateInfo? latest;
            if (res.StatusCode == HttpStatusCode.NotModified) latest = _etagResult;
            else if (res.StatusCode == HttpStatusCode.NotFound) latest = null; // no releases published yet
            else
            {
                res.EnsureSuccessStatusCode();
                latest = Parse(await res.Content.ReadAsStringAsync());
                _etag = res.Headers.ETag?.ToString();
                _etagResult = latest;
            }
            LastChecked = DateTimeOffset.Now;

            if (latest is not null && latest.Version > Current)
            {
                bool isNew = Available?.Version != latest.Version;
                Available = latest;
                SetState(UpdateState.Available);
                if (isNew) Log.Info($"Update available: {latest.Display} ({latest.AssetName})");
                try { Found?.Invoke(latest); }
                catch (Exception ex) { Log.Error("Update found handler", ex); }
            }
            else
            {
                Available = null;
                SetState(UpdateState.UpToDate);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Update check", ex);
            Error = "Couldn't reach GitHub to check for updates.";
            SetState(userInitiated ? UpdateState.Failed : Available is null ? UpdateState.Idle : UpdateState.Available);
        }
        return Available;
    }

    /// <summary>Checks first if nothing is known yet (e.g. a notification click after a restart), then installs.</summary>
    public async Task CheckAndInstallAsync()
    {
        var info = Available ?? await CheckAsync(userInitiated: true);
        if (info is not null) await InstallAsync();
    }

    public async Task InstallAsync()
    {
        var info = Available;
        if (info is null || State is UpdateState.Downloading or UpdateState.Installing) return;
        Error = null;
        Progress = 0;
        SetState(UpdateState.Downloading);
        try
        {
            var dir = DownloadDir;
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.EnumerateFiles(dir))
                try { File.Delete(old); } catch { /* still in use by an earlier setup run */ }
            var path = Path.Combine(dir, Path.GetFileName(info.AssetName));

            string hash;
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
            using (var res = await _http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token))
            {
                res.EnsureSuccessStatusCode();
                long total = res.Content.Headers.ContentLength ?? info.AssetSize;
                await using var src = await res.Content.ReadAsStreamAsync(cts.Token);
                await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
                try
                {
                    long done = 0, reported = 0;
                    int n;
                    while ((n = await src.ReadAsync(buffer, cts.Token)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, n), cts.Token);
                        sha.AppendData(buffer, 0, n);
                        done += n;
                        if (total > 0 && (done - reported) * 40 >= total)
                        {
                            reported = done;
                            Progress = Math.Min(1, done / (double)total);
                            Changed?.Invoke();
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                hash = Convert.ToHexString(sha.GetHashAndReset());
            }

            if (info.AssetSize > 0 && new FileInfo(path).Length != info.AssetSize)
                throw new InvalidDataException("The downloaded update is incomplete.");
            if (info.Sha256 is { } expected && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update failed its checksum.");

            Progress = 1;
            SetState(UpdateState.Installing);
            Log.Info($"Installing update {info.Display}");
            Process.Start(new ProcessStartInfo(path, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH=1")
            {
                UseShellExecute = true,
                WorkingDirectory = dir,
            });
            // Setup now closes this app through the quit signal and starts the new version.
        }
        catch (Exception ex)
        {
            Log.Error("Update install", ex);
            Error = ex is InvalidDataException ? ex.Message : "The update couldn't be downloaded. Try again later.";
            SetState(UpdateState.Failed);
        }
    }

    /// <summary>GitHub "latest release" JSON → the setup exe for this architecture.</summary>
    internal static UpdateInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (tag is null || !Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesUrl : ReleasesUrl;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        foreach (var a in assets.EnumerateArray())
        {
            var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (!name.StartsWith("ClaudeUsageTray-Setup-", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith($"-{Arch}.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (url is null || !url.StartsWith($"https://github.com/{Repo}/", StringComparison.OrdinalIgnoreCase)) continue;
            long size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
            string? sha = a.TryGetProperty("digest", out var d) && d.GetString() is { } digest
                          && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
            return new UpdateInfo(Normalize(version), tag, page, name, url, size, sha);
        }
        return null; // a release without a setup for this architecture
    }

    private static string DownloadDir => Path.Combine(Path.GetTempPath(), "ClaudeUsageTray-Update");

    /// <summary>The setup that installed this version has long finished by the first check: remove its download.</summary>
    private void CleanupDownloads()
    {
        if (State is UpdateState.Downloading or UpdateState.Installing) return;
        try
        {
            if (Directory.Exists(DownloadDir)) Directory.Delete(DownloadDir, recursive: true);
        }
        catch { /* still in use; the next update clears it */ }
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private void SetState(UpdateState s)
    {
        State = s;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _timer?.Stop();
        _http.Dispose();
    }
}
