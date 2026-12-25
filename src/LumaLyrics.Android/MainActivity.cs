using Android.Animation;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Microsoft.Data.Sqlite;
using ColorStateList = Android.Content.Res.ColorStateList;
using OperationCanceledException = System.OperationCanceledException;
using Settings = Android.Provider.Settings;

namespace LumaLyrics.Android;

[Activity(Name = "com.lumalyrics.android.MainActivity", Label = "Luma Lyrics", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, EnableOnBackInvokedCallback = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed partial class MainActivity : Activity
{
    private const int AudioRequest = 1, NotificationRequest = 2, BatchDocument = 3, DesktopDocument = 4, FontDocument = 5,
        LogExportDocument = 6;
    private static readonly string[] Pages = ["播放", "词库", "设置"];
    private static readonly string[] Sources = ["history", "album", "mediastore", "json", "musicdb"];
    private static readonly string[] LibraryFilterKeys = ["unavailable", "error", "synced", "instrumental", "all"];
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly List<Action> styles = [];
    private readonly List<Action> pageMotionCleanup = [];
    private readonly HashSet<View> dialogMotion = [];
    private readonly int[] portraitPositions = new int[3];
    private readonly int[] landscapePositions = new int[3];
    private int[] PositionsFor(bool landscape) => landscape ? landscapePositions : portraitPositions;
    private bool mediaConsumerHeld;
    private enum ActivePickerKind { None, ManualLyrics, ManualTranslation, FontPicker }
    private sealed record ManualLyricsRestore(Track Target, string Query, string SourceFilter, string SourceLabel)
    {
        public required string Artist { get; init; }
        public bool? IsManual { get; init; }
    }
    private sealed record ManualTranslationRestore(Track Target, string Query, CommunityTranslationSource? Source)
    {
        public required string Artist { get; init; }
    }
    private sealed record FontPickerRestore(string LanguageTag, bool Adding, string? ImmersiveThemeId, string Query);
    private ActivePickerKind activePickerKind;
    private Func<object?>? activePickerCapture;
    private Action<string>? activeOverlayPreviewLanguage;

    private void ClearPicker(ActivePickerKind kind)
    {
        if (activePickerKind != kind) return;
        activePickerKind = ActivePickerKind.None;
        activePickerCapture = null;
    }

    private static bool SamePickerTrack(Track left, Track right) =>
        TrackMetadata.FromAppleSession(left).Fingerprint == TrackMetadata.FromAppleSession(right).Fingerprint;

    private AndroidAppRuntime runtime = null!;
    private AndroidThemeRenderer theme = null!;
    private LinearLayout root = null!, body = null!;
    private ScrollView scroll = null!;
    private Action? refresh, refreshHeader, tick, batchRefresh, reloadTrackList;
    private double? presentedProgressPosition;
    private CancellationTokenSource? previewCts;
    private CancellationTokenSource? listCts;
    private AlertDialog? manualLyricsDialog, fontPickerDialog;
    private Action<FontPackDownloadProgress>? fontPackRefresh, fontPickerRefresh;
    private AlertDialog? logViewerDialog, logFileDialog, clearLogsDialog;
    private TextView? cacheLogs;
    private Action? pendingCacheRead, reloadCache;
    private long lastCacheReadTicks;
    private long nextLogStatsReadAt;
    private bool cacheReadRunning;
    private Bitmap? palette;
    private LiquidAtmosphereDrawable? atmosphere;
    private LiquidBackdropHostLayout? backdropHost;
    private ValueAnimator? atmosphereAnimator;
    private AndroidSettings? lastSettings;
    private int page, source, libraryFilter;
    private string? pendingBatchPermissionSource;
    private Action? updateBatchSourceUi;
    private int? previousPage;
    private PageShell? shell;

    // Persistent window chrome (backdrop scene, dock, header). A tab switch only replaces the page body so the
    // glass dock keeps its captured backdrop instead of being rebuilt and flashing on every tab click.
    private sealed record PageShell(bool Landscape, ScrollView Scroll, string ThemeId, int StyleCount, int CleanupCount,
        Action<int>? SelectChrome, Action<int>? UpdateHeader);
    private int overlayEditorTab, previewDesktop;
    private View? overlayEditor;
    private bool resumed, renderedLandscape;
    private bool immersiveMode, immersiveForcedLandscape, immersiveForcedPortrait, immersiveManualDismissedLandscape, portraitOpenedFromLandscape;
    private AndroidImmersiveLyricsView? immersiveView;
    private Java.Lang.Object? immersiveBackCallback;
    private int? savedSystemBarsBehavior;
    private string desktopPath = "", batchPath = "";
    private string? pendingFontLanguage;
    private string? immersiveFontThemeId;
    private string? pendingImmersiveFontThemeId;
    private Action<string>? pendingFontPreview;

    private bool IsLandscape => Resources!.Configuration!.Orientation == global::Android.Content.Res.Orientation.Landscape ||
        Resources.DisplayMetrics!.WidthPixels > Resources.DisplayMetrics.HeightPixels;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        RequestWindowFeature(WindowFeatures.NoTitle);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        if (Window?.Attributes is { } attrs)
        {
            attrs.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges;
            Window.Attributes = attrs;
        }
        runtime = AndroidAppRuntime.Get(this);
        page = state?.GetInt("page") ?? 0;
        int legacySource = state?.GetInt("source") ?? 0;
        source = state?.GetString("batchSource") is { } sourceKey
            ? Math.Max(0, Array.IndexOf(Sources, sourceKey))
            : legacySource is >= 1 and <= 3 ? legacySource + 1 : 0;
        pendingBatchPermissionSource = state?.GetString("pendingBatchPermissionSource");
        libraryFilter = Math.Clamp(state?.GetInt("libraryFilter") ?? 0, 0, LibraryFilterKeys.Length - 1);
        desktopPath = state?.GetString("desktopPath") ?? "";
        batchPath = state?.GetString("batchPath") ?? "";
        pendingFontLanguage = state?.GetString("pendingFontLanguage");
        immersiveFontThemeId = state?.GetString("immersiveFontThemeId");
        pendingImmersiveFontThemeId = state?.GetString("pendingImmersiveFontThemeId") ??
            (state?.GetBoolean("pendingImmersiveFont") == true ? ImmersiveFontProfiles.CanonicalThemeId(runtime.Settings.UiTheme) : null);
        overlayEditorTab = state?.GetInt("overlayEditorTab") ?? 0;
        previewDesktop = state?.GetInt("previewDesktop") ?? 0;
        if (state?.GetIntArray("positions") is { Length: 3 } savedPos)
            Array.Copy(savedPos, PositionsFor(IsLandscape), 3);
        if (state?.GetIntArray("portraitPositions") is { Length: 3 } portrait)
            Array.Copy(portrait, portraitPositions, 3);
        if (state?.GetIntArray("landscapePositions") is { Length: 3 } landscape)
            Array.Copy(landscape, landscapePositions, 3);
        bool openLogs = Intent?.GetBooleanExtra("openLogs", false) == true;
        if (state is null || openLogs) ApplyPageIntent(Intent);
        immersiveManualDismissedLandscape = state?.GetBoolean("immersiveManualDismissedLandscape") == true && IsLandscape;
        bool requested = Intent?.GetBooleanExtra("immersive", false) == true;
        bool restoredMode = state?.GetBoolean("immersiveMode") == true;
        bool restoredForced = state?.GetBoolean("immersiveForcedLandscape") == true;
        bool restoredPortrait = state?.GetBoolean("immersiveForcedPortrait") == true;
        if (!openLogs && ((restoredMode && (restoredForced || restoredPortrait || IsLandscape)) || (state is null && requested)))
            EnterImmersiveMode(restoredForced || (state is null && requested), restoredPortrait,
                state?.GetBoolean("portraitOpenedFromLandscape") == true);
        else if (!openLogs && ShouldEnterLandscapeImmersive())
            EnterImmersiveMode(forcedLandscape: false);
        else Render(false);
        if (openLogs) handler.Post(OpenLogViewerDialog);
        if (state is null && Intent?.GetBooleanExtra("focusOverlay", false) == true) FocusOverlayEditor();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.GetBooleanExtra("immersive", false) == true)
        {
            EnterImmersiveMode(forcedLandscape: true);
            return;
        }

        int previous = page;
        ApplyPageIntent(intent);
        bool navigating = page != previous || intent?.GetBooleanExtra("focusOverlay", false) == true ||
            intent?.GetBooleanExtra("openLogs", false) == true || intent?.GetIntExtra("tab", -1) is >= 0 and < 3;
        if (immersiveMode && navigating) ExitImmersiveMode(manual: true);
        else if (page != previous)
        {
            PositionsFor(renderedLandscape)[previous] = scroll.ScrollY;
            Render(false);
        }
        if (intent?.GetBooleanExtra("focusOverlay", false) == true) FocusOverlayEditor();
        if (intent?.GetBooleanExtra("openLogs", false) == true) handler.Post(OpenLogViewerDialog);
    }

    private void ApplyPageIntent(Intent? intent)
    {
        if (intent?.GetBooleanExtra("openLogs", false) == true || intent?.GetBooleanExtra("focusOverlay", false) == true) page = 2;
        else if (intent?.GetIntExtra("tab", -1) is >= 0 and < 3 and var tab) page = tab;
    }

    private void FocusOverlayEditor()
    {
        if (overlayEditor is not { } editor) return;
        var current = scroll;
        if (editor.IsLaidOut) ScrollToEditor();
        else editor.LayoutChange += OnLayout;

        void OnLayout(object? sender, View.LayoutChangeEventArgs args)
        {
            editor.LayoutChange -= OnLayout;
            current.Post(ScrollToEditor);
        }

        void ScrollToEditor()
        {
            if (scroll != current || overlayEditor != editor) return;
            if (AndroidMotion.SystemEnabled) current.SmoothScrollTo(0, editor.Top);
            else current.ScrollTo(0, editor.Top);
        }
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        if (!immersiveMode && scroll is not null) PositionsFor(renderedLandscape)[page] = scroll.ScrollY;
        state.PutBoolean("immersiveMode", immersiveMode);
        state.PutBoolean("immersiveForcedLandscape", immersiveForcedLandscape);
        state.PutBoolean("immersiveForcedPortrait", immersiveForcedPortrait);
        state.PutBoolean("portraitOpenedFromLandscape", portraitOpenedFromLandscape);
        state.PutBoolean("immersiveManualDismissedLandscape", immersiveManualDismissedLandscape);
        state.PutInt("page", page);
        state.PutString("batchSource", Sources[source]);
        state.PutString("pendingBatchPermissionSource", pendingBatchPermissionSource);
        state.PutInt("libraryFilter", libraryFilter);
        state.PutString("desktopPath", desktopPath);
        state.PutString("batchPath", batchPath);
        state.PutString("pendingFontLanguage", pendingFontLanguage);
        state.PutString("immersiveFontThemeId", immersiveFontThemeId);
        state.PutString("pendingImmersiveFontThemeId", pendingImmersiveFontThemeId);
        state.PutInt("overlayEditorTab", overlayEditorTab);
        state.PutInt("previewDesktop", previewDesktop);
        state.PutIntArray("portraitPositions", portraitPositions);
        state.PutIntArray("landscapePositions", landscapePositions);
        base.OnSaveInstanceState(state);
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (!immersiveMode && scroll is not null) PositionsFor(renderedLandscape)[page] = scroll.ScrollY;
        object? pendingRestore = albumApplyConfirmDialog is { IsShowing: true }
            ? null : activePickerCapture?.Invoke();
        albumApplyConfirmDialog?.Dismiss();
        manualLyricsDialog?.Dismiss();
        fontPickerDialog?.Dismiss();
        DismissLogDialogs();
        if (!IsLandscape) immersiveManualDismissedLandscape = false;
        if (immersiveMode)
        {
            if (!immersiveForcedLandscape && !immersiveForcedPortrait && !IsLandscape) ExitImmersiveMode();
            else if (resumed)
            {
                ApplyImmersiveWindow();
                immersiveView?.Refresh();
                ScheduleActivityDeadlines();
            }
            return;
        }
        if (Window is { } window) theme.SetSystemBars(window);
        if (ShouldEnterLandscapeImmersive())
        {
            EnterImmersiveMode(forcedLandscape: false);
            return;
        }
        Render(false);
        if (immersiveMode || IsDestroyed || IsFinishing) return;
        switch (pendingRestore)
        {
            case ManualLyricsRestore lyrics:
                if ((page == 0 ? runtime.CurrentTrack : lyrics.Target) is { } lyricsTarget)
                    OpenManualLyricsDialog(lyricsTarget, lyrics.IsManual, lyrics);
                break;
            case ManualTranslationRestore translation:
                if ((page == 0 ? runtime.CurrentTrack : translation.Target) is { } translationTarget)
                    OpenManualTranslationDialog(translationTarget, translation);
                break;
            case FontPickerRestore font:
                ShowFontPickerDialog(font.LanguageTag,
                    font.ImmersiveThemeId is not null ? _ => { } : tag => activeOverlayPreviewLanguage?.Invoke(tag),
                    font.Adding, font.ImmersiveThemeId, font.Query);
                break;
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        runtime.TryResumePendingAlbumApply();
        resumed = true;
        if (backdropHost is { } scene) scene.CaptureEnabled = true;
        if (immersiveMode)
        {
            MountImmersiveView();
            ApplyImmersiveWindow();
            RegisterImmersiveBack();
        }
        runtime.Changed += Refresh;
        runtime.TimelineChanged += OnTimelineChanged;
        runtime.Batch.Changed += RefreshBatch;
        runtime.AlbumApply.Changed += Refresh;
        runtime.FontPacks.Changed += RefreshFontPacks;
        RefreshFontPacks(runtime.FontPacks.Progress);
        if (!mediaConsumerHeld)
        {
            mediaConsumerHeld = true;
            runtime.AcquireMediaConsumer();
        }
        runtime.Media.Refresh(requestRebindIfNeeded: true);
        Refresh();
        RefreshBatch();
        if (listCts is null) reloadTrackList?.Invoke();
        ScheduleActivityDeadlines();
    }

    protected override void OnPause()
    {
        resumed = false;
        if (backdropHost is { } scene) scene.CaptureEnabled = false;
        AndroidMotion.Cancel(ref atmosphereAnimator);
        atmosphere?.UpdateColors(theme.AtmosphereColors());
        CancelActivityDeadlines();
        CancelLibraryReads();
        pendingCacheRead = null;
        if (immersiveMode)
        {
            Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
            ReleaseImmersiveView();
            UnregisterImmersiveBack();
        }
        CancelMotion();
        runtime.Changed -= Refresh;
        runtime.TimelineChanged -= OnTimelineChanged;
        runtime.Batch.Changed -= RefreshBatch;
        runtime.AlbumApply.Changed -= Refresh;
        runtime.FontPacks.Changed -= RefreshFontPacks;
        runtime.PersistSettings();
        if (mediaConsumerHeld)
        {
            mediaConsumerHeld = false;
            runtime.ReleaseMediaConsumer();
        }
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        CancelActivityDeadlines();
        activeOverlayPreviewLanguage = null;
        CancelMotion();
        ReleaseLiquidScene();
        pageMotionCleanup.Clear();
        ReleaseImmersiveView();
        UnregisterImmersiveBack();
        albumApplyConfirmDialog?.Dismiss();
        manualLyricsDialog?.Dismiss();
        fontPickerDialog?.Dismiss();
        DismissLogDialogs();
        base.OnDestroy();
    }

    private bool ShouldEnterLandscapeImmersive() =>
        runtime.Settings.AutoImmersiveOnLandscape && IsLandscape && page == 0 && !immersiveManualDismissedLandscape;

    private void EnterImmersiveMode(bool forcedLandscape, bool forcedPortrait = false, bool restoredFromLandscape = false)
    {
        if (!immersiveMode)
        {
            if (scroll is not null) PositionsFor(renderedLandscape)[page] = scroll.ScrollY;
            CancelLibraryReads();
            pendingCacheRead = null;
            albumApplyConfirmDialog?.Dismiss();
            manualLyricsDialog?.Dismiss();
            fontPickerDialog?.Dismiss();
            DismissLogDialogs();
            CancelMotion();
            ReleaseLiquidScene();
            pageMotionCleanup.Clear();
            activeOverlayPreviewLanguage = null;
            immersiveMode = true;
        }

        if (forcedLandscape || forcedPortrait)
        {
            immersiveForcedLandscape = forcedLandscape;
            immersiveForcedPortrait = forcedPortrait && !forcedLandscape;
            portraitOpenedFromLandscape = immersiveForcedPortrait && (IsLandscape || restoredFromLandscape);
            RequestedOrientation = immersiveForcedPortrait ? ScreenOrientation.SensorPortrait : ScreenOrientation.SensorLandscape;
        }
        MountImmersiveView();
        ApplyImmersiveWindow();
        if (resumed) RegisterImmersiveBack();
    }

    private void MountImmersiveView()
    {
        if (immersiveView is not null) return;
        immersiveView = new AndroidImmersiveLyricsView(this, runtime, () => ExitImmersiveMode(manual: true), Control, ScheduleActivityDeadlines);
        SetContentView(immersiveView);
        runtime.SetImmersiveActive(true);
        immersiveView.Refresh();
        ScheduleActivityDeadlines();
        if (AndroidMotion.SystemEnabled) AndroidMotion.Enter(immersiveView, 0f, .97f, 0f, 0f, 240);
    }

    private void ReleaseImmersiveView()
    {
        CancelActivityDeadlines();
        immersiveView?.Detach();
        immersiveView = null;
        runtime.SetImmersiveActive(false);
    }

    private void ApplyImmersiveWindow()
    {
        if (Window is not { } window) return;
        window.AddFlags(WindowManagerFlags.KeepScreenOn);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35)) window.SetDecorFitsSystemWindows(false);
            if (window.InsetsController is { } controller)
            {
                savedSystemBarsBehavior ??= controller.SystemBarsBehavior;
                controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                controller.Hide(WindowInsets.Type.SystemBars());
            }
        }
        else
        {
#pragma warning disable CS0618
            var flags = SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen |
                SystemUiFlags.HideNavigation | SystemUiFlags.Fullscreen | SystemUiFlags.ImmersiveSticky;
            window.DecorView.SystemUiVisibility = (StatusBarVisibility)flags;
#pragma warning restore CS0618
        }
    }

    private void ExitImmersiveMode(bool manual = false)
    {
        if (!immersiveMode) return;
        immersiveManualDismissedLandscape = manual && (IsLandscape || immersiveForcedLandscape || portraitOpenedFromLandscape);
        UnregisterImmersiveBack();
        ReleaseImmersiveView();
        immersiveMode = immersiveForcedLandscape = immersiveForcedPortrait = portraitOpenedFromLandscape = false;
        if (Window is { } window)
        {
            window.ClearFlags(WindowManagerFlags.KeepScreenOn);
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && window.InsetsController is { } controller)
            {
                if (savedSystemBarsBehavior is int behavior) controller.SystemBarsBehavior = behavior;
                controller.Show(WindowInsets.Type.SystemBars());
            }
        }
        savedSystemBarsBehavior = null;
        RequestedOrientation = ScreenOrientation.Unspecified;
        Render(animate: true);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus && resumed && immersiveMode) ApplyImmersiveWindow();
    }

#pragma warning disable CS0672, CA1422
    public override void OnBackPressed()
    {
        if (immersiveMode) ExitImmersiveMode(manual: true);
        else base.OnBackPressed();
    }
#pragma warning restore CS0672, CA1422

    private void RegisterImmersiveBack()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterImmersiveBackCore();
    }

    private void UnregisterImmersiveBack()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) UnregisterImmersiveBackCore();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private void RegisterImmersiveBackCore()
    {
        if (immersiveBackCallback is not null || OnBackInvokedDispatcher is not { } dispatcher) return;
        var callback = new ImmersiveBackCallback(() => ExitImmersiveMode(manual: true));
        dispatcher.RegisterOnBackInvokedCallback(global::Android.Window.IOnBackInvokedDispatcher.PriorityDefault, callback);
        immersiveBackCallback = callback;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private void UnregisterImmersiveBackCore()
    {
        if (immersiveBackCallback is not global::Android.Window.IOnBackInvokedCallback callback) return;
        OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(callback);
        immersiveBackCallback = null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private sealed class ImmersiveBackCallback(Action exit) : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => exit();
    }

    private void DismissLogDialogs()
    {
        handler.RemoveCallbacks(OpenLogViewerDialog);
        clearLogsDialog?.Dismiss();
        logFileDialog?.Dismiss();
        logViewerDialog?.Dismiss();
    }

    private Action DeferLayoutUpdate(View view, Action update)
    {
        Java.Lang.Runnable? callback = null;
        bool queued = false;
        pageMotionCleanup.Add(() =>
        {
            if (callback is null) return;
            view.RemoveCallbacks(callback);
            callback.Dispose();
            callback = null;
            queued = false;
        });
        return () =>
        {
            if (queued) return;
            callback ??= new Java.Lang.Runnable(() =>
            {
                queued = false;
                update();
            });
            queued = view.Post(callback);
        };
    }

    private void CancelMotion()
    {
        if (body is not null) AndroidMotion.Reset(body);
        foreach (var reset in pageMotionCleanup) reset();
        foreach (var view in dialogMotion)
        {
            AndroidMotion.Reset(view);
            AndroidMotion.ResetPressScales(view);
        }
    }

    private void ReleaseLiquidScene()
    {
        shell = null;
        AndroidMotion.Cancel(ref atmosphereAnimator);
        if (backdropHost is { } scene) scene.CaptureEnabled = false;
        backdropHost = null;
        atmosphere = null;
    }

    private void Render(bool animate, bool themeChange = false)
    {
        if (themeChange) immersiveFontThemeId = null;
        CancelLibraryReads();
        cacheLogs = null;
        pendingCacheRead = reloadCache = null;
        CancelMotion();
        ReleaseLiquidScene();
        pageMotionCleanup.Clear();
        int fromPage = previousPage ?? page;
        previousPage = null;
        bool motion = animate && AndroidMotion.SystemEnabled;
        styles.Clear();
        refresh = refreshHeader = tick = batchRefresh = reloadTrackList = null;
        updateBatchSourceUi = null;
        fontPackRefresh = null;
        activeOverlayPreviewLanguage = null;
        overlayEditor = null;
        lastSettings = null;
        theme = new(this, AppThemes.Find(runtime.Settings.UiTheme));
        palette = runtime.Media.CurrentArtwork;
        theme.SetArtwork(palette);
        var stage = new FrameLayout(this);
        var contentRoot = root = Column();
        if (theme.IsLiquid)
        {
            atmosphere = (LiquidAtmosphereDrawable)theme.Background();
            backdropHost = new LiquidBackdropHostLayout(this) { Atmosphere = atmosphere, CaptureEnabled = resumed };
            backdropHost.AddView(contentRoot, -1, -1);
            stage.AddView(backdropHost, -1, -1);
        }
        else
        {
            Style(() => stage.Background = theme.Background());
            stage.AddView(contentRoot, -1, -1);
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                Window!.SetDecorFitsSystemWindows(false);
        }
        else stage.SetFitsSystemWindows(true);
        bool landscape = renderedLandscape = IsLandscape;
        View? headerDivider = null;
        Action<int>? updateHeader = null;
        var tabRestyles = new List<Action>();
        if (landscape)
        {
            var header = Row(root);
            header.SetGravity(GravityFlags.CenterVertical);
            header.SetPadding(Dp(14), Dp(4), Dp(14), Dp(4));
            AddTabs(header);
            contentRoot.SetClipToPadding(false);
            headerDivider = Divider(root, 0);
        }
        else
        {
            var header = Row(root);
            header.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
            updateHeader = pageIndex => header.SetPadding(Dp(18), Dp(8), Dp(14), Dp(pageIndex == 0 ? 4 : 6));
            updateHeader(page);
            var permission = Button(header, "", GrantNextPermission, tone: ButtonTone.Tonal,
                selected: () => !HasAllPermissions(), wrapInRow: true);
            permission.TextSize = 11;
            SetButtonHeight(permission, 40);
            refreshHeader = () =>
            {
                // The ready state is not shown; the header only appears while a permission still needs granting.
                bool ready = HasAllPermissions();
                header.Visibility = ready ? ViewStates.Gone : ViewStates.Visible;
                Set(permission, "需授权限 ›");
                permission.Clickable = permission.Focusable = !ready;
                Select(permission, !ready);
            };
        }
        var contentScroll = scroll = new ScrollView(this) { FillViewport = true };
        contentScroll.SetClipToPadding(false);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        body = Column();
        if (landscape) body.SetPadding(Dp(12), Dp(6), Dp(12), Dp(8));
        else body.SetPadding(Dp(14), Dp(4), Dp(14), Dp(10));
        scroll.AddView(body, -1, -2);
        if (backdropHost is { } scene)
        {
            contentScroll.ScrollChange += (_, _) => scene.NotifyBackdropChanged();
            body.LayoutChange += (_, _) => scene.NotifyBackdropChanged();
        }
        View? scrim = null;
        FrameLayout? dock = null;
        Action<int>? dockSelect = null;
        bool? dockShown = null;
        if (!landscape)
        {
            var backdrop = new View(this)
            {
                Clickable = false, Focusable = false, ImportantForAccessibility = ImportantForAccessibility.No
            };
            scrim = backdrop;
            Style(() => backdrop.Background = theme.DockBackdropScrim());
            stage.AddView(backdrop, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(96), GravityFlags.Bottom));

            dock = BuildDock(motion ? fromPage : page, out dockSelect);
            stage.AddView(dock, new FrameLayout.LayoutParams(Dp(320), ViewGroup.LayoutParams.WrapContent,
                GravityFlags.Bottom | GravityFlags.CenterHorizontal));
            var currentDock = dock;
            pageMotionCleanup.Add(() =>
            {
                SetFadedVisibility(currentDock, dockShown != false, 160, animate: false);
                SetFadedVisibility(backdrop, dockShown != false, 160, animate: false);
                AndroidMotion.ResetPressScales(currentDock);
            });
        }
        pageMotionCleanup.Add(() => AndroidMotion.ResetPressScales(contentRoot));

        var lastInsets = (Left: 0, Top: 0, Right: 0, NavBottom: 0, ImeBottom: 0, Corner: 0);
        var scheduleDockLayout = DeferLayoutUpdate(stage, ApplyLastInsets);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            stage.SetOnApplyWindowInsetsListener(new Insets((left, top, right, navBottom, imeBottom, corner) =>
            {
                lastInsets = (left, top, right, navBottom, imeBottom, corner);
                scheduleDockLayout();
            }));
        }
        stage.LayoutChange += (_, args) =>
        {
            if (args.Right - args.Left != args.OldRight - args.OldLeft) scheduleDockLayout();
        };
        if (dock is not null)
            dock.LayoutChange += (_, args) =>
            {
                if (args.Bottom - args.Top != args.OldBottom - args.OldTop) scheduleDockLayout();
            };

        int shellStyleCount = styles.Count, shellCleanupCount = pageMotionCleanup.Count;
        switch (page)
        {
            case 0: Playback(); break;
            case 1: Library(); break;
            case 2: Preferences(selectingTheme: motion && themeChange); break;
        }
        SetContentView(stage);
        Action<int>? selectChrome = landscape ? _ => { foreach (var restyle in tabRestyles) restyle(); } : dockSelect;
        shell = new PageShell(landscape, contentScroll, theme.Theme.Id, shellStyleCount, shellCleanupCount,
            selectChrome, updateHeader);
        theme.SetSystemBars(Window!);
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) stage.RequestApplyInsets();
        else scheduleDockLayout();
        refreshHeader?.Invoke();
        refresh?.Invoke();
        tick?.Invoke();
        lastSettings = runtime.Settings;
        ScheduleActivityDeadlines();
        var current = scroll;
        int offset = PositionsFor(renderedLandscape)[page];
        if (offset != 0) current.Post(() => current.ScrollTo(0, offset));
        if (motion)
        {
            if (fromPage != page)
                AndroidMotion.Enter(body, .45f, 1f, Math.Sign(page - fromPage) * Dp(14), 0f, 200);
            else
                AndroidMotion.Enter(body, themeChange ? .78f : .65f, 1f, 0f, Dp(6), themeChange ? 180 : 150);
            if (backdropHost is { } animatedScene)
                body.PostDelayed(() =>
                {
                    if (resumed && ReferenceEquals(backdropHost, animatedScene))
                        animatedScene.NotifyBackdropChanged();
                }, 230);
        }

        void ApplyLastInsets() => ApplyDockLayout(lastInsets.Left, lastInsets.Top, lastInsets.Right,
            lastInsets.NavBottom, lastInsets.ImeBottom, lastInsets.Corner);

        void ApplyDockLayout(int safeLeft, int safeTop, int safeRight, int navBottom, int imeBottom, int bottomCornerRadius)
        {
            if (contentRoot.PaddingLeft != safeLeft || contentRoot.PaddingTop != safeTop || contentRoot.PaddingRight != safeRight)
                contentRoot.SetPadding(safeLeft, safeTop, safeRight, 0);
            if (headerDivider?.LayoutParameters is LinearLayout.LayoutParams lineParams &&
                (lineParams.LeftMargin != -safeLeft || lineParams.RightMargin != -safeRight))
            {
                lineParams.LeftMargin = -safeLeft;
                lineParams.RightMargin = -safeRight;
                headerDivider.LayoutParameters = lineParams;
            }
            var display = stage.Resources!.DisplayMetrics!;
            int screenWidth = stage.Width > 0 ? stage.Width - stage.PaddingLeft - stage.PaddingRight : display.WidthPixels;
            var metrics = AndroidDockMetrics.Compute(screenWidth, display.Density, safeLeft, safeRight, navBottom, imeBottom,
                bottomCornerRadius, dock?.Height ?? 0, landscape);
            if (contentScroll.PaddingBottom != metrics.ScrollBottomPaddingPx)
                contentScroll.SetPadding(0, 0, 0, metrics.ScrollBottomPaddingPx);
            if (dock is null || scrim is null) return;

            if (dockShown != metrics.ShowDock)
            {
                bool fade = dockShown.HasValue && resumed && AndroidMotion.SystemEnabled;
                dockShown = metrics.ShowDock;
                SetFadedVisibility(dock, metrics.ShowDock, 160, fade);
                SetFadedVisibility(scrim, metrics.ShowDock, 160, fade);
                if (metrics.ShowDock) backdropHost?.NotifyBackdropChanged();
            }
            if (!metrics.ShowDock) return;

            // Respect the actual viewport even in split screen where the nominal minimum width may not fit.
            int dockWidth = Math.Min(metrics.DockWidthPx, Math.Max(0, screenWidth - 2 * metrics.HorizontalMarginPx));
            var dockParams = (FrameLayout.LayoutParams)dock.LayoutParameters!;
            if (dockParams.Width != dockWidth || dockParams.BottomMargin != metrics.BottomMarginPx)
            {
                dockParams.Width = dockWidth;
                dockParams.BottomMargin = metrics.BottomMarginPx;
                dock.LayoutParameters = dockParams;
            }
            var scrimParams = (FrameLayout.LayoutParams)scrim.LayoutParameters!;
            if (scrimParams.Height != metrics.ScrimHeightPx)
            {
                scrimParams.Height = metrics.ScrimHeightPx;
                scrim.LayoutParameters = scrimParams;
            }
        }

        void AddTabs(LinearLayout bar)
        {
            for (int i = 0; i < Pages.Length; i++)
            {
                int index = i;
                var tab = Button(bar, Pages[i], () => SelectPage(index), trackTheme: false);
                ((LinearLayout.LayoutParams)tab.LayoutParameters!).Height = ViewGroup.LayoutParams.WrapContent;
                SetButtonHeight(tab, 38);
                void ApplyTab() => theme.StyleButton(tab, ButtonTone.Tonal, selected: page == index,
                    cornerRadius: Math.Min(theme.ButtonRadius, 20));
                tabRestyles.Add(ApplyTab);
                Style(ApplyTab);
            }
        }
    }

    private FrameLayout BuildDock(int fromPage, out Action<int> selectPage)
    {
        int selected = page;
        var dock = new FrameLayout(this)
        {
            ClipToOutline = true,
            OutlineProvider = ViewOutlineProvider.Background, Elevation = Dp(10)
        };
        var strip = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        strip.SetGravity(GravityFlags.CenterVertical);
        var indicator = new View(this) { ImportantForAccessibility = ImportantForAccessibility.No, Alpha = 0f };
        var indicatorBounds = new FrameLayout.LayoutParams(0, 0, GravityFlags.Top | GravityFlags.Left);
        var controls = dock;
        var surface = (View)dock;
        if (theme.IsLiquid && backdropHost is { } scene && OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            // The lens, the glass finish and the controls share the full dock outline.
            dock.Background = theme.Shape(Color.Transparent, theme.DockCorner);
            var lens = new LiquidGlassLensView(this, scene, Dp(theme.DockCorner));
            dock.AddView(lens, new FrameLayout.LayoutParams(-1, -1));
            surface = new LiquidGlassLayerView(this);
            dock.AddView(surface, new FrameLayout.LayoutParams(-1, -1));
            var dockTheme = theme;
            dockTheme.LiquidBackdropActive = lens.IsRealBackdropActive;
            lens.BackdropActivityChanged += () =>
            {
                dockTheme.LiquidBackdropActive = lens.IsRealBackdropActive;
                surface.Background = dockTheme.DockSurface();
            };
            dock.LayoutChange += (_, _) =>
            {
                lens.Invalidate();
                scene.NotifyBackdropChanged();
            };
            controls = new FrameLayout(this);
            dock.AddView(controls, new FrameLayout.LayoutParams(-1, -2));
        }
        controls.AddView(indicator, indicatorBounds);
        controls.AddView(strip, new FrameLayout.LayoutParams(-1, -2));
        Style(() =>
        {
            surface.Background = theme.DockSurface();
            indicator.Background = theme.DockIndicator();
            controls.SetPadding(Dp(5), Dp(5), Dp(5), Dp(5));
        });

        var items = new View[Pages.Length];
        var icons = new ImageView[Pages.Length];
        var labels = new TextView[Pages.Length];
        for (int i = 0; i < Pages.Length; i++)
        {
            int index = i;
            var item = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical, Clickable = true, Focusable = true, ContentDescription = Pages[index]
            };
            item.SetGravity(GravityFlags.Center);
            item.SetMinimumHeight(Dp(46));
            var icon = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
            var label = new TextView(this)
            {
                Text = Pages[index], TextSize = 11, ImportantForAccessibility = ImportantForAccessibility.No
            };
            label.SetSingleLine(true);
            label.SetIncludeFontPadding(false);
            item.AddView(icon, Dp(20), Dp(20));
            item.AddView(label, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(2)
            });
            icons[index] = icon;
            labels[index] = label;
            items[index] = item;
            Style(() =>
            {
                item.Background = theme.DockTabBackground();
                item.SetPadding(Dp(4), Dp(5), Dp(4), Dp(5));
                ApplyTabState(index);
            });
            item.Click += (_, _) =>
            {
                if (dock.ImportantForAccessibility != ImportantForAccessibility.NoHideDescendants) SelectPage(index);
            };
            AndroidMotion.AttachPressScale(item);
            strip.AddView(item, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        }

        int? selectedX = null;
        ValueAnimator? stretching = null;
        var scheduleIndicatorUpdate = DeferLayoutUpdate(strip, UpdateIndicator);
        strip.LayoutChange += (_, _) => scheduleIndicatorUpdate();
        pageMotionCleanup.Add(() =>
        {
            AndroidMotion.Cancel(ref stretching);
            indicator.Animate()?.Cancel();
            indicator.ScaleX = indicator.ScaleY = 1f;
            if (selectedX is int x) indicator.TranslationX = x;
        });
        selectPage = SelectVisual;
        return dock;

        void ApplyTabState(int index)
        {
            bool active = selected == index;
            items[index].Selected = active;
            var foreground = theme.DockTabForeground(active);
            icons[index].SetImageDrawable(theme.DockIcon(index, foreground, active));
            labels[index].SetTextColor(foreground);
            labels[index].SetTypeface(Typeface.Default, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }

        // Moves the active tab in place so the dock and its captured backdrop stay mounted across page changes.
        void SelectVisual(int index)
        {
            if (index == selected) return;
            selected = index;
            for (int i = 0; i < items.Length; i++) ApplyTabState(i);
            var active = items[index];
            if (active.Width == 0 || active.Height == 0 || selectedX is null) return;
            indicator.Animate()?.Cancel();
            AndroidMotion.Cancel(ref stretching);
            indicator.ScaleX = indicator.ScaleY = 1f;
            indicator.TranslationY = active.Top;
            if (AndroidMotion.SystemEnabled) MoveIndicator(indicator.TranslationX, active.Left);
            else indicator.TranslationX = active.Left;
            selectedX = active.Left;
        }

        void MoveIndicator(float startX, int endX)
        {
            indicator.TranslationX = startX;
            indicator.Animate()!.TranslationX(endX)!.SetDuration(220)!
                .SetInterpolator(AndroidMotion.EmphasizedDecelerate)!.Start();
            if (!theme.IsLiquid) return;
            var animation = stretching = ValueAnimator.OfFloat(0f, 1f, 0f)!;
            animation.SetDuration(220);
            animation.SetInterpolator(AndroidMotion.StandardEase);
            animation.Update += (_, _) =>
            {
                float bend = ((Java.Lang.Float)animation.AnimatedValue!).FloatValue();
                indicator.ScaleX = 1f + .07f * bend;
                indicator.ScaleY = 1f - .04f * bend;
            };
            AndroidMotion.Start(animation, ended =>
            {
                if (ReferenceEquals(stretching, ended)) stretching = null;
            });
        }

        void UpdateIndicator()
        {
            var active = items[selected];
            if (active.Width == 0 || active.Height == 0) return;
            if (indicatorBounds.Width != active.Width || indicatorBounds.Height != active.Height)
            {
                indicatorBounds.Width = active.Width;
                indicatorBounds.Height = active.Height;
                indicator.LayoutParameters = indicatorBounds;
            }
            indicator.Alpha = 1f;
            indicator.TranslationY = active.Top;
            if (selectedX == active.Left) return;
            indicator.Animate()?.Cancel();
            if (selectedX is null && fromPage != selected && AndroidMotion.SystemEnabled)
                MoveIndicator(items[fromPage].Left, active.Left);
            else indicator.TranslationX = active.Left;
            selectedX = active.Left;
        }
    }

    private void SelectPage(int index)
    {
        if (page == index) return;
        PositionsFor(renderedLandscape)[page] = scroll.ScrollY;
        previousPage = page;
        page = index;
        if (RenderPageOnly()) previousPage = null;
        else Render(true);
    }

    private bool RenderPageOnly()
    {
        if (shell is not { } s || immersiveMode || scroll is null || !ReferenceEquals(scroll, s.Scroll) ||
            s.Landscape != IsLandscape || AppThemes.Find(runtime.Settings.UiTheme).Id != s.ThemeId ||
            pageMotionCleanup.Count < s.CleanupCount || styles.Count < s.StyleCount) return false;

        CancelLibraryReads();
        cacheLogs = null;
        pendingCacheRead = reloadCache = null;
        AndroidMotion.Reset(body);
        for (int i = s.CleanupCount; i < pageMotionCleanup.Count; i++) pageMotionCleanup[i]();
        pageMotionCleanup.RemoveRange(s.CleanupCount, pageMotionCleanup.Count - s.CleanupCount);
        foreach (var view in dialogMotion)
        {
            AndroidMotion.Reset(view);
            AndroidMotion.ResetPressScales(view);
        }
        styles.RemoveRange(s.StyleCount, styles.Count - s.StyleCount);
        refresh = tick = batchRefresh = reloadTrackList = null;
        updateBatchSourceUi = null;
        fontPackRefresh = null;
        activeOverlayPreviewLanguage = null;
        overlayEditor = null;
        lastSettings = null;

        int fromPage = previousPage ?? page;
        bool motion = AndroidMotion.SystemEnabled;
        var contentScroll = s.Scroll;
        contentScroll.RemoveAllViews();
        body = Column();
        if (s.Landscape) body.SetPadding(Dp(12), Dp(6), Dp(12), Dp(8));
        else body.SetPadding(Dp(14), Dp(4), Dp(14), Dp(10));
        contentScroll.AddView(body, -1, -2);
        contentScroll.ScrollTo(0, 0);
        if (backdropHost is { } scene) body.LayoutChange += (_, _) => scene.NotifyBackdropChanged();
        s.UpdateHeader?.Invoke(page);
        s.SelectChrome?.Invoke(page);

        switch (page)
        {
            case 0: Playback(); break;
            case 1: Library(); break;
            case 2: Preferences(selectingTheme: false); break;
        }
        refreshHeader?.Invoke();
        refresh?.Invoke();
        tick?.Invoke();
        backdropHost?.NotifyBackdropChanged();
        lastSettings = runtime.Settings;
        ScheduleActivityDeadlines();
        var current = scroll;
        int offset = PositionsFor(renderedLandscape)[page];
        if (offset != 0) current.Post(() => current.ScrollTo(0, offset));
        if (motion)
        {
            AndroidMotion.Enter(body, .7f, 1f, Math.Sign(page - fromPage) * Dp(14), 0f, 200);
            if (backdropHost is { } animatedScene)
                body.PostDelayed(() =>
                {
                    if (resumed && ReferenceEquals(backdropHost, animatedScene))
                        animatedScene.NotifyBackdropChanged();
                }, 230);
        }
        return true;
    }

    private void Refresh()
    {
        if (!resumed) return;
        if (immersiveMode)
        {
            immersiveView?.Refresh();
            ScheduleActivityDeadlines();
            return;
        }
        if (AppThemes.Find(runtime.Settings.UiTheme).Id != theme.Theme.Id)
        {
            PositionsFor(renderedLandscape)[page] = scroll.ScrollY;
            Render(animate: true, themeChange: true);
            return;
        }
        if (!ReferenceEquals(palette, runtime.Media.CurrentArtwork))
        {
            palette = runtime.Media.CurrentArtwork;
            theme.SetArtwork(palette);
            RefreshLiquidAtmosphere();
            foreach (var apply in styles) apply();
            backdropHost?.NotifyBackdropChanged();
        }
        refreshHeader?.Invoke();
        refresh?.Invoke();
        tick?.Invoke();
        lastSettings = runtime.Settings;
        ScheduleActivityDeadlines();
    }

    private void RefreshLiquidAtmosphere()
    {
        if (atmosphere is not { } drawable || backdropHost is not { } scene) return;
        var target = theme.AtmosphereColors();
        var start = drawable.Colors;
        AndroidMotion.Cancel(ref atmosphereAnimator);
        if (!AndroidMotion.SystemEnabled || start == target)
        {
            drawable.UpdateColors(target);
            if (start != target) scene.NotifyBackdropChanged(atmosphereChanged: true);
            return;
        }
        var animation = atmosphereAnimator = ValueAnimator.OfFloat(0f, 1f)!;
        animation.SetDuration(420);
        animation.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        animation.Update += (_, _) =>
        {
            drawable.UpdateColors(start.BlendTo(target, animation.AnimatedFraction));
            scene.NotifyBackdropChanged(atmosphereChanged: true);
        };
        AndroidMotion.Start(animation, ended =>
        {
            if (ReferenceEquals(atmosphereAnimator, ended)) atmosphereAnimator = null;
        });
    }

    private void CancelActivityDeadlines()
    {
        if (runtime is null) return;
        runtime.Presentation.Cancel(AndroidPresentationSlot.ImmersiveLyrics, this);
        runtime.Presentation.Cancel(AndroidPresentationSlot.ActivityProgress, this);
        runtime.Presentation.Cancel(AndroidPresentationSlot.ActivityClock, this);
    }

    private void ScheduleActivityDeadlines()
    {
        if (!resumed) { CancelActivityDeadlines(); return; }
        if (immersiveMode && immersiveView is { } view)
        {
            runtime.Presentation.Set(AndroidPresentationSlot.ImmersiveLyrics,
                runtime.NextLyricDelayMs(view.PresentedIndex, presentedPositionAvailable: view.PresentedPositionAvailable), ImmersiveDeadline);
            runtime.Presentation.Set(AndroidPresentationSlot.ActivityProgress,
                view.NeedsProgress ? runtime.NextProgressDelayMs(view.PresentedProgressPosition, checkPresented: true) : null, ProgressDeadline);
            runtime.Presentation.Set(AndroidPresentationSlot.ActivityClock,
                view.NeedsWallClock ? AndroidPresentationTiming.WallClockDelay(DateTime.Now) : null, WallClockDeadline);
        }
        else
        {
            runtime.Presentation.Cancel(AndroidPresentationSlot.ImmersiveLyrics, this);
            runtime.Presentation.Cancel(AndroidPresentationSlot.ActivityClock, this);
            runtime.Presentation.Set(AndroidPresentationSlot.ActivityProgress,
                tick is not null ? runtime.NextProgressDelayMs(presentedProgressPosition, checkPresented: true) : null, ProgressDeadline);
        }
    }

    private void OnTimelineChanged()
    {
        if (!resumed || (!immersiveMode && tick is null)) return;
        if (immersiveMode && immersiveView is { } view)
        {
            view.RefreshLyricsIfNeeded();
            if (view.NeedsProgress) view.RefreshProgress();
        }
        else tick?.Invoke();
        ScheduleActivityDeadlines();
    }

    private void ImmersiveDeadline()
    {
        if (!resumed || !immersiveMode || immersiveView is not { } view) return;
        view.RefreshLyricsIfNeeded();
        runtime.Presentation.Set(AndroidPresentationSlot.ImmersiveLyrics,
            runtime.NextLyricDelayMs(view.PresentedIndex, presentedPositionAvailable: view.PresentedPositionAvailable), ImmersiveDeadline);
    }

    private void ProgressDeadline()
    {
        if (!resumed) return;
        if (immersiveMode && immersiveView is { } view)
        {
            if (view.NeedsProgress) view.RefreshProgress();
            runtime.Presentation.Set(AndroidPresentationSlot.ActivityProgress,
                view.NeedsProgress ? runtime.NextProgressDelayMs(view.PresentedProgressPosition, checkPresented: true) : null, ProgressDeadline);
        }
        else
        {
            tick?.Invoke();
            runtime.Presentation.Set(AndroidPresentationSlot.ActivityProgress,
                tick is not null ? runtime.NextProgressDelayMs(presentedProgressPosition, checkPresented: true) : null, ProgressDeadline);
        }
    }

    private void WallClockDeadline()
    {
        if (!resumed || !immersiveMode || immersiveView is not { } view) return;
        view.RefreshWallClock();
        runtime.Presentation.Set(AndroidPresentationSlot.ActivityClock,
            view.NeedsWallClock ? AndroidPresentationTiming.WallClockDelay(DateTime.Now) : null, WallClockDeadline);
    }

    private void Playback()
    {
        bool landscape = IsLandscape;
        var (left, right) = landscape ? SplitColumns(body, .95f, 1.05f) : (body, body);
        var access = CardIn(left);
        Label(access, "请授予悬浮窗、通知使用权和通知权限", 13, muted: true);
        var authorize = Button(access, "授予权限", GrantNextPermission);
        var hero = CardIn(left, raised: true);
        if (!landscape)
        {
            access.SetPadding(Dp(13), Dp(8), Dp(13), Dp(8));
            SetButtonHeight(authorize, 40);
            hero.SetPadding(Dp(13), Dp(8), Dp(13), Dp(8));
        }
        var metadata = Row(hero);
        metadata.SetGravity(GravityFlags.CenterVertical);
        var artBox = new FrameLayout(this) { ClipToOutline = true };
        Style(() =>
        {
            artBox.Background = theme.Shape(theme.Accent, theme.MediaCorner);
            artBox.Foreground = theme.ArtworkFrameForeground();
        });
        int artSize = Dp(landscape ? 84 : 82);
        metadata.AddView(artBox, artSize, artSize);
        var note = new TextView(this) { Text = "♪", TextSize = 32, Gravity = GravityFlags.Center };
        note.SetTextColor(Color.ParseColor(theme.Theme.AccentText));
        artBox.AddView(note, -1, -1);
        var artwork = new ImageView(this) { ContentDescription = "专辑封面" };
        artwork.SetScaleType(ImageView.ScaleType.CenterCrop);
        artBox.AddView(artwork, -1, -1);
        var oldArtwork = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        oldArtwork.SetScaleType(ImageView.ScaleType.CenterCrop);
        artBox.AddView(oldArtwork, -1, -1);
        var artworkFade = new AndroidMotion.ArtworkFade(artwork, oldArtwork);
        Bitmap? displayed = null;
        bool hasArtworkBinding = false;
        bool? artworkPlaying = null;
        var details = Column();
        details.SetPadding(Dp(12), 0, 0, 0);
        metadata.AddView(details, new LinearLayout.LayoutParams(0, -2, 1));
        var title = Label(details, "", 19, title: true);
        var artist = Label(details, "", 13.5f, muted: true);
        var match = Badge(details);
        var progress = Progress(hero, 4);
        ValueAnimator? progressAnimator = null, iconAnimator = null;
        AndroidThemeRenderer.TransportGlyph? pulsingIcon = null;
        Track? progressTrack = null;
        int lastProgress = -1;
        bool hasPlaybackBinding = false;
        var times = Row(hero);
        var elapsed = Label(times, "", 12, muted: true);
        elapsed.FontFeatureSettings = "tnum";
        elapsed.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1);
        var total = Label(times, "", 12, muted: true);
        total.FontFeatureSettings = "tnum";
        total.Gravity = GravityFlags.End;
        total.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1);
        var transport = Row(hero);
        string PlaybackAction() => runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play";
        var previous = TransportButton(transport, "上一首", () => "previous", () => Control("previous"));
        var play = TransportButton(transport, "播放", PlaybackAction, () => Control(PlaybackAction()),
            primary: true, beforeReplace: ResetPulse);
        var next = TransportButton(transport, "下一首", () => "next", () => Control("next"));

        var immersiveEntrances = Row(hero);
        Button(immersiveEntrances, "竖屏沉浸歌词",
            () => EnterImmersiveMode(forcedLandscape: false, forcedPortrait: true), tone: ButtonTone.Tonal);
        Button(immersiveEntrances, "横屏沉浸歌词",
            () => EnterImmersiveMode(forcedLandscape: true), tone: ButtonTone.Tonal);

        var stage = CardIn(right);
        var songOffset = ValueHeading(stage, "本曲偏移", 13, heading: true);
        var (resetSongOffset, offsetSteps) = OffsetControls(stage, global: false);
        var syncInfo = Label(stage, "", 12, muted: true);

        var quick = CardIn(left);
        Label(quick, "悬浮控制", 11, muted: true, title: true).AccessibilityHeading = true;
        var first = Row(quick);
        var service = Button(first, "", ToggleService, selected: () => runtime.OverlayRunning);
        var visible = Button(first, "", () => runtime.UpdateSettings(s => s with { OverlayVisible = !s.OverlayVisible }),
            selected: () => runtime.Settings.OverlayVisible);
        var locked = Button(first, "", () => runtime.UpdateSettings(s => s with { OverlayLocked = !s.OverlayLocked }),
            selected: () => runtime.Settings.OverlayLocked);
        Divider(quick, landscape ? 5 : 4);
        Label(quick, "歌词显示", 11, muted: true, title: true).AccessibilityHeading = true;
        var second = Row(quick);
        var center = Button(second, "居中对齐", () => runtime.UpdateSettings(s => s with { OverlayCenterMode = !s.OverlayCenterMode }),
            selected: () => runtime.Settings.OverlayCenterMode);
        var translated = Button(second, "中文译文", () => runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }),
            selected: () => runtime.Settings.ShowChineseTranslation);
        var scripts = SegmentTrack(quick);
        bool? showScripts = null;
        string[] ids = ["original", "simplified", "traditional"], names = ["原文", "简体", "繁體"];
        var scriptButtons = ids.Select((id, i) => SegmentButton(scripts, names[i], () => runtime.UpdateSettings(s => s with { ChineseScript = id }),
            selected: () => runtime.Settings.ChineseScript == id)).ToArray();
        Divider(quick, landscape ? 5 : 4);
        Label(quick, "常用工具", 11, muted: true, title: true).AccessibilityHeading = true;
        var refreshAlbumControls = PlaybackAlbumControls(quick);
        var manualRow = Row(quick);
        var manualSearch = Button(manualRow, "手动搜词", () =>
        {
            if (runtime.CurrentTrack is { } current) OpenManualLyricsDialog(current);
        });
        var manualTranslation = Button(manualRow, "手动搜译文", () =>
        {
            if (runtime.CurrentTrack is { } current) OpenManualTranslationDialog(current);
        });
        var prefetchAlbum = Button(manualRow, "预缓存本专辑", StartAlbumPrefetch);
        pageMotionCleanup.Add(() =>
        {
            artworkFade.Dispose();
            AndroidMotion.Reset(artBox);
            SetFadedVisibility(scripts, showScripts == true, 180, animate: false);
            ResetPulse();
            AndroidMotion.Cancel(ref progressAnimator);
            displayed = null;
            hasArtworkBinding = hasPlaybackBinding = false;
            artworkPlaying = null;
            lastProgress = -1;
        });
        refresh = () =>
        {
            Show(access, !HasAllPermissions());
            var s = runtime.Settings;
            bool canAdjustSongOffset = runtime.CanAdjustSongOffset;
            string globalOffset = Math.Abs(runtime.GlobalOffsetMs) >= 1
                ? $"全局 {AndroidAppRuntime.FormatOffsetSeconds(runtime.GlobalOffsetMs)}" : "";
            Set(songOffset, AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.SongOffsetMs));
            Set(syncInfo, canAdjustSongOffset
                ? (globalOffset.Length > 0 ? globalOffset : "负值提前 · 正值延后")
                : "当前曲目暂不支持同步调整" + (globalOffset.Length > 0 ? $"（{globalOffset}）" : ""));
            foreach (var step in offsetSteps) Enable(step, canAdjustSongOffset);
            Select(resetSongOffset, canAdjustSongOffset && Math.Abs(runtime.SongOffsetMs) >= 1, ButtonTone.Segment);
            Enable(resetSongOffset, canAdjustSongOffset && Math.Abs(runtime.SongOffsetMs) >= 1);
            var media = runtime.Media.Latest;
            var track = media?.Track;
            Set(title, track?.Title ?? "等待播放");
            Set(artist, track is null ? "" : string.Join(" · ", new[] { track.Artist, track.Album }.Where(value => value.Length != 0)));
            Set(match, runtime.MatchSource ?? runtime.Media.PackageName ?? "尚无媒体会话");
            bool motion = AndroidMotion.SystemEnabled;
            if (!hasArtworkBinding || !ReferenceEquals(displayed, runtime.Media.CurrentArtwork))
            {
                displayed = runtime.Media.CurrentArtwork;
                artworkFade.Show(displayed, hasArtworkBinding && motion, 300);
                hasArtworkBinding = true;
            }
            Show(note, displayed is null);
            bool playing = media?.Status == PlayState.Playing;
            if (artworkPlaying != playing || !motion)
            {
                float scale = playing ? 1f : .95f;
                if (artworkPlaying is not null && motion) AndroidMotion.AnimateScale(artBox, scale, 280);
                else
                {
                    AndroidMotion.Reset(artBox);
                    artBox.ScaleX = artBox.ScaleY = scale;
                }
                artworkPlaying = playing;
            }
            Enable(previous, media?.CanPrevious == true);
            Enable(play, media?.Status == PlayState.Playing ? media.CanPause : media?.CanPlay == true);
            Enable(next, media?.CanNext == true);
            refreshAlbumControls();
            Enable(manualSearch, track is not null);
            Enable(manualTranslation, track is not null);
            RefreshAlbumButton();
            string playLabel = media?.Status == PlayState.Playing ? "暂停" : "播放";
            if (play.ContentDescription != playLabel)
            {
                play.ContentDescription = playLabel;
                ResetPulse();
                var icon = SetTransportIcon(play, PlaybackAction(), primary: true);
                if (motion && hasPlaybackBinding && play.Enabled)
                {
                    pulsingIcon = icon;
                    icon.SetPulse(0f);
                    var pulse = iconAnimator = ValueAnimator.OfFloat(0f, 1f)!;
                    pulse.SetDuration(180);
                    pulse.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
                    pulse.Update += (_, _) => icon.SetPulse(pulse.AnimatedFraction);
                    AndroidMotion.Start(pulse, ended =>
                    {
                        if (!ReferenceEquals(iconAnimator, ended)) return;
                        iconAnimator = null;
                        pulsingIcon = null;
                    });
                }
            }
            else if (!motion || !play.Enabled) ResetPulse();
            Set(service, runtime.OverlayRunning ? "停止悬浮" : "启动悬浮");
            Set(visible, s.OverlayVisible ? "隐藏悬浮" : "显示悬浮");
            Set(locked, s.OverlayLocked ? "解锁" : "锁定");
            Select(service, runtime.OverlayRunning);
            Select(visible, s.OverlayVisible);
            Select(locked, s.OverlayLocked);
            Select(center, s.OverlayCenterMode);
            Select(translated, s.ShowChineseTranslation);
            center.ContentDescription = s.OverlayCenterMode ? "居中已开启" : "自由位置";
            translated.ContentDescription = s.ShowChineseTranslation ? "中文译文已开启" : "开启中文译文";
            bool chinese = runtime.HasChineseOriginal || s.ShowChineseTranslation;
            if (showScripts != chinese || !motion)
            {
                SetFadedVisibility(scripts, chinese, 180, animate: motion && showScripts.HasValue);
                showScripts = chinese;
            }
            foreach (var button in scriptButtons) button.Enabled = chinese;
            for (int i = 0; i < ids.Length; i++) Select(scriptButtons[i], s.ChineseScript == ids[i], ButtonTone.Segment);
        };
        batchRefresh = RefreshAlbumButton;

        void RefreshAlbumButton() => Enable(prefetchAlbum,
            AndroidBatchPrefetchController.HasValidAlbum(runtime.Media.Latest?.Track) && !runtime.Batch.IsRunning);

        void ResetPulse()
        {
            AndroidMotion.Cancel(ref iconAnimator);
            pulsingIcon?.SetPulse(1f);
            pulsingIcon = null;
        }

        tick = () =>
        {
            var frame = runtime.ProgressFrame();
            var duration = frame.Track?.DurationMs;
            bool newTrack = progressTrack != frame.Track;
            bool playing = frame.State == PlayState.Playing;
            int target = AndroidPresentationTiming.ProgressValue(frame.Position, duration, progress.Max);
            bool forceSnap = newTrack || !playing || !AndroidMotion.SystemEnabled || !progress.IsShown || lastProgress < 0 || target < lastProgress;
            AndroidMotion.AnimateTimelineProgress(progress, frame.Position, duration, frame.Rate,
                runtime.NextProgressDelayMs(frame.Position, checkPresented: true), forceSnap, ref progressAnimator, completed: ended =>
                {
                    if (ReferenceEquals(progressAnimator, ended)) progressAnimator = null;
                });
            lastProgress = target;
            presentedProgressPosition = frame.Position;
            progressTrack = frame.Track;
            Set(elapsed, Time(frame.Position));
            Set(total, Time(duration));
            hasPlaybackBinding = true;
        };
    }

    private void Library()
    {
        var (left, right) = IsLandscape ? SplitColumns(body) : (body, body);
        var importer = CardIn(left, "从桌面端导入歌词");
        Label(importer, "支持个人资料 ZIP、lyrics.db 和 translations.db。", 13, muted: true);
        var choose = Button(importer, "选择桌面端备份或数据库", () => Choose(DesktopDocument), primary: true);
        var input = Input(importer, "备份目录或数据库路径", desktopPath, value => desktopPath = value);
        var import = Button(importer, "按路径导入", () => ImportDesktop(desktopPath));
        var result = Label(importer, "", 13, muted: true);

        var refreshAlbumList = LibraryAlbumControls(left);
        var batch = CardIn(right, "批量获取歌词");
        var first = Row(batch);
        var second = Row(batch);
        var sourcePreview = Label(batch, "", 12, muted: true);
        string[] sourceNames = ["播放历史", "当前专辑", "本机音频", "JSON", "Library.musicdb"];
        var buttons = new Button[Sources.Length];
        var files = Column();
        Track? previewAlbumTrack = null;
        EditText path = null!;
        for (int i = 0; i < Sources.Length; i++)
        {
            int index = i;
            buttons[i] = Button(i < 3 ? first : second, sourceNames[i], () =>
            {
                source = index;
                UpdateSource();
            }, selected: () => source == index);
            SetButtonHeight(buttons[i], 36);
            buttons[i].SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
            buttons[i].TextSize = 12;
        }
        batch.AddView(files, -1, -2);
        path = Input(files, "", batchPath, value =>
        {
            batchPath = value;
            RefreshSourcePreview();
        });
        Button(files, "选择清单文件", () => Choose(BatchDocument));
        updateBatchSourceUi = UpdateSource;
        UpdateSource();
        var wifiToggle = Toggle(batch, "仅 Wi-Fi 下获取", s => s.BatchWifiOnly, (s, v) => s with { BatchWifiOnly = v });
        var translationToggle = Toggle(batch, "同时缓存社区中文译文", s => s.BatchPrefetchTranslations,
            (s, v) => s with { BatchPrefetchTranslations = v });
        Label(batch, "单次获取上限", 13, muted: true);
        var limits = SegmentTrack(batch);
        int[] caps = [0, 50, 150];
        var capButtons = caps.Select(cap => SegmentButton(limits, cap == 0 ? "不限" : $"{cap} 首",
            () => runtime.UpdateSettings(s => s with { BatchMaxPerRun = cap }),
            selected: () => runtime.Settings.BatchMaxPerRun == cap)).ToArray();
        var actions = Row(batch);
        var start = Button(actions, "开始获取", StartBatch, primary: true);
        var pause = Button(actions, "暂停", runtime.Batch.Pause);
        var resetRetries = Button(batch, "清除失败冷却", () => _ = runtime.Batch.ResetRetriesAsync(), tone: ButtonTone.Ghost);
        var progress = Progress(batch);
        var countsTop = Row(batch);
        var countsBottom = Row(batch);
        string[] countLabels = ["总计", "动态", "纯音乐", "待处理", "待补齐", "重试"];
        var counters = countLabels.Select((name, i) => StatTile(i < 3 ? countsTop : countsBottom, name)).ToArray();
        var status = Label(batch, "", 13, muted: true);

        var detailCard = CardIn(right, "曲目明细与补齐");
        var filters = SegmentTrack(detailCard);
        bool listScrollToTop = false;
        var listSummary = Label(detailCard, "", 12, muted: true);
        var emptyState = Label(detailCard, "", 13, muted: true);
        emptyState.Gravity = GravityFlags.Center;
        emptyState.SetMinHeight(Dp(64));
        Show(emptyState, false);
        var listScroll = new MaxHeightDetailScrollView(this, Dp(260));
        var listBody = Column();
        pageMotionCleanup.Add(() => AndroidMotion.Reset(listBody));
        detailCard.AddView(listScroll, -1, -2);
        listScroll.AddView(listBody, -1, -2);
        var rowStyles = new List<Action>();
        Style(() => { foreach (var apply in rowStyles) apply(); });
        var trackListProgress = () =>
        {
            var p = runtime.Batch.Progress;
            return (p.Running, p.Total, p.Synced, p.Instrumental, p.Manual, p.Unavailable, p.Errors, p.Pending,
                runtime.Batch.LibraryRevision, runtime.LastImportStatus);
        };
        var listedProgress = trackListProgress();
        var previewedProgress = listedProgress;
        var cachedProgress = listedProgress;
        IReadOnlyList<AndroidLibraryTrackRow>? renderedRows = null;
        string? renderedFilter = null;
        string[] filterNames = ["待补齐", "重试", "动态", "纯音乐", "全部"];
        var filterButtons = new Button[filterNames.Length];
        for (int i = 0; i < filterNames.Length; i++)
        {
            int index = i;
            filterButtons[i] = SegmentButton(filters, filterNames[i], () =>
            {
                libraryFilter = index;
                UpdateFilterButtons();
                listScrollToTop = true;
                rowStyles.Clear();
                listBody.RemoveAllViews();
                renderedRows = null;
                RefreshTrackList();
            }, selected: () => libraryFilter == index, compact: true);
        }
        reloadTrackList = RefreshTrackList;

        var cache = CardIn(left, "本地缓存与日志");
        var summary = Label(cache, "", 14);
        var logScroll = new ScrollView(this) { NestedScrollingEnabled = true, ClipToOutline = true };
        ConfigureLogScroll(logScroll, trackTheme: true);
        cache.AddView(logScroll, new LinearLayout.LayoutParams(-1, Dp(148)) { TopMargin = Dp(4), BottomMargin = Dp(4) });
        var logBody = Column();
        logScroll.AddView(logBody, -1, -2);
        var logs = cacheLogs = Label(logBody, "", 12, muted: true);
        logs.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        logScroll.Touch += (_, args) =>
        {
            bool active = args.Event?.ActionMasked is not (MotionEventActions.Up or MotionEventActions.Cancel);
            logScroll.Parent?.RequestDisallowInterceptTouchEvent(active);
            args.Handled = false;
        };
        var logActions = Row(cache);
        Button(logActions, "查看完整日志", OpenLogViewerDialog);
        Button(logActions, "导出诊断日志", StartExportDiagnostics);
        reloadCache = () => ReadCache(true);

        refresh = () =>
        {
            refreshAlbumList();
            wifiToggle();
            translationToggle();
            RefreshCaps();
            Enable(choose, !runtime.Importing);
            Enable(import, !runtime.Importing);
            if (input.Text != desktopPath) input.Text = desktopPath;
            if (path.Text != batchPath) path.Text = batchPath;
            if (result.Text != runtime.LastImportStatus)
            {
                result.Text = runtime.LastImportStatus;
                ReadCache(true);
            }
            if (Sources[source] is "album" or "history" && previewAlbumTrack != runtime.Media.Latest?.Track) RefreshSourcePreview();
            if (listedProgress != trackListProgress()) RefreshTrackList();
        };
        batchRefresh = () =>
        {
            var p = runtime.Batch.Progress;
            bool running = runtime.Batch.IsRunning;
            Enable(start, !running);
            Enable(pause, running);
            Enable(resetRetries, !running && (p.Unavailable > 0 || p.Errors > 0));
            progress.Progress = p.Total == 0 ? 0 : (int)(1000L * (p.Total - p.Pending) / p.Total);
            int[] values = [p.Total, p.Synced, p.Instrumental, p.Pending, p.Unavailable, p.Errors];
            for (int i = 0; i < values.Length; i++) Set(counters[i], values[i].ToString());
            Set(status, p.Manual > 0 ? $"{p.Message}（含手动保留 {p.Manual} 首）" : p.Message);
            RefreshCaps();
            var currentProgress = trackListProgress();
            if (previewedProgress != currentProgress)
            {
                previewedProgress = currentProgress;
                RefreshSourcePreview();
            }
            bool progressChanged = cachedProgress != currentProgress;
            cachedProgress = currentProgress;
            ReadCache(force: (!running && progressChanged) || string.IsNullOrEmpty(summary.Text));
            if (listedProgress != trackListProgress()) RefreshTrackList();
        };
        batchRefresh();
        if (listCts is null) RefreshTrackList();

        void UpdateFilterButtons()
        {
            for (int i = 0; i < filterButtons.Length; i++) Select(filterButtons[i], i == libraryFilter, ButtonTone.Segment);
        }

        async void RefreshTrackList()
        {
            if (!resumed) return;
            listedProgress = trackListProgress();
            listCts?.Cancel();
            var request = listCts = new();
            var token = request.Token;
            string filter = LibraryFilterKeys[libraryFilter];
            if (listScrollToTop || string.IsNullOrEmpty(listSummary.Text))
            {
                Show(listSummary, true);
                Show(emptyState, false);
                Set(listSummary, "正在读取曲目…");
            }
            try
            {
                await Task.Delay(120, token);
                var (rows, total) = await runtime.Batch.LoadLibraryTracksAsync(filter, token);
                if (!resumed || IsDestroyed || listCts != request) return;
                bool initial = renderedRows is null || renderedFilter != filter;
                if (initial)
                {
                    AndroidMotion.Reset(listBody);
                    rowStyles.Clear();
                    listBody.RemoveAllViews();
                }
                var prior = initial ? Array.Empty<AndroidLibraryTrackRow>() : renderedRows!;
                foreach (var change in OrderedRowChanges.Plan(prior, rows))
                {
                    switch (change.Kind)
                    {
                        case OrderedRowChangeKind.Remove:
                            listBody.RemoveViewAt(change.Index);
                            rowStyles.RemoveAt(change.Index);
                            break;
                        case OrderedRowChangeKind.Insert:
                            AddTrackRow(rows[change.Index], change.Index);
                            break;
                        case OrderedRowChangeKind.Move:
                            var card = listBody.GetChildAt(change.From)!;
                            var apply = rowStyles[change.From];
                            listBody.RemoveViewAt(change.From);
                            rowStyles.RemoveAt(change.From);
                            listBody.AddView(card, change.Index);
                            rowStyles.Insert(change.Index, apply);
                            break;
                    }
                }
                renderedRows = rows.ToArray();
                renderedFilter = filter;
                bool hasRows = rows.Count > 0;
                Show(emptyState, !hasRows);
                Show(listScroll, hasRows);
                Show(listSummary, hasRows);
                if (!hasRows)
                {
                    Set(emptyState, runtime.Batch.Progress.Total == 0 ? "请先运行批量获取" : "当前筛选暂无曲目");
                }
                else
                {
                    Set(listSummary, total > rows.Count ? $"共 {total} 首，显示前 {rows.Count} 首" : $"共 {total} 首");
                    if (initial && AndroidMotion.SystemEnabled) AndroidMotion.Enter(listBody, .78f, .995f, 0f, 0f, 150);
                }
                if (listScrollToTop) listScroll.ScrollTo(0, 0);
                listScrollToTop = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (listCts == request) listCts = null;
                request.Dispose();
            }
        }

        void AddTrackRow(AndroidLibraryTrackRow row, int index)
        {
            var card = DetailFrame(listBody);
            if (index != listBody.ChildCount - 1)
            {
                listBody.RemoveView(card);
                listBody.AddView(card, index);
            }
            Label(card, row.Track.Title, 14).SetTypeface(null, TypefaceStyle.Bold);
            var metadata = new[] { StatusLabel(row), row.Track.Artist, row.Track.Album };
            Label(card, string.Join(" · ", metadata.Where(s => s.Length > 0)), 13, muted: true);
            if (!string.IsNullOrWhiteSpace(row.Detail)) Label(card, row.Detail, 12, muted: true);
            var edit = Row(card);
            var search = CompactButton(edit, "手动搜词", () => OpenManualLyricsDialog(row.Track, row.Manual), trackTheme: false);
            var translation = CompactButton(edit, "手动搜译文", () => OpenManualTranslationDialog(row.Track), trackTheme: false);
            Button action = null!;
            action = CompactButton(edit, row.Manual ? "恢复自动" : "标记纯音乐", async () =>
            {
                Enable(action, false);
                Enable(search, false);
                Enable(translation, false);
                try
                {
                    if (row.Manual) await runtime.RestoreAutomaticLyricsAsync(row.Track);
                    else await runtime.MarkManualInstrumentalAsync(row.Track);
                    if (!IsDestroyed) ToastText(row.Manual ? "已恢复自动匹配" : "已标记为纯音乐");
                }
                catch (Exception e) when (IsManualWriteFailure(e))
                {
                    ReportManualWriteFailure(e);
                }
                finally
                {
                    if (!IsDestroyed)
                    {
                        Enable(action, true);
                        Enable(search, true);
                        Enable(translation, true);
                    }
                }
            }, trackTheme: false);
            void ApplyStyle()
            {
                card.Background = theme.Shape(theme.DetailSurface, theme.InputCorner);
                theme.StyleButton(search, ButtonTone.Ghost);
                theme.StyleButton(translation, ButtonTone.Ghost);
                theme.StyleButton(action, ButtonTone.Ghost);
            }
            rowStyles.Insert(index, ApplyStyle);
            ApplyStyle();
        }

        void UpdateSource()
        {
            Show(files, Sources[source] is "json" or "musicdb");
            path.Hint = Sources[source] == "musicdb" ? "Library.musicdb 路径" : "JSON 清单路径";
            for (int i = 0; i < buttons.Length; i++) Select(buttons[i], i == source);
            Set(sourcePreview, "");
            RefreshSourcePreview();
        }

        void RefreshCaps()
        {
            for (int i = 0; i < caps.Length; i++) Select(capButtons[i], runtime.Settings.BatchMaxPerRun == caps[i], ButtonTone.Segment);
        }

        async void RefreshSourcePreview()
        {
            if (!resumed) return;
            if (Sources[source] is "album" or "history") previewAlbumTrack = runtime.Media.Latest?.Track;
            CancelSourcePreview();
            var preview = previewCts = new();
            try
            {
                await Task.Delay(180, preview.Token);
                var text = await runtime.Batch.PreviewSourceAsync(Sources[source], batchPath.Trim(), preview.Token);
                if (resumed && !IsDestroyed && previewCts == preview) Set(sourcePreview, text);
            }
            catch (System.OperationCanceledException) when (preview.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or Java.Lang.RuntimeException)
            {
                if (resumed && !IsDestroyed && previewCts == preview) Set(sourcePreview, "暂时无法读取来源");
                runtime.Log.Warn("AndroidBatch", "Could not preview the batch source.", e);
            }
            finally
            {
                if (previewCts == preview) previewCts = null;
                preview.Dispose();
            }
        }

        void ReadCache(bool force = false)
        {
            if (cacheReadRunning)
            {
                if (force) pendingCacheRead = () => ReadCache(true);
                return;
            }
            long now = System.Environment.TickCount64;
            if (!force && now - lastCacheReadTicks < 2000) return;
            cacheReadRunning = true;
            lastCacheReadTicks = now;
            var expectedLog = logs;
            _ = Task.Run(() =>
            {
                string? countsText = null, logText = null;
                try
                {
                    var (tracks, docs, translations) = runtime.GetCacheSummary();
                    countsText = $"曲目 {tracks} · 歌词文档 {docs} · 中文译文 {translations}";
                }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException) { }
                try
                {
                    var (lines, _, _) = runtime.Log.ReadFilteredLines(maxLines: 12, maxReadBytes: 8192);
                    logText = lines.Count == 0 ? "暂无日志" : string.Join("\n", lines);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                finally
                {
                    handler.Post(() =>
                    {
                        try
                        {
                            if (resumed && !IsDestroyed && cacheLogs == expectedLog)
                            {
                                if (countsText is not null || string.IsNullOrEmpty(summary.Text))
                                    Set(summary, countsText ?? "暂时无法读取缓存统计");
                                if (logText is not null || string.IsNullOrEmpty(logs.Text))
                                    Set(logs, logText ?? "暂无日志");
                            }
                        }
                        finally
                        {
                            cacheReadRunning = false;
                            var nextRead = pendingCacheRead;
                            pendingCacheRead = null;
                            if (resumed && !IsDestroyed) nextRead?.Invoke();
                        }
                    });
                }
            });
        }
    }

    private void CancelSourcePreview()
    {
        var preview = previewCts;
        previewCts = null;
        preview?.Cancel();
    }

    private void CancelLibraryReads()
    {
        CancelSourcePreview();
        var list = listCts;
        listCts = null;
        list?.Cancel();
    }

    private static string StatusLabel(AndroidLibraryTrackRow row) => row switch
    {
        { Manual: true, Instrumental: true } => "手动纯音乐",
        { Manual: true, Plain: true } => "手动静态歌词",
        { Manual: true } => "手动同步歌词",
        { LyricsKind: "Instrumental" } => "纯音乐",
        { State: "Cached" } => "已缓存动态歌词",
        { State: "Error" } => "获取失败",
        { State: "Missing" } => "未找到歌词",
        { State: "Incomplete", Plain: true } => "仅静态歌词",
        { State: "Incomplete" } => "待补齐",
        { State: "Manual" } => "手动保留",
        _ => "待处理"
    };

    private void OpenManualLyricsDialog(Track target, bool? isManual = null, ManualLyricsRestore? restore = null)
    {
        if (restore is not null && !SamePickerTrack(target, restore.Target)) return;
        albumApplyConfirmDialog?.Dismiss();
        manualLyricsDialog?.Dismiss();
        var content = Column();
        content.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        content.FocusableInTouchMode = true;
        Label(content, "手动搜词", 18, title: true).AccessibilityHeading = true;
        Label(content, $"{target.Title} · {target.Artist}", 12, muted: true);
        AlbumPreferenceBar(content, runtime.GetAlbumSourcePreference(target));
        var titleInput = Input(content, "歌名", restore?.Query ?? target.Title, trackTheme: false);
        var artistInput = Input(content, "歌手 / 关键词", restore?.Artist ?? target.Artist, trackTheme: false);
        string selectedSource = restore?.SourceFilter ?? "all", selectedLabel = restore?.SourceLabel ?? "全部来源";
        var sourceButton = Button(Row(content), selectedLabel, null, trackTheme: false);
        var sources = Column();
        content.AddView(sources, -1, -2);
        Show(sources, false);
        var actions = Row(content);
        var search = Button(actions, "搜索", null, tone: ButtonTone.Tonal, trackTheme: false);
        var instrumental = Button(actions, "标记纯音乐", null, trackTheme: false);
        var restoreButton = (isManual ?? IsCurrentTrackManualMatch(target))
            ? Button(actions, "恢复自动", null, trackTheme: false) : null;
        var searchStatus = Label(content, "", 12, muted: true);
        var candidates = Column();
        var candidateScroll = new MaxHeightDetailScrollView(this, Math.Min(Dp(300), Resources!.DisplayMetrics!.HeightPixels / 2));
        content.AddView(candidateScroll, ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        candidateScroll.AddView(candidates, -1, -2);
        Show(candidateScroll, false);
        var dialogScroll = new ScrollView(this) { FillViewport = true };
        dialogScroll.AddView(content, -1, -2);
        using var builder = CreateDialogBuilder();
        var dialog = manualLyricsDialog = builder.SetView(dialogScroll)!.Create()!;
        CancellationTokenSource? searchCts = null;
        (string Title, string Artist, string Source)? activeSearchKey = null;
        bool dismissed = false, saving = false;
        activePickerKind = ActivePickerKind.ManualLyrics;
        activePickerCapture = () => saving || dismissed || !dialog.IsShowing ? null :
            new ManualLyricsRestore(target, titleInput.Text ?? "", selectedSource, selectedLabel)
            { Artist = artistInput.Text ?? "", IsManual = isManual };
        search.Click += (_, _) => _ = RunSearch(titleInput.Text, artistInput.Text);
        sourceButton.Click += (_, _) => Show(sources, sources.Visibility != ViewStates.Visible);
        foreach (var (id, label) in new[] { ("all", "全部来源"), ("NetEase", "网易云音乐"), ("QqMusic", "QQ 音乐"),
            ("LRCLIB", "LRCLIB"), ("Amll", "AMLL TTML") })
        {
            Button(Row(sources), label, () =>
            {
                if (dismissed || saving) return;
                selectedSource = id;
                selectedLabel = label;
                Set(sourceButton, label);
                Show(sources, false);
                _ = RunSearch(titleInput.Text, artistInput.Text);
            }, trackTheme: false);
        }
        instrumental.Click += (_, _) => _ = Save(() => runtime.MarkManualInstrumentalAsync(target), "已标记为纯音乐");
        if (restoreButton is not null)
            restoreButton.Click += (_, _) => _ = Save(() => runtime.RestoreAutomaticLyricsAsync(target), "已恢复自动匹配");
        dialog.DismissEvent += (_, _) =>
        {
            dismissed = true;
            CancelSearch();
            if (manualLyricsDialog == dialog)
            {
                albumApplyConfirmDialog?.Dismiss();
                ClearPicker(ActivePickerKind.ManualLyrics);
                manualLyricsDialog = null;
            }
            dialog.Dispose();
        };
        ShowDialog(dialog, hasInput: true);
        content.RequestFocus();
        _ = RunSearch(titleInput.Text, artistInput.Text);

        async Task RunSearch(string? title, string? artist)
        {
            if (saving || dismissed) return;
            var key = (Title: title?.Trim() ?? "", Artist: artist?.Trim() ?? "", Source: selectedSource);
            if (searchCts is not null && activeSearchKey == key) return;
            CancelSearch();
            activeSearchKey = key;
            Show(candidateScroll, false);
            candidates.RemoveAllViews();
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
            {
                Set(searchStatus, "请输入歌名或关键词");
                return;
            }

            var request = searchCts = new();
            var token = request.Token;
            Set(searchStatus, selectedSource == "all" ? "正在搜索歌词来源…" : $"正在搜索 {selectedLabel}…");
            try
            {
                var query = target with { Title = title?.Trim() ?? "", Artist = artist?.Trim() ?? "" };
                var result = await runtime.SearchManualLyricsAsync(query, token, target, selectedSource == "all" ? null : selectedSource);
                if (dismissed || IsDestroyed || searchCts != request) return;
                string count = result.Count == 0 ? "未找到候选歌词" : $"找到 {result.Count} 项 · 点击候选可锁定歌词";
                string unavailable = string.Join(" · ", result.UnavailableSources);
                Set(searchStatus, unavailable.Length == 0 ? count : $"{count}\n{unavailable}");
                foreach (var candidate in result) AddCandidate(candidate);
                Show(candidateScroll, result.Count > 0);
                candidateScroll.ScrollTo(0, 0);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                runtime.Log.Warn("AndroidLyrics", "Manual lyric search failed.", e);
                if (!dismissed && !IsDestroyed && searchCts == request) Set(searchStatus, "暂时无法搜索歌词，请重试");
            }
            finally
            {
                if (searchCts == request)
                {
                    searchCts = null;
                    request.Dispose();
                }
            }
        }

        void AddCandidate(LyricsCandidate candidate)
        {
            var card = DetailFrame(candidates);
            string heading = $"{candidate.Track.Title} · {candidate.Track.Artist}";
            string kind = candidate.Instrumental ? "纯音乐" : string.IsNullOrWhiteSpace(candidate.SyncedLyrics) ? "静态歌词" : "同步歌词";
            string badge = $"{kind} · {Time(candidate.Track.DurationMs)} · {candidate.SourceLabel}";
            Label(card, heading, 14).SetTypeface(null, TypefaceStyle.Bold);
            Label(card, badge, 12, muted: true);
            string preview = string.Join("\n", candidate.Content.Split('\n')
                .Select(line => System.Text.RegularExpressions.Regex.Replace(line, @"^\s*(?:\[\d+:\d{2}(?:[.:]\d+)?\]\s*)+", "").Trim())
                .Where(line => line.Length > 0).Take(2));
            if (preview.Length > 0) Label(card, preview, 13);
            card.Background = theme.RowBackground();
            var buttons = Row(card);
            CompactButton(buttons, "锁定此歌词", () => _ = Save(() => runtime.ApplyManualCandidateAsync(target, candidate),
                "已手动锁定歌词"), trackTheme:false, tone:ButtonTone.Tonal);
            if (!string.IsNullOrWhiteSpace(target.Album) && !candidate.Instrumental &&
                AlbumSourceInfo.TryFromLyricsCandidate(candidate, out var albumSource))
                CompactButton(buttons, "应用到整张专辑", () =>
                {
                    if (!saving && !dismissed) ConfirmAlbumLyrics(target,candidate,albumSource);
                }, trackTheme:false);
        }

        async Task Save(Func<Task> update, string success)
        {
            if (saving || dismissed) return;
            saving = true;
            CancelSearch();
            Enable(search, false);
            Show(sources, false);
            Enable(sourceButton, false);
            Enable(instrumental, false);
            if (restoreButton is not null) Enable(restoreButton, false);
            Set(searchStatus, "正在保存…");
            try
            {
                await update();
                if (!IsDestroyed) ToastText(success);
                if (!dismissed) dialog.Dismiss();
            }
            catch (Exception e) when (IsManualWriteFailure(e))
            {
                ReportManualWriteFailure(e);
                if (dismissed || IsDestroyed) return;
                Set(searchStatus, "无法保存歌词设置，请重试");
                Enable(search, true);
                Enable(sourceButton, true);
                Enable(instrumental, true);
                if (restoreButton is not null) Enable(restoreButton, true);
                saving = false;
            }
        }

        void CancelSearch()
        {
            var request = searchCts;
            searchCts = null;
            request?.Cancel();
            request?.Dispose();
        }
    }

    private bool IsCurrentTrackManualMatch(Track target) => runtime.CurrentTrackIsManual && runtime.CurrentTrack is { } current &&
        TrackMetadata.FromAppleSession(current).Fingerprint == TrackMetadata.FromAppleSession(target).Fingerprint;

    private static bool IsManualWriteFailure(Exception e) => e is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException;

    private void ReportManualWriteFailure(Exception e)
    {
        runtime.Log.Warn("AndroidLyrics", "Could not save manual lyric settings.", e);
        if (!IsDestroyed) ToastText("无法保存歌词设置，请重试");
    }

    private void ToastText(string message) => Toast.MakeText(this, message, ToastLength.Short)?.Show();

    private void CopyDiagnosticSummary()
    {
        var clipboard = (ClipboardManager)GetSystemService(ClipboardService)!;
        using var clip = ClipData.NewPlainText("Luma Lyrics 诊断摘要", runtime.BuildDiagnosticSummary(Permissions()));
        clipboard.PrimaryClip = clip;
        ToastText("已复制诊断摘要");
    }

    private void StartExportDiagnostics()
    {
        using var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("text/plain");
        intent.PutExtra(Intent.ExtraTitle, $"luma-lyrics-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        try { StartActivityForResult(intent, LogExportDocument); }
        catch (ActivityNotFoundException e)
        {
            runtime.Log.Warn("Diagnostics", "No document picker is available.", e);
            ToastText("导出日志失败");
        }
    }

    private async void ExportDiagnostics(global::Android.Net.Uri uri)
    {
        try
        {
            await runtime.ExportDiagnosticsToUriAsync(uri, Permissions());
            nextLogStatsReadAt = 0;
            if (!IsDestroyed) ToastText("已导出诊断日志");
        }
        catch (Exception e)
        {
            runtime.Log.Warn("Diagnostics", "Could not export the diagnostic log bundle.", e);
            if (!IsDestroyed) ToastText("导出日志失败");
        }
        if (!IsDestroyed) Refresh();
    }

    private void ConfirmClearLogs(Action? onCleared = null)
    {
        if (clearLogsDialog?.IsShowing == true) return;
        var content = Column();
        content.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        Label(content, "清空日志", 18, title: true).AccessibilityHeading = true;
        Label(content, "确定清空所有本地应用日志和崩溃记录吗？", 14);
        using var builder = CreateDialogBuilder();
        var dialog = clearLogsDialog = builder.SetView(content)!.Create()!;
        var actions = Row(content);
        Button(actions, "取消", dialog.Dismiss, trackTheme: false);
        Button(actions, "清空", Clear, tone: ButtonTone.Tonal, trackTheme: false);
        dialog.DismissEvent += (_, _) =>
        {
            if (clearLogsDialog == dialog) clearLogsDialog = null;
            dialog.Dispose();
        };
        ShowDialog(dialog);

        async void Clear()
        {
            dialog.Dismiss();
            await runtime.ClearLogsAsync();
            if (IsDestroyed) return;
            nextLogStatsReadAt = 0;
            ToastText("已清空日志");
            onCleared?.Invoke();
            reloadCache?.Invoke();
            Refresh();
        }
    }

    private void OpenLogViewerDialog()
    {
        if (IsFinishing || IsDestroyed || logViewerDialog?.IsShowing == true) return;
        logViewerDialog?.Dismiss();
        var content = Column();
        content.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        content.FocusableInTouchMode = true;
        Label(content, "诊断与日志", 18, title: true).AccessibilityHeading = true;
        var status = Label(content, "正在读取日志…", 12, muted: true);

        var outerScroll = new ScrollView(this) { FillViewport = true };
        outerScroll.AddView(content, -1, -2);
        using var builder = CreateDialogBuilder();
        var dialog = logViewerDialog = builder.SetView(outerScroll)!.Create()!;
        CancellationTokenSource? load = null;
        IReadOnlyList<AppLogFileInfo> files = [];
        string? selectedFile = null;
        AppLogLevel? minimum = null;
        string keyword = "";

        var fileActions = Row(content);
        var file = CompactButton(fileActions, "当前文件: …", null, trackTheme: false);
        file.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 3)
        {
            LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(3), BottomMargin = Dp(3)
        };
        file.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        Enable(file, false);
        var reloadButton = CompactButton(fileActions, "刷新", null, trackTheme: false);

        var levelsRow = Row(content);
        (string Label, AppLogLevel? Level)[] levels =
            [("全部", null), ("详细", AppLogLevel.Debug), ("信息+", AppLogLevel.Info), ("警告/错误", AppLogLevel.Warn)];
        var levelButtons = new Button[levels.Length];
        for (int i = 0; i < levels.Length; i++)
        {
            var (label, level) = levels[i];
            levelButtons[i] = CompactButton(levelsRow, label, null, selected: () => minimum == level, trackTheme: false);
        }

        var keywordInput = Input(content, "筛选关键词或模块", keyword, trackTheme: false);
        var outputScroll = new DetailScrollView(this);
        ConfigureLogScroll(outputScroll);
        int outputHeight = IsLandscape
            ? Math.Max(Dp(110), Math.Min(Dp(155), Resources!.DisplayMetrics!.HeightPixels * 24 / 100))
            : Math.Min(Dp(320), Resources!.DisplayMetrics!.HeightPixels * 45 / 100);
        content.AddView(outputScroll, new LinearLayout.LayoutParams(-1, outputHeight)
        {
            TopMargin = Dp(4), BottomMargin = Dp(6)
        });
        var output = new TextView(this) { TextSize = 11, Typeface = Typeface.Monospace };
        output.SetTextColor(theme.Text);
        output.SetTextIsSelectable(true);
        outputScroll.AddView(output, -1, -2);

        file.Click += (_, _) => ChooseLogFile();
        reloadButton.Click += (_, _) => Reload(keepScroll: true);
        for (int i = 0; i < levels.Length; i++)
        {
            var level = levels[i].Level;
            levelButtons[i].Click += (_, _) => SetLevel(level);
        }
        keywordInput.TextChanged += (_, _) =>
        {
            keyword = keywordInput.Text ?? "";
            Reload(debounce: true);
        };

        var actions = Row(content);
        CompactButton(actions, "复制摘要", CopyDiagnosticSummary, trackTheme: false, tone: ButtonTone.Neutral);
        CompactButton(actions, "导出日志", StartExportDiagnostics, trackTheme: false, tone: ButtonTone.Neutral);
        var remainingActions = IsLandscape ? actions : Row(content);
        CompactButton(remainingActions, "清空日志", () => ConfirmClearLogs(() =>
        {
            selectedFile = null;
            Reload();
        }), trackTheme: false, tone: ButtonTone.Ghost);
        CompactButton(remainingActions, "关闭", dialog.Dismiss, trackTheme: false, tone: ButtonTone.Tonal);

        dialog.DismissEvent += (_, _) =>
        {
            load?.Cancel();
            if (logViewerDialog == dialog)
            {
                logViewerDialog = null;
                logFileDialog?.Dismiss();
            }
            dialog.Dispose();
        };
        ShowDialog(dialog, hasInput: true);
        content.RequestFocus();
        Reload();

        void SetLevel(AppLogLevel? level)
        {
            if (minimum == level) return;
            minimum = level;
            for (int i = 0; i < levels.Length; i++) Select(levelButtons[i], levels[i].Level == level);
            Reload();
        }

        void ChooseLogFile()
        {
            if (files.Count == 0 || logFileDialog?.IsShowing == true) return;
            var pickerContent = Column();
            pickerContent.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
            Label(pickerContent, "选择日志文件", 18, title: true).AccessibilityHeading = true;
            var pickerScroll = new ScrollView(this);
            var options = Column();
            pickerScroll.AddView(options, -1, -2);
            pickerContent.AddView(pickerScroll, -1, Math.Min(Dp(350), Resources!.DisplayMetrics!.HeightPixels / 2));
            using var pickerBuilder = CreateDialogBuilder();
            var picker = logFileDialog = pickerBuilder.SetView(pickerContent)!.Create()!;
            foreach (var item in files)
            {
                string label = $"{(item.IsCrash ? "[崩溃] " : "")}{item.Name} · {FormatLogSize(item.SizeBytes)}";
                Button(options, label, () =>
                {
                    selectedFile = item.Name;
                    picker.Dismiss();
                    Reload();
                }, selected: () => selectedFile == item.Name, trackTheme: false);
            }
            CompactButton(Row(pickerContent), "取消", picker.Dismiss, trackTheme: false);
            picker.DismissEvent += (_, _) =>
            {
                if (logFileDialog == picker) logFileDialog = null;
                picker.Dispose();
            };
            ShowDialog(picker);
        }

        async void Reload(bool debounce = false, bool keepScroll = false)
        {
            if (logViewerDialog != dialog || !dialog.IsShowing) return;
            load?.Cancel();
            var request = load = new CancellationTokenSource();
            var token = request.Token;
            string? requestedFile = selectedFile;
            var requestedLevel = minimum;
            string requestedKeyword = keyword;
            try
            {
                if (debounce) await Task.Delay(200, token);
                var result = await runtime.LoadLogViewAsync(requestedFile, requestedLevel, requestedKeyword, token: token);
                if (token.IsCancellationRequested || logViewerDialog != dialog || !dialog.IsShowing) return;

                bool preserveScroll = keepScroll && requestedFile == result.SelectedFile;
                bool scrollToEnd = string.IsNullOrWhiteSpace(requestedKeyword) &&
                    (!preserveScroll || !outputScroll.CanScrollVertically(1));
                int scrollY = preserveScroll ? outputScroll.ScrollY : 0;
                files = result.Files;
                selectedFile = result.SelectedFile;
                var selected = files.FirstOrDefault(item => item.Name == selectedFile);
                Set(file, $"当前文件: {selectedFile}");
                Enable(file, files.Count > 0);
                string size = selected is null ? "—" : FormatLogSize(selected.SizeBytes);
                string truncated = result.Truncated ? " · 已截断" : "";
                string verbose = runtime.Settings.VerboseDiagnostics ? "开启" : "关闭";
                Set(status, $"{selectedFile} · {size} · 匹配 {result.TotalMatched} 行{truncated} · 详细日志{verbose}");
                Set(output, result.Lines.Count > 0 ? string.Join("\n", result.Lines) : "没有匹配的日志");
                outputScroll.Post(() =>
                {
                    if (token.IsCancellationRequested || logViewerDialog != dialog || !dialog.IsShowing) return;
                    int viewportHeight = outputScroll.Height - outputScroll.PaddingTop - outputScroll.PaddingBottom;
                    outputScroll.ScrollTo(0, scrollToEnd ? Math.Max(0, output.Height - viewportHeight) : scrollY);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (token.IsCancellationRequested || logViewerDialog != dialog || !dialog.IsShowing) return;
                runtime.Log.Warn("Diagnostics", "Could not load the log viewer.", e);
                Set(status, "暂时无法读取日志");
            }
            finally
            {
                if (load == request) load = null;
                request.Dispose();
            }
        }
    }

    private static string FormatLogSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024d * 1024):0.#} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };

    private void Preferences(bool selectingTheme)
    {
        bool landscape = IsLandscape;
        int cols = landscape ? 6 : 3;
        var appearance = Card("应用外观主题");
        LinearLayout row = null!;
        for (int i = 0; i < AppThemes.All.Count; i++)
        {
            if (i % cols == 0)
            {
                row = Row(appearance);
                row.BaselineAligned = false;
            }
            var option = AppThemes.All[i];
            var tile = Column();
            tile.SetGravity(GravityFlags.Center);
            tile.Focusable = true;
            tile.Selected = theme.Theme.Id == option.Id;
            tile.SetPadding(Dp(5), Dp(9), Dp(5), Dp(9));
            tile.SetMinimumHeight(Dp(94));
            row.AddView(tile, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1)
            {
                LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(3), BottomMargin = Dp(3)
            });
            var dots = Row(tile);
            dots.SetGravity(GravityFlags.Center);
            int dotCorner = option.Id switch { "paper" => 0, "bauhaus" => 1, "studio" => 2, _ => 10 };
            foreach (var hex in new[] { option.WindowEnd, option.Panel, option.Accent })
            {
                var dot = new View(this) { ImportantForAccessibility = ImportantForAccessibility.No };
                Style(() => dot.Background = theme.SwatchDot(hex, dotCorner, option.IsDark));
                var size = new LinearLayout.LayoutParams(Dp(13), Dp(13));
                size.SetMargins(Dp(2), 0, Dp(2), 0);
                dots.AddView(dot, size);
            }
            var name = Label(tile, option.Name, 14);
            name.Gravity = GravityFlags.Center;
            name.SetTextColor(Color.ParseColor(option.Text));
            string englishName = option.Id switch
            {
                "liquid" => "LIQUID GLASS", "frost" => "FROST", "material" => "SOFT FORM",
                "paper" => "PAPER", "studio" => "AFTER HOURS", "bauhaus" => "BAUHAUS", _ => option.EnglishName
            };
            var english = Label(tile, englishName, landscape ? 9 : 10);
            english.SetSingleLine(true);
            english.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            english.Gravity = GravityFlags.CenterHorizontal | GravityFlags.Top;
            english.SetTextColor(Color.ParseColor(option.Muted));
            tile.ContentDescription = $"{option.Name} {option.EnglishName}";
            Style(() => tile.Background = theme.Swatch(option, tile.Selected));
            tile.Click += (_, _) => runtime.UpdateSettings(s => s with { UiTheme = option.Id });
            AndroidMotion.AttachPressScale(tile);
            if (selectingTheme && tile.Selected) AndroidMotion.BounceSelection(tile);
        }

        var refreshOverlay = BuildOverlayEditor();

        var (leftBottom, rightBottom) = landscape ? SplitColumns(body) : (body, body);
        var syncCard = CardIn(leftBottom);
        var globalSyncValue = ValueHeading(syncCard, "歌词同步", 18, heading: true);
        Label(syncCard, "全局偏移适用于蓝牙延迟，正值延后，负值提前。", 13, muted: true);
        var (resetGlobalOffset, _) = OffsetControls(syncCard, global: true);

        var access = CardIn(rightBottom, "权限与播放器偏好");
        var overlayAccess = SettingRow(access, "悬浮窗权限", RequestOverlay, inlineStatus: true);
        var listenerAccess = SettingRow(access, "通知使用权", () => LaunchSettings(Settings.ActionNotificationListenerSettings), inlineStatus: true);
        var notifications = SettingRow(access, "显示通知", RequestNotifications, inlineStatus: true);
        var package = Input(access, "首选播放器包名", runtime.Settings.PreferredPackage);
        Button(access, "保存首选播放器", () => runtime.UpdateSettings(s => s with { PreferredPackage = package.Text?.Trim() ?? "" }),
            tone: ButtonTone.Tonal);

        var immersive = Card("沉浸歌词");
        var autoImmersive = Toggle(immersive, "横屏时自动进入沉浸歌词", s => s.AutoImmersiveOnLandscape,
            (s, enabled) => s with { AutoImmersiveOnLandscape = enabled });
        Label(immersive, "横屏沉浸歌词默认布局", 14, title: true);
        var immersiveLayouts = SegmentTrack(immersive);
        var immersiveSplit = SegmentButton(immersiveLayouts, "分栏封面",
            () => runtime.UpdateSettings(s => s with { ImmersiveLayout = "split" }),
            () => runtime.Settings.ImmersiveLayout == "split");
        var immersiveCentered = SegmentButton(immersiveLayouts, "纯居中大字",
            () => runtime.UpdateSettings(s => s with { ImmersiveLayout = "centered" }),
            () => runtime.Settings.ImmersiveLayout == "centered");

        var refreshImmersiveFonts = BuildImmersiveFontControls(immersive);

        var diagnostics = Card("诊断与日志");
        var verbose = Toggle(diagnostics, "详细诊断日志", s => s.VerboseDiagnostics,
            (s, v) => s with { VerboseDiagnostics = v });
        var diagnosticStatus = Label(diagnostics, "", 12, muted: true);
        var diagnosticActions = Row(diagnostics);
        Button(diagnosticActions, "查看日志", OpenLogViewerDialog);
        Button(diagnosticActions, "复制诊断摘要", CopyDiagnosticSummary);
        diagnosticActions = Row(diagnostics);
        Button(diagnosticActions, "导出诊断日志", StartExportDiagnostics);
        Button(diagnosticActions, "清空日志", () => ConfirmClearLogs(), tone: ButtonTone.Ghost);
        int logFiles = 0, crashFiles = 0;
        nextLogStatsReadAt = 0;

        refresh = () =>
        {
            if (lastSettings != runtime.Settings) refreshOverlay();
            Set(globalSyncValue, AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.GlobalOffsetMs));
            Select(resetGlobalOffset, Math.Abs(runtime.GlobalOffsetMs) >= 1, ButtonTone.Segment);
            Enable(resetGlobalOffset, Math.Abs(runtime.GlobalOffsetMs) >= 1);
            var state = Permissions();
            overlayAccess(state.Overlay ? "已授权" : "去授权 ›");
            listenerAccess(state.Listener ? "已授权" : "去授权 ›");
            notifications(state.Notifications ? "已授权" : "去授权 ›");
            verbose();
            autoImmersive();
            refreshImmersiveFonts();
            Select(immersiveSplit, runtime.Settings.ImmersiveLayout == "split", ButtonTone.Segment);
            Select(immersiveCentered, runtime.Settings.ImmersiveLayout == "centered", ButtonTone.Segment);
            long now = System.Environment.TickCount64;
            if (now >= nextLogStatsReadAt || lastSettings?.VerboseDiagnostics != runtime.Settings.VerboseDiagnostics)
            {
                var files = runtime.Log.ListFiles();
                logFiles = files.Count;
                crashFiles = files.Count(file => file.IsCrash);
                nextLogStatsReadAt = now + 15_000;
            }
            string connection = LyricsNotificationListenerService.IsConnected ? "已连接" : state.Listener ? "已授权(待重连)" : "未授权";
            Set(diagnosticStatus, $"通知监听 {connection} · 媒体会话 {runtime.Media.PackageName ?? "无"} · " +
                $"日志文件 {logFiles} 个 · 崩溃 {crashFiles} 份 · 近期告警 {runtime.Log.RecentIssues().Count} 条");
        };

        string versionText = runtime.AppVersionLabel == "unknown" ? "Luma Lyrics" : $"Luma Lyrics v{runtime.AppVersionLabel}";
        var versionLabel = Label(body, versionText, 12, muted: true);
        versionLabel.Gravity = GravityFlags.Center;
        versionLabel.SetPadding(0, Dp(4), 0, Dp(12));
    }

    private Action BuildOverlayEditor()
    {
        var overlay = Card("悬浮歌词外观与尺寸");
        overlayEditor = overlay;
        bool landscape = IsLandscape;
        var (leftPane, rightPane) = landscape ? SplitColumns(overlay, .92f, 1.08f) : (overlay, overlay);
        var typography = Column();
        var background = Column();
        var panels = Column();
        LayoutTransition? panelTransition = null;
        bool panelsBound = false, backgroundPanelBuilt = false;
        pageMotionCleanup.Add(() => panels.LayoutTransition = null);
        panels.ViewDetachedFromWindow += (_, _) =>
        {
            panels.LayoutTransition = null;
            panelTransition?.Dispose();
            panelTransition = null;
        };
        var updates = new List<Action>();
        string? previewLanguageTag = null;
        var previewBox = new FrameLayout(this) { ClipToOutline = true, OutlineProvider = ViewOutlineProvider.Background };
        leftPane.AddView(previewBox, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6), BottomMargin = Dp(6) });
        var wallpaper = new View(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        LiquidBackdropHostLayout? previewHost = null;
        LiquidGlassLensView? previewLens = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var host = previewHost = new LiquidBackdropHostLayout(this);
            host.AddView(wallpaper, new FrameLayout.LayoutParams(-1, -1));
            previewBox.AddView(host, new FrameLayout.LayoutParams(-1, -1));
            pageMotionCleanup.Add(() => host.CaptureEnabled = false);
        }
        else previewBox.AddView(wallpaper, new FrameLayout.LayoutParams(-1, -1));

        var previewPanel = new FrameLayout(this);
        var panelLayout = new FrameLayout.LayoutParams(-1, -2)
        {
            LeftMargin = Dp(12), RightMargin = Dp(12), TopMargin = Dp(14), BottomMargin = Dp(14)
        };
        previewBox.AddView(previewPanel, panelLayout);
        var previewCardHost = new FrameLayout(this);
        var preview = new AndroidOverlayCard(this);
        var layout = new FrameLayout.LayoutParams(-1, -2);
        if (previewHost is { } scene)
        {
            var lens = previewLens = new LiquidGlassLensView(this, scene, 0,
                (width, height) => (float)Current().ResolveCornerRadius(width, height))
            {
                Visibility = ViewStates.Invisible
            };
            previewCardHost.AddView(lens, new FrameLayout.LayoutParams(-1, -1));
            lens.BackdropActivityChanged += ApplyPreviewAppearance;
            previewCardHost.LayoutChange += (_, args) =>
            {
                if ((args.Left, args.Top, args.Right, args.Bottom) ==
                    (args.OldLeft, args.OldTop, args.OldRight, args.OldBottom)) return;
                lens.InvalidateCornerRadius();
                scene.NotifyBackdropChanged();
            };
        }
        previewCardHost.AddView(preview, new FrameLayout.LayoutParams(-1, -2));
        previewPanel.AddView(previewCardHost, layout);
        var schedulePreviewUpdate = DeferLayoutUpdate(previewBox, ConfigurePreview);
        previewBox.LayoutChange += (_, args) =>
        {
            if (args.Right - args.Left != args.OldRight - args.OldLeft) schedulePreviewUpdate();
        };
        string[] desktops = ["#222631", "#EAEFF3", "#376E83"];
        int displayedDesktop = -1;
        var desktopRow = SegmentTrack(leftPane);
        string[] desktopNames = ["深色桌面", "浅色桌面", "彩色桌面"];
        for (int i = 0; i < desktopNames.Length; i++)
        {
            int index = i;
            Choice(desktopRow, desktopNames[i], () => { previewDesktop = index; Update(); }, () => previewDesktop == index);
        }
        Style(() => previewBox.Background = theme.Shape(Color.Transparent, theme.MediaCorner));

        LinearLayout row = null!;
        for (int i = 0; i < OverlayThemes.All.Count; i++)
        {
            if (i % 2 == 0) row = Row(leftPane);
            var preset = OverlayThemes.All[i];
            var tile = Column();
            tile.SetGravity(GravityFlags.Center);
            tile.Focusable = true;
            tile.ContentDescription = preset.Name;
            tile.SetMinimumHeight(Dp(60));
            tile.SetPadding(Dp(5), Dp(6), Dp(5), Dp(6));
            Weight(row, tile);
            var sample = Row(tile);
            sample.SetGravity(GravityFlags.Center);
            foreach (string hex in new[] { preset.Appearance.Background, preset.Appearance.Color, preset.Appearance.Accent })
            {
                var dot = new View(this) { ImportantForAccessibility = ImportantForAccessibility.No };
                Style(() => dot.Background = theme.SwatchDot(hex, theme.SmallDotCorner, theme.Theme.IsDark));
                sample.AddView(dot, new LinearLayout.LayoutParams(Dp(14), Dp(11)) { LeftMargin = Dp(2), RightMargin = Dp(2) });
            }
            var label = Label(tile, preset.Name, 12);
            label.Gravity = GravityFlags.Center;
            label.ImportantForAccessibility = ImportantForAccessibility.No;
            bool Selected() => Current().Preset == preset.Name;
            void ApplyTile()
            {
                tile.Selected = Selected();
                tile.Background = theme.Tile(tile.Selected);
            }
            Style(ApplyTile);
            updates.Add(() =>
            {
                if (tile.Selected == Selected()) return;
                ApplyTile();
                if (tile.Selected && resumed) AndroidMotion.BounceSelection(tile);
            });
            tile.Click += (_, _) => runtime.SelectOverlayPreset(preset.Name);
            AndroidMotion.AttachPressScale(tile);
        }
        var themeFooter = Row(leftPane);
        themeFooter.SetGravity(GravityFlags.End);
        Button(themeFooter, "重置当前主题", runtime.ResetCurrentOverlayTheme, tone: ButtonTone.Ghost, wrapInRow: true);

        var tabs = SegmentTrack(rightPane);
        Choice(tabs, "文字与排版", () => { overlayEditorTab = 0; Update(); }, () => overlayEditorTab == 0);
        Choice(tabs, "背景与布局", () => { overlayEditorTab = 1; Update(); }, () => overlayEditorTab == 1);
        rightPane.AddView(panels, -1, -2);
        panels.AddView(typography, -1, -2);
        panels.AddView(background, -1, -2);

        Label(typography, "多语言字体配置", 15, title: true).AccessibilityHeading = true;
        activeOverlayPreviewLanguage = SetPreviewLanguage;
        var languageRows = Column();
        typography.AddView(languageRows, -1, -2);
        var languageHint = Label(languageRows, "未单独配置时，各语种将自动使用系统或内置推荐字体", 13, muted: true);
        var configuredRows = Column();
        languageRows.AddView(configuredRows, -1, -2);
        var languageButtons = new Dictionary<string, Action<string, string, string>>();
        var languageStyles = new List<Action>();
        Style(() => { foreach (var apply in languageStyles) apply(); });
        var addLanguage = Button(typography, "添加语言字体", () =>
        {
            var configuredTags = ConfiguredLanguageFonts(Current()).Select(entry => entry.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ChooseFontLanguage("添加语言字体", LyricFontLanguages.All.Where(language => !configuredTags.Contains(language.Tag)),
                null, tag => ShowFontPickerDialog(tag, SetPreviewLanguage, adding: true));
        }, tone: ButtonTone.Ghost);
        updates.Add(() =>
        {
            var current = Current();
            var configured = ConfiguredLanguageFonts(current).ToArray();
            Show(languageHint, configured.Length == 0);
            if (!languageButtons.Keys.SequenceEqual(configured.Select(entry => entry.Tag)))
            {
                configuredRows.RemoveAllViews();
                languageButtons.Clear();
                languageStyles.Clear();
                foreach (var (tag, _) in configured)
                {
                    var row = Row(configuredRows);
                    row.SetGravity(GravityFlags.CenterVertical);
                    void OpenPicker() => ShowFontPickerDialog(tag, SetPreviewLanguage);
                    row.Click += (_, _) => OpenPicker();
                    var chooseColumn = Column();
                    row.AddView(chooseColumn, new LinearLayout.LayoutParams(0, -2, 1));
                    string name = LyricFontLanguages.Get(tag).Name;
                    var choose = FontSettingRow(chooseColumn, name, OpenPicker, styleGroup: languageStyles);
                    var remove = Button(row, "移除", () =>
                    {
                        if (StringComparer.OrdinalIgnoreCase.Equals(previewLanguageTag, tag)) previewLanguageTag = null;
                        runtime.RemoveLanguageFont(tag);
                        var updated = Current();
                        if (StringComparer.OrdinalIgnoreCase.Equals(updated.FontLanguage, tag) && updated.Font.Length > 0)
                            runtime.SetFontForLanguage(tag, "");
                    }, trackTheme: false,
                        tone: ButtonTone.Ghost, wrapInRow: true);
                    remove.ContentDescription = $"移除{name}字体";
                    languageStyles.Add(() => theme.StyleButton(remove, ButtonTone.Ghost));
                    languageButtons.Add(tag, choose);
                }
            }
            foreach (var (tag, fontId) in configured)
                languageButtons[tag](fontId, tag, current.Weight);
            Enable(addLanguage, configured.Length < LyricFontLanguages.All.Count);
            fontPackRefresh?.Invoke(runtime.FontPacks.Progress);
        });
        BuildFontPackControls(typography);
        Segments(typography, "字重", ["常规", "中等", "半粗", "粗体"], ["Normal", "Medium", "SemiBold", "Bold"],
            a => a.Weight, (a, value) => a with { Weight = value });
        Segments(typography, "文字对齐", ["居左", "居中", "居右"], ["Left", "Center", "Right"],
            a => a.Alignment, (a, value) => a with { Alignment = value });
        Metric(typography, "主歌词字号", " sp", 12, 48, a => a.FontSize, (a, v) => a with { FontSize = v });
        Metric(typography, "次行字号比例", "%", 45, 100, a => a.NextScale, (a, v) => a with { NextScale = v });
        Metric(typography, "次行不透明度", "%", 15, 100, a => a.NextOpacity, (a, v) => a with { NextOpacity = v });
        Metric(typography, "阴影强度", "%", 0, 100, a => a.ShadowStrength, (a, v) => a with { ShadowStrength = v });
        Metric(typography, "切换时长", " ms", 120, 500, a => a.TransitionMs, (a, v) => a with { TransitionMs = v });
        ColorPicker(typography, "文字颜色", a => a.Color, (a, value) => a with { Color = value });
        ColorPicker(typography, "强调/译文颜色", a => a.Accent, (a, value) => a with { Accent = value });
        updates.Add(Toggle(typography, "显示中文译文", s => s.ShowChineseTranslation,
            (s, v) => s with { ShowChineseTranslation = v }));
        AppearanceToggle(typography, "显示下一句歌词", a => a.TwoLines, (a, v) => a with { TwoLines = v });
        AppearanceToggle(typography, "文字柔和阴影", a => a.Shadow, (a, v) => a with { Shadow = v });
        AppearanceToggle(typography, "歌词切换动画", a => a.Animations, (a, v) => a with { Animations = v });

        return Update;

        void BuildBackgroundPanel()
        {
            updates.Add(Toggle(background, "水平居中模式", s => s.OverlayCenterMode, (s, v) => s with { OverlayCenterMode = v }));
            AppearanceToggle(background, "完全透明背景", a => a.Transparent, (a, v) => a with { Transparent = v });
            AppearanceToggle(background, "精细边框与轮廓", a => a.Border, (a, v) => a with { Border = v });
            ColorPicker(background, "背景底色", a => a.Background, (a, value) => a with { Background = value });
            Metric(background, "圆角比例", "%", 0, 100, a => a.CornerRatio ?? 0, (a, v) => a with { CornerRatio = v });
            Metric(background, "背景不透明度", "%", 0, 100, a => a.Opacity, (a, v) => a with { Opacity = v });
            Metric(background, "材质高光强度", "%", 0, 100, a => a.GlassIntensity, (a, v) => a with { GlassIntensity = v });
            updates.Add(Slider(background, landscape ? "横屏悬浮窗宽度" : "悬浮窗宽度", "%", landscape ? 30 : 45, 100,
                () => runtime.GetEffectiveOverlayWidthPercent(landscape),
                (v, persist) => runtime.UpdateSettings(s => landscape
                    ? s with { LandscapeOverlayWidthPercent = v } : s with { OverlayWidthPercent = v }, persist)));
            Metric(background, "卡片留白", " dp", 6, 28, a => a.Padding, (a, v) => a with { Padding = v });
            Metric(background, "两行间距", " dp", 0, 24, a => a.LineGap, (a, v) => a with { LineGap = v });
            var blankLabel = Label(background, "", 15, title: true);
            updates.Add(() => Set(blankLabel, $"短暂器乐段隐藏阈值 · {BlankHideLabel(runtime.Settings.OverlayBlankHideSeconds)}"));
            int[] thresholds = [5, 8, 10, 15, 30, 0];
            LinearLayout thresholdRow = null!;
            for (int i = 0; i < thresholds.Length; i++)
            {
                if (i % 3 == 0) thresholdRow = SegmentTrack(background);
                int seconds = thresholds[i];
                Choice(thresholdRow, BlankHideLabel(seconds),
                    () => runtime.UpdateSettings(s => s with { OverlayBlankHideSeconds = seconds }),
                    () => runtime.Settings.OverlayBlankHideSeconds == seconds);
            }
        }

        static string BlankHideLabel(int seconds) => seconds == 0 ? "不隐藏" : $"{seconds} 秒";

        OverlayAppearance Current() => runtime.EffectiveOverlayAppearance;

        static IEnumerable<(string Tag, string FontId)> ConfiguredLanguageFonts(OverlayAppearance current)
        {
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (current.Font.Length > 0 && added.Add(current.FontLanguage))
                yield return (current.FontLanguage, current.Font);
            foreach (string tag in current.LanguageFonts.Languages)
                if (current.LanguageFonts.Fonts.TryGetValue(tag, out var id) && id.Length > 0 && added.Add(tag))
                    yield return (tag, id);
        }

        void SetPreviewLanguage(string tag)
        {
            if (!preview.IsAttachedToWindow) return;
            previewLanguageTag = tag;
            ConfigurePreview();
        }

        void Update()
        {
            bool showingTypography = overlayEditorTab == 0;
            if (!showingTypography && !backgroundPanelBuilt)
            {
                backgroundPanelBuilt = true;
                BuildBackgroundPanel();
            }
            bool switchingPanel = showingTypography != (typography.Visibility == ViewStates.Visible);
            if (!panelsBound || !resumed || !AndroidMotion.SystemEnabled)
                panels.LayoutTransition = null;
            else if (switchingPanel)
                panels.LayoutTransition = panelTransition ??= CreatePanelTransition();
            Show(typography, showingTypography);
            Show(background, !showingTypography);
            panelsBound = true;
            if (displayedDesktop != previewDesktop)
            {
                displayedDesktop = previewDesktop;
                wallpaper.Background = theme.PreviewBackdrop(displayedDesktop, desktops[displayedDesktop]);
                previewHost?.NotifyBackdropChanged();
            }
            ConfigurePreview();
            foreach (var update in updates) update();
        }

        static LayoutTransition CreatePanelTransition()
        {
            var transition = new LayoutTransition();
            transition.SetDuration(180);
            transition.SetInterpolator(LayoutTransitionType.Appearing, AndroidMotion.EmphasizedDecelerate);
            transition.SetInterpolator(LayoutTransitionType.Disappearing, AndroidMotion.StandardEase);
            transition.DisableTransitionType(LayoutTransitionType.ChangeAppearing);
            transition.DisableTransitionType(LayoutTransitionType.ChangeDisappearing);
            return transition;
        }

        void Choice(LinearLayout parent, string title, Action click, Func<bool> selected)
        {
            var choice = SegmentButton(parent, title, click, selected: selected);
            updates.Add(() => Select(choice, selected(), ButtonTone.Segment));
        }

        void Segments(LinearLayout parent, string title, string[] names, string[] values,
            Func<OverlayAppearance, string> read, Func<OverlayAppearance, string, OverlayAppearance> write)
        {
            Label(parent, title, 14);
            var segment = SegmentTrack(parent);
            for (int i = 0; i < values.Length; i++)
            {
                string value = values[i];
                Choice(segment, names[i], () => runtime.UpdateOverlayAppearance(a => write(a, value)),
                    () => read(Current()) == value);
            }
        }

        void Metric(LinearLayout parent, string title, string unit, int min, int max,
            Func<OverlayAppearance, double> read, Func<OverlayAppearance, double, OverlayAppearance> write)
        {
            double scale = unit == "%" ? 100 : 1;
            updates.Add(Slider(parent, title, unit, min, max, () => (int)Math.Round(read(Current()) * scale),
                (v, persist) => runtime.UpdateOverlayAppearance(a => write(a, v / scale), persist)));
        }

        void AppearanceToggle(LinearLayout parent, string title, Func<OverlayAppearance, bool> read,
            Func<OverlayAppearance, bool, OverlayAppearance> write) =>
            updates.Add(Toggle(parent, title, s => read(s.OverlayAppearance),
                (s, value) => AndroidAppRuntime.WithOverlayAppearance(s, write(Current(), value))));

        void ColorPicker(LinearLayout parent, string title, Func<OverlayAppearance, string> read,
            Func<OverlayAppearance, string, OverlayAppearance> write)
        {
            Label(parent, title, 14);
            string[] colors = ["#F5F7FA", "#202B40", "#B8DFFF", "#D9B8FA", "#EDF3E9", "#25332C", "#F6EFE2", "#B07957"];
            var swatches = Row(parent);
            foreach (string color in colors)
            {
                var swatch = new Button(this) { ContentDescription = $"{title} {color}" };
                swatch.SetMinimumWidth(0);
                swatch.SetMinWidth(0);
                SetButtonHeight(swatch, 40);
                swatch.SetPadding(0, 0, 0, 0);
                swatch.BackgroundTintList = null;
                AndroidThemeRenderer.RemoveElevation(swatch);
                Weight(swatches, swatch);
                void ApplySwatch()
                {
                    bool selected = read(Current()) == color;
                    swatch.Selected = selected;
                    var sample = theme.Shape(Color.ParseColor(color), theme.SwatchCorner, theme.QuietBorder, Dp(1));
                    Drawable fill = sample;
                    if (selected)
                    {
                        var ring = new LayerDrawable([
                            theme.Shape(theme.SubtleSurface, theme.SwatchRingCorner, theme.Accent, Dp(1)), sample]);
                        ring.SetLayerInset(1, Dp(3), Dp(3), Dp(3), Dp(3));
                        fill = ring;
                    }
                    swatch.Background = new RippleDrawable(ColorStateList.ValueOf(theme.Accent), fill, null);
                }
                Style(ApplySwatch);
                updates.Add(() =>
                {
                    if (swatch.Selected == (read(Current()) == color)) return;
                    ApplySwatch();
                    if (swatch.Selected && resumed) AndroidMotion.BounceSelection(swatch);
                });
                swatch.Click += (_, _) => runtime.UpdateOverlayAppearance(a => write(a, color));
                AndroidMotion.AttachPressScale(swatch);
            }

            string saved = read(Current());
            string preset = Current().Preset;
            var field = Input(parent, $"{title} #RRGGBB", saved);
            bool syncing = false;
            field.TextChanged += (_, _) =>
            {
                if (syncing) return;
                string value = field.Text?.Trim() ?? "";
                bool valid = ValidHex(value);
                field.Error = !valid && value.Length >= 7 ? "请输入 #RRGGBB 格式的颜色" : null;
                if (!valid) return;
                saved = value.ToUpperInvariant();
                if (read(Current()) != saved) runtime.UpdateOverlayAppearance(a => write(a, saved));
            };
            field.FocusChange += (_, args) =>
            {
                if (!args.HasFocus && !ValidHex(field.Text?.Trim() ?? "")) field.Error = "请输入 #RRGGBB 格式的颜色";
            };
            updates.Add(() =>
            {
                string current = read(Current());
                string currentPreset = Current().Preset;
                if (saved == current && preset == currentPreset) return;
                saved = current;
                preset = currentPreset;
                syncing = true;
                field.Text = current;
                field.Error = null;
                syncing = false;
            });
        }

        void ConfigurePreview()
        {
            var settings = runtime.Settings;
            int available = Math.Max(0, previewBox.Width - panelLayout.LeftMargin - panelLayout.RightMargin);
            int target = available == 0 ? -1 : Math.Max(1, available * runtime.GetEffectiveOverlayWidthPercent(landscape) / 100);
            var gravity = settings.OverlayCenterMode ? GravityFlags.CenterHorizontal : GravityFlags.Left;
            if (layout.Width != target || layout.Gravity != gravity)
            {
                layout.Width = target;
                layout.Gravity = gravity;
                previewCardHost.LayoutParameters = layout;
            }
            var appearance = Current();
            if (previewLens is { } lens && previewHost is { } host)
            {
                float optics = (float)appearance.BackgroundEffectOpacity();
                bool useLens = appearance.Material == "liquid" && appearance.SystemBlur &&
                    !appearance.Transparent && optics > 0;
                lens.Alpha = optics;
                lens.Visibility = useLens ? ViewStates.Visible : ViewStates.Invisible;
                host.CaptureEnabled = useLens && resumed;
                if (host.CaptureEnabled)
                {
                    lens.InvalidateCornerRadius();
                    host.NotifyBackdropChanged();
                }
            }
            ApplyPreviewAppearance();
            string languageTag = previewLanguageTag ?? ConfiguredLanguageFonts(appearance).FirstOrDefault().Tag ?? appearance.FontLanguage;
            string sample = LyricFontLanguages.Get(languageTag).Sample;
            string translated = "浮光歌词 · 中文译文字体预览";
            string next = "下一句歌词预览 · Next line";
            if (settings.ChineseScript != "original")
            {
                try
                {
                    if (languageTag is "zh-Hans" or "zh-Hant") sample = ChineseScript.Convert(sample, settings.ChineseScript);
                    translated = ChineseScript.Convert(translated, settings.ChineseScript);
                    next = ChineseScript.Convert(next, settings.ChineseScript);
                }
                catch (InvalidOperationException) { }
            }
            preview.ShowLines(sample, translated, next, originalLanguage: languageTag);
        }

        void ApplyPreviewAppearance()
        {
            var appearance = Current();
            bool lensActive = previewHost?.CaptureEnabled == true &&
                previewLens is { Visibility: ViewStates.Visible, IsRealBackdropActive: true };
            preview.Apply(appearance, runtime.DataRoot, chineseScript: runtime.Settings.ChineseScript,
                backdropBlurActive: lensActive, refractionLensActive: lensActive);
        }
    }

    private static bool ValidHex(string value) => value.Length == 7 && value[0] == '#' &&
        value.Skip(1).All(char.IsAsciiHexDigit);

    private static string FontName(string id) => AndroidOverlayFontCatalog.DisplayName(id);

    private Action<string, string, string> FontSettingRow(LinearLayout parent, string title, Action onClick,
        List<Action>? styleGroup = null)
    {
        TextView? detail = null;
        var setText = SettingRow(parent, title, onClick, styleGroup: styleGroup, captureDetail: view => detail = view);
        return (id, language, weight) =>
        {
            setText(FontName(id));
            SetFontLocale(detail!, LyricFontLanguages.Get(language));
            detail!.Typeface = AndroidOverlayFonts.ResolveTypeface(id, weight, runtime.DataRoot);
        };
    }

    private static void SetFontLocale(TextView view, LyricFontLanguage language)
    {
        using var locale = Java.Util.Locale.ForLanguageTag(language.Tag);
        view.TextLocale = locale!;
        view.TextDirection = language.Script is "Arab" or "Hebr" ? TextDirection.Rtl : TextDirection.FirstStrongLtr;
    }

    private void RefreshFontPacks(FontPackDownloadProgress state)
    {
        fontPackRefresh?.Invoke(state);
        fontPickerRefresh?.Invoke(state);
        if (!state.IsRunning) refresh?.Invoke();
    }

    private void BuildFontPackControls(LinearLayout parent)
    {
        Label(parent, "扩展风格字体包", 15, title: true).AccessibilityHeading = true;
        var status = Label(parent, "", 12, muted: true);
        var message = Label(parent, "", 12, muted: true);
        var bar = Progress(parent);
        var all = Button(parent, "", () =>
        {
            if (runtime.FontPacks.Progress.IsRunning) runtime.FontPacks.Cancel();
            else runtime.FontPacks.StartDownloadAll();
        });
        var actions = Row(parent);
        IReadOnlyList<LyricFontLanguage> pendingLanguages = [];
        var language = Button(actions, "按语言下载", () =>
            ChooseFontLanguage("选择要下载扩展字体的语言", pendingLanguages, null,
                tag => runtime.FontPacks.StartDownloadLanguage(tag)));
        var clear = Button(actions, "清理缓存", () =>
        {
            var content = Column();
            content.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
            Label(content, "清理缓存", 18, title: true).AccessibilityHeading = true;
            Label(content, "删除已下载的扩展字体？以后可重新下载。", 14);
            using var builder = CreateDialogBuilder();
            var dialog = builder.SetView(content)!.Create()!;
            var confirmationActions = Row(content);
            Button(confirmationActions, "取消", dialog.Dismiss, trackTheme: false);
            Button(confirmationActions, "清理", () =>
            {
                dialog.Dismiss();
                runtime.FontPacks.ClearAll();
            }, tone: ButtonTone.Tonal, trackTheme: false);
            dialog.DismissEvent += (_, _) => dialog.Dispose();
            ShowDialog(dialog);
        }, tone: ButtonTone.Ghost);
        FontPackDownloadProgress? lastState = null;
        (int Count, long Bytes) stats = default;
        fontPackRefresh = state =>
        {
            bool statsChanged = lastState is null || lastState.Finished != state.Finished ||
                (!state.IsRunning && !ReferenceEquals(lastState, state));
            if (statsChanged) stats = runtime.FontPacks.GetStats();
            lastState = state;
            var (count, bytes) = stats;
            if (!state.IsRunning && statsChanged)
            {
                pendingLanguages = LyricFontLanguages.All.DistinctBy(item => item.Tag, StringComparer.OrdinalIgnoreCase)
                    .Where(item => AndroidOverlayFontCatalog.GetDownloadableForLanguage(item.Tag)
                        .Any(spec => !AndroidOverlayFonts.IsDownloadedPackAvailable(runtime.DataRoot, spec))).ToArray();
            }
            int total = AndroidOverlayFontCatalog.Downloadable.Count;
            Set(status, $"已离线保留 {count} / {total} 款扩展字体（约 {bytes / 1_000_000d:F1} MB · 更新应用无需重下）");
            Set(message, state.Message);
            Show(message, state.Message.Length > 0);
            Show(bar, state.IsRunning);
            double fraction = state.ExpectedBytes > 0 ? Math.Clamp((double)state.BytesReceived / state.ExpectedBytes, 0, 1) : 0;
            bar.Progress = state.Total > 0 ? (int)((state.Finished + fraction) * bar.Max / state.Total) : 0;
            Set(all, state.IsRunning ? "取消下载" : "一键下载全部扩展字体");
            Enable(all, state.IsRunning || count < total);
            Enable(language, !state.IsRunning && pendingLanguages.Count > 0);
            Enable(clear, !state.IsRunning && count > 0);
        };
        fontPackRefresh(runtime.FontPacks.Progress);
    }

    private void ShowFontPickerDialog(string languageTag, Action<string> onFontSelected, bool adding = false, string? immersiveThemeId = null, string? initialQuery = null)
    {
        fontPickerDialog?.Dismiss();
        var language = LyricFontLanguages.Get(languageTag);
        OverlayAppearance CurrentAppearance() => immersiveThemeId is not null
            ? AndroidImmersiveFonts.Resolve(runtime.Settings, immersiveThemeId).Appearance : runtime.EffectiveOverlayAppearance;
        void SelectFont(string id)
        {
            if (immersiveThemeId is not null) SetImmersiveLanguageFont(immersiveThemeId, language.Tag, id);
            else runtime.SetFontForLanguage(language.Tag, id);
        }
        string CurrentFontId() => immersiveThemeId is not null ? AndroidImmersiveFonts.Resolve(runtime.Settings, immersiveThemeId).FontId(language.Tag)
            : AndroidOverlayFonts.EffectiveFontId(CurrentAppearance(), language.Tag);
        var appearance = CurrentAppearance();
        string? selected = adding ? null : CurrentFontId();
        string dataRoot = runtime.DataRoot;
        var panel = Column();
        panel.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        PickerLabel(panel, $"选择{language.Name}字体", 18).AccessibilityHeading = true;
        var search = Input(panel, "搜索字体名或风格…", initialQuery ?? "", trackTheme: false);
        var statistics = PickerLabel(panel, "", 12, muted: true);
        var scroller = new ScrollView(this);
        var rows = Column();
        scroller.AddView(rows, -1, -2);
        int listHeight = Math.Min(Dp(420), (int)(Resources!.DisplayMetrics!.HeightPixels * .65));
        panel.AddView(scroller, new LinearLayout.LayoutParams(-1, listHeight, 1));
        var progressText = PickerLabel(panel, "", 12, muted: true);
        using var builder = CreateDialogBuilder();
        var dialog = fontPickerDialog = builder.SetView(panel)!.Create()!;
        activePickerKind = ActivePickerKind.FontPicker;
        activePickerCapture = () => dialog.IsShowing
            ? new FontPickerRestore(languageTag, adding, immersiveThemeId, search.Text ?? "") : null;
        dialogMotion.Add(rows);
        Button(panel, "导入本地字体", () =>
        {
            dialog.Dismiss();
            ChooseFontFile(language.Tag, onFontSelected, immersiveThemeId);
        }, tone: ButtonTone.Tonal, trackTheme: false);
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var downloadButtons = new List<Button>();
        IReadOnlyList<AndroidOverlayFonts.Option> choices = [];
        DownloadableFontSpec[] pending = [];
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool wasDownloading = runtime.FontPacks.Progress.IsRunning;
        int loadRevision = 0;
        int renderRevision = 0;
        search.TextChanged += (_, _) => RenderRows(resetScroll: true);
        fontPickerRefresh = state =>
        {
            Set(progressText, state.Message);
            Show(progressText, state.Message.Length > 0);
            foreach (var button in downloadButtons) Enable(button, !state.IsRunning);
            if (!state.IsRunning && wasDownloading) _ = LoadRows();
            wasDownloading = state.IsRunning;
        };
        dialog.DismissEvent += (_, _) =>
        {
            dialogMotion.Remove(rows);
            AndroidMotion.Reset(rows);
            if (ReferenceEquals(fontPickerDialog, dialog))
            {
                ClearPicker(ActivePickerKind.FontPicker);
                fontPickerDialog = null;
                fontPickerRefresh = null;
            }
            lifetime.Cancel();
            lifetime.Dispose();
            dialog.Dispose();
        };
        panel.FocusableInTouchMode = true;
        panel.RequestFocus();
        ShowDialog(dialog, hasInput: true);
        fontPickerRefresh(runtime.FontPacks.Progress);
        _ = LoadRows();

        async Task LoadRows()
        {
            int load = ++loadRevision;
            string? selectedAtLoad = selected;
            try
            {
                var (loadedChoices, loadedPacks) = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var ids = AndroidOverlayFonts.GetDownloadedPackIds(dataRoot);
                    return (AndroidOverlayFonts.GetAvailableFontsForLanguage(dataRoot, language.Tag, selectedAtLoad, ids),
                        ids.ToHashSet(StringComparer.OrdinalIgnoreCase));
                }, token).ConfigureAwait(false);
                handler.Post(() =>
                {
                    if (token.IsCancellationRequested || load != loadRevision || !ReferenceEquals(fontPickerDialog, dialog)) return;
                    installed = loadedPacks;
                    choices = adding && selectedAtLoad is null
                        ? loadedChoices.Where(option => option.Id.Length > 0).ToArray() : loadedChoices;
                    pending = AndroidOverlayFontCatalog.GetDownloadableForLanguage(language.Tag)
                        .Where(font => !installed.Contains(font.Id)).ToArray();
                    RenderRows(resetScroll: false);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        void RenderRows(bool resetScroll)
        {
            if (token.IsCancellationRequested) return;
            int render = ++renderRevision;
            if (resetScroll) scroller.ScrollTo(0, 0);
            int scrollY = scroller.ScrollY;
            string query = search.Text?.Trim() ?? "";
            var filteredChoices = query.Length == 0 ? choices : choices.Where(option =>
                Matches(option.Id, OptionName(option), AndroidOverlayFontCatalog.FindDownloadable(option.Id)?.StyleTag)).ToArray();
            var filteredPending = query.Length == 0 ? pending : pending.Where(font => Matches(font.Id, font.Name, font.StyleTag)).ToArray();
            Set(statistics, query.Length == 0 ? $"可用 {choices.Count} 款 · 可下载 {pending.Length} 款"
                : $"匹配 {filteredChoices.Count}/{choices.Count} 款");
            rows.RemoveAllViews();
            downloadButtons.Clear();
            var uncached = new List<(string Id, TextView Name, TextView Sample)>();
            foreach (var option in filteredChoices)
            {
                bool checkedOption = StringComparer.OrdinalIgnoreCase.Equals(selected, option.Id);
                string name = OptionName(option);
                var row = Row(rows);
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(Dp(10), Dp(7), Dp(8), Dp(7));
                row.Background = theme.RowBackground();
                row.Clickable = row.Focusable = true;
                row.Click += (_, _) =>
                {
                    SelectFont(option.Id);
                    onFontSelected(language.Tag);
                    dialog.Dismiss();
                };
                var text = Column();
                row.AddView(text, new LinearLayout.LayoutParams(0, -2, 1));
                var title = PickerLabel(text, name, 16, singleLine: true);
                var sample = PickerLabel(text, language.Sample, 12.5f, muted: true, singleLine: true);
                SetFontLocale(title, language);
                SetFontLocale(sample, language);
                if (AndroidOverlayFonts.TryGetCachedTypeface(option.Id, appearance.Weight, dataRoot, out var face))
                    title.Typeface = sample.Typeface = face;
                else
                    uncached.Add((option.Id, title, sample));
                string badge = (checkedOption, installed.Contains(option.Id)) switch
                {
                    (true, true) => "已选 · 已下载",
                    (true, false) => "已选",
                    (false, true) => "已下载",
                    _ => ""
                };
                if (badge.Length > 0)
                {
                    var label = new TextView(this) { Text = badge, TextSize = 11 };
                    label.SetTextColor(theme.Accent);
                    row.AddView(label, -2, -2);
                }
                row.ContentDescription = badge.Length == 0 ? name : $"{name} · {badge}";
            }

            if (filteredPending.Length > 0)
            {
                PickerLabel(rows, "扩展风格字体（下载后永久保留，更新免重下）", 14).AccessibilityHeading = true;
                downloadButtons.Add(Button(rows, "一键下载本语言",
                    () => runtime.FontPacks.StartDownloadLanguage(language.Tag), trackTheme: false));
                foreach (var font in filteredPending)
                {
                    var row = Row(rows);
                    row.SetGravity(GravityFlags.CenterVertical);
                    var text = Column();
                    row.AddView(text, new LinearLayout.LayoutParams(0, -2, 1));
                    PickerLabel(text, $"{font.Name} · {font.StyleTag}", 14);
                    downloadButtons.Add(Button(row, $"{font.ApproxBytes / 1_000_000d:F1} MB 下载", () =>
                    {
                        var before = CurrentAppearance();
                        var immersivePreference = immersiveThemeId is null ? null : AndroidImmersiveFonts.GetProfile(runtime.Settings, immersiveThemeId);
                        string previous = CurrentFontId();
                        runtime.FontPacks.StartDownloadSingle(font.Id, id =>
                        {
                            if (token.IsCancellationRequested || IsDestroyed || IsFinishing ||
                                !ReferenceEquals(fontPickerDialog, dialog) || !dialog.IsShowing)
                                return;
                            var current = CurrentAppearance();
                            if ((immersiveThemeId is null || immersivePreference == AndroidImmersiveFonts.GetProfile(runtime.Settings, immersiveThemeId)) &&
                                current.Preset == before.Preset && CurrentFontId() == previous)
                            {
                                SelectFont(id);
                                onFontSelected(language.Tag);
                            }
                            if (token.IsCancellationRequested || IsDestroyed || IsFinishing ||
                                !ReferenceEquals(fontPickerDialog, dialog) || !dialog.IsShowing)
                                return;
                            selected = CurrentFontId();
                            _ = LoadRows();
                        });
                    }, trackTheme: false, wrapInRow: true));
                }
            }
            foreach (var button in downloadButtons) Enable(button, !runtime.FontPacks.Progress.IsRunning);
            if (rows.ChildCount > 0 && resumed && AndroidMotion.SystemEnabled) AndroidMotion.Enter(rows, .80f, .995f, 0f, 0f, 150);
            else AndroidMotion.Reset(rows);
            scroller.Post(() => { if (!token.IsCancellationRequested && render == renderRevision) scroller.ScrollTo(0, scrollY); });
            _ = Task.Run(() =>
            {
                foreach (var (id, title, sample) in uncached)
                {
                    if (token.IsCancellationRequested || render != Volatile.Read(ref renderRevision)) return;
                    var face = AndroidOverlayFonts.ResolveTypeface(id, appearance.Weight, dataRoot);
                    handler.Post(() =>
                    {
                        if (!token.IsCancellationRequested && render == renderRevision) title.Typeface = sample.Typeface = face;
                    });
                }
            }, token);

            bool Matches(string id, string name, string? style) =>
                name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                style?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        }

        string OptionName(AndroidOverlayFonts.Option option) =>
            option.Id.Length == 0 ? "恢复语言默认字体" : option.Name;

        TextView PickerLabel(LinearLayout parent, string value, float size, bool muted = false, bool singleLine = false)
        {
            var label = new TextView(this) { Text = value, TextSize = size };
            label.SetTextColor(muted ? theme.Muted : theme.Text);
            label.SetSingleLine(singleLine);
            if (singleLine) label.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            parent.AddView(label, -1, -2);
            return label;
        }
    }

    private void ChooseFontLanguage(string title, IEnumerable<LyricFontLanguage> languages, string? selected, Action<string> onSelected) =>
        ChooseOverlayOption(title, languages.Select(language => new AndroidOverlayFonts.Option(language.Tag, $"{language.Name} · {language.Tag}")),
            selected, onSelected);

    private void ChooseOverlayOption(string title, IEnumerable<AndroidOverlayFonts.Option> choices, string? selected, Action<string> onSelected)
    {
        var list = Column();
        list.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        Label(list, title, 18, title: true).AccessibilityHeading = true;
        var picker = new ScrollView(this);
        var options = Column();
        picker.AddView(options, -1, -2);
        list.AddView(picker, -1, Math.Min(Dp(360), Resources!.DisplayMetrics!.HeightPixels / 2));
        using var builder = CreateDialogBuilder();
        var dialog = builder.SetView(list)!.Create()!;
        dialog.DismissEvent += (_, _) => dialog.Dispose();
        foreach (var option in choices)
        {
            var item = Button(options, option.Name, () =>
            {
                dialog.Dismiss();
                onSelected(option.Id);
            }, selected: () => StringComparer.OrdinalIgnoreCase.Equals(selected, option.Id), trackTheme: false,
                tone: ButtonTone.Segment);
            item.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
            item.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        }
        ShowDialog(dialog);
    }

    private void ChooseFontFile(string language, Action<string> onFontSelected, string? immersiveThemeId = null)
    {
        pendingFontLanguage = language;
        pendingFontPreview = onFontSelected;
        pendingImmersiveFontThemeId = immersiveThemeId;
        Choose(FontDocument);
    }

    private void RefreshBatch() => batchRefresh?.Invoke();

    private (bool Overlay, bool Listener, bool Notifications) Permissions()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        return (Settings.CanDrawOverlays(this), manager.IsNotificationListenerAccessGranted(LyricsNotificationListenerService.ComponentName),
            manager.AreNotificationsEnabled());
    }

    private bool HasAllPermissions()
    {
        var (overlay, listener, notifications) = Permissions();
        return overlay && listener && notifications;
    }

    private void GrantNextPermission()
    {
        var (overlay, listener, notifications) = Permissions();
        if (!overlay) RequestOverlay();
        else if (!listener) LaunchSettings(Settings.ActionNotificationListenerSettings);
        else if (!notifications) RequestNotifications();
    }

    private void RequestOverlay() => LaunchSettings(Settings.ActionManageOverlayPermission,
        global::Android.Net.Uri.Parse("package:" + PackageName));

    private void RequestNotifications()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationRequest);
        else
        {
            using var intent = new Intent(Settings.ActionAppNotificationSettings);
            intent.PutExtra(Settings.ExtraAppPackage, PackageName);
            StartActivity(intent);
        }
    }

    private void StartBatch()
    {
        var selected = Sources[source];
        if (selected == "mediastore")
        {
            string permission = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? global::Android.Manifest.Permission.ReadMediaAudio : global::Android.Manifest.Permission.ReadExternalStorage;
            if (CheckSelfPermission(permission) != Permission.Granted)
            {
                pendingBatchPermissionSource = selected;
                RequestPermissions([permission], AudioRequest);
                return;
            }
        }
        using var intent = LyricsOverlayService.Command(this, LyricsOverlayService.BatchAction);
        intent.PutExtra("source", selected);
        if (selected is "json" or "musicdb") intent.PutExtra("path", batchPath.Trim());
        if (runtime.Settings.BatchMaxPerRun > 0) intent.PutExtra("max", runtime.Settings.BatchMaxPerRun);
        StartCommand(intent);
    }

    private void StartAlbumPrefetch()
    {
        var target = runtime.Media.Latest?.Track;
        var check = runtime.Batch.CheckStart("album", target);
        if (check != BatchStartResult.Started || target is null)
        {
            ToastText(AndroidBatchPrefetchController.AlbumStartMessage(
                check == BatchStartResult.Started ? BatchStartResult.MissingAlbum : check));
            return;
        }
        using var intent = LyricsOverlayService.Command(this, LyricsOverlayService.PrefetchAlbumAction);
        intent.PutExtra("expectedTitle", target.Title);
        intent.PutExtra("expectedArtist", target.Artist);
        intent.PutExtra("expectedAlbum", target.Album);
        StartCommand(intent);
    }

    private void Choose(int request)
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        if (request == FontDocument) intent.PutExtra(Intent.ExtraAllowMultiple, true);
        StartActivityForResult(intent, request);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == FontDocument)
        {
            string? language = pendingFontLanguage;
            var onFontSelected = pendingFontPreview;
            var immersiveThemeId = pendingImmersiveFontThemeId;
            pendingImmersiveFontThemeId = null;
            pendingFontLanguage = null;
            pendingFontPreview = null;
            if (resultCode != Result.Ok || data is null) return;
            var sources = new List<string>();
            using var clip = data.ClipData;
            if (clip is not null)
            {
                for (int i = 0; i < clip.ItemCount; i++)
                {
                    using var item = clip.GetItemAt(i);
                    if (item?.Uri?.ToString() is { } source) sources.Add(source);
                }
            }
            if (sources.Count == 0 && data.Data?.ToString() is { } single) sources.Add(single);
            if (sources.Count > 0) ImportOverlayFonts(sources, language, onFontSelected, immersiveThemeId);
            return;
        }
        if (resultCode != Result.Ok || data?.Data is not { } uri) return;
        if (requestCode == LogExportDocument)
        {
            ExportDiagnostics(uri);
        }
        else if (requestCode == DesktopDocument)
        {
            desktopPath = uri.ToString()!;
            ImportDesktop(desktopPath);
        }
        else if (requestCode == BatchDocument)
        {
            try { ContentResolver!.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission); }
            catch (Java.Lang.SecurityException) { }
            batchPath = uri.ToString()!;
        }
        Refresh();
    }

    private async void ImportOverlayFonts(IReadOnlyList<string> pathsOrUris, string? language, Action<string>? onFontSelected, string? immersiveThemeId = null)
    {
        try
        {
            var imported = immersiveThemeId is not null
                ? await Task.Run(() => AndroidOverlayFonts.ImportBatchAsync(this, runtime.DataRoot, pathsOrUris))
                : await runtime.ImportFontFilesAsync(pathsOrUris, language);
            if (immersiveThemeId is not null)
            {
                AndroidOverlayFonts.InvalidateCache();
                SetImmersiveLanguageFont(immersiveThemeId, language ?? LyricFontLanguages.SystemLanguage, imported[0]);
            }
            if (language is not null) onFontSelected?.Invoke(language);
            string appliedDisplayName = AndroidOverlayFontCatalog.DisplayName(imported[0]);
            string message = imported.Count == 1 ? "已导入并选用字体" : $"已导入 {imported.Count} 款字体，并选用 {appliedDisplayName}";
            Toast.MakeText(this, message, ToastLength.Short)?.Show();
        }
        catch (Exception e)
        {
            runtime.Log.Warn("AndroidFonts", "Could not import the font.", e);
            Toast.MakeText(this, e is InvalidDataException ? e.Message : "字体导入失败，请检查文件与读取权限",
                ToastLength.Short)?.Show();
        }
    }

    private async void ImportDesktop(string path)
    {
        if (runtime.Importing) return;
        if (string.IsNullOrWhiteSpace(path))
        {
            Toast.MakeText(this, "请选择文件或输入路径", ToastLength.Short)?.Show();
            return;
        }
        try { await runtime.ImportDesktopAsync(path.Trim()); }
        catch (Exception) { Refresh(); }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AudioRequest)
        {
            var pending = pendingBatchPermissionSource;
            pendingBatchPermissionSource = null;
            bool requestedMediaStore = pending == "mediastore"
                || (pending is null && Sources[source] == "mediastore");
            if (grantResults.Length > 0 && grantResults[0] == Permission.Granted && requestedMediaStore)
            {
                source = Array.IndexOf(Sources, "mediastore");
                updateBatchSourceUi?.Invoke();
                StartBatch();
            }
        }
        Refresh();
    }

    private async void Control(string command)
    {
        try { await runtime.Media.ControlAsync(command); }
        catch (Java.Lang.RuntimeException e)
        {
            runtime.Log.Warn("AndroidMedia", "Transport control unavailable.", e);
            Toast.MakeText(this, "播放器暂不可控", ToastLength.Short)?.Show();
        }
    }

    private void ToggleService()
    {
        var action = !runtime.OverlayRunning ? LyricsOverlayService.StartAction
            : runtime.Batch.IsRunning || runtime.AlbumApply.IsRunning ? LyricsOverlayService.StopOverlayAction
            : LyricsOverlayService.StopAction;
        using var intent = LyricsOverlayService.Command(this, action);
        if (!StartCommand(intent) && action == LyricsOverlayService.StopAction) StopService(intent);
    }

    private bool StartCommand(Intent intent)
    {
        try
        {
            StartForegroundService(intent);
            return true;
        }
        catch (Java.Lang.RuntimeException e)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not start foreground service.", e);
            ToastText("无法启动悬浮服务");
            return false;
        }
    }

    private void LaunchSettings(string action, global::Android.Net.Uri? uri = null)
    {
        using var intent = uri is null ? new Intent(action) : new Intent(action, uri);
        StartActivity(intent);
    }

    private sealed class Insets(Action<int, int, int, int, int, int> apply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                int imeBottom = insets.GetInsets(WindowInsets.Type.Ime()).Bottom;
                int corner = OperatingSystem.IsAndroidVersionAtLeast(31) ? Math.Max(
                    insets.GetRoundedCorner((int)RoundedCornerPosition.BottomLeft)?.Radius ?? 0,
                    insets.GetRoundedCorner((int)RoundedCornerPosition.BottomRight)?.Radius ?? 0) : 0;
                apply(safe.Left, safe.Top, safe.Right, safe.Bottom, imeBottom, corner);
            }
            return insets;
        }
    }

    private int Dp(float size) => theme.Dp(size);
    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };

    private LinearLayout Row(LinearLayout parent)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        parent.AddView(row, -1, -2);
        return row;
    }

    private void Style(Action apply)
    {
        styles.Add(apply);
        apply();
    }

    private (LinearLayout Left, LinearLayout Right) SplitColumns(LinearLayout parent, float leftWeight = 1f, float rightWeight = 1f)
    {
        var split = Row(parent);
        split.BaselineAligned = false;
        var left = Column();
        var right = Column();
        split.AddView(left, new LinearLayout.LayoutParams(0, -2, leftWeight) { RightMargin = Dp(4) });
        split.AddView(right, new LinearLayout.LayoutParams(0, -2, rightWeight) { LeftMargin = Dp(4) });
        return (left, right);
    }

    private LinearLayout Card(string? title = null, bool raised = false) => CardIn(body, title, raised);

    private LinearLayout CardIn(LinearLayout parent, string? title = null, bool raised = false)
    {
        var card = Column();
        Style(() =>
        {
            card.Background = theme.Card(raised);
            card.Elevation = theme.CardElevation(raised);
        });
        card.SetPadding(Dp(13), Dp(10), Dp(13), Dp(10));
        parent.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(9) });
        if (title is not null) Label(card, title, 18, title: true).AccessibilityHeading = true;
        return card;
    }

    private LinearLayout DetailFrame(LinearLayout parent)
    {
        var card = Column();
        card.Background = theme.DetailSurfaceBackground();
        card.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        parent.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });
        return card;
    }

    private class DetailScrollView : ScrollView
    {
        public DetailScrollView(Context context) : base(context) => NestedScrollingEnabled = true;

        public override bool DispatchTouchEvent(MotionEvent? e)
        {
            if (e?.ActionMasked == MotionEventActions.Down && (CanScrollVertically(1) || CanScrollVertically(-1)))
                Parent?.RequestDisallowInterceptTouchEvent(true);
            bool handled = base.DispatchTouchEvent(e);
            if (!handled || e?.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
                Parent?.RequestDisallowInterceptTouchEvent(false);
            return handled;
        }
    }

    private sealed class MaxHeightDetailScrollView(Context context, int maxHeightPx) : DetailScrollView(context)
    {
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            int height = MeasureSpec.GetMode(heightMeasureSpec) == MeasureSpecMode.Unspecified ? maxHeightPx :
                Math.Min(maxHeightPx, MeasureSpec.GetSize(heightMeasureSpec));
            base.OnMeasure(widthMeasureSpec, MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.AtMost));
        }
    }

    private void ConfigureLogScroll(ScrollView view, bool trackTheme = false)
    {
        void ApplyBackground() => view.Background = theme.Shape(theme.SubtleSurface, theme.InputCorner, theme.QuietBorder, Dp(1));
        if (trackTheme) Style(ApplyBackground);
        else ApplyBackground();
        view.ClipToOutline = true;
        view.SetClipToPadding(true);
        view.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        view.VerticalFadingEdgeEnabled = true;
        view.SetFadingEdgeLength(Dp(12));
    }

    private TextView Label(LinearLayout parent, string text, float size, bool muted = false, bool title = false)
    {
        var label = new TextView(this) { Text = text, TextSize = size };
        label.SetTextColor(muted ? theme.Muted : theme.Text);
        if (title) theme.StyleTitle(label);
        label.SetPadding(0, Dp(2), 0, Dp(2));
        parent.AddView(label, -1, -2);
        return label;
    }

    private TextView Badge(LinearLayout parent)
    {
        var label = new TextView(this) { TextSize = 11, Gravity = GravityFlags.Center };
        label.SetTextColor(theme.Muted);
        Style(() => label.Background = theme.BadgeBackground());
        label.SetPadding(Dp(5), Dp(3), Dp(5), Dp(3));
        if (parent.Orientation == Orientation.Horizontal) Weight(parent, label);
        else parent.AddView(label, -2, -2);
        return label;
    }

    private TextView ValueHeading(LinearLayout parent, string title, float size, bool heading = false)
    {
        var row = Row(parent);
        row.SetGravity(GravityFlags.CenterVertical);
        var label = Label(row, title, size, title: heading);
        label.AccessibilityHeading = heading;
        label.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1);
        var value = Badge(row);
        value.LayoutParameters = new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(8) };
        value.SetMinWidth(Dp(64));
        value.TextSize = 12;
        value.FontFeatureSettings = "tnum";
        value.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        return value;
    }

    private TextView StatTile(LinearLayout row, string title)
    {
        var tile = Column();
        Weight(row, tile);
        Style(() => tile.Background = theme.DetailSurfaceBackground());
        tile.SetPadding(Dp(3), Dp(4), Dp(3), Dp(4));
        var count = Label(tile, "0", 20);
        count.FontFeatureSettings = "tnum";
        count.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        count.Gravity = GravityFlags.Center;
        Label(tile, title, 11, muted: true).Gravity = GravityFlags.Center;
        return count;
    }

    private Action<string> SettingRow(LinearLayout parent, string title, Action click, bool inlineStatus = false,
        List<Action>? styleGroup = null, Action<TextView>? captureDetail = null)
    {
        var row = Row(parent);
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(Dp(10), Dp(5), Dp(8), Dp(5));
        row.SetMinimumHeight(Dp(48));
        ((LinearLayout.LayoutParams)row.LayoutParameters!).BottomMargin = Dp(3);
        row.Clickable = row.Focusable = true;
        row.Click += (_, _) => click();
        if (styleGroup is null) Style(() => row.Background = theme.RowBackground());
        else
        {
            row.Background = theme.RowBackground();
            styleGroup.Add(() => row.Background = theme.RowBackground());
        }
        var left = Column();
        row.AddView(left, new LinearLayout.LayoutParams(0, -2, 1));
        var name = Label(left, title, 13);
        name.ImportantForAccessibility = ImportantForAccessibility.No;
        TextView detail;
        if (inlineStatus)
        {
            detail = new TextView(this) { TextSize = 11 };
            detail.SetPadding(Dp(7), Dp(4), Dp(7), Dp(4));
            void BadgeStyle()
            {
                detail.SetTextColor(theme.Accent);
                detail.Background = theme.Shape(theme.SubtleSurface, theme.InputCorner);
            }
            Style(BadgeStyle);
            row.AddView(detail, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(6) });
        }
        else
        {
            detail = Label(left, "", 12, muted: true);
            var chevron = new TextView(this) { Text = "›", TextSize = 19, ImportantForAccessibility = ImportantForAccessibility.No };
            chevron.SetTextColor(theme.Muted);
            row.AddView(chevron, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(5) });
        }
        captureDetail?.Invoke(detail);
        detail.ImportantForAccessibility = ImportantForAccessibility.No;
        detail.SetSingleLine(true);
        detail.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        row.ContentDescription = title;
        return value =>
        {
            Set(detail, value);
            row.ContentDescription = value.Length == 0 ? title : $"{title} · {value}";
        };
    }

    private View Divider(LinearLayout parent, int margin = 8)
    {
        var line = new View(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        Style(() =>
        {
            if (theme.IsLiquid) line.Background = theme.DividerDrawable();
            else line.SetBackgroundColor(theme.QuietBorder);
        });
        parent.AddView(line, new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(margin), BottomMargin = Dp(margin) });
        return line;
    }

    private (Button Reset, Button[] Steps) OffsetControls(LinearLayout parent, bool global)
    {
        var row = SegmentTrack(parent);
        void Adjust(int ms)
        {
            if (global) runtime.AdjustGlobalOffset(ms);
            else runtime.AdjustSongOffset(ms);
        }
        var earlierLarge = SegmentButton(row, "−0.5s", () => Adjust(-500), compact: true);
        var earlierSmall = SegmentButton(row, "−0.1s", () => Adjust(-100), compact: true);
        var reset = SegmentButton(row, "重置", () =>
        {
            if (global) runtime.SetGlobalOffset(0);
            else runtime.SetSongOffset(0);
        }, () => Math.Abs(global ? runtime.GlobalOffsetMs : runtime.SongOffsetMs) >= 1, compact: true);
        var laterSmall = SegmentButton(row, "+0.1s", () => Adjust(100), compact: true);
        var laterLarge = SegmentButton(row, "+0.5s", () => Adjust(500), compact: true);
        return (reset, [earlierLarge, earlierSmall, laterSmall, laterLarge]);
    }

    private Button TransportButton(LinearLayout row, string description, Func<string> icon, Action click,
        bool primary = false, Action? beforeReplace = null)
    {
        var button = Button(row, "", click, primary, weight: primary ? 1.35f : 1, tone: primary ? ButtonTone.Primary : ButtonTone.Ghost,
            pressScale: .94f);
        button.ContentDescription = description;
        SetButtonHeight(button, 48);
        Style(() =>
        {
            beforeReplace?.Invoke();
            SetTransportIcon(button, icon(), primary);
        });
        return button;
    }

    private AndroidThemeRenderer.TransportGlyph SetTransportIcon(Button button, string icon, bool primary)
    {
        var glyph = theme.TransportIcon(icon, primary ? theme.AccentText : theme.Text);
        var foreground = new LayerDrawable([glyph]);
        foreground.SetLayerSize(0, Dp(22), Dp(22));
        foreground.SetLayerGravity(0, GravityFlags.Center);
        var previous = button.Foreground as LayerDrawable;
        var oldGlyph = previous is { NumberOfLayers: 1 }
            ? previous.GetDrawable(0) as AndroidThemeRenderer.TransportGlyph : null;
        button.Foreground = foreground;
        oldGlyph?.Dispose();
        return glyph;
    }

    private AlertDialog.Builder CreateDialogBuilder() =>
        theme.IsLiquid && OperatingSystem.IsAndroidVersionAtLeast(31) && IsCrossWindowBlurEnabled()
            ? new AlertDialog.Builder(this, global::Android.Resource.Style.ThemeMaterialPanel)
            : new AlertDialog.Builder(this);

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private bool IsCrossWindowBlurEnabled() => WindowManager?.IsCrossWindowBlurEnabled == true;

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private static void SetDialogBackgroundBlur(Window window, int radius) => window.SetBackgroundBlurRadius(radius);

    private void ShowDialog(AlertDialog dialog, bool hasInput = false)
    {
        if (hasInput) dialog.Window?.SetSoftInputMode(SoftInput.StateAlwaysHidden | SoftInput.AdjustResize);
        dialog.Show();
        if (dialog.Window is { } window)
        {
            bool backdropActive = theme.IsLiquid && OperatingSystem.IsAndroidVersionAtLeast(31) && IsCrossWindowBlurEnabled();
            window.SetBackgroundDrawable(theme.DialogSurface(backdropActive));
            if (backdropActive && OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                int targetWidth = Math.Min(Dp(420), (int)Math.Round(Resources!.DisplayMetrics!.WidthPixels * 0.88f));
                window.SetLayout(targetWidth, ViewGroup.LayoutParams.WrapContent);
                window.SetFormat(Format.Translucent);
                window.DecorView.ClipToOutline = true;
                SetDialogBackgroundBlur(window, Dp(16));
            }
        }
        if (dialog.Window?.FindViewById(global::Android.Resource.Id.Content) is { } content && AndroidMotion.SystemEnabled)
        {
            dialogMotion.Add(content);
            dialog.DismissEvent += (_, _) =>
            {
                dialogMotion.Remove(content);
                AndroidMotion.Reset(content);
            };
            AndroidMotion.Enter(content, .78f, .99f, 0f, Dp(3), 150);
        }
    }

    private void Weight(LinearLayout parent, View view, float weight = 1f)
    {
        parent.AddView(view, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, weight)
        {
            LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(3), BottomMargin = Dp(3)
        });
    }

    private Button Button(LinearLayout parent, string text, Action? click, bool primary = false, Func<bool>? selected = null,
        bool trackTheme = true, float weight = 1f, ButtonTone? tone = null, bool wrapInRow = false, float pressScale = .95f)
    {
        var button = new Button(this) { Text = text, TextSize = 13, Gravity = GravityFlags.Center };
        button.SetIncludeFontPadding(false);
        SetButtonHeight(button, 44);
        button.SetAllCaps(false);
        button.SetMinimumWidth(0);
        button.SetMinWidth(0);
        var buttonTone = tone ?? (primary ? ButtonTone.Primary : selected is null ? ButtonTone.Neutral : ButtonTone.Tonal);
        if (trackTheme) Style(() => theme.StyleButton(button, buttonTone, selected?.Invoke()));
        else theme.StyleButton(button, buttonTone, selected?.Invoke());
        button.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
        if (click is not null)
        {
            button.Click += (_, _) => click();
            AndroidMotion.AttachPressScale(button, pressScale);
        }
        if (parent.Orientation == Orientation.Horizontal && wrapInRow) parent.AddView(button, -2, -2);
        else if (parent.Orientation == Orientation.Horizontal) Weight(parent, button, weight);
        else parent.AddView(button, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(4) });
        return button;
    }

    private LinearLayout SegmentTrack(LinearLayout parent)
    {
        var row = Row(parent);
        row.SetPadding(Dp(3), Dp(3), Dp(3), Dp(3));
        Style(() => row.Background = theme.SegmentTrack());
        var margins = (LinearLayout.LayoutParams)row.LayoutParameters!;
        margins.TopMargin = Dp(4);
        margins.BottomMargin = Dp(4);
        return row;
    }

    private Button SegmentButton(LinearLayout row, string text, Action click, Func<bool>? selected = null, bool compact = false)
    {
        var button = Button(row, text, click, selected: selected, tone: ButtonTone.Segment);
        button.TextSize = 12;
        SetButtonHeight(button, compact ? 34 : 38);
        button.SetPadding(Dp(2), Dp(4), Dp(2), Dp(4));
        button.LayoutParameters = new LinearLayout.LayoutParams(0, -1, 1);
        return button;
    }

    private Button CompactButton(LinearLayout row, string text, Action? click, Func<bool>? selected = null,
        bool trackTheme = true, ButtonTone? tone = null)
    {
        var button = Button(row, text, click, selected: selected, trackTheme: trackTheme,
            tone: tone ?? (selected is null ? ButtonTone.Ghost : ButtonTone.Tonal));
        button.TextSize = 11;
        button.SetSingleLine(true);
        SetButtonHeight(button, 36);
        button.SetPadding(Dp(2), Dp(3), Dp(2), Dp(3));
        return button;
    }

    private void SetButtonHeight(Button button, int dp)
    {
        button.SetMinimumHeight(Dp(dp));
        button.SetMinHeight(Dp(dp));
    }

    private EditText Input(LinearLayout parent, string hint, string initial, Action<string>? update = null, bool trackTheme = true)
    {
        var field = new EditText(this) { Text = initial, Hint = hint, TextSize = 14 };
        field.SetSingleLine(true);
        void ApplyStyle()
        {
            field.BackgroundTintList = null;
            field.Background = theme.InputBackground();
            field.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
            field.SetTextColor(theme.Text);
            field.SetHintTextColor(theme.Muted);
        }
        if (trackTheme) Style(ApplyStyle);
        else ApplyStyle();
        if (update is not null) field.TextChanged += (_, _) => update(field.Text ?? "");
        parent.AddView(field, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(4), BottomMargin = Dp(4) });
        return field;
    }

    private ProgressBar Progress(LinearLayout parent, int height = 5)
    {
        var progress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
        Style(() => ApplyProgressStyle(progress));
        parent.AddView(progress, new LinearLayout.LayoutParams(-1, Dp(height)) { TopMargin = Dp(8), BottomMargin = Dp(2) });
        return progress;
    }

    private Action Toggle(LinearLayout parent, string title, Func<AndroidSettings, bool> read,
        Func<AndroidSettings, bool, AndroidSettings> write)
    {
        var toggle = new Switch(this) { Text = title, Checked = read(runtime.Settings) };
        toggle.SetMinHeight(Dp(46));
        toggle.SetTextColor(theme.Text);
        Style(() => theme.StyleSwitch(toggle));
        parent.AddView(toggle, -1, -2);
        toggle.CheckedChange += (_, args) =>
        {
            if (args.IsChecked != read(runtime.Settings)) runtime.UpdateSettings(s => write(s, args.IsChecked));
        };
        return () => toggle.Checked = read(runtime.Settings);
    }

    private Action Slider(LinearLayout parent, string name, string unit, int min, int max,
        Func<int> read, Action<int, bool> write)
    {
        var valueLabel = ValueHeading(parent, name, 14);
        var slider = new SeekBar(this) { Max = max - min, ContentDescription = name };
        Style(() =>
        {
            ApplyProgressStyle(slider);
            slider.ThumbTintList = null;
            slider.SetThumb(theme.SeekThumb());
            slider.ThumbOffset = Dp(9);
            slider.SplitTrack = false;
        });
        parent.AddView(slider, -1, Dp(38));
        bool tracking = false;
        slider.StartTrackingTouch += (_, _) => tracking = true;
        slider.StopTrackingTouch += (_, _) =>
        {
            tracking = false;
            runtime.PersistSettings();
        };
        slider.ProgressChanged += (_, args) =>
        {
            if (args.FromUser) write(args.Progress + min, !tracking);
        };
        return () =>
        {
            int value = Math.Clamp(read(), min, max);
            Set(valueLabel, $"{value}{unit}");
            if (slider.Progress != value - min) slider.Progress = value - min;
        };
    }

    private void ApplyProgressStyle(ProgressBar progress)
    {
        progress.ProgressTintList = null;
        progress.ProgressBackgroundTintList = null;
        progress.SecondaryProgressTintList = null;
        progress.ProgressDrawable = theme.ProgressTrack();
    }

    private void Select(Button button, bool selected, ButtonTone tone = ButtonTone.Tonal)
    {
        if (button.Selected != selected) theme.StyleButton(button, tone, selected);
    }

    private void Enable(Button button, bool enabled)
    {
        button.Enabled = enabled;
        button.Alpha = enabled ? 1 : theme.DisabledButtonAlpha;
    }

    private static void Show(View view, bool show)
    {
        var visibility = show ? ViewStates.Visible : ViewStates.Gone;
        if (view.Visibility != visibility) view.Visibility = visibility;
    }

    private static void SetFadedVisibility(View view, bool visible, long duration, bool animate)
    {
        var motion = view.Animate()!;
        motion.Cancel();
        view.ImportantForAccessibility = visible
            ? view is ViewGroup ? ImportantForAccessibility.Auto : ImportantForAccessibility.No
            : ImportantForAccessibility.NoHideDescendants;
        if (view is ViewGroup group)
        {
            group.DescendantFocusability = visible ? DescendantFocusability.BeforeDescendants : DescendantFocusability.BlockDescendants;
            if (!visible && group.HasFocus) group.ClearFocus();
        }
        if (!animate)
        {
            view.Alpha = visible ? 1f : 0f;
            Show(view, visible);
            return;
        }
        if (visible) Show(view, true);
        motion.Alpha(visible ? 1f : 0f)!.SetDuration(duration)!.SetStartDelay(0)!
            .SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        if (!visible) motion.WithEndAction(new Java.Lang.Runnable(() => Show(view, false)));
        motion.Start();
    }

    private static void Set(TextView target, string text)
    {
        if (target.Text != text) target.Text = text;
    }

    private static string Time(double? ms) => ms is >= 0 ? TimeSpan.FromMilliseconds(ms.Value).ToString(@"m\:ss") : "—";
}
