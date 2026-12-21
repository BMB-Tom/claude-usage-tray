using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeUsageTray;

/// <summary>
/// Custom entry point: enforces a single instance. A second launch just signals the running
/// instance and exits immediately:
///   (no flag)  open the flyout
///   --quit     exit cleanly (the installer uses the same signal, so the tray icon is removed)
///   --update   check GitHub for a newer release and install it
/// --unregister-notifications removes the app's notification registration (run by the uninstaller).
/// </summary>
public static class Program
{
    private const string MutexName = @"Local\ClaudeUsageTray.SingleInstance";
    internal const string ShowEventName = @"Local\ClaudeUsageTray.Show";
    internal const string QuitEventName = @"Local\ClaudeUsageTray.Quit";
    internal const string UpdateEventName = @"Local\ClaudeUsageTray.Update";

    [STAThread]
    private static int Main(string[] args)
    {
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        if (Has("--unregister-notifications"))
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Services.Notifier.UnregisterAll();
            return 0;
        }

        bool quit = Has("--quit");
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(quit ? QuitEventName : Has("--update") ? UpdateEventName : ShowEventName);
                evt.Set();
            }
            catch
            {
                // The other instance is still starting (or predates this signal); nothing else to do.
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
