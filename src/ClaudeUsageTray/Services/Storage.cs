using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudeUsageTray.Interop;

namespace ClaudeUsageTray.Services;

internal static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageTray");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string SessionFile => Path.Combine(DataDir, "session.bin");
    public static string WebViewDataDir => Path.Combine(DataDir, "WebView2");

    public static void Ensure() => Directory.CreateDirectory(DataDir);
}

/// <summary>Per-user encryption via Windows DPAPI: only this Windows account can decrypt.</summary>
internal static unsafe class SecureStore
{
    private static readonly byte[] Entropy = "ClaudeUsageTray.v1"u8.ToArray();

    public static byte[] Protect(ReadOnlySpan<byte> plain) => Transform(plain, protect: true);
    public static byte[] Unprotect(ReadOnlySpan<byte> cipher) => Transform(cipher, protect: false);

    private static byte[] Transform(ReadOnlySpan<byte> input, bool protect)
    {
        fixed (byte* pIn = input)
        fixed (byte* pEnt = Entropy)
        {
            var inBlob = new Native.DATA_BLOB { cbData = (uint)input.Length, pbData = pIn };
            var entBlob = new Native.DATA_BLOB { cbData = (uint)Entropy.Length, pbData = pEnt };
            Native.DATA_BLOB outBlob = default;
            int ok = protect
                ? Native.CryptProtectData(&inBlob, null, &entBlob, 0, 0, Native.CRYPTPROTECT_UI_FORBIDDEN, &outBlob)
                : Native.CryptUnprotectData(&inBlob, null, &entBlob, 0, 0, Native.CRYPTPROTECT_UI_FORBIDDEN, &outBlob);
            if (ok == 0) throw new InvalidOperationException("DPAPI operation failed.");
            try { return new ReadOnlySpan<byte>(outBlob.pbData, (int)outBlob.cbData).ToArray(); }
            finally { Native.LocalFree((nint)outBlob.pbData); }
        }
    }
}

public sealed class AppSettings
{
    public int RefreshMinutes { get; set; } = 5;
    public bool Notifications { get; set; } = true;
    public string InsightsRange { get; set; } = "7d";
    public bool InsightsExpanded { get; set; }
    public bool FirstRunDone { get; set; }
    /// <summary>Release tag we last raised an "update available" notification for (once per release).</summary>
    public string? LastNotifiedUpdate { get; set; }
    /// <summary>Version that last ran; a change means an update just finished.</summary>
    public string? LastRunVersion { get; set; }
}

/// <summary>What we keep after sign-in: claude.ai cookies plus the user agent they were issued to.</summary>
public sealed class SessionData
{
    public Dictionary<string, string> Cookies { get; set; } = new(StringComparer.Ordinal);
    public string UserAgent { get; set; } = "";
    public string? OrganizationId { get; set; }
    public DateTimeOffset SignedInAt { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SessionData))]
internal sealed partial class StorageJson : JsonSerializerContext;

internal static class SettingsStore
{
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize(File.ReadAllText(AppPaths.SettingsFile), StorageJson.Default.AppSettings) ?? new();
        }
        catch { /* fall back to defaults */ }
        return new AppSettings();
    }

    public static void Save(AppSettings s)
    {
        try
        {
            AppPaths.Ensure();
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(s, StorageJson.Default.AppSettings));
        }
        catch { }
    }
}

internal static class SessionStore
{
    public static SessionData? Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SessionFile)) return null;
            var plain = SecureStore.Unprotect(File.ReadAllBytes(AppPaths.SessionFile));
            var s = JsonSerializer.Deserialize(plain, StorageJson.Default.SessionData);
            return s is { Cookies.Count: > 0 } && s.Cookies.ContainsKey("sessionKey") ? s : null;
        }
        catch { return null; }
    }

    public static void Save(SessionData s)
    {
        AppPaths.Ensure();
        var plain = JsonSerializer.SerializeToUtf8Bytes(s, StorageJson.Default.SessionData);
        File.WriteAllBytes(AppPaths.SessionFile, SecureStore.Protect(plain));
        Array.Clear(plain);
    }

    public static void Clear()
    {
        try { File.Delete(AppPaths.SessionFile); } catch { }
    }
}

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClaudeUsageTray";

    public static bool IsEnabled()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(ValueName) is string s && s.Contains(Environment.ProcessPath ?? "\u0000", StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --autostart");
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

internal static class SystemTheme
{
    public static bool TaskbarIsLight()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }
}
