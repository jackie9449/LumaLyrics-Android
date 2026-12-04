using Android.App;
using Android.Content;
using Android.Service.Notification;

namespace LumaLyrics.Android;

[Service(Name = ClassName, Exported = true, Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE")]
public sealed class LyricsNotificationListenerService : NotificationListenerService
{
    public const string ClassName = "com.lumalyrics.android.LyricsNotificationListenerService";
    public static ComponentName ComponentName { get; } = new("com.lumalyrics.android", ClassName);
    public static bool IsConnected { get; private set; }
    public static event Action? ConnectionChanged;

    public override void OnListenerConnected() => SetConnected(true);
    public override void OnListenerDisconnected() => SetConnected(false);

    public override void OnDestroy()
    {
        SetConnected(false);
        base.OnDestroy();
    }

    private static void SetConnected(bool connected)
    {
        if (IsConnected == connected) return;
        IsConnected = connected;
        ConnectionChanged?.Invoke();
    }
}
