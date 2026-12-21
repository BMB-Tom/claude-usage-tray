namespace ClaudeUsageTray;

/// <summary>Tiny append-only diagnostics log (%LOCALAPPDATA%\ClaudeUsageTray\app.log, capped at 256 KB).</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Services.AppPaths.DataDir, "app.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string context, Exception ex) => Write("ERROR", $"{context}: {ex}");

    private static void Write(string level, string message)
    {
        System.Diagnostics.Debug.WriteLine($"[{level}] {message}");
        try
        {
            lock (Gate)
            {
                Services.AppPaths.Ensure();
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
