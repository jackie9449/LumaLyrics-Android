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
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using ColorStateList = Android.Content.Res.ColorStateList;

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
    public const string PrefetchAlbumAction = Prefix + "PREFETCH_ALBUM";
    public const string PauseBatchAction = Prefix + "PAUSE_BATCH";
    public const string MediaPrevAction = Prefix + "MEDIA_PREV";
    public const string MediaPlayPauseAction = Prefix + "MEDIA_PLAY_PAUSE";
    public const string MediaNextAction = Prefix + "MEDIA_NEXT";
    public const string CenterAction = Prefix + "TOGGLE_CENTER";
    public const string ThemeAction = Prefix + "SET_THEME";
    public const string SizeAction = Prefix + "SET_OVERLAY_SIZE";
    public const string ImportAction = Prefix + "IMPORT_DESKTOP";
    public const string MenuAction = Prefix + "TOGGLE_MENU";
    public const string AppearanceAction = Prefix + "SET_OVERLAY_APPEARANCE";
    public const string OffsetAction = Prefix + "ADJUST_OFFSET";
    private const string ChannelId = "luma_overlay";
    private const int NotificationId = 10;

    private readonly record struct DisplayViewport(int Width, int Height, int SafeLeft, int SafeTop, int SafeRight, int SafeBottom)
    {
        public bool IsLandscape => Width > Height;
        public int SafeWidth => Math.Max(1, SafeRight - SafeLeft);
        public int SafeHeight => Math.Max(1, SafeBottom - SafeTop);
    }

    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly Handler menuHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? menuTimeout, menuPlacement;
    private LinearLayout? menuView;
    private WindowManagerLayoutParams? menuLayout;
    private Button? menuTranslation, menuCenter, menuPlay;
    private Button? menuOffsetReset;
    private Button[]? menuOffsetButtons;
    private OverlayAppearance? menuAppearance;
    private bool moved;
    private int touchSlop;
    private AndroidAppRuntime runtime = null!;
    private IWindowManager window = null!;
    private NotificationManager notifications = null!;
    private Bitmap? notificationLargeIcon;
    private WindowManagerLayoutParams? layout;
    private FrameLayout? card;
    private AndroidOverlayCard content = null!;
    private View handle = null!;
    private readonly CancellationTokenSource lifetime = new();
    private AndroidSettings? resizeDraft;
    private bool resizing;
    private bool attached, foreground, dragging;
    private float startX, startY;
    private float startFontSize;
    private int startWidth;
    private int originX, originY;
    private AndroidSettings? applied;
    private DisplayViewport lastViewport;

    internal static Intent Command(Context context, string action) =>
        new Intent(context, typeof(LyricsOverlayService)).SetAction(action)!;

    public override void OnCreate()
    {
        base.OnCreate();
        runtime = AndroidAppRuntime.Get(this);
        touchSlop = ViewConfiguration.Get(this)!.ScaledTouchSlop;
        menuTimeout = new Java.Lang.Runnable(CloseMenu);
        menuPlacement = new Java.Lang.Runnable(PlaceMenu);
        window = GetSystemService(WindowService)!.JavaCast<IWindowManager>();
        notifications = (NotificationManager)GetSystemService(NotificationService)!;
        notificationLargeIcon = BitmapFactory.DecodeResource(Resources, Resource.Mipmap.ic_launcher);
        if (notificationLargeIcon is null)
        {
            // API 26+ can resolve the launcher icon to an adaptive drawable instead of a bitmap.
            using var icon = GetDrawable(Resource.Mipmap.ic_launcher);
            if (icon is not null)
            {
                int size = Math.Max(1, Math.Max(icon.IntrinsicWidth, icon.IntrinsicHeight));
                notificationLargeIcon = Bitmap.CreateBitmap(size, size, Bitmap.Config.Argb8888!);
                using var canvas = new Canvas(notificationLargeIcon);
                icon.SetBounds(0, 0, size, size);
                icon.Draw(canvas);
            }
        }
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
            runtime.Log.Debug("AndroidOverlay", "Foreground command: stop overlay.");
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        runtime.OverlayRunning = true;
        switch (intent?.Action)
        {
            case StartAction: runtime.Log.Debug("AndroidOverlay", "Foreground command: start overlay."); break;
            case VisibleAction: runtime.UpdateSettings(s => s with { OverlayVisible = !s.OverlayVisible }); break;
            case LockAction: runtime.UpdateSettings(s => s with { OverlayLocked = !s.OverlayLocked }); break;
            case TranslationAction: runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }); break;
            case CenterAction: runtime.UpdateSettings(s => s with { OverlayCenterMode = !s.OverlayCenterMode }); break;
            case ThemeAction:
                var theme = intent.GetStringExtra("theme");
                if (OverlayThemes.All.Any(item => item.Name == theme))
                    runtime.SelectOverlayPreset(theme!);
                else if (AppThemes.All.Any(item => item.Id == theme))
                    runtime.UpdateSettings(s => s with { UiTheme = theme! });
                break;
            case SizeAction:
                bool landscape = intent.GetBooleanExtra("landscape", GetDisplayViewport().IsLandscape);
                runtime.UpdateSettings(s => AndroidAppRuntime.WithOverlayAppearance(landscape
                    ? s with { LandscapeOverlayWidthPercent = Math.Clamp(intent.GetIntExtra("widthPercent", runtime.GetEffectiveOverlayWidthPercent(true)), 30, 100) }
                    : s with { OverlayWidthPercent = Math.Clamp(intent.GetIntExtra("widthPercent", s.OverlayWidthPercent), 45, 100) },
                    runtime.EffectiveOverlayAppearance with
                {
                    FontSize = intent.HasExtra("fontSizeSp") ? intent.GetIntExtra("fontSizeSp", 20) : runtime.EffectiveOverlayAppearance.FontSize,
                    Padding = intent.HasExtra("paddingDp") ? intent.GetIntExtra("paddingDp", 12) : runtime.EffectiveOverlayAppearance.Padding
                }));
                break;
            case AppearanceAction:
                SetOverlayAppearance(intent);
                break;
            case OffsetAction:
                string scope = intent.GetStringExtra("scope") ?? "song";
                bool reset = intent.GetBooleanExtra("reset", false);
                if (scope == "global")
                {
                    if (reset) runtime.SetGlobalOffset(0);
                    else if (intent.HasExtra("setMs")) runtime.SetGlobalOffset(intent.GetIntExtra("setMs", 0));
                    else if (intent.HasExtra("deltaMs")) runtime.AdjustGlobalOffset(intent.GetIntExtra("deltaMs", 0));
                }
                else
                {
                    if (reset) runtime.SetSongOffset(0);
                    else if (intent.HasExtra("setMs")) runtime.SetSongOffset(intent.GetIntExtra("setMs", 0));
                    else if (intent.HasExtra("deltaMs")) runtime.AdjustSongOffset(intent.GetIntExtra("deltaMs", 0));
                }
                break;
            case ImportAction:
                _ = ImportDesktop(intent.GetStringExtra("path"));
                break;
            case BatchAction:
                runtime.Log.Debug("AndroidOverlay", "Foreground command: run batch.");
                if (intent.HasExtra("translations"))
                    runtime.UpdateSettings(s => s with { BatchPrefetchTranslations = intent.GetBooleanExtra("translations", s.BatchPrefetchTranslations) });
                int maximum = intent.GetIntExtra("max", -1);
                runtime.Batch.Start(intent.GetStringExtra("source") ?? "history", intent.GetStringExtra("path"),
                    maximum >= 0 ? maximum : null);
                break;
            case PrefetchAlbumAction:
                runtime.Log.Debug("AndroidOverlay", "Foreground command: prefetch album.");
                int cap = runtime.Settings.BatchMaxPerRun;
                runtime.Batch.Start("album", null, cap > 0 ? cap : null);
                break;
            case PauseBatchAction: runtime.Batch.Pause(); break;
            case MediaPrevAction: Control("previous"); break;
            case MediaPlayPauseAction: Control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"); break;
            case MediaNextAction: Control("next"); break;
        }
        runtime.Notify();
        if (intent?.Action == MenuAction) ToggleMenu();
        return StartCommandResult.NotSticky;
    }

    private void SetOverlayAppearance(Intent intent)
    {
        if (intent.GetStringExtra("preset") is { } preset) runtime.SelectOverlayPreset(preset);
        runtime.UpdateOverlayAppearance(a => a with
        {
            Font = intent.GetStringExtra("font") ?? a.Font,
            Weight = intent.GetStringExtra("weight") ?? a.Weight,
            Alignment = intent.GetStringExtra("alignment") ?? a.Alignment,
            CornerRatio = Percent("cornerPercent", a.CornerRatio ?? 0),
            Color = intent.GetStringExtra("textColor") ?? a.Color,
            Accent = intent.GetStringExtra("accentColor") ?? a.Accent,
            Background = intent.GetStringExtra("bgColor") ?? a.Background,
            Transparent = intent.GetBooleanExtra("transparent", a.Transparent),
            Border = intent.GetBooleanExtra("border", a.Border),
            Shadow = intent.GetBooleanExtra("shadow", a.Shadow),
            ShadowStrength = Percent("shadowPercent", a.ShadowStrength),
            GlassIntensity = Percent("glassPercent", a.GlassIntensity),
            LineGap = Number("lineGapDp", a.LineGap),
            NextScale = Percent("nextScalePercent", a.NextScale),
            NextOpacity = Percent("nextOpacityPercent", a.NextOpacity),
            Animations = intent.GetBooleanExtra("animations", a.Animations),
            TransitionMs = Number("transitionMs", a.TransitionMs)
        });

        double Number(string key, double fallback) => intent.HasExtra(key) ? intent.GetIntExtra(key, (int)fallback) : fallback;
        double Percent(string key, double fallback) => Number(key, fallback * 100) / 100;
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
        CloseMenu();
        dragging = resizing = false;
        resizeDraft = null;
        applied = null;
        lastViewport = default;
        Refresh();
        handler.PostDelayed(Refresh, 80);
    }

    private Notification BuildNotification()
    {
        var settings = runtime.Settings;
        var progress = runtime.Batch.Progress;
        bool batchRunning = runtime.Batch.IsRunning;
        var media = runtime.Media.Latest;
        var track = media?.Track;
        var title = track is null ? "Luma Lyrics"
            : string.IsNullOrEmpty(track.Artist) ? track.Title : $"{track.Title} · {track.Artist}";
        var status = batchRunning ? $"批量获取中 · 动态 {progress.Synced}/{progress.Total} · 待处理 {progress.Pending}"
            : runtime.OverlayIssue ?? (!settings.OverlayVisible ? "悬浮歌词已隐藏"
                : settings.OverlayLocked ? "悬浮歌词已启用 · 锁定穿透" : "悬浮歌词已启用 · 可拖动");
        using var open = new Intent(this, typeof(MainActivity));
        using var content = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var style = new Notification.DecoratedCustomViewStyle();
        using var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_stat_luma)!
            .SetColor(Color.ParseColor("#111622").ToArgb())!
            .SetStyle(style)!
            .SetContentTitle(title)!
            .SetContentText(status)!
            .SetContentIntent(content)!
            .SetOngoing(true)!
            .SetOnlyAlertOnce(true)!;
        if (notificationLargeIcon is not null) builder.SetLargeIcon(notificationLargeIcon);
        if (batchRunning) builder.SetProgress(progress.Total, Math.Max(0, progress.Total - progress.Pending), progress.Total == 0);

        using var expanded = new RemoteViews(PackageName, Resource.Layout.notification_overlay_expanded);
        var line = batchRunning ? "" : runtime.Frame().PrimaryLine;
        var subtitle = batchRunning ? progress.Message : !string.IsNullOrWhiteSpace(line) ? line
            : $"偏移 {AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.SongOffsetMs)} · {(settings.ShowChineseTranslation ? "译文开" : "译文关")}";
        expanded.SetTextViewText(Resource.Id.notif_subtitle, subtitle);
        Bind(Resource.Id.btn_notif_visible, 1, VisibleAction, settings.OverlayVisible ? "隐藏" : "显示");
        Bind(Resource.Id.btn_notif_lock, 2, LockAction, settings.OverlayLocked ? "解锁" : "锁定");
        Bind(Resource.Id.btn_notif_center, 3, CenterAction, settings.OverlayCenterMode ? "取消居中" : "居中");
        Bind(Resource.Id.btn_notif_translation, 4, TranslationAction, settings.ShowChineseTranslation ? "关译文" : "开译文");
        Bind(Resource.Id.btn_notif_prev, 5, MediaPrevAction, "上一曲");
        Bind(Resource.Id.btn_notif_play, 6, MediaPlayPauseAction, media?.Status == PlayState.Playing ? "暂停" : "播放");
        Bind(Resource.Id.btn_notif_next, 7, MediaNextAction, "下一曲");
        Bind(Resource.Id.btn_notif_stop_or_pause_batch, 8, batchRunning ? PauseBatchAction : StopAction, batchRunning ? "暂停批量" : "停止");
        builder.SetCustomBigContentView(expanded);
        return builder.Build();

        void Bind(int id, int requestCode, string command, string label)
        {
            using var intent = Command(this, command);
            using var action = PendingIntent.GetService(this, requestCode, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            expanded.SetTextViewText(id, label);
            expanded.SetOnClickPendingIntent(id, action);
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
        if (menuView is not null) RefreshMenu(runtime.Frame().PlayState);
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
        bool hasText = frame.PrimaryLine.Length + frame.TranslationLine.Length + (settings.OverlayAppearance.TwoLines ? frame.NextLine.Length : 0) > 0;
        if (!settings.OverlayVisible || frame.Instrumental || frame.CurrentTrack is null || (!hasText && !placeholder))
        {
            Detach();
            return;
        }

        try
        {
            if (card is null) CreateCard();
            if (settings.OverlayLocked)
            {
                dragging = resizing = false;
                resizeDraft = null;
                CloseMenu();
            }
            var appearance = resizeDraft is { } draft ? settings with
            {
                OverlayWidthPercent = draft.OverlayWidthPercent,
                LandscapeOverlayWidthPercent = draft.LandscapeOverlayWidthPercent,
                OverlayAppearance = settings.OverlayAppearance with
                {
                    FontSize = draft.OverlayAppearance.FontSize
                }
            } : settings;
            var viewport = GetDisplayViewport();
            bool changed = !SameAppearance(applied, appearance) || viewport != lastViewport;
            if (changed) ApplyAppearance(appearance, viewport);
            content.ShowLines(hasText ? frame.PrimaryLine : frame.StatusText, frame.TranslationLine, frame.NextLine);
            if (!attached)
            {
                window.AddView(card!, layout!);
                attached = true;
                runtime.Log.Debug("AndroidOverlay", "Overlay attached.");
            }
            else if (changed) window.UpdateViewLayout(card!, layout!);
            if (changed) ScheduleMenuPlacement();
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

    private DisplayViewport GetDisplayViewport()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var metrics = window.CurrentWindowMetrics!;
            var bounds = metrics.Bounds!;
            var safe = metrics.WindowInsets!.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            return new DisplayViewport(bounds.Width(), bounds.Height(), safe.Left, safe.Top,
                bounds.Width() - safe.Right, bounds.Height() - safe.Bottom);
        }

        var screen = Resources!.DisplayMetrics!;
        int safeTop = screen.WidthPixels > screen.HeightPixels ? Dp(12) : Dp(32);
        return new DisplayViewport(screen.WidthPixels, screen.HeightPixels, 0, safeTop, screen.WidthPixels, screen.HeightPixels);
    }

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
            WindowManagerFlags.NotFocusable, Format.Translucent)
        {
            LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges
        };
        card.Touch += Drag;
        card.Click += (_, _) => ToggleMenu();
        handle.Touch += Resize;
        card.LayoutChange += (_, args) =>
        {
            if (!attached) return;
            var viewport = GetDisplayViewport();
            int x = layout!.X, y = layout.Y;
            ClampPosition(viewport);
            if (x != layout.X || y != layout.Y) window.UpdateViewLayout(card, layout);
            ScheduleMenuPlacement();
        };
    }

    private static bool SameAppearance(AndroidSettings? old, AndroidSettings current) => old is not null &&
        old.OverlayAppearance == current.OverlayAppearance && old.OverlayWidthPercent == current.OverlayWidthPercent &&
        old.OverlayCenterMode == current.OverlayCenterMode && old.OverlayLocked == current.OverlayLocked &&
        old.OverlayX == current.OverlayX && old.OverlayY == current.OverlayY && old.OverlayYFraction == current.OverlayYFraction &&
        old.LandscapeOverlayWidthPercent == current.LandscapeOverlayWidthPercent &&
        old.LandscapeOverlayX == current.LandscapeOverlayX && old.LandscapeOverlayY == current.LandscapeOverlayY &&
        old.LandscapeOverlayYFraction == current.LandscapeOverlayYFraction;

    private void ApplyAppearance(AndroidSettings settings, DisplayViewport viewport)
    {
        bool viewportChanged = lastViewport.Width != viewport.Width || lastViewport.Height != viewport.Height;
        if (viewportChanged)
            runtime.Log.Debug("AndroidOverlay", $"Viewport: {(viewport.IsLandscape ? "landscape" : "portrait")} {viewport.Width}x{viewport.Height}.");
        bool positionChanged = applied is null || viewportChanged || applied.OverlayCenterMode != settings.OverlayCenterMode ||
            (viewport.IsLandscape
                ? applied.LandscapeOverlayX != settings.LandscapeOverlayX || applied.LandscapeOverlayY != settings.LandscapeOverlayY ||
                    applied.LandscapeOverlayYFraction != settings.LandscapeOverlayYFraction
                : applied.OverlayX != settings.OverlayX || applied.OverlayY != settings.OverlayY ||
                    applied.OverlayYFraction != settings.OverlayYFraction);
        applied = settings;
        lastViewport = viewport;
        int max = Math.Max(1, viewport.SafeWidth - Dp(12));
        int widthPercent = viewport.IsLandscape
            ? (settings.LandscapeOverlayWidthPercent is int lw
                ? Math.Clamp(lw, 30, 100)
                : Math.Clamp((int)Math.Round(settings.OverlayWidthPercent * 0.62), 35, 72))
            : Math.Clamp(settings.OverlayWidthPercent, 45, 100);
        layout!.Width = Math.Clamp((int)(viewport.SafeWidth * widthPercent / 100f), Math.Min(Dp(160), max), max);
        layout.Gravity = GravityFlags.Top | GravityFlags.Left;
        layout.Flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen
            | (settings.OverlayLocked ? WindowManagerFlags.NotTouchable : 0);
        // Android filters touches through untrusted overlays above this opacity.
        layout.Alpha = settings.OverlayLocked && OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (GetSystemService(InputService) as InputManager)?.MaximumObscuringOpacityForTouch ?? .8f : 1f;
        if (positionChanged && !dragging)
        {
            int cardH = Math.Max(Dp(56), card?.Height ?? Dp(72));
            int travelY = Math.Max(0, viewport.SafeHeight - cardH - Dp(8));
            int centeredX = viewport.SafeLeft + (viewport.SafeWidth - layout.Width) / 2;
            int? savedX = viewport.IsLandscape ? settings.LandscapeOverlayX : settings.OverlayX;
            int? savedY = viewport.IsLandscape ? settings.LandscapeOverlayY : settings.OverlayY;
            float fraction = viewport.IsLandscape ? settings.LandscapeOverlayYFraction ?? settings.OverlayYFraction : settings.OverlayYFraction;
            layout.X = settings.OverlayCenterMode ? centeredX : savedX ?? centeredX;
            layout.Y = savedY ?? (viewport.SafeTop + Dp(4) + (int)Math.Round(travelY * Math.Clamp(fraction, 0f, 1f)));
        }
        ClampPosition(viewport);
        var appearance = AndroidAppRuntime.NormalizeOverlayAppearance(settings.OverlayAppearance);
        content.Apply(appearance, runtime.DataRoot, layout.Alpha);
        var accent = Color.ParseColor(appearance.Accent);
        var grip = new GradientDrawable();
        grip.SetCornerRadius(Dp(9));
        grip.SetColor(Color.Argb(180, accent.R, accent.G, accent.B));
        grip.SetStroke(Dp(1), Color.ParseColor(appearance.Color));
        handle.Background = grip;
        handle.Visibility = settings.OverlayLocked ? ViewStates.Gone : ViewStates.Visible;
    }

    private void ClampPosition(DisplayViewport viewport)
    {
        int minX = viewport.SafeLeft + Dp(4);
        int maxX = Math.Max(minX, viewport.SafeRight - Dp(4) - layout!.Width);
        layout.X = runtime.Settings.OverlayCenterMode
            ? Math.Clamp(viewport.SafeLeft + (viewport.SafeWidth - layout.Width) / 2, minX, maxX)
            : Math.Clamp(layout.X, minX, maxX);
        int cardH = Math.Max(Dp(28), card!.Height);
        int minY = viewport.SafeTop + Dp(4);
        int maxY = Math.Max(minY, viewport.SafeBottom - Dp(4) - cardH);
        layout.Y = Math.Clamp(layout.Y, minY, maxY);
    }

    private void ToggleMenu()
    {
        if (menuView is not null) { CloseMenu(); return; }
        if (!attached || runtime.Settings.OverlayLocked || !runtime.Settings.OverlayVisible) return;

        var menu = new LinearLayout(this) { Orientation = Orientation.Vertical };
        menu.SetPadding(Dp(5), Dp(5), Dp(5), Dp(5));
        menu.Touch += (_, args) =>
        {
            if (args.Event is not { ActionMasked: MotionEventActions.Outside } touch || card is null) return;
            // The card receives the same tap and toggles the menu on release.
            int[] location = new int[2];
            card.GetLocationOnScreen(location);
            if (touch.RawX < location[0] || touch.RawX >= location[0] + card.Width ||
                touch.RawY < location[1] || touch.RawY >= location[1] + card.Height)
                CloseMenu();
            args.Handled = true;
        };

        var first = AddRow();
        menuTranslation = Add(first, "译", () => runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }));
        menuCenter = Add(first, "居中", () => runtime.UpdateSettings(s => s with { OverlayCenterMode = !s.OverlayCenterMode }));
        Add(first, "上一曲", () => Control("previous"));
        menuPlay = Add(first, "播放", () => Control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"));
        Add(first, "下一曲", () => Control("next"));
        var second = AddRow();
        Add(second, "外观", () => OpenMain(true));
        Add(second, "锁定", () => runtime.UpdateSettings(s => s with { OverlayLocked = true }));
        Add(second, "主窗", () => OpenMain(false));
        Add(second, "隐藏", () => runtime.UpdateSettings(s => s with { OverlayVisible = false }));
        var third = AddRow();
        menuOffsetButtons = new Button[5];
        menuOffsetButtons[0] = Add(third, "−0.5s", () => runtime.AdjustSongOffset(-500));
        menuOffsetButtons[1] = Add(third, "−0.1s", () => runtime.AdjustSongOffset(-100));
        menuOffsetButtons[2] = menuOffsetReset = Add(third, "+0.0s", () => runtime.SetSongOffset(0));
        menuOffsetButtons[3] = Add(third, "+0.1s", () => runtime.AdjustSongOffset(100));
        menuOffsetButtons[4] = Add(third, "+0.5s", () => runtime.AdjustSongOffset(500));

        menuView = menu;
        menuLayout = new WindowManagerLayoutParams(-2, -2, WindowManagerTypes.ApplicationOverlay,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.WatchOutsideTouch | WindowManagerFlags.LayoutInScreen,
            Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
            LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges
        };
        try
        {
            RefreshMenu(runtime.Frame().PlayState);
            LocateMenu();
            ApplyMenuSurface();
            window.AddView(menu, menuLayout);
            RestartMenuTimeout();
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not display the overlay menu.", e);
            CloseMenu();
        }

        LinearLayout AddRow()
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            menu.AddView(row, -1, -2);
            return row;
        }

        Button Add(LinearLayout row, string text, Action action)
        {
            var button = new Button(this) { Text = text, TextSize = 12 };
            button.SetSingleLine(true);
            button.SetAllCaps(false);
            button.SetMinimumWidth(0);
            button.SetMinWidth(0);
            button.SetMinHeight(GetDisplayViewport().IsLandscape ? Dp(34) : Dp(40));
            button.SetPadding(Dp(2), Dp(3), Dp(2), Dp(3));
            row.AddView(button, new LinearLayout.LayoutParams(0, -2, 1)
            {
                LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(2), BottomMargin = Dp(2)
            });
            button.Click += (_, _) =>
            {
                RestartMenuTimeout();
                action();
            };
            return button;
        }
    }

    private void RefreshMenu(PlayState state)
    {
        var settings = runtime.Settings;
        var appearance = runtime.EffectiveOverlayAppearance;
        if (menuAppearance != appearance)
        {
            menuAppearance = appearance;
            for (int r = 0; r < menuView!.ChildCount; r++)
            {
                var row = (LinearLayout)menuView.GetChildAt(r)!;
                for (int i = 0; i < row.ChildCount; i++)
                {
                    var button = (Button)row.GetChildAt(i)!;
                    StyleMenuButton(button, button == menuPlay);
                }
            }
            ApplyMenuSurface();
        }
        SetSelection(menuTranslation!, settings.ShowChineseTranslation);
        SetSelection(menuCenter!, settings.OverlayCenterMode);
        bool canAdjustSongOffset = runtime.CanAdjustSongOffset;
        string offsetText = AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.SongOffsetMs);
        if (menuOffsetReset!.Text != offsetText) menuOffsetReset.Text = offsetText;
        foreach (var button in menuOffsetButtons!)
        {
            button.Enabled = canAdjustSongOffset;
            button.Alpha = canAdjustSongOffset ? 1f : .45f;
        }
        SetSelection(menuOffsetReset, canAdjustSongOffset && Math.Abs(runtime.SongOffsetMs) >= 1);
        string playText = state == PlayState.Playing ? "暂停" : "播放";
        if (menuPlay!.Text != playText) menuPlay.Text = playText;

        void SetSelection(Button button, bool selected)
        {
            if (button.Selected != selected) StyleMenuButton(button, selected);
        }
    }

    private void StyleMenuButton(Button button, bool selected)
    {
        var appearance = menuAppearance!;
        var accent = Color.ParseColor(appearance.Accent);
        var text = Color.ParseColor(appearance.Color);
        var shape = new GradientDrawable();
        button.Selected = selected;
        shape.SetColor(selected ? accent : AndroidOverlayCard.WithOpacity(text, .08f));
        float luminance = .299f * accent.R + .587f * accent.G + .114f * accent.B;
        button.SetTextColor(selected ? (luminance >= 140 ? Color.Black : Color.White) : text);
        shape.SetCornerRadius(Dp(9));
        button.BackgroundTintList = null;
        button.Background = new RippleDrawable(
            ColorStateList.ValueOf(AndroidOverlayCard.WithOpacity(selected ? Color.Gray : accent, .24f)), shape, null);
    }

    private void ApplyMenuSurface()
    {
        var appearance = menuAppearance! with
        {
            Transparent = false,
            Opacity = Math.Max(.88, .82 + .18 * menuAppearance!.Opacity),
            CornerRatio = Math.Min(menuAppearance.CornerRatio ?? .4, .26)
        };
        menuView!.Background = AndroidOverlayCard.Surface(appearance, menuView.MeasuredWidth, menuView.MeasuredHeight, Dp(1));
    }

    private void LocateMenu()
    {
        var viewport = GetDisplayViewport();
        int margin = Dp(8);
        int minX = viewport.SafeLeft + margin;
        int maxRight = viewport.SafeRight - margin;
        int minY = viewport.SafeTop + margin;
        int maxBottom = viewport.SafeBottom - margin;
        int width = Math.Max(1, Math.Min(Dp(340), maxRight - minX));
        menuView!.Measure(View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        int height = menuView.MeasuredHeight;
        int[] position = new int[2];
        card!.GetLocationOnScreen(position);
        int cardLeft = position[0], cardTop = position[1];
        int cardRight = cardLeft + card.Width, cardBottom = cardTop + card.Height;
        int x = cardLeft + (card.Width - width) / 2;
        int y;
        if (cardTop - margin - height >= minY) y = cardTop - margin - height;
        else if (cardBottom + margin + height <= maxBottom) y = cardBottom + margin;
        else if (viewport.IsLandscape && cardRight + margin + width <= maxRight)
        {
            x = cardRight + margin;
            y = cardTop + (card.Height - height) / 2;
        }
        else if (viewport.IsLandscape && cardLeft - margin - width >= minX)
        {
            x = cardLeft - margin - width;
            y = cardTop + (card.Height - height) / 2;
        }
        else y = cardTop - minY >= maxBottom - cardBottom ? minY : maxBottom - height;
        menuLayout!.Width = width;
        menuLayout.X = Math.Clamp(x, minX, Math.Max(minX, maxRight - width));
        menuLayout.Y = Math.Clamp(y, minY, Math.Max(minY, maxBottom - height));
    }

    private void ScheduleMenuPlacement()
    {
        if (menuView is null) return;
        menuHandler.RemoveCallbacks(menuPlacement!);
        menuHandler.Post(menuPlacement!);
    }

    private void PlaceMenu()
    {
        if (menuView is null || menuLayout is null) return;
        try
        {
            LocateMenu();
            ApplyMenuSurface();
            window.UpdateViewLayout(menuView, menuLayout);
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not reposition the overlay menu.", e);
            CloseMenu();
        }
    }

    private void RestartMenuTimeout()
    {
        menuHandler.RemoveCallbacks(menuTimeout!);
        menuHandler.PostDelayed(menuTimeout!, 6000);
    }

    private void CloseMenu()
    {
        if (menuView is not { } menu) return;
        menuHandler.RemoveCallbacksAndMessages(null);
        menuView = null;
        menuLayout = null;
        menuAppearance = null;
        menuTranslation = menuCenter = menuPlay = null;
        menuOffsetReset = null;
        menuOffsetButtons = null;
        try { window.RemoveViewImmediate(menu); }
        catch (Java.Lang.IllegalArgumentException) { }
    }

    private void OpenMain(bool focusOverlay)
    {
        CloseMenu();
        using var intent = new Intent(this, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        if (focusOverlay) intent.PutExtra("tab", 2).PutExtra("focusOverlay", true);
        StartActivity(intent);
    }

    private async void Control(string command)
    {
        try { await runtime.Media.ControlAsync(command); }
        catch (Java.Lang.RuntimeException e) { runtime.Log.Warn("AndroidMedia", "Transport control unavailable.", e); }
    }

    private void Drag(object? sender, View.TouchEventArgs args)
    {
        if (args.Event is not { } touch || layout is null || card is null || runtime.Settings.OverlayLocked) return;
        switch (touch.ActionMasked)
        {
            case MotionEventActions.Down:
                dragging = true;
                moved = false;
                startX = touch.RawX;
                startY = touch.RawY;
                originX = layout.X;
                originY = layout.Y;
                break;
            case MotionEventActions.Move when dragging && touch.PointerCount == 1:
                float dx = touch.RawX - startX, dy = touch.RawY - startY;
                if (!moved)
                {
                    moved = dx * dx + dy * dy > touchSlop * touchSlop;
                    if (!moved) break;
                    CloseMenu();
                }
                layout.X = originX + (int)dx;
                layout.Y = originY + (int)dy;
                ClampPosition(GetDisplayViewport());
                if (attached) window.UpdateViewLayout(card, layout);
                break;
            case MotionEventActions.Up when dragging:
                dragging = false;
                if (moved)
                {
                    var viewport = GetDisplayViewport();
                    ClampPosition(viewport);
                    int minY = viewport.SafeTop + Dp(4);
                    int maxY = Math.Max(minY, viewport.SafeBottom - Dp(4) - Math.Max(Dp(28), card.Height));
                    float fraction = maxY > minY ? Math.Clamp((layout.Y - minY) / (float)(maxY - minY), 0f, 1f) : 0f;
                    runtime.UpdateSettings(s => viewport.IsLandscape
                        ? s with
                        {
                            LandscapeOverlayX = s.OverlayCenterMode ? s.LandscapeOverlayX : layout.X,
                            LandscapeOverlayY = layout.Y,
                            LandscapeOverlayYFraction = fraction
                        }
                        : s with
                        {
                            OverlayX = s.OverlayCenterMode ? s.OverlayX : layout.X,
                            OverlayY = layout.Y,
                            OverlayYFraction = fraction
                        });
                }
                else card.PerformClick();
                break;
            case MotionEventActions.PointerDown or MotionEventActions.Cancel when dragging:
                dragging = false;
                layout.X = originX;
                layout.Y = originY;
                ClampPosition(GetDisplayViewport());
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
                CloseMenu();
                resizing = true;
                startX = touch.RawX;
                startY = touch.RawY;
                resizeDraft = runtime.Settings;
                startFontSize = (float)runtime.EffectiveOverlayAppearance.FontSize;
                startWidth = runtime.GetEffectiveOverlayWidthPercent(GetDisplayViewport().IsLandscape);
                break;
            case MotionEventActions.Move when resizing && touch.PointerCount == 1 && resizeDraft is { } currentDraft:
                var viewport = GetDisplayViewport();
                float scale = runtime.Settings.OverlayCenterMode ? 2 : 1;
                int delta = (int)Math.Round((touch.RawX - startX) * scale * 100 / viewport.SafeWidth);
                int fontDelta = (int)Math.Round((touch.RawY - startY) / Dp(4));
                var sized = viewport.IsLandscape
                    ? currentDraft with { LandscapeOverlayWidthPercent = Math.Clamp(startWidth + delta, 30, 100) }
                    : currentDraft with { OverlayWidthPercent = Math.Clamp(startWidth + delta, 45, 100) };
                resizeDraft = sized with
                {
                    OverlayAppearance = sized.OverlayAppearance with
                    {
                        FontSize = Math.Clamp(startFontSize + fontDelta, 12, 48)
                    }
                };
                handler.RemoveCallbacks(DrawFrame);
                DrawFrame();
                break;
            case MotionEventActions.Up when resizing && resizeDraft is { } draft:
                resizing = false;
                resizeDraft = null;
                runtime.UpdateSettings(s => AndroidAppRuntime.WithOverlayAppearance(
                    s with
                    {
                        OverlayWidthPercent = draft.OverlayWidthPercent,
                        LandscapeOverlayWidthPercent = draft.LandscapeOverlayWidthPercent
                    },
                    s.OverlayAppearance with { FontSize = draft.OverlayAppearance.FontSize }));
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
        CloseMenu();
        dragging = resizing = false;
        resizeDraft = null;
        applied = null;
        if (!attached) return;
        attached = false;
        try
        {
            window.RemoveViewImmediate(card!);
            runtime.Log.Debug("AndroidOverlay", "Overlay detached.");
        }
        catch (Java.Lang.IllegalArgumentException e)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not remove the overlay window.", e);
        }
    }

    public override void OnDestroy()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        runtime.Changed -= Refresh;
        runtime.Batch.Changed -= UpdateNotification;
        handler.RemoveCallbacksAndMessages(null);
        Detach();
        menuTimeout?.Dispose();
        menuPlacement?.Dispose();
        runtime.Batch.Pause();
        runtime.OverlayRunning = false;
        runtime.OverlayIssue = null;
        runtime.Notify();
        if (foreground) StopForeground(StopForegroundFlags.Remove);
        notificationLargeIcon?.Dispose();
        notificationLargeIcon = null;
        base.OnDestroy();
    }
}
