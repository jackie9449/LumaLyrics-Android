using Android.App;
using Android.Content;
using Android.Service.Notification;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

[Service(Name = ClassName, Exported = true, Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE")]
public sealed class LyricsNotificationListenerService : NotificationListenerService
{
    public const string ClassName = "com.lumalyrics.android.LyricsNotificationListenerService";
    public static ComponentName ComponentName { get; } = new("com.lumalyrics.android", ClassName);
    public static bool IsConnected { get; private set; }
    public static event Action? ConnectionChanged;
    private static long lastRebindAttemptAt;

    public static bool TryRequestRebind(AppLog log, bool force = false)
    {
        if (IsConnected) return false;

        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref lastRebindAttemptAt);
        int cooldownMs = force ? 3_000 : 30_000;
        if (previous != 0 && now - previous < cooldownMs) return false;
        if (Interlocked.CompareExchange(ref lastRebindAttemptAt, now, previous) != previous) return false;

        try
        {
            RequestRebind(ComponentName);
            log.Info("AndroidMedia", "Requested notification listener rebind.");
            return true;
        }
        catch (Java.Lang.RuntimeException e)
        {
            log.Warn("AndroidMedia", "Could not request notification listener rebind.", e);
            return false;
        }
    }

    public override void OnListenerConnected() => SetConnected(true);
    public override void OnListenerDisconnected() => SetConnected(false);

    public override void OnDestroy()
    {
        SetConnected(false);
        base.OnDestroy();
    }

    private static void SetConnected(bool connected)
    {
        if (connected) Interlocked.Exchange(ref lastRebindAttemptAt, 0);
        if (IsConnected == connected) return;
        IsConnected = connected;
        ConnectionChanged?.Invoke();
    }
}
