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
using LumaLyrics.Infrastructure;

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
    public const string CenterAction = Prefix + "TOGGLE_CENTER";
    public const string ThemeAction = Prefix + "SET_THEME";
    public const string SizeAction = Prefix + "SET_OVERLAY_SIZE";
    public const string ImportAction = Prefix + "IMPORT_DESKTOP";
    private const string ChannelId = "luma_overlay";
    private const int NotificationId = 10;

    private readonly Handler handler = new(Looper.MainLooper!);
    private AndroidAppRuntime runtime = null!;
    private IWindowManager window = null!;
    private NotificationManager notifications = null!;
    private WindowManagerLayoutParams? layout;
    private FrameLayout? card;
    private AndroidOverlayCard content = null!;
    private View handle = null!;
    private readonly CancellationTokenSource lifetime = new();
    private AndroidSettings? resizeDraft;
    private bool resizing;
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
            case CenterAction: runtime.UpdateSettings(s => s with { OverlayCenterMode = !s.OverlayCenterMode }); break;
            case ThemeAction:
                var theme = intent.GetStringExtra("theme");
                if (OverlayThemes.All.Any(item => item.Name == theme))
                    runtime.UpdateSettings(s => s with { OverlayPreset = theme! });
                else if (AppThemes.All.Any(item => item.Id == theme))
                    runtime.UpdateSettings(s => s with { UiTheme = theme! });
                break;
            case SizeAction:
                runtime.UpdateSettings(s => s with
                {
                    OverlayWidthPercent = Math.Clamp(intent.GetIntExtra("widthPercent", s.OverlayWidthPercent), 45, 100),
                    OverlayFontSizeSp = intent.HasExtra("fontSizeSp") ? Math.Clamp(intent.GetIntExtra("fontSizeSp", 20), 12, 36) : s.OverlayFontSizeSp,
                    OverlayPaddingDp = Math.Clamp(intent.GetIntExtra("paddingDp", s.OverlayPaddingDp), 6, 24)
                });
                break;
            case ImportAction:
                _ = ImportDesktop(intent.GetStringExtra("path"));
                break;
            case BatchAction:
                int maximum = intent.GetIntExtra("max", -1);
                runtime.Batch.Start(intent.GetStringExtra("source") ?? "history", intent.GetStringExtra("path"),
                    maximum >= 0 ? maximum : null);
                break;
        }
        runtime.Notify();
        return StartCommandResult.NotSticky;
    }

    private async Task ImportDesktop(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            global::Android.Util.Log.Warn("LumaLyrics", "Desktop import requires a path.");
            return;
        }
        try
        {
            var result = await runtime.ImportDesktopAsync(path, lifetime.Token);
            global::Android.Util.Log.Info("LumaLyrics", $"Desktop import complete ({result.SourceKind}): lyrics={result.ImportedLyrics}, skippedLyrics={result.SkippedLyrics}, translations={result.ImportedTranslations}, skippedTranslations={result.SkippedTranslations}");
        }
        catch (Exception e)
        {
            global::Android.Util.Log.Warn("LumaLyrics", $"Desktop import ended: {e.GetType().Name}");
        }
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        dragging = resizing = false;
        resizeDraft = null;
        applied = null;
        Refresh();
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
        bool hasText = frame.PrimaryLine.Length + frame.TranslationLine.Length + (settings.OverlayTwoLines ? frame.NextLine.Length : 0) > 0;
        if (!settings.OverlayVisible || frame.Instrumental || frame.CurrentTrack is null || (!hasText && !placeholder))
        {
            Detach();
            return;
        }

        try
        {
            if (card is null) CreateCard();
            if (settings.OverlayLocked) { dragging = resizing = false; resizeDraft = null; }
            var appearance = resizeDraft is { } draft ? settings with
            {
                OverlayWidthPercent = draft.OverlayWidthPercent, OverlayFontSizeSp = draft.OverlayFontSizeSp
            } : settings;
            bool changed = !SameAppearance(applied, appearance);
            if (changed) ApplyAppearance(appearance);
            content.ShowLines(hasText ? frame.PrimaryLine : frame.StatusText, frame.TranslationLine, frame.NextLine);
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
        card = new FrameLayout(this);
        content = new AndroidOverlayCard(this);
        card.AddView(content, -1, -2);
        handle = new View(this) { ContentDescription = "拖动调整悬浮歌词大小" };
        var gripParams = new FrameLayout.LayoutParams(Dp(18), Dp(18), GravityFlags.Bottom | GravityFlags.Right);
        gripParams.SetMargins(0, 0, Dp(6), Dp(6));
        card.AddView(handle, gripParams);
        layout = new WindowManagerLayoutParams(-2, -2, WindowManagerTypes.ApplicationOverlay,
            WindowManagerFlags.NotFocusable, Format.Translucent);
        card.Touch += Drag;
        handle.Touch += Resize;
        card.LayoutChange += (_, args) =>
        {
            if (!attached || args.Bottom - args.Top == args.OldBottom - args.OldTop) return;
            int y = layout.Y;
            ClampPosition();
            if (y != layout.Y) window.UpdateViewLayout(card, layout);
        };
    }

    private static bool SameAppearance(AndroidSettings? old, AndroidSettings current) => old is not null &&
        old.OverlayPreset == current.OverlayPreset && old.OverlayWidthPercent == current.OverlayWidthPercent &&
        old.OverlayFontSizeSp == current.OverlayFontSizeSp && old.OverlayPaddingDp == current.OverlayPaddingDp &&
        old.OverlayOpacity == current.OverlayOpacity && old.OverlayTwoLines == current.OverlayTwoLines &&
        old.OverlayCenterMode == current.OverlayCenterMode && old.OverlayLocked == current.OverlayLocked &&
        old.OverlayX == current.OverlayX && old.OverlayY == current.OverlayY && old.OverlayYFraction == current.OverlayYFraction;

    private void ApplyAppearance(AndroidSettings settings)
    {
        var screen = Resources!.DisplayMetrics!;
        var positionChanged = applied is null || applied.OverlayCenterMode != settings.OverlayCenterMode ||
            applied.OverlayX != settings.OverlayX || applied.OverlayY != settings.OverlayY;
        applied = settings;
        int max = Math.Max(1, screen.WidthPixels - Dp(12));
        layout!.Width = Math.Clamp((int)(screen.WidthPixels * Math.Clamp(settings.OverlayWidthPercent, 45, 100) / 100f),
            Math.Min(Dp(160), max), max);
        layout.Gravity = GravityFlags.Top | (settings.OverlayCenterMode ? GravityFlags.CenterHorizontal : GravityFlags.Left);
        layout.Flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen
            | (settings.OverlayLocked ? WindowManagerFlags.NotTouchable : 0);
        // Android filters touches through untrusted overlays above this opacity.
        layout.Alpha = settings.OverlayLocked && OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (GetSystemService(InputService) as InputManager)?.MaximumObscuringOpacityForTouch ?? .8f : 1f;
        if (positionChanged && !dragging)
        {
            layout.X = settings.OverlayX ?? (screen.WidthPixels - layout.Width) / 2;
            layout.Y = settings.OverlayY ?? (int)(screen.HeightPixels * settings.OverlayYFraction);
        }
        ClampPosition();
        content.Apply(settings, layout.Alpha);
        var appearance = (OverlayThemes.All.FirstOrDefault(theme => theme.Name == settings.OverlayPreset) ?? OverlayThemes.All[0]).Appearance;
        var accent = Color.ParseColor(appearance.Accent);
        var grip = new GradientDrawable();
        grip.SetCornerRadius(Dp(9));
        grip.SetColor(Color.Argb(180, accent.R, accent.G, accent.B));
        grip.SetStroke(Dp(1), Color.ParseColor(appearance.Color));
        handle.Background = grip;
        handle.Visibility = settings.OverlayLocked ? ViewStates.Gone : ViewStates.Visible;
    }

    private void ClampPosition()
    {
        var screen = Resources!.DisplayMetrics!;
        layout!.X = runtime.Settings.OverlayCenterMode ? 0 : Math.Clamp(layout.X, 0, Math.Max(0, screen.WidthPixels - layout.Width));
        layout.Y = Math.Clamp(layout.Y, 0, Math.Max(0, screen.HeightPixels - Math.Max(Dp(28), card!.Height)));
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
                layout.X = originX + (int)(touch.RawX - startX);
                layout.Y = originY + (int)(touch.RawY - startY);
                ClampPosition();
                if (attached) window.UpdateViewLayout(card, layout);
                break;
            case MotionEventActions.Up when dragging:
                dragging = false;
                runtime.UpdateSettings(s => s with { OverlayX = s.OverlayCenterMode ? s.OverlayX : layout.X, OverlayY = layout.Y });
                card.PerformClick();
                break;
            case MotionEventActions.PointerDown or MotionEventActions.Cancel when dragging:
                dragging = false;
                layout.X = originX;
                layout.Y = originY;
                ClampPosition();
                if (attached) window.UpdateViewLayout(card, layout);
                break;
        }
        args.Handled = true;
    }

    private void Resize(object? sender, View.TouchEventArgs args)
    {
        if (args.Event is not { } touch || runtime.Settings.OverlayLocked) return;
        switch (touch.ActionMasked)
        {
            case MotionEventActions.Down:
                resizing = true;
                startX = touch.RawX;
                startY = touch.RawY;
                resizeDraft = runtime.Settings;
                break;
            case MotionEventActions.Move when resizing && touch.PointerCount == 1:
                var settings = runtime.Settings;
                var screen = Resources!.DisplayMetrics!;
                float scale = settings.OverlayCenterMode ? 2 : 1;
                resizeDraft = settings with
                {
                    OverlayWidthPercent = Math.Clamp(settings.OverlayWidthPercent +
                        (int)Math.Round((touch.RawX - startX) * scale * 100 / screen.WidthPixels), 45, 100),
                    OverlayFontSizeSp = Math.Clamp(settings.OverlayFontSizeSp +
                        (int)Math.Round((touch.RawY - startY) / Dp(4)), 12, 36)
                };
                handler.RemoveCallbacks(DrawFrame);
                DrawFrame();
                break;
            case MotionEventActions.Up when resizing && resizeDraft is { } draft:
                resizing = false;
                resizeDraft = null;
                runtime.UpdateSettings(s => s with { OverlayWidthPercent = draft.OverlayWidthPercent, OverlayFontSizeSp = draft.OverlayFontSizeSp });
                handle.PerformClick();
                break;
            case MotionEventActions.PointerDown or MotionEventActions.Cancel when resizing:
                resizing = false;
                resizeDraft = null;
                Refresh();
                break;
        }
        args.Handled = true;
    }

    private void Detach()
    {
        dragging = resizing = false;
        resizeDraft = null;
        applied = null;
        if (!attached) return;
        attached = false;
        try { window.RemoveViewImmediate(card!); }
        catch (Java.Lang.IllegalArgumentException) { }
    }

    public override void OnDestroy()
    {
        lifetime.Cancel();
        lifetime.Dispose();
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
