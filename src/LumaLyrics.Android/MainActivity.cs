using Android.Animation;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using ColorStateList = Android.Content.Res.ColorStateList;
using Settings = Android.Provider.Settings;

namespace LumaLyrics.Android;

[Activity(Name = "com.lumalyrics.android.MainActivity", Label = "Luma Lyrics", MainLauncher = true, Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout)]
public sealed class MainActivity : Activity
{
    private const int AudioRequest = 1, NotificationRequest = 2, BatchDocument = 3, DesktopDocument = 4, FontDocument = 5;
    private static readonly string[] Pages = ["播放", "词库", "设置"];
    private static readonly string[] Sources = ["history", "mediastore", "json", "musicdb"];
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly List<Action> styles = [];
    private readonly int[] positions = new int[3];
    private AndroidAppRuntime runtime = null!;
    private AndroidThemeRenderer theme = null!;
    private LinearLayout root = null!, body = null!;
    private ScrollView scroll = null!;
    private Action? refresh, tick, batchRefresh;
    private CancellationTokenSource? previewCts;
    private TextView? cacheLogs;
    private Action? pendingCacheRead;
    private long lastCacheReadTicks;
    private bool cacheReadRunning;
    private Bitmap? palette;
    private AndroidSettings? lastSettings;
    private int page, source;
    private int overlayEditorTab, previewDesktop;
    private View? overlayEditor;
    private bool resumed;
    private string desktopPath = "", batchPath = "";

    private bool IsLandscape => Resources!.Configuration!.Orientation == global::Android.Content.Res.Orientation.Landscape ||
        Resources.DisplayMetrics!.WidthPixels > Resources.DisplayMetrics.HeightPixels;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        RequestWindowFeature(WindowFeatures.NoTitle);
        if (Window?.Attributes is { } attrs)
        {
            attrs.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges;
            Window.Attributes = attrs;
        }
        runtime = AndroidAppRuntime.Get(this);
        page = state?.GetInt("page") ?? 0;
        source = state?.GetInt("source") ?? 0;
        desktopPath = state?.GetString("desktopPath") ?? "";
        batchPath = state?.GetString("batchPath") ?? "";
        overlayEditorTab = state?.GetInt("overlayEditorTab") ?? 0;
        previewDesktop = state?.GetInt("previewDesktop") ?? 0;
        if (state?.GetIntArray("positions") is { Length: 3 } savedPos) Array.Copy(savedPos, positions, 3);
        if (state is null) ApplyPageIntent(Intent);
        Render(false);
        if (state is null && Intent?.GetBooleanExtra("focusOverlay", false) == true) FocusOverlayEditor();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        int previous = page;
        ApplyPageIntent(intent);
        if (page != previous)
        {
            positions[previous] = scroll.ScrollY;
            Render(false);
        }
        if (intent?.GetBooleanExtra("focusOverlay", false) == true) FocusOverlayEditor();
    }

    private void ApplyPageIntent(Intent? intent)
    {
        if (intent?.GetBooleanExtra("focusOverlay", false) == true) page = 2;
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
            current.ScrollTo(0, editor.Top);
        }
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        if (scroll is not null) positions[page] = scroll.ScrollY;
        state.PutInt("page", page);
        state.PutInt("source", source);
        state.PutString("desktopPath", desktopPath);
        state.PutString("batchPath", batchPath);
        state.PutInt("overlayEditorTab", overlayEditorTab);
        state.PutInt("previewDesktop", previewDesktop);
        state.PutIntArray("positions", positions);
        base.OnSaveInstanceState(state);
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (scroll is not null) positions[page] = scroll.ScrollY;
        Render(false);
    }

    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        runtime.Changed += Refresh;
        runtime.Batch.Changed += RefreshBatch;
        runtime.Media.Refresh();
        Refresh();
        RefreshBatch();
        Tick();
    }

    protected override void OnPause()
    {
        resumed = false;
        handler.RemoveCallbacks(Tick);
        CancelSourcePreview();
        pendingCacheRead = null;
        body.Animate()?.Cancel();
        body.Alpha = 1;
        body.TranslationY = 0;
        runtime.Changed -= Refresh;
        runtime.Batch.Changed -= RefreshBatch;
        runtime.PersistSettings();
        base.OnPause();
    }

    private void Render(bool animate)
    {
        CancelSourcePreview();
        cacheLogs = null;
        pendingCacheRead = null;
        body?.Animate()?.Cancel();
        styles.Clear();
        refresh = tick = batchRefresh = null;
        overlayEditor = null;
        lastSettings = null;
        theme = new(this, AppThemes.Find(runtime.Settings.UiTheme));
        palette = runtime.Media.CurrentArtwork;
        theme.SetArtwork(palette);
        root = Column();
        Style(() => root.Background = theme.Background());
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                Window!.SetDecorFitsSystemWindows(false);
            root.SetOnApplyWindowInsetsListener(new Insets());
        }
        else root.SetFitsSystemWindows(true);
        bool landscape = IsLandscape;
        if (landscape)
        {
            var header = Row(root);
            header.SetGravity(GravityFlags.CenterVertical);
            header.SetPadding(Dp(14), Dp(4), Dp(14), Dp(4));
            Style(() => header.Background = theme.Card(true));
            var appTitle = new TextView(this) { Text = "Luma Lyrics", TextSize = 18 };
            appTitle.SetTextColor(theme.Text);
            theme.StyleTitle(appTitle);
            appTitle.SetSingleLine(true);
            header.AddView(appTitle, new LinearLayout.LayoutParams(-2, -2) { RightMargin = Dp(14) });
            AddTabs(header);
        }
        else Label(root, "Luma Lyrics", 23, title: true).SetPadding(Dp(18), Dp(10), Dp(18), Dp(8));
        scroll = new ScrollView(this) { FillViewport = true };
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        body = Column();
        if (landscape) body.SetPadding(Dp(12), Dp(6), Dp(12), Dp(8));
        else body.SetPadding(Dp(14), Dp(4), Dp(14), Dp(10));
        scroll.AddView(body, -1, -2);
        if (!landscape)
        {
            var tabs = Row(root);
            tabs.SetPadding(Dp(10), Dp(3), Dp(10), Dp(5));
            Style(() => tabs.Background = theme.Card(true));
            AddTabs(tabs);
        }
        switch (page)
        {
            case 0: Playback(); break;
            case 1: Library(); break;
            case 2: Preferences(); break;
        }
        SetContentView(root);
        theme.SetSystemBars(Window!);
        root.RequestApplyInsets();
        refresh?.Invoke();
        tick?.Invoke();
        lastSettings = runtime.Settings;
        var current = scroll;
        int offset = positions[page];
        if (offset != 0) current.Post(() => current.ScrollTo(0, offset));
        if (animate && ValueAnimator.AreAnimatorsEnabled())
        {
            body.Alpha = .65f;
            body.TranslationY = Dp(6);
            body.Animate()?.Alpha(1)?.TranslationY(0)?.SetDuration(150)?.Start();
        }

        void AddTabs(LinearLayout bar)
        {
            for (int i = 0; i < Pages.Length; i++)
            {
                int index = i;
                var tab = Button(bar, Pages[i], () => SelectPage(index), selected: () => page == index);
                if (landscape) tab.SetMinHeight(Dp(38));
            }
        }
    }

    private void SelectPage(int index)
    {
        if (page == index) return;
        positions[page] = scroll.ScrollY;
        page = index;
        Render(true);
    }

    private void Refresh()
    {
        if (!resumed) return;
        if (AppThemes.Find(runtime.Settings.UiTheme).Id != theme.Theme.Id)
        {
            positions[page] = scroll.ScrollY;
            Render(false);
            return;
        }
        if (!ReferenceEquals(palette, runtime.Media.CurrentArtwork))
        {
            palette = runtime.Media.CurrentArtwork;
            theme.SetArtwork(palette);
            foreach (var apply in styles) apply();
        }
        refresh?.Invoke();
        tick?.Invoke();
        lastSettings = runtime.Settings;
    }

    private void Tick()
    {
        if (!resumed) return;
        if (runtime.Media.Latest?.Status == PlayState.Playing) tick?.Invoke();
        handler.PostDelayed(Tick, 200);
    }

    private void Playback()
    {
        bool landscape = IsLandscape;
        var (left, right) = landscape ? SplitColumns(body, .95f, 1.05f) : (body, body);
        var access = CardIn(left);
        var permissions = Label(access, "", 13, muted: true);
        var authorize = Button(access, "授予权限", GrantNextPermission, primary: true);
        var hero = CardIn(left, raised: true);
        var metadata = Row(hero);
        metadata.SetGravity(GravityFlags.CenterVertical);
        var artBox = new FrameLayout(this) { ClipToOutline = true };
        Style(() => artBox.Background = theme.Shape(theme.Accent, 14));
        int artSize = Dp(landscape ? 62 : 76);
        metadata.AddView(artBox, artSize, artSize);
        var note = new TextView(this) { Text = "♪", TextSize = 32, Gravity = GravityFlags.Center };
        note.SetTextColor(Color.ParseColor(theme.Theme.AccentText));
        artBox.AddView(note, -1, -1);
        var artwork = new ImageView(this) { ContentDescription = "专辑封面" };
        artwork.SetScaleType(ImageView.ScaleType.CenterCrop);
        artBox.AddView(artwork, -1, -1);
        Bitmap? displayed = null;
        var details = Column();
        details.SetPadding(Dp(12), 0, 0, 0);
        metadata.AddView(details, new LinearLayout.LayoutParams(0, -2, 1));
        var title = Label(details, "", 21, title: true);
        var artist = Label(details, "", 13, muted: true);
        var match = Badge(details);
        var progress = Progress(hero);
        var time = Label(hero, "", 12, muted: true);
        var transport = Row(hero);
        var previous = Button(transport, "上一首", () => Control("previous"));
        var play = Button(transport, "播放", () => Control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"), primary: true);
        var next = Button(transport, "下一首", () => Control("next"));

        var stage = CardIn(right);
        if (landscape) stage.SetMinimumHeight(Dp(210));
        stage.SetMinimumHeight(Dp(145));
        stage.SetGravity(GravityFlags.CenterVertical);
        var line = Label(stage, "", 22);
        line.SetTypeface(null, TypefaceStyle.Bold);
        var translation = Label(stage, "", 17);
        Style(() => translation.SetTextColor(theme.Accent));
        var following = Label(stage, "", 15, muted: true);
        foreach (var label in new[] { line, translation, following }) label.Gravity = GravityFlags.Center;
        var syncInfo = Label(stage, "", 12, muted: true);
        syncInfo.Gravity = GravityFlags.Center;
        syncInfo.SetPadding(0, Dp(10), 0, Dp(2));
        var syncRow = Row(stage);
        var earlierLarge = OffsetButton(syncRow, "−0.5s", () => runtime.AdjustSongOffset(-500));
        var earlierSmall = OffsetButton(syncRow, "−0.1s", () => runtime.AdjustSongOffset(-100));
        var resetSongOffset = OffsetButton(syncRow, "重置", () => runtime.SetSongOffset(0));
        var laterSmall = OffsetButton(syncRow, "+0.1s", () => runtime.AdjustSongOffset(100));
        var laterLarge = OffsetButton(syncRow, "+0.5s", () => runtime.AdjustSongOffset(500));

        var quick = CardIn(left);
        var first = Row(quick);
        var service = Button(first, "", ToggleService);
        var visible = Button(first, "", () => runtime.UpdateSettings(s => s with { OverlayVisible = !s.OverlayVisible }));
        var locked = Button(first, "", () => runtime.UpdateSettings(s => s with { OverlayLocked = !s.OverlayLocked }));
        var second = Row(quick);
        var center = Button(second, "", () => runtime.UpdateSettings(s => s with { OverlayCenterMode = !s.OverlayCenterMode }),
            selected: () => runtime.Settings.OverlayCenterMode);
        var translated = Button(second, "", () => runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }),
            selected: () => runtime.Settings.ShowChineseTranslation);
        var scripts = Row(quick);
        string[] ids = ["original", "simplified", "traditional"], names = ["原文", "简体", "繁體"];
        var scriptButtons = ids.Select((id, i) => Button(scripts, names[i], () => runtime.UpdateSettings(s => s with { ChineseScript = id }),
            selected: () => runtime.Settings.ChineseScript == id)).ToArray();

        refresh = () =>
        {
            var accessState = Permissions();
            bool ready = accessState.Overlay && accessState.Listener && accessState.Notifications;
            Show(access, !landscape || !ready);
            Set(permissions, ready ? "权限已就绪" : "请授予悬浮窗、通知使用权和通知权限");
            Show(authorize, !ready);
            var s = runtime.Settings;
            bool canAdjustSongOffset = runtime.CanAdjustSongOffset;
            string globalOffset = Math.Abs(runtime.GlobalOffsetMs) >= 1
                ? $"全局 {AndroidAppRuntime.FormatOffsetSeconds(runtime.GlobalOffsetMs)}" : "";
            Set(syncInfo, canAdjustSongOffset
                ? $"本曲偏移 {AndroidAppRuntime.FormatOffsetSeconds(runtime.SongOffsetMs)}" +
                    (globalOffset.Length > 0 ? $" · {globalOffset}" : "（负值提前 · 正值延后）")
                : "当前曲目暂不支持同步调整" + (globalOffset.Length > 0 ? $"（{globalOffset}）" : ""));
            Enable(earlierLarge, canAdjustSongOffset);
            Enable(earlierSmall, canAdjustSongOffset);
            Enable(laterSmall, canAdjustSongOffset);
            Enable(laterLarge, canAdjustSongOffset);
            Enable(resetSongOffset, canAdjustSongOffset && Math.Abs(runtime.SongOffsetMs) >= 1);
            var media = runtime.Media.Latest;
            var track = media?.Track;
            Set(title, track?.Title ?? "等待播放");
            Set(artist, track is null ? "" : string.Join(" · ", new[] { track.Artist, track.Album }.Where(value => value.Length != 0)));
            Set(match, runtime.MatchSource ?? runtime.Media.PackageName ?? "尚无媒体会话");
            if (!ReferenceEquals(displayed, runtime.Media.CurrentArtwork))
            {
                displayed = runtime.Media.CurrentArtwork;
                artwork.SetImageBitmap(displayed);
            }
            Show(artwork, displayed is not null);
            Show(note, displayed is null);
            Enable(previous, media?.CanPrevious == true);
            Enable(play, media?.Status == PlayState.Playing ? media.CanPause : media?.CanPlay == true);
            Enable(next, media?.CanNext == true);
            Set(play, media?.Status == PlayState.Playing ? "暂停" : "播放");
            Set(service, runtime.OverlayRunning ? "停止悬浮" : "启动悬浮");
            Set(visible, s.OverlayVisible ? "隐藏悬浮" : "显示悬浮");
            Set(locked, s.OverlayLocked ? "解锁" : "锁定");
            Set(center, s.OverlayCenterMode ? "居中已开启" : "自由位置");
            Set(translated, s.ShowChineseTranslation ? "中文译文已开启" : "开启中文译文");
            Select(center, s.OverlayCenterMode);
            Select(translated, s.ShowChineseTranslation);
            Show(scripts, runtime.HasChineseOriginal || s.ShowChineseTranslation);
            for (int i = 0; i < ids.Length; i++) Select(scriptButtons[i], s.ChineseScript == ids[i]);
        };
        tick = () =>
        {
            var frame = runtime.Frame();
            var duration = frame.CurrentTrack?.DurationMs;
            progress.Progress = duration is > 0 && frame.PositionMs is double position
                ? (int)Math.Clamp(position * 1000 / duration.Value, 0, 1000) : 0;
            Set(time, $"{Time(frame.PositionMs)}  /  {Time(duration)}");
            Line(line, frame.Instrumental ? "" : frame.PrimaryLine.Length == 0 ? frame.StatusText : frame.PrimaryLine);
            Line(translation, frame.TranslationLine);
            Line(following, frame.NextLine);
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

        var batch = CardIn(right, "批量获取歌词");
        var first = Row(batch);
        var second = Row(batch);
        var sourcePreview = Label(batch, "", 12, muted: true);
        string[] sourceNames = ["播放历史", "本机音频", "JSON", "Library.musicdb"];
        var buttons = new Button[Sources.Length];
        var files = Column();
        EditText path = null!;
        for (int i = 0; i < Sources.Length; i++)
        {
            int index = i;
            buttons[i] = Button(i < 2 ? first : second, sourceNames[i], () =>
            {
                source = index;
                UpdateSource();
            }, selected: () => source == index);
        }
        batch.AddView(files, -1, -2);
        path = Input(files, "", batchPath, value =>
        {
            batchPath = value;
            RefreshSourcePreview();
        });
        Button(files, "选择清单文件", () => Choose(BatchDocument));
        UpdateSource();
        var wifiToggle = Toggle(batch, "仅 Wi-Fi 下获取", s => s.BatchWifiOnly, (s, v) => s with { BatchWifiOnly = v });
        var translationToggle = Toggle(batch, "同时缓存社区中文译文", s => s.BatchPrefetchTranslations,
            (s, v) => s with { BatchPrefetchTranslations = v });
        Label(batch, "单次获取上限", 13, muted: true);
        var limits = Row(batch);
        int[] caps = [0, 50, 150];
        var capButtons = caps.Select(cap => Button(limits, cap == 0 ? "不限" : $"{cap} 首",
            () => runtime.UpdateSettings(s => s with { BatchMaxPerRun = cap }),
            selected: () => runtime.Settings.BatchMaxPerRun == cap)).ToArray();
        var actions = Row(batch);
        var start = Button(actions, "开始获取", StartBatch, primary: true);
        var pause = Button(actions, "暂停", runtime.Batch.Pause);
        var resetRetries = Button(batch, "清除失败冷却", () => _ = runtime.Batch.ResetRetriesAsync());
        var progress = Progress(batch);
        var countsTop = Row(batch);
        var countsBottom = Row(batch);
        var counters = Enumerable.Range(0, 6).Select(i => Badge(i < 3 ? countsTop : countsBottom)).ToArray();
        var status = Label(batch, "", 13, muted: true);

        var cache = CardIn(left, "本地缓存与日志");
        var summary = Label(cache, "", 14);
        var logScroll = new ScrollView(this) { NestedScrollingEnabled = true };
        cache.AddView(logScroll, -1, Dp(145));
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

        refresh = () =>
        {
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
        };
        batchRefresh = () =>
        {
            var p = runtime.Batch.Progress;
            bool running = runtime.Batch.IsRunning;
            Enable(start, !running);
            Enable(pause, running);
            Enable(resetRetries, !running && (p.Unavailable > 0 || p.Errors > 0));
            progress.Progress = p.Total == 0 ? 0 : (int)(1000L * (p.Total - p.Pending) / p.Total);
            string[] values = [$"总计 {p.Total}", $"动态 {p.Synced}", $"纯音乐 {p.Instrumental}",
                $"待处理 {p.Pending}", $"待补齐 {p.Unavailable}", $"重试 {p.Errors}"];
            for (int i = 0; i < values.Length; i++) Set(counters[i], values[i]);
            Set(status, p.Manual > 0 ? $"{p.Message}（含手动保留 {p.Manual} 首）" : p.Message);
            RefreshCaps();
            RefreshSourcePreview();
            ReadCache(force: !running || string.IsNullOrEmpty(summary.Text));
        };
        batchRefresh();

        void UpdateSource()
        {
            Show(files, source >= 2);
            path.Hint = source == 3 ? "Library.musicdb 路径" : "JSON 清单路径";
            for (int i = 0; i < buttons.Length; i++) Select(buttons[i], i == source);
            Set(sourcePreview, "");
            RefreshSourcePreview();
        }

        void RefreshCaps()
        {
            for (int i = 0; i < caps.Length; i++) Select(capButtons[i], runtime.Settings.BatchMaxPerRun == caps[i]);
        }

        async void RefreshSourcePreview()
        {
            if (!resumed) return;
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
                    using var file = new FileStream(runtime.Log.CurrentLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    long offset = Math.Max(0, file.Length - 8192);
                    file.Seek(offset, SeekOrigin.Begin);
                    using var reader = new StreamReader(file);
                    if (offset > 0) reader.ReadLine();
                    logText = string.Join("\n", reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(12));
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

    private void Preferences()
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
            tile.SetMinimumHeight(Dp(landscape ? 78 : 88));
            row.AddView(tile, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1)
            {
                LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(3), BottomMargin = Dp(3)
            });
            var dots = Row(tile);
            dots.SetGravity(GravityFlags.Center);
            foreach (var hex in new[] { option.WindowEnd, option.Panel, option.Accent })
            {
                var dot = new View(this) { Background = theme.Shape(Color.ParseColor(hex), 10, Color.ParseColor(option.Border), Dp(1)) };
                var size = new LinearLayout.LayoutParams(Dp(13), Dp(13));
                size.SetMargins(Dp(2), 0, Dp(2), 0);
                dots.AddView(dot, size);
            }
            var name = Label(tile, option.Name, 14);
            name.Gravity = GravityFlags.Center;
            name.SetTextColor(Color.ParseColor(option.Text));
            var english = Label(tile, option.EnglishName, landscape ? 9 : 10);
            english.SetMinLines(2);
            english.SetMaxLines(2);
            english.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            english.Gravity = GravityFlags.CenterHorizontal | GravityFlags.Top;
            english.SetTextColor(Color.ParseColor(option.Muted));
            tile.ContentDescription = $"{option.Name} {option.EnglishName}";
            Style(() => tile.Background = new global::Android.Graphics.Drawables.RippleDrawable(
                ColorStateList.ValueOf(Color.ParseColor(option.Border)), theme.Swatch(option, tile.Selected), null));
            tile.Click += (_, _) => runtime.UpdateSettings(s => s with { UiTheme = option.Id });
        }

        var refreshOverlay = BuildOverlayEditor();

        var (leftBottom, rightBottom) = landscape ? SplitColumns(body) : (body, body);
        var syncCard = CardIn(leftBottom, "歌词同步");
        var globalSyncLabel = Label(syncCard, "", 13, muted: true);
        var syncRow = Row(syncCard);
        OffsetButton(syncRow, "−0.5s", () => runtime.AdjustGlobalOffset(-500));
        OffsetButton(syncRow, "−0.1s", () => runtime.AdjustGlobalOffset(-100));
        var resetGlobalOffset = OffsetButton(syncRow, "重置", () => runtime.SetGlobalOffset(0));
        OffsetButton(syncRow, "+0.1s", () => runtime.AdjustGlobalOffset(100));
        OffsetButton(syncRow, "+0.5s", () => runtime.AdjustGlobalOffset(500));

        var access = CardIn(rightBottom, "权限与播放器偏好");
        var overlayAccess = Button(access, "", RequestOverlay);
        var listenerAccess = Button(access, "", () => LaunchSettings(Settings.ActionNotificationListenerSettings));
        var notifications = Button(access, "", RequestNotifications);
        var package = Input(access, "首选播放器包名", runtime.Settings.PreferredPackage);
        Button(access, "保存首选播放器", () => runtime.UpdateSettings(s => s with { PreferredPackage = package.Text?.Trim() ?? "" }));

        refresh = () =>
        {
            if (lastSettings != runtime.Settings) refreshOverlay();
            Set(globalSyncLabel, $"全局歌词偏移 {AndroidAppRuntime.FormatOffsetSeconds(runtime.GlobalOffsetMs)}（正数延后，负数提前；适用于蓝牙延迟）");
            Enable(resetGlobalOffset, Math.Abs(runtime.GlobalOffsetMs) >= 1);
            var state = Permissions();
            Set(overlayAccess, state.Overlay ? "悬浮窗已授权" : "授予悬浮窗权限");
            Set(listenerAccess, state.Listener ? "通知使用权已授权" : "授予通知使用权");
            Set(notifications, state.Notifications ? "通知已允许" : "允许显示通知");
            Enable(notifications, !state.Notifications);
        };

        string versionText = "Luma Lyrics";
        try
        {
            var info = PackageManager?.GetPackageInfo(PackageName!, 0);
            if (info is not null)
            {
#pragma warning disable CS0618
                long code = OperatingSystem.IsAndroidVersionAtLeast(28) ? info.LongVersionCode : info.VersionCode;
#pragma warning restore CS0618
                versionText = $"Luma Lyrics v{info.VersionName} ({code})";
            }
        }
        catch (PackageManager.NameNotFoundException) { }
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
        var updates = new List<Action>();
        var previewBox = new FrameLayout(this);
        previewBox.SetPadding(Dp(12), Dp(14), Dp(12), Dp(14));
        leftPane.AddView(previewBox, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6), BottomMargin = Dp(6) });
        var preview = new AndroidOverlayCard(this);
        var layout = new FrameLayout.LayoutParams(-1, -2);
        previewBox.AddView(preview, layout);
        previewBox.LayoutChange += (_, args) =>
        {
            if (args.Right - args.Left != args.OldRight - args.OldLeft) ConfigurePreview();
        };
        string[] desktops = ["#222631", "#EAEFF3", "#376E83"];
        var desktopRow = Row(leftPane);
        string[] desktopNames = ["深色桌面", "浅色桌面", "彩色桌面"];
        for (int i = 0; i < desktopNames.Length; i++)
        {
            int index = i;
            Choice(desktopRow, desktopNames[i], () => { previewDesktop = index; Update(); }, () => previewDesktop == index);
        }
        Style(() => previewBox.Background = theme.PreviewBackdrop(Color.ParseColor(desktops[previewDesktop])));

        LinearLayout row = null!;
        for (int i = 0; i < OverlayThemes.All.Count; i++)
        {
            if (i % 2 == 0) row = Row(leftPane);
            string name = OverlayThemes.All[i].Name;
            Choice(row, name, () => runtime.SelectOverlayPreset(name), () => Current().Preset == name);
        }
        Button(leftPane, "重置当前主题", runtime.ResetCurrentOverlayTheme);

        var tabs = Row(rightPane);
        Choice(tabs, "文字与排版", () => { overlayEditorTab = 0; Update(); }, () => overlayEditorTab == 0);
        Choice(tabs, "背景与布局", () => { overlayEditorTab = 1; Update(); }, () => overlayEditorTab == 1);
        rightPane.AddView(typography, -1, -2);
        rightPane.AddView(background, -1, -2);

        var fontRow = Row(typography);
        var font = Button(fontRow, "", ChooseOverlayFont);
        Button(fontRow, "导入字体", () => Choose(FontDocument));
        updates.Add(() =>
        {
            string id = Current().Font;
            string name = AndroidOverlayFonts.BuiltIn.FirstOrDefault(option => option.Id == id)?.Name ?? id;
            Set(font, $"字体 / {name}");
        });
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
        AppearanceToggle(typography, "显示下一句歌词", a => a.TwoLines, (a, v) => a with { TwoLines = v });
        AppearanceToggle(typography, "文字柔和阴影", a => a.Shadow, (a, v) => a with { Shadow = v });
        AppearanceToggle(typography, "歌词切换动画", a => a.Animations, (a, v) => a with { Animations = v });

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

        tick = () =>
        {
            var frame = runtime.Frame();
            bool sample = frame.Instrumental || string.IsNullOrEmpty(frame.PrimaryLine);
            preview.ShowLines(sample ? "在旋律里慢慢唱" : frame.PrimaryLine,
                sample && runtime.Settings.ShowChineseTranslation ? "在旋律中轻声歌唱" : frame.TranslationLine,
                sample ? "让下一句随风而来" : frame.NextLine);
        };
        return Update;

        OverlayAppearance Current() => runtime.EffectiveOverlayAppearance;

        void Update()
        {
            Show(typography, overlayEditorTab == 0);
            Show(background, overlayEditorTab == 1);
            previewBox.Background = theme.PreviewBackdrop(Color.ParseColor(desktops[previewDesktop]));
            ConfigurePreview();
            foreach (var update in updates) update();
        }

        void Choice(LinearLayout parent, string title, Action click, Func<bool> selected)
        {
            var choice = Button(parent, title, click, selected: selected);
            updates.Add(() => Select(choice, selected()));
        }

        void Segments(LinearLayout parent, string title, string[] names, string[] values,
            Func<OverlayAppearance, string> read, Func<OverlayAppearance, string, OverlayAppearance> write)
        {
            Label(parent, title, 14);
            var segment = Row(parent);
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
                swatch.SetMinHeight(Dp(40));
                swatch.BackgroundTintList = null;
                Weight(swatches, swatch);
                void ApplySwatch()
                {
                    bool selected = read(Current()) == color;
                    swatch.Selected = selected;
                    swatch.Background = new global::Android.Graphics.Drawables.RippleDrawable(
                        ColorStateList.ValueOf(theme.Accent),
                        theme.Shape(Color.ParseColor(color), 7, selected ? theme.Accent : theme.Muted, Dp(selected ? 3 : 1)), null);
                }
                Style(ApplySwatch);
                updates.Add(() => { if (swatch.Selected != (read(Current()) == color)) ApplySwatch(); });
                swatch.Click += (_, _) => runtime.UpdateOverlayAppearance(a => write(a, color));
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
            int available = Math.Max(0, previewBox.Width - previewBox.PaddingLeft - previewBox.PaddingRight);
            int target = available == 0 ? -1 : Math.Max(1, available * runtime.GetEffectiveOverlayWidthPercent(landscape) / 100);
            var gravity = settings.OverlayCenterMode ? GravityFlags.CenterHorizontal : GravityFlags.Left;
            if (layout.Width != target || layout.Gravity != gravity)
            {
                layout.Width = target;
                layout.Gravity = gravity;
                preview.LayoutParameters = layout;
            }
            preview.Apply(Current(), runtime.DataRoot);
        }
    }

    private static bool ValidHex(string value) => value.Length == 7 && value[0] == '#' &&
        value.Skip(1).All(char.IsAsciiHexDigit);

    private void ChooseOverlayFont()
    {
        var list = Column();
        list.Background = theme.Card(true);
        list.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        Label(list, "悬浮歌词字体", 18, title: true);
        var picker = new ScrollView(this);
        var options = Column();
        picker.AddView(options, -1, -2);
        list.AddView(picker, -1, Math.Min(Dp(360), Resources!.DisplayMetrics!.HeightPixels / 2));
        using var builder = new AlertDialog.Builder(this);
        var dialog = builder.SetView(list)!.Create()!;
        dialog.DismissEvent += (_, _) => dialog.Dispose();
        foreach (var option in AndroidOverlayFonts.GetAvailableFonts(runtime.DataRoot))
        {
            var item = new Button(this) { Text = option.Name };
            item.SetAllCaps(false);
            theme.StyleButton(item, selected: runtime.EffectiveOverlayAppearance.Font == option.Id);
            options.AddView(item, -1, -2);
            item.Click += (_, _) =>
            {
                runtime.UpdateOverlayAppearance(a => a with { Font = option.Id });
                dialog.Dismiss();
            };
        }
        dialog.Show();
    }

    private void RefreshBatch() => batchRefresh?.Invoke();

    private (bool Overlay, bool Listener, bool Notifications) Permissions()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        return (Settings.CanDrawOverlays(this), manager.IsNotificationListenerAccessGranted(LyricsNotificationListenerService.ComponentName),
            manager.AreNotificationsEnabled());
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

    private void Choose(int request)
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        StartActivityForResult(intent, request);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (resultCode != Result.Ok || data?.Data is not { } uri) return;
        if (requestCode == FontDocument)
        {
            ImportOverlayFont(uri.ToString()!);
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

    private async void ImportOverlayFont(string path)
    {
        try
        {
            await runtime.ImportFontFileAsync(path);
            Toast.MakeText(this, "已导入并选用字体", ToastLength.Short)?.Show();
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
        if (requestCode == AudioRequest && grantResults.Length > 0 && grantResults[0] == Permission.Granted && source == 1)
            StartBatch();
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
        using var intent = LyricsOverlayService.Command(this, runtime.OverlayRunning ? LyricsOverlayService.StopAction : LyricsOverlayService.StartAction);
        if (runtime.OverlayRunning) StopService(intent);
        else StartCommand(intent);
    }

    private void StartCommand(Intent intent)
    {
        try { StartForegroundService(intent); }
        catch (Java.Lang.RuntimeException e)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not start foreground service.", e);
            Toast.MakeText(this, "无法启动悬浮服务", ToastLength.Short)?.Show();
        }
    }

    private void LaunchSettings(string action, global::Android.Net.Uri? uri = null)
    {
        using var intent = uri is null ? new Intent(action) : new Intent(action, uri);
        StartActivity(intent);
    }

    private sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
            }
            return insets;
        }
    }

    private int Dp(float size) => theme.Dp(size);
    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };

    private LinearLayout Row(LinearLayout parent)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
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
        Style(() => card.Background = theme.Card(raised));
        card.SetPadding(Dp(13), Dp(10), Dp(13), Dp(10));
        parent.AddView(card, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(9) });
        if (title is not null) Label(card, title, 18, title: true).AccessibilityHeading = true;
        return card;
    }

    private TextView Label(LinearLayout parent, string text, int size, bool muted = false, bool title = false)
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
        label.SetTextColor(theme.Text);
        Style(() => label.Background = theme.Shape(Color.ParseColor(theme.Theme.AccentSoft), 10));
        label.SetPadding(Dp(5), Dp(3), Dp(5), Dp(3));
        if (parent.Orientation == Orientation.Horizontal) Weight(parent, label);
        else parent.AddView(label, -2, -2);
        return label;
    }

    private void Weight(LinearLayout parent, View view)
    {
        parent.AddView(view, new LinearLayout.LayoutParams(0, -2, 1)
        {
            LeftMargin = Dp(2), RightMargin = Dp(2), TopMargin = Dp(3), BottomMargin = Dp(3)
        });
    }

    private Button Button(LinearLayout parent, string text, Action click, bool primary = false, Func<bool>? selected = null)
    {
        var button = new Button(this) { Text = text, TextSize = 13 };
        button.SetMinHeight(Dp(44));
        button.SetAllCaps(false);
        button.SetMinimumWidth(0);
        Style(() => theme.StyleButton(button, primary, selected?.Invoke()));
        button.SetPadding(Dp(5), Dp(4), Dp(5), Dp(4));
        button.Click += (_, _) => click();
        if (parent.Orientation == Orientation.Horizontal) Weight(parent, button);
        else parent.AddView(button, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(4) });
        return button;
    }

    private Button OffsetButton(LinearLayout row, string text, Action click)
    {
        var button = Button(row, text, click);
        button.TextSize = 11;
        button.SetSingleLine(true);
        button.SetMinHeight(Dp(38));
        button.SetPadding(Dp(2), Dp(3), Dp(2), Dp(3));
        return button;
    }

    private EditText Input(LinearLayout parent, string hint, string initial, Action<string>? update = null)
    {
        var field = new EditText(this) { Text = initial, Hint = hint, TextSize = 14 };
        field.SetSingleLine(true);
        field.SetTextColor(theme.Text);
        field.SetHintTextColor(theme.Muted);
        Style(() => field.BackgroundTintList = ColorStateList.ValueOf(theme.Accent));
        if (update is not null) field.TextChanged += (_, _) => update(field.Text ?? "");
        parent.AddView(field, -1, -2);
        return field;
    }

    private ProgressBar Progress(LinearLayout parent)
    {
        var progress = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
        Style(() => progress.ProgressTintList = ColorStateList.ValueOf(theme.Accent));
        parent.AddView(progress, -1, Dp(15));
        return progress;
    }

    private Action Toggle(LinearLayout parent, string title, Func<AndroidSettings, bool> read,
        Func<AndroidSettings, bool, AndroidSettings> write)
    {
        var toggle = new Switch(this) { Text = title, Checked = read(runtime.Settings) };
        toggle.SetMinHeight(Dp(46));
        toggle.SetTextColor(theme.Text);
        Style(() => toggle.ThumbTintList = new ColorStateList(
            [new[] { global::Android.Resource.Attribute.StateChecked }, Array.Empty<int>()],
            [theme.Accent.ToArgb(), theme.Muted.ToArgb()]));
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
        var label = Label(parent, "", 14);
        var slider = new SeekBar(this) { Max = max - min, ContentDescription = name };
        Style(() =>
        {
            slider.ProgressTintList = ColorStateList.ValueOf(theme.Accent);
            slider.ThumbTintList = ColorStateList.ValueOf(theme.Accent);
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
            Set(label, $"{name}  {value}{unit}");
            if (slider.Progress != value - min) slider.Progress = value - min;
        };
    }

    private void Select(Button button, bool selected)
    {
        if (button.Selected != selected) theme.StyleButton(button, selected: selected);
    }

    private static void Enable(Button button, bool enabled)
    {
        button.Enabled = enabled;
        button.Alpha = enabled ? 1 : .5f;
    }

    private static void Show(View view, bool show)
    {
        var visibility = show ? ViewStates.Visible : ViewStates.Gone;
        if (view.Visibility != visibility) view.Visibility = visibility;
    }

    private static void Line(TextView view, string text)
    {
        Set(view, text);
        Show(view, text.Length != 0);
    }

    private static void Set(TextView target, string text)
    {
        if (target.Text != text) target.Text = text;
    }

    private static string Time(double? ms) => ms is >= 0 ? TimeSpan.FromMilliseconds(ms.Value).ToString(@"m\:ss") : "—";
}
