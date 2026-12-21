using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeUsageTray;

/// <summary>
/// Custom entry point: enforces a single instance. A second launch just asks the
/// running instance to open its flyout (or, with --quit, to exit) and exits immediately.
/// The installer uses the same quit event so the tray icon is removed cleanly.
/// </summary>
public static class Program
{
    private const string MutexName = @"Local\ClaudeUsageTray.SingleInstance";
    internal const string ShowEventName = @"Local\ClaudeUsageTray.Show";
    internal const string QuitEventName = @"Local\ClaudeUsageTray.Quit";

    [STAThread]
    private static int Main(string[] args)
    {
        bool quit = args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(quit ? QuitEventName : ShowEventName);
                evt.Set();
            }
            catch
            {
                // The other instance is still starting; nothing else to do.
            }
            return 0;
        }
        if (quit) return 0; // nothing running to close

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(args);
        });

        GC.KeepAlive(mutex);
        return 0;
    }
}
