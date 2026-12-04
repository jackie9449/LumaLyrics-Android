using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Input;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;

namespace LumaLyrics.Android;

[Service(Name = ClassName, Exported = true, Permission = "android.permission.DUMP", ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed class LyricsOverlayService : Service
{
    public const string ClassName = "com.lumalyrics.android.LyricsOverlayService";
    private const string Prefix = "com.lumalyrics.android.ACTION_";
    public const string StartAction = Prefix + "START_OVERLAY";
    public const string StopAction = Prefix + "STOP_OVERLAY";
    public const string VisibleAction = Prefix + "TOGGLE_VISIBLE";
    public const string LockAction = Prefix + "TOGGLE_LOCK";
    public const string TranslationAction = Prefix + "TOGGLE_TRANSLATION";
    public const string BatchAction = Prefix + "RUN_BATCH";
    private const string ChannelId = "luma_overlay";
    private const int NotificationId = 10;

    private readonly Handler handler = new(Looper.MainLooper!);
    private AndroidAppRuntime runtime = null!;
    private IWindowManager window = null!;
    private NotificationManager notifications = null!;
    private WindowManagerLayoutParams? layout;
    private LinearLayout? card;
    private TextView primary = null!, translation = null!, next = null!;
    private bool attached, foreground, dragging;
    private float startX, startY;
    private int originX, originY;
    private AndroidSettings? applied;

    internal static Intent Command(Context context, string action) =>
        new Intent(context, typeof(LyricsOverlayService)).SetAction(action)!;

    public override void OnCreate()
    {
        base.OnCreate();
        runtime = AndroidAppRuntime.Get(this);
        window = GetSystemService(WindowService)!.JavaCast<IWindowManager>();
        notifications = (NotificationManager)GetSystemService(NotificationService)!;
        using var channel = new NotificationChannel(ChannelId, "悬浮歌词", NotificationImportance.Low)
        {
            Description = "悬浮歌词与批量获取进度"
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        notifications.CreateNotificationChannel(channel);
        runtime.Changed += Refresh;
        runtime.Batch.Changed += UpdateNotification;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!foreground)
        {
            using var notification = BuildNotification();
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else StartForeground(NotificationId, notification);
            foreground = true;
        }
        if (intent?.Action == StopAction)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        runtime.OverlayRunning = true;
        switch (intent?.Action)
        {
            case VisibleAction: runtime.UpdateSettings(s => s with { OverlayVisible = !s.OverlayVisible }); break;
            case LockAction: runtime.UpdateSettings(s => s with { OverlayLocked = !s.OverlayLocked }); break;
            case TranslationAction: runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }); break;
            case BatchAction:
                int maximum = intent.GetIntExtra("max", -1);
                runtime.Batch.Start(intent.GetStringExtra("source") ?? "history", intent.GetStringExtra("path"),
                    maximum >= 0 ? maximum : null);
                break;
        }
        runtime.Notify();
        return StartCommandResult.NotSticky;
    }

    private Notification BuildNotification()
    {
        var settings = runtime.Settings;
        var progress = runtime.Batch.Progress;
        using var open = new Intent(this, typeof(MainActivity));
        using var content = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(global::Android.Resource.Drawable.IcMediaPlay)!
            .SetContentTitle("Luma Lyrics")!
            .SetContentText(runtime.Batch.IsRunning || progress.Total > 0
                ? $"动态 {progress.Synced}/{progress.Total} · 待处理 {progress.Pending} · 重试 {progress.Errors}"
                : runtime.OverlayIssue ?? (settings.OverlayVisible ? "悬浮歌词已启用" : "悬浮歌词已隐藏"))!
            .SetContentIntent(content)!
            .SetOngoing(true)!
            .SetOnlyAlertOnce(true)!;
        if (runtime.Batch.IsRunning) builder.SetProgress(progress.Total, progress.Total - progress.Pending, progress.Total == 0);
        Add(1, VisibleAction, settings.OverlayVisible ? "隐藏" : "显示");
        Add(2, LockAction, settings.OverlayLocked ? "解锁" : "锁定");
        Add(3, TranslationAction, settings.ShowChineseTranslation ? "关闭译文" : "开启译文");
        Add(4, StopAction, "停止");
        return builder.Build();

        void Add(int id, string command, string title)
        {
            using var intent = Command(this, command);
            using var action = PendingIntent.GetService(this, id, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            using var item = new Notification.Action.Builder(null, title, action).Build();
            builder.AddAction(item);
        }
    }

    private void UpdateNotification()
    {
        if (!foreground) return;
        using var notification = BuildNotification();
        notifications.Notify(NotificationId, notification);
    }

    private void Refresh()
    {
        if (!runtime.OverlayRunning) return;
        handler.RemoveCallbacksAndMessages(null);
        var previousIssue = runtime.OverlayIssue;
        DrawFrame();
        UpdateNotification();
        if (previousIssue != runtime.OverlayIssue) handler.Post(runtime.Notify);
    }

    private void DrawFrame()
    {
        var settings = runtime.Settings;
        bool permitted = global::Android.Provider.Settings.CanDrawOverlays(this);
        if (!permitted)
        {
            if (runtime.OverlayIssue is null) runtime.Log.Warn("AndroidOverlay", "Overlay permission is required.");
            runtime.OverlayIssue = "需要悬浮窗权限";
            Detach();
            return;
        }
        runtime.OverlayIssue = null;

        var frame = runtime.Frame();
        bool placeholder = frame.StatusText is "正在查找歌词…" or "等待播放进度";
        bool hasText = frame.PrimaryLine.Length + frame.TranslationLine.Length + frame.NextLine.Length > 0;
        if (!settings.OverlayVisible || frame.Instrumental || frame.CurrentTrack is null || (!hasText && !placeholder))
        {
            Detach();
            return;
        }

        try
        {
            if (card is null) CreateCard();
            bool changed = applied != settings;
            if (changed) ApplyAppearance(settings);
            SetLine(primary, hasText ? frame.PrimaryLine : frame.StatusText);
            SetLine(translation, frame.TranslationLine);
            SetLine(next, frame.NextLine);
            if (!attached)
            {
                window.AddView(card!, layout!);
                attached = true;
            }
            else if (changed) window.UpdateViewLayout(card!, layout!);
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not display the overlay window.", e);
            runtime.OverlayIssue = "悬浮窗暂不可用";
            Detach();
            return;
        }

        if (frame.PlayState == LumaLyrics.Core.PlayState.Playing)
            handler.PostDelayed(DrawFrame, 33);
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private void CreateCard()
    {
        var screen = Resources!.DisplayMetrics!;
        card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        primary = AddLine(Color.White);
        translation = AddLine(Color.Rgb(226, 216, 255));
        next = AddLine(Color.Rgb(187, 185, 204));
        layout = new WindowManagerLayoutParams(Math.Min(screen.WidthPixels - Dp(24), Dp(480)), -2,
            WindowManagerTypes.ApplicationOverlay, WindowManagerFlags.NotFocusable, Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left
        };
        card.Touch += Drag;

        TextView AddLine(Color color)
        {
            var line = new TextView(this) { Gravity = GravityFlags.Center, ImportantForAccessibility = ImportantForAccessibility.No };
            line.SetTextColor(color);
            line.SetShadowLayer(Dp(2), 0, Dp(1), Color.Black);
            line.SetMaxLines(3);
            card.AddView(line, -1, -2);
            return line;
        }
    }

    private void ApplyAppearance(AndroidSettings settings)
    {
        var screen = Resources!.DisplayMetrics!;
        var positionChanged = applied is null || applied.OverlayX != settings.OverlayX || applied.OverlayY != settings.OverlayY;
        applied = settings;
        layout!.Flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen
            | (settings.OverlayLocked ? WindowManagerFlags.NotTouchable : 0);
        // Android 12 filters touches through untrusted overlays above the obscuring-opacity limit.
        layout.Alpha = settings.OverlayLocked && OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (GetSystemService(InputService) as InputManager)?.MaximumObscuringOpacityForTouch ?? .8f : 1f;
        if (positionChanged && !dragging)
        {
            layout.X = Math.Clamp(settings.OverlayX ?? (screen.WidthPixels - layout.Width) / 2, 0, Math.Max(0, screen.WidthPixels - layout.Width));
            layout.Y = Math.Clamp(settings.OverlayY ?? (int)(screen.HeightPixels * settings.OverlayYFraction), 0, Math.Max(0, screen.HeightPixels - Dp(80)));
        }
        var background = new GradientDrawable();
        background.SetCornerRadius(Dp(20));
        float opacity = Math.Clamp(settings.OverlayOpacity / Math.Max(.01f, layout.Alpha), 0, 1);
        background.SetColor(Color.Argb((int)(255 * opacity), 24, 21, 34));
        background.SetStroke(Dp(1), Color.Argb((int)(58 * opacity), 209, 195, 247));
        card!.Background = background;
        primary.TextSize = settings.OverlayFontSizeSp;
        translation.TextSize = Math.Max(12, settings.OverlayFontSizeSp - 3);
        next.TextSize = Math.Max(11, settings.OverlayFontSizeSp - 5);
    }

    private void Drag(object? sender, View.TouchEventArgs args)
    {
        if (args.Event is not { } touch || layout is null || card is null || runtime.Settings.OverlayLocked) return;
        switch (touch.ActionMasked)
        {
            case MotionEventActions.Down:
                dragging = true;
                startX = touch.RawX;
                startY = touch.RawY;
                originX = layout.X;
                originY = layout.Y;
                break;
            case MotionEventActions.Move when dragging && touch.PointerCount == 1:
                var screen = Resources!.DisplayMetrics!;
                layout.X = Math.Clamp(originX + (int)(touch.RawX - startX), 0, Math.Max(0, screen.WidthPixels - card.Width));
                layout.Y = Math.Clamp(originY + (int)(touch.RawY - startY), 0, Math.Max(0, screen.HeightPixels - card.Height));
                if (attached) window.UpdateViewLayout(card, layout);
                break;
            case MotionEventActions.Up when dragging:
                dragging = false;
                runtime.UpdateSettings(s => s with { OverlayX = layout.X, OverlayY = layout.Y });
                card.PerformClick();
                break;
            case MotionEventActions.PointerDown or MotionEventActions.Cancel:
                dragging = false;
                layout.X = originX;
                layout.Y = originY;
                if (attached) window.UpdateViewLayout(card, layout);
                break;
        }
        args.Handled = true;
    }

    private static void SetLine(TextView view, string text)
    {
        if (view.Text != text) view.Text = text;
        var visibility = text.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        if (view.Visibility != visibility) view.Visibility = visibility;
    }

    private void Detach()
    {
        dragging = false;
        if (!attached) return;
        attached = false;
        try { window.RemoveViewImmediate(card!); }
        catch (Java.Lang.IllegalArgumentException) { }
    }

    public override void OnDestroy()
    {
        runtime.Changed -= Refresh;
        runtime.Batch.Changed -= UpdateNotification;
        handler.RemoveCallbacksAndMessages(null);
        Detach();
        runtime.Batch.Pause();
        runtime.OverlayRunning = false;
        runtime.OverlayIssue = null;
        runtime.Notify();
        if (foreground) StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}
