using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace ClaudeUsageTray.Services;

/// <summary>
/// Windows app notifications ("toasts") under the app's own name and icon, via the Windows App SDK.
/// Clicks come back as <see cref="Invoked"/> with the notification's arguments, also when the click
/// launched the app (see <see cref="TakeLaunchArguments"/>). Callers fall back to tray balloons
/// when registration isn't possible.
/// </summary>
internal sealed class Notifier
{
    public const string ActionKey = "action";
    public const string ActionOpen = "open";
    public const string ActionInstallUpdate = "install-update";

    private const string UpdateTag = "update";
    private const string UpdateGroup = "updates";

    private uint _progressSeq;
    private DateTimeOffset _lastProgress;

    public bool IsRegistered { get; private set; }

    /// <summary>A notification or one of its buttons was clicked (raised on the UI thread).</summary>
    public event Action<IDictionary<string, string>>? Invoked;

    public void Register(DispatcherQueue queue)
    {
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            var mgr = AppNotificationManager.Default;
            // Subscribe before Register, so a click that launched the app is not missed.
            mgr.NotificationInvoked += (_, e) =>
            {
                var args = e.Arguments;
                queue.TryEnqueue(() => Invoked?.Invoke(args));
            };
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
            mgr.Register("Claude Usage Tray", new Uri(icon));
            IsRegistered = true;
        }
        catch (Exception ex)
        {
            Log.Error("Notification registration", ex);
        }
    }

    /// <summary>Arguments of the notification click that started this process, if that's how it started.</summary>
    public static IDictionary<string, string>? TakeLaunchArguments()
    {
        try
        {
            var a = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            return a.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.AppNotification
                   && a.Data is AppNotificationActivatedEventArgs n ? n.Arguments : null;
        }
        catch { return null; }
    }

    /// <summary>Removes the app's notification registration (run by the uninstaller).</summary>
    public static void UnregisterAll()
    {
        try { AppNotificationManager.Default.UnregisterAll(); }
        catch (Exception ex) { Log.Error("Notification unregistration", ex); }
    }

    public bool ShowAlert(string title, string text)
    {
        if (!IsRegistered) return false;
        return Show(new AppNotificationBuilder()
            .AddArgument(ActionKey, ActionOpen)
            .AddText(title)
            .AddText(text)
            .BuildNotification());
    }

    public bool ShowUpdateAvailable(UpdateInfo info)
    {
        if (!IsRegistered) return false;
        return Show(new AppNotificationBuilder()
            .AddArgument(ActionKey, ActionOpen)
            .SetTag(UpdateTag).SetGroup(UpdateGroup)
            .AddText("Update available")
            .AddText($"Claude Usage Tray {info.Display} is ready to install. You have {UpdateService.CurrentDisplay}.")
            .AddButton(new AppNotificationButton("Update now").AddArgument(ActionKey, ActionInstallUpdate))
            .AddButton(new AppNotificationButton("What's new").SetInvokeUri(new Uri(info.PageUrl)))
            .BuildNotification());
    }

    /// <summary>Replaces the "update available" notification with a live progress bar.</summary>
    public void ShowUpdateProgress(UpdateInfo info)
    {
        if (!IsRegistered) return;
        _progressSeq = 1;
        var n = new AppNotificationBuilder()
            .SetTag(UpdateTag).SetGroup(UpdateGroup)
            .AddText($"Updating Claude Usage Tray to {info.Display}")
            .AddProgressBar(new AppNotificationProgressBar().BindStatus().BindValue().BindValueStringOverride())
            .MuteAudio()
            .BuildNotification();
        n.Progress = new AppNotificationProgressData(_progressSeq) { Status = "Downloading…", Value = 0, ValueStringOverride = "0%" };
        Show(n);
    }

    public async void UpdateProgress(double value, string status, bool force = false)
    {
        if (!IsRegistered) return;
        var now = DateTimeOffset.Now;
        if (!force && now - _lastProgress < TimeSpan.FromMilliseconds(250)) return; // the shell needn't see every chunk
        _lastProgress = now;
        try
        {
            var data = new AppNotificationProgressData(++_progressSeq)
            {
                Status = status,
                Value = Math.Clamp(value, 0, 1),
                ValueStringOverride = $"{Math.Clamp(value, 0, 1):P0}",
            };
            await AppNotificationManager.Default.UpdateAsync(data, UpdateTag, UpdateGroup);
        }
        catch { /* the user may have dismissed it */ }
    }

    public async void RemoveUpdateNotifications()
    {
        if (!IsRegistered) return;
        try { await AppNotificationManager.Default.RemoveByGroupAsync(UpdateGroup); }
        catch { }
    }

    private static bool Show(AppNotification n)
    {
        try
        {
            AppNotificationManager.Default.Show(n);
            return n.Id != 0;
        }
        catch (Exception ex)
        {
            Log.Error("Notification", ex);
            return false;
        }
    }
}
