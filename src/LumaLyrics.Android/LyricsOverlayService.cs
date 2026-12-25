using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Android.Animation;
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
    public const string AlbumApplyAction = Prefix + "ALBUM_APPLY";
    public const string StopOverlayAction = Prefix + "STOP_OVERLAY_ONLY";
    public const string StopAction = Prefix + "STOP_OVERLAY";
    public const string VisibleAction = Prefix + "TOGGLE_VISIBLE";
    public const string LockAction = Prefix + "TOGGLE_LOCK";
    public const string TranslationAction = Prefix + "TOGGLE_TRANSLATION";
    public const string BatchAction = Prefix + "RUN_BATCH";
    public const string PrefetchAlbumAction = Prefix + "PREFETCH_ALBUM";
    public const string CancelAlbumApplyAction = Prefix + "CANCEL_ALBUM_APPLY";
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
    private ScrollView? menuScroll;
    private ScrollView? closingMenu;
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
    private WindowManagerLayoutParams? layout;
    private FrameLayout? card;
    private AndroidOverlayCard content = null!;
    private Dialog? overlayDialog;
    private CrossWindowBlurListener? blurListener;
    private bool crossBlurEnabled, blurAppearanceDirty, drawRoundedLiquidOnCard;
    private GradientDrawable? roundedBlurBackground;
    private bool roundedBlurBackgroundInstalled;
    private double liquidCornerRatio;
    private int backgroundBlurPx, appliedRoundedBlurPx = -1;
    private readonly CancellationTokenSource lifetime = new();
    private bool attached, foreground, dragging, destroying;
    private bool screenInteractive = true, mediaConsumerHeld;
    private PowerManager? power;
    private ScreenStateReceiver? screenReceiver;
    private bool screenReceiverRegistered;
    private Track? sleepingNotificationTrack;
    private PlayState sleepingNotificationState;
    private ValueAnimator? positionAnimator;
    private bool? nightModeOverride;
    private float startX, startY;
    private long? blankSinceTick;
    private Track? lastTrack;
    private string lastPrimary = "", lastTranslation = "", lastNext = "";
    private string lastNotifiedLine = "";
    private Track? lastNotifiedTrack;
    private bool lastNotifiedBatch, lastNotifiedAlbum, lastNotifiedImmersive;
    private long? lastNotifiedGeneration, lastNotifiedRevision;
    private AndroidNotificationPresentation? lastNotificationState;
    private long lastNotificationAt;
    private LyricRenderFrame? lastRenderedIdentity;
    private long lastNotifiedLineAt;
    private int originX, originY;
    private AndroidSettings? applied;
    private DisplayViewport lastViewport;
    private float lastDensity;
    private bool pendingFractionAlign;
    private DisplayViewport pendingViewport;
    private float pendingFraction;
    private DisplayViewport cachedViewport;
    private bool viewportDirty = true;
    private long lastViewportCheckedAt;
    private bool cachedOverlayPermitted;
    private bool permissionDirty = true;
    private long lastPermissionCheckedAt;
    private bool explicitStop;
    private int activeImports;
    private Java.Lang.Runnable autoStopCheck = null!;

    internal static Intent Command(Context context, string action) =>
        new Intent(context, typeof(LyricsOverlayService)).SetAction(action)!;

    public override void OnCreate()
    {
        base.OnCreate();
        viewportDirty = permissionDirty = true;
        autoStopCheck = new Java.Lang.Runnable(CheckAutoStop);
        runtime = AndroidAppRuntime.Get(this);
        power = GetSystemService(PowerService) as PowerManager;
        screenInteractive = power?.IsInteractive ?? true;
        runtime.RecordOverlayScreenState(screenInteractive);
        screenReceiver = new ScreenStateReceiver(this);
        using (var filter = new IntentFilter())
        {
            filter.AddAction(Intent.ActionScreenOn);
            filter.AddAction(Intent.ActionScreenOff);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(screenReceiver, filter, ReceiverFlags.NotExported);
            else RegisterReceiver(screenReceiver, filter);
            screenReceiverRegistered = true;
        }
        touchSlop = ViewConfiguration.Get(this)!.ScaledTouchSlop;
        menuTimeout = new Java.Lang.Runnable(CloseMenu);
        menuPlacement = new Java.Lang.Runnable(PlaceMenu);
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
        runtime.TimelineChanged += OnTimelineChanged;
        runtime.Batch.Changed += OnBackgroundTaskChanged;
        runtime.AlbumApply.Changed += OnBackgroundTaskChanged;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        permissionDirty = true;
        if (!foreground)
        {
            var state = CaptureNotification(runtime.Frame(), out _);
            using var notification = BuildNotification(state);
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else StartForeground(NotificationId, notification);
            foreground = true;
            lastNotificationState = state;
            lastNotificationAt = System.Environment.TickCount64;
        }
        if (intent?.Action == StopAction)
        {
            runtime.Log.Debug("AndroidOverlay", "Foreground command: stop overlay.");
            explicitStop = true;
            runtime.Batch.Pause();
            runtime.AlbumApply.Cancel(clearPersistedJob: true);
            runtime.OverlayRunning = false;
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        if (intent?.Action == StopOverlayAction)
        {
            runtime.OverlayRunning = false;
            StopDrawing();
            runtime.OverlayIssue = null;
            runtime.Notify();
            OnBackgroundTaskChanged();
            return StartCommandResult.NotSticky;
        }

        if (intent?.Action is StartAction or VisibleAction or LockAction or TranslationAction or CenterAction
            or ThemeAction or SizeAction or AppearanceAction or OffsetAction or MenuAction)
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
            case AlbumApplyAction: break;
            case ImportAction:
                activeImports++;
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
                var expectedTitle = intent.GetStringExtra("expectedTitle");
                var expectedArtist = intent.GetStringExtra("expectedArtist");
                var expectedAlbum = intent.GetStringExtra("expectedAlbum");
                var startResult = BatchStartResult.MissingAlbum;
                if (!string.IsNullOrWhiteSpace(expectedTitle) && !string.IsNullOrWhiteSpace(expectedAlbum))
                {
                    var expectedTrack = new Track(expectedTitle, expectedArtist ?? "", expectedAlbum, null);
                    startResult = runtime.Batch.Start("album", null, cap > 0 ? cap : null, expectedTrack);
                }
                Toast.MakeText(this, AndroidBatchPrefetchController.AlbumStartMessage(startResult), ToastLength.Short)?.Show();
                break;
            case CancelAlbumApplyAction: runtime.AlbumApply.Cancel(); break;
            case PauseBatchAction: runtime.Batch.Pause(); break;
            case MediaPrevAction: Control("previous"); break;
            case MediaPlayPauseAction: Control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"); break;
            case MediaNextAction: Control("next"); break;
        }
        runtime.Notify();
        if (intent?.Action == MenuAction) ToggleMenu();
        OnBackgroundTaskChanged();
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
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                global::Android.Util.Log.Warn("LumaLyrics", "Desktop import requires a path.");
                return;
            }
            var result = await runtime.ImportDesktopAsync(path, lifetime.Token);
            global::Android.Util.Log.Info("LumaLyrics", $"Desktop import complete ({result.SourceKind}): lyrics={result.ImportedLyrics}, skippedLyrics={result.SkippedLyrics}, translations={result.ImportedTranslations}, skippedTranslations={result.SkippedTranslations}");
        }
        catch (Exception e)
        {
            global::Android.Util.Log.Warn("LumaLyrics", $"Desktop import ended: {e.GetType().Name}");
        }
        finally
        {
            activeImports--;
            ScheduleAutoStopCheck();
        }
    }

    private bool Idle => !runtime.OverlayRunning && !runtime.Batch.IsRunning &&
        !runtime.AlbumApply.IsRunning && activeImports == 0;

    private void OnBackgroundTaskChanged()
    {
        if (destroying) return;
        UpdateNotification();
        ScheduleAutoStopCheck();
    }

    private void ScheduleAutoStopCheck()
    {
        if (destroying) return;
        handler.RemoveCallbacks(autoStopCheck);
        if (Idle) handler.Post(autoStopCheck);
    }

    private void CheckAutoStop()
    {
        if (!destroying && Idle) StopSelf();
    }

    // The service owns a media polling consumer only while a lit surface or
    // its live notification is relevant. Session callbacks remain registered
    // during screen-off/idle so history and controls are never lost.
    private void SyncMediaConsumer()
    {
        bool wanted = !destroying && screenInteractive && runtime.OverlayRunning;
        if (wanted == mediaConsumerHeld) return;
        mediaConsumerHeld = wanted;
        if (wanted) runtime.AcquireMediaConsumer();
        else runtime.ReleaseMediaConsumer();
    }

    private void ScreenStateChanged()
    {
        if (destroying) return;
        bool interactive = power?.IsInteractive ?? true;
        if (interactive == screenInteractive) return;
        screenInteractive = interactive;
        runtime.RecordOverlayScreenState(interactive);
        SyncMediaConsumer();
        if (!interactive)
        {
            sleepingNotificationTrack = runtime.CurrentTrack;
            sleepingNotificationState = runtime.Media.Latest?.Status ?? PlayState.Closed;
            StopDrawing();
            return;
        }
        // This includes lighting the lock screen. Resample and repaint now,
        // not at the next watchdog tick. Existing notification actions survive.
        permissionDirty = viewportDirty = true;
        if (runtime.OverlayRunning) runtime.RefreshMediaAfterScreenWake();
        else if (foreground) UpdateNotification();
    }

    private sealed class ScreenStateReceiver(LyricsOverlayService owner) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => owner.ScreenStateChanged();
    }

    private void StopDrawing()
    {
        runtime.Presentation.Cancel(AndroidPresentationSlot.Overlay, this);
        runtime.Presentation.Cancel(AndroidPresentationSlot.NotificationLyrics, this);
        runtime.Presentation.Cancel(AndroidPresentationSlot.WindowMaintenance, this);
        lastRenderedIdentity = null;
        if (attached || menuView is not null || closingMenu is not null) Detach();
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (newConfig is not null)
            nightModeOverride = (newConfig.UiMode & global::Android.Content.Res.UiMode.NightMask) ==
                global::Android.Content.Res.UiMode.NightYes;
        CloseMenu(immediate: true);
        AndroidMotion.Cancel(ref positionAnimator);
        dragging = false;
        pendingFractionAlign = false;
        applied = null;
        lastViewport = default;
        viewportDirty = true;
        Refresh();
        if (foreground && !runtime.OverlayRunning) UpdateNotification();
        handler.PostDelayed(() =>
        {
            viewportDirty = true;
            Refresh();
        }, 80);
    }

    private bool IsSystemNightMode() =>
        nightModeOverride ?? (((Resources?.Configuration?.UiMode ?? global::Android.Content.Res.UiMode.NightNo) &
            global::Android.Content.Res.UiMode.NightMask) == global::Android.Content.Res.UiMode.NightYes);

    private AndroidNotificationPresentation CaptureNotification(LyricRenderFrame frame, out long? lineDelay)
    {
        bool isNight = IsSystemNightMode();
        var settings = runtime.Settings;
        var progress = runtime.Batch.Progress;
        bool batchRunning = runtime.Batch.IsRunning;
        var albumProgress = runtime.AlbumApply.IsRunning ? runtime.AlbumApply.Progress : null;
        bool albumRunning = albumProgress != null;
        bool bothRunning = batchRunning && albumRunning;
        string bothSummary = bothRunning
            ? $"批量 {Math.Max(0, progress.Total - progress.Pending)}/{progress.Total} · 专辑 {albumProgress!.Processed}/{albumProgress.Total}"
            : "";
        bool immersiveHidden = !batchRunning && !albumRunning && runtime.OverlayIssue is null
            && settings.OverlayVisible && runtime.ImmersiveActive;
        var media = runtime.Media.Latest;
        var track = media?.Track;
        var title = track is null ? "Luma Lyrics"
            : string.IsNullOrEmpty(track.Artist) ? track.Title : $"{track.Title} · {track.Artist}";
        var status = bothRunning ? bothSummary
            : batchRunning ? $"批量获取中 · 动态 {progress.Synced}/{progress.Total} · 待处理 {progress.Pending}"
            : albumProgress != null ? $"整专辑应用中 · {albumProgress.Processed}/{albumProgress.Total}"
            : immersiveHidden ? "沉浸歌词中 · 悬浮已暂隐"
            : runtime.OverlayIssue ?? (!settings.OverlayVisible ? "悬浮歌词已隐藏"
                : settings.OverlayLocked ? "悬浮歌词已启用 · 锁定穿透" : "悬浮歌词已启用 · 可拖动");
        bool playing = media?.Status == PlayState.Playing;
        string primary = batchRunning || albumRunning || immersiveHidden ? "" : frame.PrimaryLine;
        long now = System.Environment.TickCount64;
        bool reset = lastNotifiedTrack != track || lastNotifiedBatch != batchRunning || lastNotifiedAlbum != albumRunning ||
            lastNotifiedImmersive != immersiveHidden || lastNotifiedGeneration != media?.Generation || lastNotifiedRevision != media?.Revision;
        lineDelay = AndroidNotificationTiming.LineDelay(lastNotifiedLine, primary,
            reset || !playing || frame.Instrumental, now - lastNotifiedLineAt);
        if (reset || lineDelay == 0)
        {
            lastNotifiedTrack = track;
            lastNotifiedBatch = batchRunning;
            lastNotifiedAlbum = albumRunning;
            lastNotifiedImmersive = immersiveHidden;
            lastNotifiedGeneration = media?.Generation;
            lastNotifiedRevision = media?.Revision;
            lastNotifiedLine = primary;
            lastNotifiedLineAt = now;
            lineDelay = null;
        }
        string line = lastNotifiedLine;
        string offsetStatus = $"偏移 {AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.SongOffsetMs)} · {(settings.ShowChineseTranslation ? "译文开" : "译文关")}";
        int maximum = bothRunning ? progress.Total + albumProgress!.Total : batchRunning ? progress.Total : albumProgress?.Total ?? 0;
        int processed = (batchRunning ? Math.Max(0, progress.Total - progress.Pending) : 0) + (albumProgress?.Processed ?? 0);
        bool indeterminate = bothRunning ? progress.Total == 0 || albumProgress!.Total == 0
            : batchRunning ? progress.Total == 0 : albumProgress?.Total == 0;
        return new(isNight, title, status,
            !immersiveHidden && line.Length > 0 ? line : status,
            bothRunning ? bothSummary : batchRunning ? progress.Message : albumProgress != null ? albumProgress.Message :
            immersiveHidden ? status : line.Length > 0 ? line : runtime.OverlayIssue ?? offsetStatus,
            settings.OverlayVisible, settings.OverlayLocked, settings.OverlayCenterMode, settings.ShowChineseTranslation,
            playing, batchRunning, albumRunning, maximum, processed, indeterminate);
    }

    private Notification BuildNotification(AndroidNotificationPresentation state)
    {
        runtime.RecordNotificationBuild();
        bool isNight = state.Night;
        using var config = new global::Android.Content.Res.Configuration(Resources!.Configuration!);
        config.UiMode = (config.UiMode & ~global::Android.Content.Res.UiMode.NightMask) |
            (isNight ? global::Android.Content.Res.UiMode.NightYes : global::Android.Content.Res.UiMode.NightNo);
        using var colorContext = CreateConfigurationContext(config)!;
        Color ReadColor(int id) => new(colorContext.GetColor(id));
        Color primaryTextColor = ReadColor(Resource.Color.notif_text_primary);
        Color secondaryTextColor = ReadColor(Resource.Color.notif_text_secondary);
        Color iconTintColor = ReadColor(Resource.Color.notif_icon_tint);
        Color activeTextColor = ReadColor(Resource.Color.notif_btn_active_text);
        Color accentColor = ReadColor(Resource.Color.notif_accent);
        int buttonBackground = isNight ? Resource.Drawable.bg_notif_btn_dark : Resource.Drawable.bg_notif_btn_light;
        int activeButtonBackground = isNight ? Resource.Drawable.bg_notif_btn_active_dark : Resource.Drawable.bg_notif_btn_active_light;
        bool batchRunning = state.BatchRunning, albumRunning = state.AlbumRunning, bothRunning = batchRunning && albumRunning;
        using var open = new Intent(this, typeof(MainActivity));
        const PendingIntentFlags intentFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using var content = PendingIntent.GetActivity(this, 0, open, intentFlags);
        using var style = new Notification.DecoratedCustomViewStyle();
        using var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_stat_luma)!
            .SetColor(accentColor.ToArgb())!
            .SetStyle(style)!
            .SetContentTitle(state.Title)!
            .SetContentText(state.Status)!
            .SetContentIntent(content)!
            .SetVisibility(NotificationVisibility.Public)!
            .SetOngoing(true)!
            .SetOnlyAlertOnce(true)!;
        if (state.TaskRunning) builder.SetProgress(state.ProgressMax, state.ProgressValue, state.Indeterminate);

        using var compact = new RemoteViews(PackageName, Resource.Layout.notification_overlay_compact);
        using var expanded = new RemoteViews(PackageName, Resource.Layout.notification_overlay_expanded);
        string visibility = state.Visible ? "隐藏" : "显示";
        string locking = state.Locked ? "解锁" : "锁定";
        string translation = state.Translation ? "关译文" : "开译文";
        string playback = state.Playing ? "暂停" : "播放";
        compact.SetTextViewText(Resource.Id.notif_compact_title, state.Title);
        compact.SetTextColor(Resource.Id.notif_compact_title, primaryTextColor);
        compact.SetTextViewText(Resource.Id.notif_compact_subtitle, state.CompactLine);
        compact.SetTextColor(Resource.Id.notif_compact_subtitle, secondaryTextColor);
        compact.SetOnClickPendingIntent(Resource.Id.notif_compact_title, content);
        compact.SetOnClickPendingIntent(Resource.Id.notif_compact_subtitle, content);
        expanded.SetTextViewText(Resource.Id.notif_expanded_title, state.Title);
        expanded.SetTextColor(Resource.Id.notif_expanded_title, primaryTextColor);
        expanded.SetOnClickPendingIntent(Resource.Id.notif_expanded_title, content);
        expanded.SetTextViewText(Resource.Id.notif_subtitle, state.ExpandedLine);
        expanded.SetTextColor(Resource.Id.notif_subtitle, secondaryTextColor);

        BindExpanded(Resource.Id.btn_notif_visible, 1, VisibleAction, visibility, state.Visible);
        BindExpanded(Resource.Id.btn_notif_lock, 2, LockAction, locking, state.Locked);
        BindExpanded(Resource.Id.btn_notif_center, 3, CenterAction, state.Center ? "取消居中" : "居中", state.Center);
        BindExpanded(Resource.Id.btn_notif_translation, 4, TranslationAction, translation, state.Translation);
        BindExpanded(Resource.Id.btn_notif_prev, 5, MediaPrevAction, "上一曲");
        BindExpanded(Resource.Id.btn_notif_play, 6, MediaPlayPauseAction, playback);
        BindExpanded(Resource.Id.btn_notif_next, 7, MediaNextAction, "下一曲");
        BindActivity(Resource.Id.btn_notif_immersive, 8, intent => intent.PutExtra("immersive", true));
        BindExpanded(Resource.Id.btn_notif_offset_minus, 9, OffsetAction, "-0.5s", deltaMs: -500);
        BindExpanded(Resource.Id.btn_notif_offset_plus, 10, OffsetAction, "+0.5s", deltaMs: 500);
        BindActivity(Resource.Id.btn_notif_appearance, 11, intent => intent.PutExtra("tab", 2).PutExtra("focusOverlay", true));
        expanded.SetViewVisibility(Resource.Id.notif_parallel_task_row, bothRunning ? ViewStates.Visible : ViewStates.Gone);
        if (bothRunning)
        {
            BindExpanded(Resource.Id.btn_notif_parallel_pause_batch, 17, PauseBatchAction, "暂停批量");
            BindExpanded(Resource.Id.btn_notif_parallel_stop_album, 18, CancelAlbumApplyAction, "停止专辑");
            BindExpanded(Resource.Id.btn_notif_stop_or_pause_batch, 12, StopAction, "停止");
        }
        else
            BindExpanded(Resource.Id.btn_notif_stop_or_pause_batch, 12, batchRunning ? PauseBatchAction : albumRunning ? CancelAlbumApplyAction : StopAction,
                batchRunning ? "暂停批量" : albumRunning ? "停止专辑" : "停止");

        BindCompact(Resource.Id.btn_compact_visible, 13, VisibleAction, $"{visibility}悬浮歌词",
            state.Visible ? Resource.Drawable.ic_notif_eye : Resource.Drawable.ic_notif_eye_off, state.Visible);
        BindCompact(Resource.Id.btn_compact_lock, 14, LockAction, $"{locking}悬浮歌词",
            state.Locked ? Resource.Drawable.ic_notif_lock : Resource.Drawable.ic_notif_unlock, state.Locked);
        BindCompact(Resource.Id.btn_compact_translation, 15, TranslationAction,
            state.Translation ? "关闭中文译文" : "开启中文译文", Resource.Drawable.ic_notif_translate, state.Translation);
        BindCompact(Resource.Id.btn_compact_play, 16, MediaPlayPauseAction, playback,
            state.Playing ? Resource.Drawable.ic_notif_pause : Resource.Drawable.ic_notif_play);
        builder.SetCustomContentView(compact);
        builder.SetCustomBigContentView(expanded);
        return builder.Build();


        void BindExpanded(int id, int requestCode, string command, string label, bool active = false, int? deltaMs = null)
        {
            expanded.SetTextViewText(id, label);
            expanded.SetTextColor(id, active ? activeTextColor : primaryTextColor);
            BindService(expanded, id, requestCode, command, active, deltaMs);
        }

        void BindCompact(int id, int requestCode, string command, string label, int icon, bool active = false)
        {
            compact.SetContentDescription(id, label);
            compact.SetImageViewResource(id, icon);
            compact.SetInt(id, "setColorFilter", (active ? activeTextColor : iconTintColor).ToArgb());
            BindService(compact, id, requestCode, command, active);
        }

        void BindService(RemoteViews views, int id, int requestCode, string command, bool active, int? deltaMs = null)
        {
            using var intent = Command(this, command);
            if (deltaMs is int delta) intent.PutExtra("scope", "song").PutExtra("deltaMs", delta);
            using var action = PendingIntent.GetService(this, requestCode, intent, intentFlags);
            views.SetOnClickPendingIntent(id, action);
            views.SetInt(id, "setBackgroundResource", active ? activeButtonBackground : buttonBackground);
        }

        void BindActivity(int id, int requestCode, Action<Intent> configure)
        {
            using var intent = new Intent(this, typeof(MainActivity));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            configure(intent);
            using var action = PendingIntent.GetActivity(this, requestCode, intent, intentFlags);
            expanded.SetOnClickPendingIntent(id, action);
            expanded.SetTextColor(id, primaryTextColor);
            expanded.SetInt(id, "setBackgroundResource", buttonBackground);
        }
    }

    private void UpdateNotification() => UpdateNotification(runtime.Frame());

    private void UpdateNotification(LyricRenderFrame frame)
    {
        if (!foreground || destroying) return;
        var state = CaptureNotification(frame, out long? lineDelay);
        bool live = !state.TaskRunning && !(runtime.ImmersiveActive && runtime.Settings.OverlayVisible && runtime.OverlayIssue is null)
            && AndroidMediaPowerPolicy.NeedsNotificationLyrics(screenInteractive, runtime.OverlayRunning,
                frame.PlayState == PlayState.Playing, frame.Instrumental, frame.CurrentTrack is not null);
        runtime.Presentation.Set(AndroidPresentationSlot.NotificationLyrics,
            live ? AndroidPresentationTiming.Earlier(runtime.NextLyricDelayMs(frame.ActiveIndex, presentedPositionAvailable: frame.PositionMs.HasValue), lineDelay) : null, NotificationDeadline);

        long now = System.Environment.TickCount64;
        long? delay = AndroidNotificationTiming.PublishDelay(lastNotificationState, state, now - lastNotificationAt);
        if (delay is null)
        {
            runtime.RecordNotificationSkipped();
            runtime.Presentation.Cancel(AndroidPresentationSlot.NotificationProgress, this);
            return;
        }
        if (delay > 0)
        {
            runtime.RecordNotificationDeferred();
            runtime.Presentation.Set(AndroidPresentationSlot.NotificationProgress, delay, UpdateNotification);
            return;
        }
        runtime.Presentation.Cancel(AndroidPresentationSlot.NotificationProgress, this);
        using var notification = BuildNotification(state);
        notifications.Notify(NotificationId, notification);
        lastNotificationState = state;
        lastNotificationAt = now;
    }

    private void NotificationDeadline()
    {
        if (destroying || !screenInteractive || !runtime.OverlayRunning) return;
        runtime.RecordNotificationPollAttempt();
        UpdateNotification();
    }

    private void Refresh()
    {
        if (destroying) return;
        SyncMediaConsumer();
        if (!runtime.OverlayRunning)
        {
            StopDrawing();
            UpdateNotification();
            return;
        }
        if (!screenInteractive)
        {
            var track = runtime.CurrentTrack;
            var state = runtime.Media.Latest?.Status ?? PlayState.Closed;
            if (track != sleepingNotificationTrack || state != sleepingNotificationState)
            {
                sleepingNotificationTrack = track;
                sleepingNotificationState = state;
                UpdateNotification();
            }
            return;
        }
        var previousIssue = runtime.OverlayIssue;
        var frame = runtime.Frame();
        RenderFrame(frame);
        if (menuView is not null) RefreshMenu(frame.PlayState);
        UpdateNotification(frame);
        if (previousIssue != runtime.OverlayIssue) handler.Post(runtime.Notify);
    }

    private void OnTimelineChanged()
    {
        if (destroying || !runtime.OverlayRunning || !screenInteractive) return;
        var frame = runtime.Frame();
        if (lastRenderedIdentity != (frame with { PositionMs = null }))
            RenderFrame(frame);
        else if (runtime.OverlayIssue is null && AndroidMediaPowerPolicy.NeedsOverlayWindow(screenInteractive,
            runtime.OverlayRunning, runtime.Settings.OverlayVisible, runtime.ImmersiveActive, frame.Instrumental,
            frame.CurrentTrack is not null))
            ScheduleOverlay(frame);
        // A corrected position may move backward or cross several lines. The
        // notification's own deadline is recalculated and its state gate skips IPC
        // if its visible content did not change.
        UpdateNotification(frame);
    }

    private void DrawFrame()
    {
        if (destroying || !runtime.OverlayRunning || !screenInteractive) return;
        var frame = runtime.Frame();
        RenderFrame(frame);
        UpdateNotification(frame);
    }

    private void ScheduleOverlay(LyricRenderFrame frame)
    {
        long? blankRemaining = attached && blankSinceTick is long since && runtime.Settings.OverlayBlankHideSeconds > 0
            ? Math.Max(1, runtime.Settings.OverlayBlankHideSeconds * 1000L - (System.Environment.TickCount64 - since)) : null;
        runtime.Presentation.Set(AndroidPresentationSlot.Overlay, runtime.NextLyricDelayMs(frame.ActiveIndex, blankRemaining, frame.PositionMs.HasValue), DrawFrame);
    }

    private void ScheduleWindowMaintenance(long? delay) =>
        runtime.Presentation.Set(AndroidPresentationSlot.WindowMaintenance, delay, MaintainWindow);

    private void MaintainWindow()
    {
        if (destroying || !screenInteractive || !runtime.OverlayRunning || !runtime.Settings.OverlayVisible ||
            runtime.ImmersiveActive || runtime.CurrentTrack is null) return;
        bool permitted = global::Android.Provider.Settings.CanDrawOverlays(this);
        lastPermissionCheckedAt = System.Environment.TickCount64;
        if (permitted != cachedOverlayPermitted || (permitted && runtime.OverlayIssue is not null))
        {
            cachedOverlayPermitted = permitted;
            permissionDirty = true;
            Refresh();
            return;
        }
        if (!permitted)
        {
            ScheduleWindowMaintenance(500);
            return;
        }
        if (!attached) return;
        var viewport = GetDisplayViewport();
        if (viewport != lastViewport || lastDensity != Resources!.DisplayMetrics!.Density)
        {
            viewportDirty = true;
            Refresh();
            return;
        }
        ScheduleWindowMaintenance(1000);
    }


    private void RenderFrame(LyricRenderFrame frame)
    {
        if (destroying || !runtime.OverlayRunning || !screenInteractive) return;
        runtime.Presentation.Cancel(AndroidPresentationSlot.Overlay, this);
        runtime.Presentation.Cancel(AndroidPresentationSlot.WindowMaintenance, this);
        lastRenderedIdentity = frame with { PositionMs = null };
        string primary = frame.PrimaryLine;

        var settings = runtime.Settings;
        // Hidden/immersive/instrumental states do not need a window permission
        // or viewport check. Their notification remains a separate consumer.
        if (lastTrack != frame.CurrentTrack || frame.Instrumental)
        {
            lastTrack = frame.CurrentTrack;
            blankSinceTick = null;
            lastPrimary = lastTranslation = lastNext = "";
        }
        if (!AndroidMediaPowerPolicy.NeedsOverlayWindow(screenInteractive, runtime.OverlayRunning,
            settings.OverlayVisible, runtime.ImmersiveActive, frame.Instrumental, frame.CurrentTrack is not null))
        {
            if (attached || menuView is not null) Detach();
            if (!settings.OverlayVisible || runtime.ImmersiveActive || frame.Instrumental)
            {
                runtime.OverlayIssue = null;
                permissionDirty = true;
            }
            else if (permissionDirty)
            {
                // A visible overlay with no current track still reports the
                // permission result once; it does not run a continuous poll.
                cachedOverlayPermitted = global::Android.Provider.Settings.CanDrawOverlays(this);
                lastPermissionCheckedAt = System.Environment.TickCount64;
                permissionDirty = false;
                runtime.OverlayIssue = cachedOverlayPermitted ? null : "需要悬浮窗权限";
            }
            return;
        }
        runtime.RecordOverlayRenderAttempt();
        long permissionNow = System.Environment.TickCount64;
        if (permissionDirty || permissionNow - lastPermissionCheckedAt >= (cachedOverlayPermitted ? 1000 : 250))
        {
            cachedOverlayPermitted = global::Android.Provider.Settings.CanDrawOverlays(this);
            lastPermissionCheckedAt = permissionNow;
            permissionDirty = false;
        }
        if (!cachedOverlayPermitted)
        {
            if (runtime.OverlayIssue is null) runtime.Log.Warn("AndroidOverlay", "Overlay permission is required.");
            runtime.OverlayIssue = "需要悬浮窗权限";
            Detach();
            ScheduleWindowMaintenance(500);
            return;
        }
        runtime.OverlayIssue = null;

        string translation = frame.TranslationLine, next = frame.NextLine;
        // The next-line preview does not end a blank interval on the current timeline.
        bool hasText = !string.IsNullOrWhiteSpace(primary) || !string.IsNullOrWhiteSpace(translation);
        bool placeholder = frame.StatusText is "正在查找歌词…" or "等待播放进度";
        if (hasText)
        {
            blankSinceTick = null;
            (lastPrimary, lastTranslation, lastNext) = (primary, translation, next);
        }
        else if (placeholder)
        {
            blankSinceTick = null;
            primary = frame.StatusText;
        }
        else
        {
            long now = System.Environment.TickCount64;
            blankSinceTick ??= now;
            if (settings.OverlayBlankHideSeconds > 0 && now - blankSinceTick.Value >= settings.OverlayBlankHideSeconds * 1000L)
            {
                if (attached) Detach();
                ScheduleOverlay(frame);
                return;
            }

            bool hasPrevious = lastPrimary.Length > 0;
            primary = hasPrevious ? lastPrimary : "♪";
            translation = hasPrevious && settings.ShowChineseTranslation ? lastTranslation : "";
            next = hasPrevious ? lastNext : "";
        }

        try
        {
            if (card is null) CreateCard();
            if (!attached && OperatingSystem.IsAndroidVersionAtLeast(31)) EnsureOverlayHost();
            if (settings.OverlayLocked)
            {
                dragging = false;
                CloseMenu(immediate: true);
            }
            if (!attached) viewportDirty = true;
            var viewport = GetCachedDisplayViewport();
            bool changed = blurAppearanceDirty || !SameAppearance(applied, settings) || viewport != lastViewport ||
                lastDensity != Resources!.DisplayMetrics!.Density;
            if (changed) ApplyAppearance(settings, viewport);
            content.ShowLines(primary, translation, next);
            if (!attached)
            {
                AttachHost();
                if (MotionEnabled) AndroidMotion.Enter(card!, 0f, .94f, 0f, 0f, 180);
                else AndroidMotion.Reset(card!);
                runtime.Log.Debug("AndroidOverlay", "Overlay attached.");
            }
            else if (changed) UpdateHostLayout();
            if (changed) ScheduleMenuPlacement();
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            permissionDirty = true;
            runtime.Log.Warn("AndroidOverlay", "Could not display the overlay window.", e);
            runtime.OverlayIssue = "悬浮窗暂不可用";
            Detach();
            ScheduleWindowMaintenance(2000);
            return;
        }

        ScheduleOverlay(frame);
        if (attached) ScheduleWindowMaintenance(1000);
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
    private bool MotionEnabled => runtime.EffectiveOverlayAppearance.Animations && AndroidMotion.SystemEnabled;

    private DisplayViewport GetCachedDisplayViewport()
    {
        long now = System.Environment.TickCount64;
        if (viewportDirty || now - lastViewportCheckedAt >= 1000)
        {
            cachedViewport = GetDisplayViewport();
            lastViewportCheckedAt = now;
            viewportDirty = false;
        }
        return cachedViewport;
    }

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
        layout = new WindowManagerLayoutParams(-2, -2, WindowManagerTypes.ApplicationOverlay,
            WindowManagerFlags.NotFocusable, Format.Translucent)
        {
            LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges
        };
        card.Touch += Drag;
        card.Click += (_, _) => ToggleMenu();
        card.LayoutChange += (_, args) =>
        {
            if (!attached) return;
            var viewport = GetDisplayViewport();
            int x = layout!.X, y = layout.Y;
            if (pendingFractionAlign && !dragging && positionAnimator is null && card is { Height: > 0 } &&
                viewport == pendingViewport && lastDensity == Resources!.DisplayMetrics!.Density)
            {
                pendingFractionAlign = false;
                layout.Y = FractionY(viewport, Math.Max(Dp(28), card.Height), pendingFraction);
            }
            ClampPosition(viewport, center: positionAnimator is null);
            if (x != layout.X || y != layout.Y) UpdateHostLayout();
            ScheduleMenuPlacement();
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void EnsureOverlayHost()
    {
        crossBlurEnabled = window.IsCrossWindowBlurEnabled;
        if (overlayDialog is not null) return;

        var dialog = overlayDialog = new Dialog(this, Resource.Style.LumaOverlayDialogTheme);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        dialog.SetCancelable(false);
        dialog.SetCanceledOnTouchOutside(false);
        var hostWindow = dialog.Window!;
        hostWindow.SetType(WindowManagerTypes.ApplicationOverlay);
        hostWindow.SetGravity(GravityFlags.Top | GravityFlags.Left);
        hostWindow.SetFormat(Format.Translucent);
        hostWindow.ClearFlags(WindowManagerFlags.DimBehind);
        hostWindow.SetElevation(0f);
        hostWindow.SetContentView(card!, new ViewGroup.LayoutParams(-1, -2));
        var decor = hostWindow.DecorView;
        decor.SetPadding(0, 0, 0, 0);
        decor.SetMinimumWidth(0);
        decor.SetMinimumHeight(0);
        decor.ClipToOutline = true;
        decor.LayoutChange += (_, _) => RefreshRoundedBlur();
        decor.ViewAttachedToWindow += (_, _) => RefreshRoundedBlur();

        void RefreshRoundedBlur()
        {
            if (drawRoundedLiquidOnCard && overlayDialog?.Window is { } currentWindow)
                SyncRoundedLiquidBlur(currentWindow);
        }
        if (hostWindow.FindViewById(global::Android.Resource.Id.Content) is { } hostContent)
        {
            hostContent.SetPadding(0, 0, 0, 0);
            hostContent.SetMinimumWidth(0);
            hostContent.SetMinimumHeight(0);
        }
        content.SurfaceUpdated = surface =>
        {
            if (drawRoundedLiquidOnCard || overlayDialog?.Window is not { } currentWindow) return;
            roundedBlurBackgroundInstalled = false;
            appliedRoundedBlurPx = -1;
            currentWindow.SetBackgroundDrawable(surface);
            currentWindow.SetBackgroundBlurRadius(backgroundBlurPx);
            currentWindow.DecorView.InvalidateOutline();
        };
    }

    private void AttachHost()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) AttachDialogHost();
        else
        {
            window.AddView(card!, layout!);
            attached = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void AttachDialogHost()
    {
        var dialog = overlayDialog!;
        SyncDialogWindowParams(dialog.Window!);
        dialog.Show();
        attached = true;
        SyncDialogAppearance();
        blurListener = new CrossWindowBlurListener(this);
        window.AddCrossWindowBlurEnabledListener(MainExecutor!, blurListener);
    }

    private void UpdateHostLayout()
    {
        if (!attached) return;
        try
        {
            if (overlayDialog?.Window is { } hostWindow) SyncDialogWindowParams(hostWindow);
            else window.UpdateViewLayout(card!, layout!);
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not update the overlay window.", e);
            Detach();
        }
    }

    private void SyncDialogWindowParams(Window hostWindow)
    {
        var attrs = hostWindow.Attributes!;
        if (attrs.Type == WindowManagerTypes.ApplicationOverlay &&
            attrs.Format == Format.Translucent &&
            attrs.Width == layout!.Width &&
            attrs.Height == ViewGroup.LayoutParams.WrapContent &&
            attrs.Gravity == layout.Gravity && attrs.X == layout.X && attrs.Y == layout.Y &&
            attrs.Flags == layout.Flags && attrs.Alpha == layout.Alpha &&
            attrs.LayoutInDisplayCutoutMode == layout.LayoutInDisplayCutoutMode)
            return; // Preserve all live system blur attributes and avoid equal Binder layout updates.
        attrs.Type = WindowManagerTypes.ApplicationOverlay;
        attrs.Format = Format.Translucent;
        attrs.Width = layout!.Width;
        attrs.Height = ViewGroup.LayoutParams.WrapContent;
        attrs.Gravity = layout.Gravity;
        attrs.X = layout.X;
        attrs.Y = layout.Y;
        attrs.Flags = layout.Flags;
        attrs.Alpha = layout.Alpha;
        attrs.LayoutInDisplayCutoutMode = layout.LayoutInDisplayCutoutMode;
        hostWindow.Attributes = attrs;
    }

    private void DetachHost()
    {
        bool wasAttached = attached;
        attached = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) DetachDialogHost();
        else if (wasAttached) window.RemoveViewImmediate(card!);
        if (wasAttached) runtime.Log.Debug("AndroidOverlay", "Overlay detached.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void DetachDialogHost()
    {
        try
        {
            if (blurListener is { } listener)
            {
                blurListener = null;
                try { window.RemoveCrossWindowBlurEnabledListener(listener); }
                finally { listener.Dispose(); }
            }
        }
        finally
        {
            appliedRoundedBlurPx = -1;
            overlayDialog?.Dismiss();
        }
    }

    private sealed class CrossWindowBlurListener(LyricsOverlayService owner) : Java.Lang.Object, Java.Util.Functions.IConsumer
    {
        public void Accept(Java.Lang.Object? value)
        {
            if (!ReferenceEquals(owner.blurListener, this) || !owner.attached || owner.destroying) return;
            bool enabled = value?.JavaCast<Java.Lang.Boolean>()?.BooleanValue() == true;
            if (enabled == owner.crossBlurEnabled) return;
            owner.crossBlurEnabled = enabled;
            owner.blurAppearanceDirty = true;
            owner.Refresh();
        }
    }

    private static bool SameAppearance(AndroidSettings? old, AndroidSettings current) => old is not null &&
        old.OverlayAppearance == current.OverlayAppearance && old.OverlayWidthPercent == current.OverlayWidthPercent &&
        old.ChineseScript == current.ChineseScript &&
        old.OverlayCenterMode == current.OverlayCenterMode && old.OverlayLocked == current.OverlayLocked &&
        old.OverlayX == current.OverlayX && old.OverlayY == current.OverlayY && old.OverlayYFraction == current.OverlayYFraction &&
        old.LandscapeOverlayWidthPercent == current.LandscapeOverlayWidthPercent &&
        old.LandscapeOverlayX == current.LandscapeOverlayX && old.LandscapeOverlayY == current.LandscapeOverlayY &&
        old.LandscapeOverlayYFraction == current.LandscapeOverlayYFraction &&
        old.OverlayViewportHeight == current.OverlayViewportHeight &&
        old.OverlayViewportDensity == current.OverlayViewportDensity &&
        old.LandscapeOverlayViewportHeight == current.LandscapeOverlayViewportHeight &&
        old.LandscapeOverlayViewportDensity == current.LandscapeOverlayViewportDensity;

    private int FractionY(DisplayViewport viewport, int height, float fraction)
    {
        int minY = viewport.SafeTop + Dp(4);
        int maxY = Math.Max(minY, viewport.SafeBottom - Dp(4) - height);
        return minY + (int)Math.Round((maxY - minY) * Math.Clamp(fraction, 0f, 1f));
    }

    private void ApplyAppearance(AndroidSettings settings, DisplayViewport viewport)
    {
        float density = Resources!.DisplayMetrics!.Density;
        bool viewportChanged = lastViewport != viewport || lastDensity != density;
        bool animateCenter = attached && !dragging && !viewportChanged && applied is { OverlayCenterMode: false } &&
            settings.OverlayCenterMode && MotionEnabled;
        int previousX = layout!.X, previousY = layout.Y;
        if (viewportChanged)
            runtime.Log.Debug("AndroidOverlay", $"Viewport: {(viewport.IsLandscape ? "landscape" : "portrait")} {viewport.Width}x{viewport.Height}.");
        bool positionChanged = applied is null || viewportChanged || applied.OverlayCenterMode != settings.OverlayCenterMode ||
            (viewport.IsLandscape
                ? applied.LandscapeOverlayX != settings.LandscapeOverlayX || applied.LandscapeOverlayY != settings.LandscapeOverlayY ||
                    applied.LandscapeOverlayViewportHeight != settings.LandscapeOverlayViewportHeight ||
                    applied.LandscapeOverlayViewportDensity != settings.LandscapeOverlayViewportDensity ||
                    applied.LandscapeOverlayYFraction != settings.LandscapeOverlayYFraction
                : applied.OverlayX != settings.OverlayX || applied.OverlayY != settings.OverlayY ||
                    applied.OverlayViewportHeight != settings.OverlayViewportHeight ||
                    applied.OverlayViewportDensity != settings.OverlayViewportDensity ||
                    applied.OverlayYFraction != settings.OverlayYFraction);
        if (positionChanged || settings.OverlayLocked || !MotionEnabled)
            AndroidMotion.Cancel(ref positionAnimator);
        applied = settings;
        lastViewport = viewport;
        lastDensity = density;
        int max = Math.Max(1, viewport.SafeWidth - Dp(12));
        int widthPercent = viewport.IsLandscape
            ? (settings.LandscapeOverlayWidthPercent is int lw
                ? Math.Clamp(lw, 30, 100)
                : Math.Clamp((int)Math.Round(settings.OverlayWidthPercent * 0.62), 35, 72))
            : Math.Clamp(settings.OverlayWidthPercent, 45, 100);
        layout!.Width = Math.Clamp((int)(viewport.SafeWidth * widthPercent / 100f), Math.Min(Dp(160), max), max);
        layout.Gravity = GravityFlags.Top | GravityFlags.Left;
        layout.Flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal | WindowManagerFlags.LayoutInScreen
            | (settings.OverlayLocked ? WindowManagerFlags.NotTouchable : 0);
        if (overlayDialog is not null) layout.Flags |= WindowManagerFlags.HardwareAccelerated;
        // Android filters touches through untrusted overlays above this opacity.
        layout.Alpha = settings.OverlayLocked && OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (GetSystemService(InputService) as InputManager)?.MaximumObscuringOpacityForTouch ?? .8f : 1f;
        if (positionChanged && !dragging)
        {
            int estimatedHeight = Math.Max(Dp(28), card?.Height ?? 0);
            int centeredX = viewport.SafeLeft + (viewport.SafeWidth - layout.Width) / 2;
            int? savedX = viewport.IsLandscape ? settings.LandscapeOverlayX : settings.OverlayX;
            int? savedY = viewport.IsLandscape ? settings.LandscapeOverlayY : settings.OverlayY;
            int? savedH = viewport.IsLandscape ? settings.LandscapeOverlayViewportHeight : settings.OverlayViewportHeight;
            float? savedD = viewport.IsLandscape ? settings.LandscapeOverlayViewportDensity : settings.OverlayViewportDensity;
            bool hasExplicitFraction = !viewport.IsLandscape || settings.LandscapeOverlayYFraction.HasValue;
            float fraction = viewport.IsLandscape && hasExplicitFraction
                ? settings.LandscapeOverlayYFraction.GetValueOrDefault() : settings.OverlayYFraction;
            layout.X = settings.OverlayCenterMode ? centeredX : savedX ?? centeredX;
            if (savedY is int py && (savedH is null || savedD is null ||
                (Math.Abs(viewport.SafeHeight - savedH.Value) <= 2 && Math.Abs(density - savedD.Value) <= 0.01f)))
            {
                layout.Y = py;
                pendingFractionAlign = false;
            }
            else
            {
                layout.Y = FractionY(viewport, estimatedHeight, fraction);
                pendingViewport = viewport;
                pendingFraction = fraction;
                pendingFractionAlign = true;
            }
        }
        ClampPosition(viewport, center: positionAnimator is null);
        if (animateCenter)
        {
            int targetX = layout.X, targetY = layout.Y;
            layout.X = previousX;
            layout.Y = previousY;
            ClampPosition(viewport, center: false);
            MoveCardTo(targetX, targetY, viewport);
        }
        var appearance = AndroidAppRuntime.NormalizeOverlayAppearance(settings.OverlayAppearance);
        float effect = (float)appearance.BackgroundEffectOpacity();
        liquidCornerRatio = appearance.CornerRatio ?? 0;
        drawRoundedLiquidOnCard = appearance.Material == "liquid" && liquidCornerRatio > 0;
        backgroundBlurPx = crossBlurEnabled && appearance.SystemBlur && !appearance.Transparent && appearance.Opacity > 0
            ? appearance.Material switch
            {
                "liquid" => BlurRadius(3.2f, 3.2f, 6.4f),
                "frost" => BlurRadius(18f, 18f, 40f),
                _ => 0
            }
            : 0;
        blurAppearanceDirty = false;
        content.Apply(appearance, runtime.DataRoot, layout.Alpha, settings.ChineseScript,
            backdropBlurActive: backgroundBlurPx > 0, drawSurfaceOnSelf: overlayDialog is null || drawRoundedLiquidOnCard);
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) SyncDialogAppearance();

        int BlurRadius(float minimum, float strength, float maximum) =>
            Math.Clamp((int)MathF.Round((minimum + strength * (float)appearance.GlassIntensity) * density * effect),
                0, (int)MathF.Round(maximum * density));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void SyncDialogAppearance()
    {
        if (overlayDialog?.Window is not { } hostWindow) return;
        SyncDialogWindowParams(hostWindow);
        if (drawRoundedLiquidOnCard) SyncRoundedLiquidBlur(hostWindow);
        else content.ApplySurface();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void SyncRoundedLiquidBlur(Window hostWindow)
    {
        // DecorView takes the system blur shape from the original window background's
        // round-rect outline. Keep that geometry separate from the card's optical drawing:
        // swapping a freshly created glass drawable during layout can leave empty or stale bounds.
        var decor = hostWindow.DecorView;
        var shape = roundedBlurBackground;
        if (shape is null)
        {
            roundedBlurBackground = shape = new GradientDrawable();
            shape.SetColor(Color.Transparent);
        }

        int width = decor.Width, height = decor.Height;
        var bounds = shape.Bounds;
        bool sizeChanged = width > 0 && height > 0 &&
            (bounds.Left != 0 || bounds.Top != 0 || bounds.Right != width || bounds.Bottom != height);
        float radius = (float)(Math.Min(width, height) * .5 * liquidCornerRatio);
        bool radiusChanged = radius > 0 && shape.CornerRadius != radius;
        if (sizeChanged) shape.SetBounds(0, 0, width, height);
        if (radiusChanged) shape.SetCornerRadius(radius);
        bool install = !roundedBlurBackgroundInstalled;
        if (install)
        {
            hostWindow.SetBackgroundDrawable(shape);
            roundedBlurBackgroundInstalled = true;
        }

        // The initial Decor pass may have no measurable size. Never submit a native
        // rectangular blur before its rounded shape is ready. Layout change re-enables it.
        int blur = radius > 0 && decor.IsAttachedToWindow ? backgroundBlurPx : 0;
        if (install || appliedRoundedBlurPx != blur)
        {
            hostWindow.SetBackgroundBlurRadius(blur);
            appliedRoundedBlurPx = blur;
        }
        if (install || sizeChanged || radiusChanged)
        {
            decor.InvalidateOutline();
            decor.Invalidate();
        }
    }

    private void ClampPosition(DisplayViewport viewport, bool center = true)
    {
        int minX = viewport.SafeLeft + Dp(4);
        int maxX = Math.Max(minX, viewport.SafeRight - Dp(4) - layout!.Width);
        layout.X = center && runtime.Settings.OverlayCenterMode
            ? Math.Clamp(viewport.SafeLeft + (viewport.SafeWidth - layout.Width) / 2, minX, maxX)
            : Math.Clamp(layout.X, minX, maxX);
        int cardH = Math.Max(Dp(28), card!.Height);
        int minY = viewport.SafeTop + Dp(4);
        int maxY = Math.Max(minY, viewport.SafeBottom - Dp(4) - cardH);
        layout.Y = Math.Clamp(layout.Y, minY, maxY);
    }

    private void MoveCardTo(int x, int y, DisplayViewport viewport)
    {
        AndroidMotion.Cancel(ref positionAnimator);
        if (!attached || layout is not { } position || card is null) return;
        int startX = position.X, startY = position.Y;
        if (!MotionEnabled || (startX == x && startY == y))
        {
            ApplyPosition(x, y);
            return;
        }
        var motion = positionAnimator = ValueAnimator.OfFloat(0f, 1f)!;
        motion.SetDuration(180);
        motion.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        motion.Update += (_, _) =>
        {
            if (!attached || destroying) return;
            float fraction = motion.AnimatedFraction;
            ApplyPosition(startX + (int)Math.Round((x - startX) * fraction),
                startY + (int)Math.Round((y - startY) * fraction));
        };
        AndroidMotion.Start(motion, ended => { if (ReferenceEquals(positionAnimator, ended)) positionAnimator = null; });

        void ApplyPosition(int left, int top)
        {
            position.X = left;
            position.Y = top;
            ClampPosition(viewport, center: false);
            UpdateHostLayout();
            ScheduleMenuPlacement();
        }
    }

    private void ToggleMenu()
    {
        if (menuView is not null) { CloseMenu(); return; }
        if (!attached || runtime.Settings.OverlayLocked || !runtime.Settings.OverlayVisible) return;
        RemoveClosingMenu();

        var menu = new LinearLayout(this) { Orientation = Orientation.Vertical };
        menu.SetPadding(Dp(6), Dp(6), Dp(6), Dp(6));
        var scroller = new ScrollView(this) { ClipToOutline = true };
        scroller.AddView(menu, -1, -2);
        scroller.Touch += (_, args) =>
        {
            if (args.Event?.ActionMasked is MotionEventActions.Down or MotionEventActions.Move)
                RestartMenuTimeout();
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
        menuScroll = scroller;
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
            window.AddView(scroller, menuLayout);
            if (MotionEnabled) AndroidMotion.Enter(scroller, 0f, .97f, 0f, Dp(5), 160);
            RestartMenuTimeout();
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not display the overlay menu.", e);
            CloseMenu(immediate: true);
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
            button.SetAllCaps(false);
            button.SetMinimumWidth(0);
            button.SetMinWidth(0);
            int minimumHeight = GetDisplayViewport().IsLandscape ? Dp(34) : Dp(40);
            button.SetMinimumHeight(minimumHeight);
            button.SetMinHeight(minimumHeight);
            button.SetPadding(Dp(2), Dp(4), Dp(2), Dp(4));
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
        AndroidThemeRenderer.RemoveElevation(button);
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
        menuScroll!.Background = AndroidOverlayCard.Surface(appearance,
            Math.Max(0, menuLayout!.Width), Math.Max(0, menuLayout.Height), Dp(1), Resources!.DisplayMetrics!.Density);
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
        int height = Math.Min(menuView.MeasuredHeight, Math.Max(1, maxBottom - minY));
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
        menuLayout.Height = height;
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
        if (menuScroll is null || menuLayout is null) return;
        try
        {
            LocateMenu();
            ApplyMenuSurface();
            window.UpdateViewLayout(menuScroll, menuLayout);
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not reposition the overlay menu.", e);
            CloseMenu(immediate: true);
        }
    }

    private void RestartMenuTimeout()
    {
        menuHandler.RemoveCallbacks(menuTimeout!);
        menuHandler.PostDelayed(menuTimeout!, 6000);
    }

    private void CloseMenu() => CloseMenu(immediate: false);

    private void CloseMenu(bool immediate)
    {
        if (immediate) RemoveClosingMenu();
        if (menuScroll is not { } menu) return;
        var position = menuLayout!;
        menuHandler.RemoveCallbacksAndMessages(null);
        menuView = null;
        menuScroll = null;
        menuLayout = null;
        menuAppearance = null;
        menuTranslation = menuCenter = menuPlay = null;
        menuOffsetReset = null;
        menuOffsetButtons = null;
        closingMenu = menu;
        if (immediate || destroying || !MotionEnabled || !menu.IsAttachedToWindow)
        {
            RemoveClosingMenu();
            return;
        }

        try
        {
            menu.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
            position.Flags = (position.Flags | WindowManagerFlags.NotTouchable) & ~WindowManagerFlags.WatchOutsideTouch;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                position.Alpha = (GetSystemService(InputService) as InputManager)?.MaximumObscuringOpacityForTouch ?? .8f;
            window.UpdateViewLayout(menu, position);
            var motion = menu.Animate()!;
            motion.Cancel();
            motion.Alpha(0f)!.SetStartDelay(0)!.SetDuration(120)!.SetInterpolator(AndroidMotion.StandardEase)!
                .WithEndAction(new Java.Lang.Runnable(() =>
                {
                    if (!destroying && ReferenceEquals(closingMenu, menu)) RemoveClosingMenu();
                }))!.Start();
        }
        catch (Exception e) when (e is Java.Lang.SecurityException or WindowManagerBadTokenException or Java.Lang.IllegalArgumentException)
        {
            RemoveClosingMenu();
        }
    }

    private void RemoveClosingMenu()
    {
        if (closingMenu is not { } menu) return;
        closingMenu = null;
        menu.Animate()?.Cancel();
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
                pendingFractionAlign = false;
                AndroidMotion.Cancel(ref positionAnimator);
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
                UpdateHostLayout();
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
                    float density = Resources!.DisplayMetrics!.Density;
                    runtime.UpdateSettings(s => viewport.IsLandscape
                        ? s with
                        {
                            LandscapeOverlayX = s.OverlayCenterMode ? s.LandscapeOverlayX : layout.X,
                            LandscapeOverlayY = layout.Y,
                            LandscapeOverlayYFraction = fraction,
                            LandscapeOverlayViewportHeight = viewport.SafeBottom - viewport.SafeTop,
                            LandscapeOverlayViewportDensity = density
                        }
                        : s with
                        {
                            OverlayX = s.OverlayCenterMode ? s.OverlayX : layout.X,
                            OverlayY = layout.Y,
                            OverlayYFraction = fraction,
                            OverlayViewportHeight = viewport.SafeBottom - viewport.SafeTop,
                            OverlayViewportDensity = density
                        });
                }
                else card.PerformClick();
                break;
            case MotionEventActions.PointerDown or MotionEventActions.Cancel when dragging:
                pendingFractionAlign = false;
                dragging = false;
                var bounds = GetDisplayViewport();
                int draggedX = layout.X, draggedY = layout.Y;
                layout.X = originX;
                layout.Y = originY;
                ClampPosition(bounds);
                int returnX = layout.X, returnY = layout.Y;
                layout.X = draggedX;
                layout.Y = draggedY;
                MoveCardTo(returnX, returnY, bounds);
                break;
        }
        args.Handled = true;
    }

    private void Detach()
    {
        CloseMenu(immediate: true);
        AndroidMotion.Cancel(ref positionAnimator);
        dragging = false;
        pendingFractionAlign = false;
        applied = null;
        if (card is not null) AndroidMotion.Reset(card);
        try
        {
            DetachHost();
        }
        catch (Java.Lang.IllegalArgumentException e)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not remove the overlay window.", e);
        }
    }

    public override void OnDestroy()
    {
        destroying = true;
        pendingFractionAlign = false;
        lifetime.Cancel();
        lifetime.Dispose();
        runtime.Changed -= Refresh;
        runtime.TimelineChanged -= OnTimelineChanged;
        StopDrawing();
        runtime.Presentation.Cancel(AndroidPresentationSlot.NotificationProgress, this);
        if (screenReceiverRegistered && screenReceiver is { } receiver)
        {
            screenReceiverRegistered = false;
            try { UnregisterReceiver(receiver); }
            catch (Java.Lang.IllegalArgumentException) { }
            receiver.Dispose();
        }
        screenReceiver = null;
        if (mediaConsumerHeld) { mediaConsumerHeld = false; runtime.ReleaseMediaConsumer(); }
        runtime.Batch.Changed -= OnBackgroundTaskChanged;
        runtime.AlbumApply.Changed -= OnBackgroundTaskChanged;
        if (!explicitStop)
        {
            runtime.AlbumApply.SuspendForShutdown();
            runtime.Batch.Pause();
        }
        handler.RemoveCallbacksAndMessages(null);
        Detach();
        if (overlayDialog is not null)
        {
            content.SurfaceUpdated = null;
            overlayDialog.Dispose();
            overlayDialog = null;
        }
        roundedBlurBackground?.Dispose();
        roundedBlurBackground = null;
        menuTimeout?.Dispose();
        menuPlacement?.Dispose();
        autoStopCheck.Dispose();
        runtime.OverlayRunning = false;
        runtime.OverlayIssue = null;
        runtime.Notify();
        if (foreground) StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}
