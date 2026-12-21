using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeUsageTray;

/// <summary>
/// Custom entry point: enforces a single instance. A second launch just asks the
/// running instance to open its flyout and exits immediately.
/// </summary>
public static class Program
{
    private const string MutexName = @"Local\ClaudeUsageTray.SingleInstance";
    internal const string ShowEventName = @"Local\ClaudeUsageTray.Show";

    [STAThread]
    private static int Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowEventName);
                evt.Set();
            }
            catch
            {
                // The other instance is still starting; nothing else to do.
            }
            return 0;
        }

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
