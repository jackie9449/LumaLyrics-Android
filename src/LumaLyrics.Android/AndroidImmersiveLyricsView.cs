using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using AccessibilityManager = Android.Views.Accessibility.AccessibilityManager;
using ContentMode = Android.Views.Accessibility.ContentMode;
using Rect = Android.Graphics.Rect;

namespace LumaLyrics.Android;

internal sealed class AndroidImmersiveLyricsView : FrameLayout
{
    private sealed class CenterPivotLinearLayout(Context context) : LinearLayout(context)
    {
        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            PivotX = w * .5f;
            PivotY = h * .5f;
        }
    }

    private sealed record PreparedLine(string Primary, string Translation, string OriginalTag, string TranslatedTag,
        Typeface OriginalFace, Typeface TranslationFace);
    private sealed record LyricRowHolder(CenterPivotLinearLayout Container, TextView Original)
    {
        public TextView? Translation;
        public int Index = -1;
        public float LastScale = float.NaN, LastAlpha = float.NaN;
        public bool LastSelected, LastSynced, FontDirty = true;
        public string BoundOriginalTag = "", BoundTranslatedTag = "";
        public Typeface? BoundOriginalFace, BoundTranslationFace;
    }
    private sealed record HudIsland(FrameLayout Frame, View Surface, LiquidGlassLensView? Lens);

    private readonly AndroidAppRuntime runtime;
    private readonly Action<string> control;
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly Java.Lang.Runnable hideHud, resumeAutoScroll;
    private readonly PreDrawListener preDraw;
    private readonly View vignette;
    private readonly LinearLayout stage, topHud, bottomHud, quietHeader, timeline;
    private readonly TextView hudTitle, quietTitle, quietClock, elapsed, duration;
    private readonly Button exitButton, splitButton, centeredButton, translationButton, scriptButton, smallerButton,
        largerButton, shiftEarlier, resetOffset, shiftLater;
    private readonly TransportControl previous, play, next;
    private readonly ProgressBar hudProgress;
    private readonly LinearLayout transportContainer, offsetGroup, playbackGroup;
    private bool? stackedTransport;
    private Keycode? pendingConfirmKey;
    private readonly List<PreparedLine> preparedLines = [];
    // Retain exact native TextView measurements across changes of the active
    // line's fallback language; keyed by the actual per-line locale and face.
    private const int MeasurementCacheLimit = 1024;
    private readonly Dictionary<PreparedLine, int> measurementCache = new();
    private readonly Dictionary<string, PreparedLine[]> languageVariants = new(StringComparer.Ordinal);
    private (int Width, float FontSize, float FontScale, int DensityDpi, string Configuration)? measurementKey;
    private readonly Dictionary<int, LyricRowHolder> mountedRows = new();
    private readonly Stack<LyricRowHolder> recycledPool = new();
    private readonly List<int> recycleIndices = [];
    private LyricRowHolder? measureTemplate;
    private int[] rowHeights = [], rowTops = [];
    private int topPad, bottomPad, totalContentHeight, measuredContentWidth, measuredViewportHeight;
    private float measuredFontScale, measuredFontSize;
    private bool heightsDirty;
    private int fontAssetGeneration = -1;
    private string? primaryLanguage;
    private bool showTranslation;
    private readonly Rect touchBounds = new();
    private AndroidThemeRenderer theme;
    private Bitmap? artwork;
    private ScrollView? lyricsScroll;
    private FrameLayout? lyricsColumn;
    private TextView? emptyStatusView;
    private TextView? stageTitle, stageArtist, stageClock, stageTimes, artPlaceholder;
    private FrameLayout? artFrame;
    private ImageView? cover;
    private AndroidMotion.ArtworkFade? artworkFade;
    private ProgressBar? stageProgress;
    private IReadOnlyList<ImmersiveLyricLine>? lines;
    private AndroidImmersiveFonts.Typography? fontTypography;
    private Track? track;
    private string? layout, script, playIcon;
    private int fontSize, activeIndex = -1, lastHudProgress = -1, lastStageProgress = -1;
    private bool synced, hasTranslation, pendingScroll, snapScroll, hudVisible = true, quietVisible, detached, stageTouch, tapMoved;
    private bool userScrolling, motionWasEnabled;
    private bool? artworkPlaying;
    private float downX, downY;
    private readonly int touchSlop;
    private ValueAnimator? scrollAnimator, hudProgressAnimator, stageProgressAnimator, backgroundAnimator, atmosphereDrift;
    private int[]? backgroundColors;
    private LiquidAtmosphereDrawable? atmosphere;
    private LiquidBackdropHostLayout? backdropHost;
    private HudIsland? topIsland, bottomIsland;
    private View TopHudView => topIsland?.Frame ?? (View)topHud;
    private View BottomHudView => bottomIsland?.Frame ?? (View)bottomHud;

    private readonly Action timelineDemandChanged;

    public AndroidImmersiveLyricsView(Context context, AndroidAppRuntime runtime, Action exit, Action<string> control, Action timelineDemandChanged)
        : base(context)
    {
        this.runtime = runtime;
        this.control = control;
        this.timelineDemandChanged = timelineDemandChanged;
        theme = new(context, AppThemes.Find(runtime.Settings.UiTheme));
        touchSlop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
        hideHud = new Java.Lang.Runnable(HideHudIfIdle);
        resumeAutoScroll = new Java.Lang.Runnable(() =>
        {
            userScrolling = false;
            QueueScroll(snap: false);
        });
        preDraw = new PreDrawListener(AlignActiveLine);
        Clickable = true;
        Focusable = true;
        ContentDescription = hudVisible ? "隐藏控制栏" : "显示控制栏";

        vignette = new View(context) { ImportantForAccessibility = ImportantForAccessibility.No };
        AddView(vignette, new LayoutParams(-1, -1));
        stage = Horizontal();
        AddView(stage, new LayoutParams(-1, -1));

        quietHeader = Horizontal();
        quietHeader.SetGravity(GravityFlags.CenterVertical);
        quietHeader.SetPadding(Dp(14), Dp(8), Dp(14), Dp(8));
        quietTitle = NewText(quietHeader, 13, singleLine: true, weighted: true);
        quietClock = NewText(quietHeader, 13, singleLine: true);
        quietClock.FontFeatureSettings = "tnum";
        quietHeader.Alpha = 0f;
        quietHeader.Visibility = ViewStates.Invisible;
        quietHeader.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
        AddView(quietHeader, new LayoutParams(-1, -2, GravityFlags.Top));

        topHud = Vertical();
        var heading = AddRow(topHud);
        exitButton = AddButton(heading, "退出", exit, weighted: false);
        hudTitle = NewText(heading, 15, singleLine: true, weighted: true, bold: true);
        var controls = AddRow(topHud);
        splitButton = AddButton(controls, "分栏", () => runtime.UpdateSettings(s => s with { ImmersiveLayout = "split" }));
        centeredButton = AddButton(controls, "居中", () => runtime.UpdateSettings(s => s with { ImmersiveLayout = "centered" }));
        translationButton = AddButton(controls, "译文", () => runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }));
        scriptButton = AddButton(controls, "繁简", CycleScript);
        smallerButton = AddButton(controls, "A-", () => ChangeFontSize(-2));
        largerButton = AddButton(controls, "A+", () => ChangeFontSize(2));
        smallerButton.ContentDescription = "缩小歌词字号";
        largerButton.ContentDescription = "放大歌词字号";
        AddView(topHud, new LayoutParams(-1, -2, GravityFlags.Top));

        bottomHud = Vertical();
        timeline = AddRow(bottomHud);
        elapsed = NewText(timeline, 12, singleLine: true);
        hudProgress = NewProgress();
        timeline.AddView(hudProgress, new LinearLayout.LayoutParams(0, Dp(4), 1) { LeftMargin = Dp(8), RightMargin = Dp(8) });
        duration = NewText(timeline, 12, singleLine: true);
        elapsed.FontFeatureSettings = duration.FontFeatureSettings = "tnum";
        transportContainer = AddRow(bottomHud);
        offsetGroup = AddRow(transportContainer);
        playbackGroup = AddRow(transportContainer);
        shiftEarlier = AddButton(offsetGroup, "-0.5s", () => runtime.AdjustSongOffset(-500));
        resetOffset = AddButton(offsetGroup, "", () => runtime.SetSongOffset(0));
        shiftLater = AddButton(offsetGroup, "+0.5s", () => runtime.AdjustSongOffset(500));
        previous = AddTransportButton(playbackGroup, () => this.control("previous"));
        play = AddTransportButton(playbackGroup, () => this.control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"));
        next = AddTransportButton(playbackGroup, () => this.control("next"));
        transportContainer.LayoutChange += (_, _) => UpdateTransportLayout();
        UpdateTransportLayout();
        AddView(bottomHud, new LayoutParams(-1, -2, GravityFlags.Bottom));
        ConfigureLiquidScene();
        ApplyInsets(null);
    }

    public void Refresh()
    {
        if (detached) return;
        var frame = runtime.ImmersiveFrame();
        var settings = runtime.Settings;
        var typography = AndroidImmersiveFonts.Resolve(settings);
        bool motion = MotionEnabled;
        bool resetMotion = motionWasEnabled && !motion;
        motionWasEnabled = motion;
        var newArtwork = runtime.Media.CurrentArtwork;
        var appTheme = AppThemes.Find(settings.UiTheme);
        bool changeTheme = theme.Theme.Id != appTheme.Id;
        if (changeTheme)
        {
            bool changesScene = theme.IsLiquid != (appTheme.Id == "liquid");
            theme = new(Context!, appTheme);
            ConfigureLiquidScene();
            if (changesScene) layout = null;
        }
        bool changeArt = !ReferenceEquals(artwork, newArtwork);
        bool newTrack = track != frame.CurrentTrack;
        if (newTrack)
        {
            handler.RemoveCallbacks(resumeAutoScroll);
            userScrolling = false;
        }
        artwork = newArtwork;
        bool portrait = Resources?.Configuration?.Orientation != global::Android.Content.Res.Orientation.Landscape;
        string desiredLayout = portrait ? "portrait" : settings.ImmersiveLayout;
        bool changeLayout = layout != desiredLayout;
        bool firstLayout = layout is null;
        if (changeLayout)
        {
            layout = desiredLayout;
            splitButton.Visibility = centeredButton.Visibility = portrait ? ViewStates.Gone : ViewStates.Visible;
            BuildStage();
            if (!firstLayout && motion) AndroidMotion.Enter(stage, 0f, 1f, 0f, Dp(8), 220);
        }
        if (changeTheme || changeArt || changeLayout || resetMotion)
        {
            theme.SetArtwork(artwork);
            ApplyTheme();
        }
        UpdateAtmosphereDrift();
        if (cover is not null && (changeLayout || changeArt || resetMotion))
        {
            artPlaceholder!.Visibility = artwork is null ? ViewStates.Visible : ViewStates.Invisible;
            artworkFade!.Show(artwork, changeArt && !changeLayout && motion, 320);
        }

        track = frame.CurrentTrack;
        int currentFontGeneration = AndroidOverlayFonts.Generation;
        bool changedDocument = fontAssetGeneration != currentFontGeneration || changeLayout || newTrack || !ReferenceEquals(lines, frame.Lines) ||
            showTranslation != settings.ShowChineseTranslation ||
            fontTypography?.Appearance != typography.Appearance ||
            fontTypography?.UniversalFamily != typography.UniversalFamily || script != settings.ChineseScript;
        bool rebuild = changedDocument || primaryLanguage != frame.PrimaryLanguage;
        if (changedDocument)
        {
            measurementCache.Clear();
            languageVariants.Clear();
        }
        fontAssetGeneration = currentFontGeneration;
        bool resizing = fontSize != typography.SizeSp;
        fontSize = typography.SizeSp;
        bool prevSynced = synced;
        synced = frame.IsSynced;
        if (changedDocument)
        {
            lines = frame.Lines;
            primaryLanguage = frame.PrimaryLanguage;
            showTranslation = settings.ShowChineseTranslation;
            hasTranslation = lines.Any(line => line.Translation.Length > 0);
            script = settings.ChineseScript;
            fontTypography = typography;
            BuildLyrics(frame, typography);
        }
        else
        {
            if (primaryLanguage != frame.PrimaryLanguage)
            {
                primaryLanguage = frame.PrimaryLanguage;
                // The old renderer would rebuild every row using the new fallback.
                // Keep that exact fallback semantics, but don't destroy/recreate the
                // existing views or remeasure unaffected lines on mixed-language songs.
                if (frame.Lines.Count > 0)
                {
                    var variant = PrepareLyrics(frame, typography);
                    for (int i = 0; i < variant.Length; i++)
                    {
                        if (preparedLines[i] == variant[i]) continue;
                        preparedLines[i] = variant[i];
                        heightsDirty = true;
                    }
                }
            }
            if (lines?.Count == 0) Text(emptyStatusView, frame.Instrumental ? "" : frame.StatusText);
        }

        int previousIndex = activeIndex;
        activeIndex = frame.ActiveIndex;
        PresentedPositionAvailable = frame.PositionMs.HasValue;
        if (rebuild || resizing || resetMotion || prevSynced != synced)
        {
            heightsDirty |= resizing;
            UpdateMountedWindow();
            foreach (var row in mountedRows.Values) StyleLine(row, force: true);
            QueueScroll(snap: true);
        }
        else if (previousIndex != activeIndex)
        {
            bool nextLines = previousIndex >= 0 && activeIndex - previousIndex is >= 1 and <= 3;
            UpdateMountedWindow();
            foreach (var holder in mountedRows.Values)
            {
                int i = holder.Index;
                var row = holder.Container;
                bool visible = lyricsScroll is { } viewport &&
                    row.Bottom > viewport.ScrollY && row.Top < viewport.ScrollY + viewport.Height;
                bool staggerLine = nextLines && visible && !userScrolling && Math.Abs(i - activeIndex) <= 2;
                StyleLine(holder, animate: motion && visible, delay: staggerLine ? 24 * (i - activeIndex + 2) : null);
            }
            QueueScroll(snap: false);
        }

        string title = track?.Title ?? "等待播放";
        string artist = track?.Artist ?? "";
        string album = track?.Album ?? "";
        Text(hudTitle, Join(title, artist));
        Text(quietTitle, title);
        Text(stageTitle, title);
        Text(stageArtist, Join(artist, album));
        bool playing = frame.PlayState == PlayState.Playing;
        RefreshProgress(force: newTrack || changeLayout || resetMotion);

        var media = runtime.Media.Latest;
        Enable(previous.Button, media?.CanPrevious == true);
        bool playWasEnabled = play.Button.Enabled;
        Enable(play.Button, playing ? media?.CanPause == true : media?.CanPlay == true);
        Enable(next.Button, media?.CanNext == true);
        previous.Icon.Alpha = previous.Button.Alpha;
        if (playWasEnabled != play.Button.Enabled || playIcon is null || resetMotion)
        {
            AndroidMotion.Reset(play.Icon);
            play.Icon.Alpha = play.Button.Enabled ? 1f : .85f;
        }
        next.Icon.Alpha = next.Button.Alpha;
        Enable(shiftEarlier, runtime.CanAdjustSongOffset);
        Enable(shiftLater, runtime.CanAdjustSongOffset);
        Enable(resetOffset, runtime.CanAdjustSongOffset && Math.Abs(runtime.SongOffsetMs) >= 1);
        string offset = AndroidAppRuntime.FormatCompactOffsetSeconds(runtime.SongOffsetMs);
        Text(resetOffset, offset);
        resetOffset.ContentDescription = $"本曲偏移 {offset}，点击归零";
        bool chinese = runtime.HasChineseOriginal || (settings.ShowChineseTranslation && hasTranslation);
        Enable(scriptButton, chinese);
        scriptButton.ContentDescription = settings.ChineseScript switch
        {
            "simplified" => "繁简切换，当前简体",
            "traditional" => "繁简切换，当前繁體",
            _ => "繁简切换，当前原文"
        };
        Enable(smallerButton, fontSize > AndroidImmersiveFonts.MinimumSize);
        Enable(largerButton, fontSize < AndroidImmersiveFonts.MaximumSize);
        string decreaseSize = $"缩小歌词字号，当前 {fontSize} sp";
        string increaseSize = $"放大歌词字号，当前 {fontSize} sp";
        if (smallerButton.ContentDescription != decreaseSize) smallerButton.ContentDescription = decreaseSize;
        if (largerButton.ContentDescription != increaseSize) largerButton.ContentDescription = increaseSize;
        Select(splitButton, layout == "split");
        Select(centeredButton, layout == "centered");
        Select(translationButton, settings.ShowChineseTranslation);
        string action = playing ? "pause" : "play";
        bool changeIcon = playIcon is not null && playIcon != action;
        if (changeTheme || changeArt || changeLayout || playIcon != action)
        {
            playIcon = action;
            SetTransport(previous, "previous", "上一首");
            SetTransport(play, playIcon, playing ? "暂停" : "播放", primary: true);
            SetTransport(next, "next", "下一首");
        }
        if (changeIcon && motion && play.Button.Enabled) AndroidMotion.Enter(play.Icon, .55f, .84f, 0f, 0f, 180);
        if (artFrame is not null && (artworkPlaying != playing || resetMotion))
        {
            float scale = playing ? 1f : .94f;
            if (artworkPlaying is not null && motion) AndroidMotion.AnimateScale(artFrame, scale, 280);
            else
            {
                AndroidMotion.Reset(artFrame);
                artFrame.ScaleX = artFrame.ScaleY = scale;
            }
            artworkPlaying = playing;
        }
        if (resetMotion)
        {
            AndroidMotion.Reset(stage);
            ApplyHudVisibility(animate: false);
        }
        else UpdateQuietHeader(motion);
        RefreshWallClock();
    }

    internal int PresentedIndex => activeIndex;
    internal bool PresentedPositionAvailable { get; private set; }
    internal double? PresentedProgressPosition { get; private set; }
    internal bool NeedsProgress => !detached && (hudVisible || stageProgress is not null);
    internal bool NeedsWallClock => !detached && (quietVisible || stageClock is not null);

    internal void RefreshLyricsIfNeeded()
    {
        if (!detached && (runtime.CurrentLyricIndex != activeIndex ||
            PresentedPositionAvailable != runtime.ProgressFrame().Position.HasValue)) Refresh();
    }

    internal void RefreshWallClock()
    {
        if (!NeedsWallClock) return;
        string time = DateTime.Now.ToString("HH:mm");
        if (quietVisible) Text(quietClock, time);
        if (stageClock is not null) Text(stageClock, time);
    }

    internal void RefreshProgress(bool force = false)
    {
        if (!NeedsProgress) return;
        var frame = runtime.ProgressFrame();
        var length = frame.Track?.DurationMs;
        string positionText = FormatTime(frame.Position);
        string durationText = FormatTime(length);
        bool playing = frame.State == PlayState.Playing;
        PresentedProgressPosition = frame.Position;
        long? next = runtime.NextProgressDelayMs(frame.Position, checkPresented: true);
        if (hudVisible)
        {
            Text(elapsed, positionText);
            Text(duration, durationText);
            AndroidMotion.AnimateTimelineProgress(hudProgress, frame.Position, length, frame.Rate, next,
                force || !playing || !MotionEnabled || lastHudProgress < 0 ||
                    AndroidPresentationTiming.ProgressValue(frame.Position, length, hudProgress.Max) < lastHudProgress, ref hudProgressAnimator,
                completed: ended => { if (ReferenceEquals(hudProgressAnimator, ended)) hudProgressAnimator = null; }, allowMotion: MotionEnabled);
            lastHudProgress = AndroidPresentationTiming.ProgressValue(frame.Position, length, hudProgress.Max);
        }
        if (stageProgress is { } meter)
        {
            Text(stageTimes, $"{positionText}  /  {durationText}");
            AndroidMotion.AnimateTimelineProgress(meter, frame.Position, length, frame.Rate, next,
                force || !playing || !MotionEnabled || lastStageProgress < 0 ||
                    AndroidPresentationTiming.ProgressValue(frame.Position, length, meter.Max) < lastStageProgress, ref stageProgressAnimator,
                completed: ended => { if (ReferenceEquals(stageProgressAnimator, ended)) stageProgressAnimator = null; }, allowMotion: MotionEnabled);
            lastStageProgress = AndroidPresentationTiming.ProgressValue(frame.Position, length, meter.Max);
        }
    }

    private void BuildStage()
    {
        AndroidMotion.Cancel(ref scrollAnimator);
        AndroidMotion.Cancel(ref stageProgressAnimator);
        if (artFrame is not null) AndroidMotion.Reset(artFrame);
        artworkFade?.Dispose();
        artworkFade = null;
        artworkPlaying = null;
        ClearRows();
        lyricsScroll = null;
        lyricsColumn = null;
        AndroidMotion.Reset(stage);
        stage.RemoveAllViews();
        cover = null;
        artPlaceholder = stageTitle = stageArtist = stageTimes = stageClock = null;
        stageProgress = null;
        lastStageProgress = -1;
        artFrame = null;
        if (layout == "split")
        {
            var info = Vertical();
            info.SetGravity(GravityFlags.Center);
            info.SetPadding(Dp(9), Dp(22), Dp(14), Dp(10));
            stage.AddView(info, new LinearLayout.LayoutParams(0, -1, .36f));
            stageClock = NewText(info, 16, singleLine: true);
            stageClock.FontFeatureSettings = "tnum";
            artFrame = new FrameLayout(Context!) { ClipToOutline = true };
            info.AddView(artFrame, new LinearLayout.LayoutParams(0, 0) { TopMargin = Dp(5), BottomMargin = Dp(6) });
            artPlaceholder = new TextView(Context!) { Text = "♪", Gravity = GravityFlags.Center, TextSize = 44 };
            artFrame.AddView(artPlaceholder, new LayoutParams(-1, -1));
            cover = new ImageView(Context!) { ContentDescription = "专辑封面" };
            cover.SetScaleType(ImageView.ScaleType.CenterCrop);
            artFrame.AddView(cover, new LayoutParams(-1, -1));
            var outgoing = new ImageView(Context!) { ImportantForAccessibility = ImportantForAccessibility.No };
            outgoing.SetScaleType(ImageView.ScaleType.CenterCrop);
            artFrame.AddView(outgoing, new LayoutParams(-1, -1));
            artworkFade = new(cover, outgoing);
            info.LayoutChange += (_, _) => SizeArtwork(info);
            stageTitle = NewText(info, 21, singleLine: true, bold: true);
            stageArtist = NewText(info, 14, singleLine: true);
            stageProgress = NewProgress();
            info.AddView(stageProgress, new LinearLayout.LayoutParams(-1, Dp(4)) { TopMargin = Dp(6), BottomMargin = Dp(4) });
            stageTimes = NewText(info, 12, singleLine: true);
            stageTimes.FontFeatureSettings = "tnum";
        }

        var viewport = lyricsScroll = new ScrollView(Context!)
        {
            FillViewport = true, VerticalFadingEdgeEnabled = true, VerticalScrollBarEnabled = false
        };
        viewport.SetFadingEdgeLength(Dp(32));
        lyricsColumn = new FrameLayout(Context!);
        viewport.AddView(lyricsColumn, new ScrollView.LayoutParams(-1, -2));
        stage.AddView(viewport, new LinearLayout.LayoutParams(0, -1, layout == "split" ? .64f : 1));
        viewport.ScrollChange += (_, _) =>
        {
            if (detached || !ReferenceEquals(viewport, lyricsScroll)) return;
            UpdateMountedWindow();
            if (theme.IsLiquid) backdropHost?.NotifyBackdropChanged();
        };
        viewport.LayoutChange += (_, e) =>
        {
            if (detached || !ReferenceEquals(viewport, lyricsScroll)) return;
            bool widthChanged = e.Right - e.Left != e.OldRight - e.OldLeft;
            if (widthChanged || e.Bottom - e.Top != e.OldBottom - e.OldTop)
            {
                heightsDirty |= widthChanged;
                UpdateMountedWindow();
                QueueScroll(snap: true);
                backdropHost?.NotifyBackdropChanged();
            }
        };
    }

    private void BuildLyrics(ImmersiveLyricFrame frame, AndroidImmersiveFonts.Typography typography)
    {
        var column = lyricsColumn!;
        ClearRows();
        if (frame.Lines.Count == 0)
        {
            emptyStatusView = new TextView(Context!)
            {
                Gravity = GravityFlags.Center, TextSize = 18,
                Text = frame.Instrumental ? "" : frame.StatusText
            };
            emptyStatusView.SetIncludeFontPadding(false);
            emptyStatusView.SetTextColor(theme.Muted);
            column.AddView(emptyStatusView, new LayoutParams(-1, -2, GravityFlags.Center));
            return;
        }
        heightsDirty = true;
        preparedLines.AddRange(PrepareLyrics(frame, typography));
    }

    private PreparedLine[] PrepareLyrics(ImmersiveLyricFrame frame, AndroidImmersiveFonts.Typography typography)
    {
        string originalFallback = frame.PrimaryLanguage;
        if (languageVariants.TryGetValue(originalFallback, out var cached)) return cached;
        string translatedLanguage = script == "traditional" ? "zh-Hant" : "zh-Hans";
        var faces = new Dictionary<string, Typeface>(StringComparer.Ordinal);
        Typeface Face(string tag)
        {
            if (!faces.TryGetValue(tag, out var face))
                faces.Add(tag, face = typography.TypefaceFor(tag, runtime.DataRoot));
            return face;
        }
        var translatedFont = Face(translatedLanguage);
        var prepared = new PreparedLine[frame.Lines.Count];
        for (int i = 0; i < prepared.Length; i++)
        {
            var line = frame.Lines[i];
            string tag = AndroidOverlayFonts.DetectLanguage(line.Primary, originalFallback);
            if (tag is ("zh-Hans" or "zh-Hant") && script is ("simplified" or "traditional"))
                tag = translatedLanguage;
            prepared[i] = new(line.Primary, line.Translation, tag, translatedLanguage, Face(tag), translatedFont);
        }
        if (languageVariants.Count < 4 && prepared.Length <= MeasurementCacheLimit)
            languageVariants.TryAdd(originalFallback, prepared);
        return prepared;
    }

    private void ClearRows()
    {
        AndroidMotion.Cancel(ref scrollAnimator);
        foreach (var row in mountedRows.Values) row.Container.Animate()?.Cancel();
        mountedRows.Clear();
        recycledPool.Clear();
        recycleIndices.Clear();
        preparedLines.Clear();
        emptyStatusView = null;
        measureTemplate = null;
        rowHeights = rowTops = [];
        topPad = bottomPad = totalContentHeight = measuredContentWidth = measuredViewportHeight = 0;
        measuredFontScale = measuredFontSize = 0;
        heightsDirty = pendingScroll = snapScroll = false;
        lyricsColumn?.RemoveAllViews();
        lyricsColumn?.SetMinimumHeight(0);
        backdropHost?.NotifyBackdropChanged();
    }

    private TextView AddLyricText(LinearLayout container)
    {
        var text = NewText(container, 18);
        text.BreakStrategy = global::Android.Text.BreakStrategy.HighQuality;
        text.HyphenationFrequency = global::Android.Text.HyphenationFrequency.None;
        return text;
    }

    private LyricRowHolder CreateRow()
    {
        var container = new CenterPivotLinearLayout(Context!) { Orientation = Orientation.Vertical };
        container.SetGravity(GravityFlags.Center);
        container.SetPadding(0, Dp(3), 0, Dp(3));
        return new(container, AddLyricText(container));
    }

    private void BindText(LyricRowHolder row, int index)
    {
        var line = preparedLines[index];
        row.Index = index;
        row.Original.Text = line.Primary;
        row.Original.SetTextColor(theme.Text);
        if (row.FontDirty || row.BoundOriginalTag != line.OriginalTag)
            ApplyLocale(row.Original, row.BoundOriginalTag = line.OriginalTag);
        if (row.FontDirty || row.BoundOriginalFace != line.OriginalFace)
            row.Original.Typeface = row.BoundOriginalFace = line.OriginalFace;
        if (row.FontDirty) row.Original.TextSize = fontSize;
        if (!string.IsNullOrEmpty(line.Translation))
        {
            var translation = row.Translation ??= AddLyricText(row.Container);
            translation.Visibility = ViewStates.Visible;
            translation.Text = line.Translation;
            translation.SetTextColor(theme.Accent);
            if (row.FontDirty || row.BoundTranslatedTag != line.TranslatedTag)
                ApplyLocale(translation, row.BoundTranslatedTag = line.TranslatedTag);
            if (row.FontDirty || row.BoundTranslationFace != line.TranslationFace)
                translation.Typeface = row.BoundTranslationFace = line.TranslationFace;
            translation.TextSize = fontSize * .66f;
        }
        else if (row.Translation is { } hidden) hidden.Visibility = ViewStates.Gone;
        row.FontDirty = false;
    }

    private bool EnsureMetrics(ScrollView viewport)
    {
        int width = viewport.Width - 2 * Dp(16);
        if (width <= 0 || viewport.Height <= 0 || preparedLines.Count == 0) return false;
        float scale = Resources?.Configuration?.FontScale ?? 1f;
        if (heightsDirty || rowHeights.Length != preparedLines.Count || width != measuredContentWidth ||
            measuredFontScale != scale || measuredFontSize != fontSize)
        {
            var template = measureTemplate ??= CreateRow();
            template.FontDirty = true;
            int w = MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly);
            int h = MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified);
            if (rowHeights.Length != preparedLines.Count)
            {
                rowHeights = new int[preparedLines.Count];
                rowTops = new int[preparedLines.Count];
            }
            var key = (width, (float)fontSize, scale, (int)(Resources?.DisplayMetrics?.DensityDpi ?? 0),
                Resources?.Configuration?.ToString() ?? "");
            if (measurementKey != key)
            {
                measurementCache.Clear();
                measurementKey = key;
            }
            for (int i = 0; i < preparedLines.Count; i++)
            {
                var line = preparedLines[i];
                if (measurementCache.TryGetValue(line, out int cachedHeight))
                {
                    rowHeights[i] = cachedHeight;
                    continue;
                }
                BindText(template, i);
                // The offscreen template never receives a layout pass between bindings.
                template.Container.ForceLayout();
                template.Container.Measure(w, h);
                rowHeights[i] = template.Container.MeasuredHeight;
                if (measurementCache.Count < MeasurementCacheLimit)
                    measurementCache.TryAdd(line, rowHeights[i]);
            }
            measuredContentWidth = width;
            measuredFontScale = scale;
            measuredFontSize = fontSize;
            heightsDirty = false;
            foreach (var row in mountedRows.Values)
            {
                row.FontDirty = true;
                BindText(row, row.Index);
            }
            UpdateOffsets(viewport, 0);
        }
        else if (measuredViewportHeight != viewport.Height) UpdateOffsets(viewport, rowHeights.Length);
        return true;
    }

    private void UpdateOffsets(ScrollView viewport, int first)
    {
        for (int i = first; i < rowHeights.Length; i++)
            rowTops[i] = i == 0 ? 0 : rowTops[i - 1] + rowHeights[i - 1];
        measuredViewportHeight = viewport.Height;
        int padding = (int)(viewport.Height * .42);
        topPad = Math.Max(padding, (viewport.Height - rowHeights[0]) / 2);
        bottomPad = Math.Max(padding, (viewport.Height - rowHeights[^1]) / 2);
        totalContentHeight = topPad + rowTops[^1] + rowHeights[^1] + bottomPad;
        lyricsColumn!.SetMinimumHeight(totalContentHeight);
        foreach (var row in mountedRows.Values)
        {
            var size = (LayoutParams)row.Container.LayoutParameters!;
            int top = topPad + rowTops[row.Index];
            if (size.TopMargin == top && size.LeftMargin == Dp(16)) continue;
            size.SetMargins(Dp(16), top, Dp(16), 0);
            row.Container.LayoutParameters = size;
        }
        backdropHost?.NotifyBackdropChanged();
    }

    private int RowAt(int y)
    {
        int index = Array.BinarySearch(rowTops, y - topPad);
        return index >= 0 ? index : Math.Max(0, ~index - 1);
    }

    private bool UpdateMountedWindow()
    {
        if (detached || lyricsScroll is not { } viewport || lyricsColumn is not { } column ||
            !EnsureMetrics(viewport)) return false;
        int overscan = Math.Max(Dp(220), viewport.Height / 2);
        int first = RowAt(viewport.ScrollY - overscan);
        int last = RowAt(viewport.ScrollY + viewport.Height + overscan);
        bool active = activeIndex >= 0 && activeIndex < rowHeights.Length;
        recycleIndices.Clear();
        foreach (int i in mountedRows.Keys)
            if ((i < first || i > last) && (!active || Math.Abs(i - activeIndex) > 2))
                recycleIndices.Add(i);
        foreach (int i in recycleIndices)
        {
            var row = mountedRows[i];
            mountedRows.Remove(i);
            row.Container.Animate()?.Cancel();
            column.RemoveView(row.Container);
            row.Index = -1;
            row.FontDirty = true;
            recycledPool.Push(row);
        }
        bool changed = recycleIndices.Count > 0;
        for (int i = first; i <= last; i++) Mount(i);
        if (active)
            for (int i = Math.Max(0, activeIndex - 2); i <= Math.Min(rowHeights.Length - 1, activeIndex + 2); i++)
                Mount(i);
        if (changed) backdropHost?.NotifyBackdropChanged();
        return changed;

        void Mount(int i)
        {
            if (mountedRows.ContainsKey(i)) return;
            var row = recycledPool.Count > 0 ? recycledPool.Pop() : CreateRow();
            BindText(row, i);
            StyleLine(row, force: true);
            mountedRows.Add(i, row);
            column.AddView(row.Container, new LayoutParams(-1, -2, GravityFlags.Top)
            {
                LeftMargin = Dp(16), RightMargin = Dp(16), TopMargin = topPad + rowTops[i]
            });
            changed = true;
        }
    }

    private void StyleLine(LyricRowHolder row, bool force = false, bool animate = false, int? delay = null)
    {
        int index = row.Index;
        int distance = index - activeIndex;
        float scale = !synced || distance == 0 ? 1f : .78f;
        float alpha = !synced ? 1f : distance switch
        {
            0 => 1f, -1 => .36f, < -1 => .24f, 1 => .54f, 2 => .40f, _ => .28f
        };
        var view = row.Container;
        if (!force && row.LastScale == scale && row.LastAlpha == alpha &&
            row.LastSelected == (distance == 0) && row.LastSynced == synced) return;
        row.LastScale = scale;
        row.LastAlpha = alpha;
        row.LastSelected = distance == 0;
        row.LastSynced = synced;
        if (view.Selected != (distance == 0)) view.Selected = distance == 0;
        var transition = view.Animate()!;
        transition.Cancel();
        if (!animate)
        {
            view.ScaleX = view.ScaleY = scale;
            view.Alpha = alpha;
            view.TranslationY = 0f;
            return;
        }
        if (delay is null && view.ScaleX == scale && view.Alpha == alpha && view.TranslationY == 0f) return;
        if (delay is not null && view.TranslationY == 0f) view.TranslationY = Dp(7);
        transition.ScaleX(scale)!.ScaleY(scale)!.Alpha(alpha)!.TranslationY(0f)!
            .SetStartDelay(delay ?? 0)!.SetDuration(360)!.SetInterpolator(AndroidMotion.EmphasizedDecelerate)!.Start();
    }

    private void QueueScroll(bool snap)
    {
        pendingScroll = true;
        snapScroll |= snap;
        Invalidate();
    }

    private bool AlignActiveLine()
    {
        if (detached || lyricsScroll is not { Height: > 0 } viewport || lyricsColumn is not { } column)
            return true;
        if (preparedLines.Count == 0)
        {
            pendingScroll = snapScroll = false;
            return true;
        }
        if (viewport.Width <= 2 * Dp(16)) return true;
        if (heightsDirty || rowHeights.Length == 0 || measuredContentWidth != viewport.Width - 2 * Dp(16) ||
            measuredViewportHeight != viewport.Height || measuredFontScale != (Resources?.Configuration?.FontScale ?? 1f))
        {
            UpdateMountedWindow();
            QueueScroll(snap: true);
            return false;
        }

        // A recycled view can retain its previous height until the next layout pass.
        int first = rowHeights.Length;
        foreach (var row in mountedRows.Values)
        {
            int height = row.Container.Height;
            if (height <= 0 || row.Container.IsLayoutRequested || height == rowHeights[row.Index]) continue;
            rowHeights[row.Index] = height;
            first = Math.Min(first, row.Index);
        }
        if (first < rowHeights.Length)
        {
            int anchor = RowAt(viewport.ScrollY);
            int oldTop = topPad + rowTops[anchor];
            UpdateOffsets(viewport, first);
            if (userScrolling)
                viewport.ScrollBy(0, topPad + rowTops[anchor] - oldTop);
            else if (synced) QueueScroll(snap: true);
            UpdateMountedWindow();
            return false;
        }
        if (!pendingScroll) return true;
        if (column.IsLayoutRequested) return false;
        pendingScroll = false;
        bool snap = snapScroll;
        snapScroll = false;
        if (userScrolling) return true;
        if (!synced && !snap) return true;
        int target = 0;
        if (activeIndex >= 0 && activeIndex < rowHeights.Length)
        {
            target = Math.Clamp(topPad + rowTops[activeIndex] + (rowHeights[activeIndex] - viewport.Height) / 2,
                0, Math.Max(0, totalContentHeight - viewport.Height));
        }
        AndroidMotion.Cancel(ref scrollAnimator);
        if (viewport.ScrollY == target) return true;
        if (snap || !MotionEnabled)
        {
            viewport.ScrollTo(0, target);
            UpdateMountedWindow();
            return !column.IsLayoutRequested;
        }
        else
        {
            var animation = scrollAnimator = ValueAnimator.OfInt(viewport.ScrollY, target)!;
            animation.SetDuration(420);
            animation.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
            animation.Update += (_, _) =>
            {
                viewport.ScrollTo(0, ((Java.Lang.Integer)animation.AnimatedValue!).IntValue());
                UpdateMountedWindow();
            };
            AndroidMotion.Start(animation, ended =>
            {
                if (ReferenceEquals(scrollAnimator, ended)) scrollAnimator = null;
            });
        }
        return true;
    }

    private bool MotionEnabled => runtime.EffectiveOverlayAppearance.Animations && AndroidMotion.SystemEnabled;

    public override bool OnTouchEvent(MotionEvent? e) => !detached && e is not null;

    public override bool PerformClick()
    {
        base.PerformClick();
        if (detached) return false;
        SetHudVisible(!hudVisible);
        if (!OperatingSystem.IsAndroidVersionAtLeast(36))
            AnnounceForAccessibility(hudVisible ? "已显示控制栏" : "已隐藏控制栏");
        return true;
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (base.DispatchKeyEvent(e))
        {
            if (e?.Action == KeyEventActions.Up) pendingConfirmKey = null;
            return true;
        }
        if (e is null || detached || e.KeyCode is not (Keycode.DpadCenter or Keycode.Enter or Keycode.Space))
            return false;
        if (e.Action == KeyEventActions.Down && e.RepeatCount == 0)
        {
            pendingConfirmKey = e.KeyCode;
            return true;
        }
        if (e.Action == KeyEventActions.Up)
        {
            bool confirm = !e.IsCanceled && pendingConfirmKey == e.KeyCode;
            pendingConfirmKey = null;
            return confirm && PerformClick();
        }
        return false;
    }

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is null || detached) return base.DispatchTouchEvent(e);
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = e.GetX();
                downY = e.GetY();
                stageTouch = !hudVisible || (!Hit(TopHudView) && !Hit(BottomHudView));
                tapMoved = false;
                if (hudVisible) RestartHudTimeout();
                if (stageTouch)
                {
                    handler.RemoveCallbacks(resumeAutoScroll);
                    AndroidMotion.Cancel(ref scrollAnimator);
                }
                break;
            case MotionEventActions.PointerDown:
                tapMoved = true;
                break;
            case MotionEventActions.Move:
                tapMoved |= Math.Abs(e.GetX() - downX) > touchSlop || Math.Abs(e.GetY() - downY) > touchSlop;
                break;
        }
        if (stageTouch && tapMoved && !userScrolling)
        {
            userScrolling = true;
            AndroidMotion.Cancel(ref scrollAnimator);
        }
        bool handled = base.DispatchTouchEvent(e);
        if (!detached && e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
        {
            if (stageTouch && userScrolling) handler.PostDelayed(resumeAutoScroll, 3500);
            if (e.ActionMasked == MotionEventActions.Up && stageTouch && !tapMoved) PerformClick();
            else if (hudVisible) RestartHudTimeout();
            stageTouch = false;
        }
        return handled;

        bool Hit(View view)
        {
            view.GetHitRect(touchBounds);
            return touchBounds.Contains((int)downX, (int)downY);
        }
    }

    private void SetHudVisible(bool visible)
    {
        if (detached) return;
        hudVisible = visible;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            StateDescription = visible ? "控制栏已显示" : "控制栏已隐藏";
        ContentDescription = visible ? "隐藏控制栏" : "显示控制栏";
        if (!visible)
        {
            AndroidMotion.Cancel(ref hudProgressAnimator);
            lastHudProgress = -1;
        }
        handler.RemoveCallbacks(hideHud);
        ApplyHudVisibility(MotionEnabled);
        if (visible) { RefreshProgress(force: true); RestartHudTimeout(); }
        RefreshWallClock();
        timelineDemandChanged();
    }

    private void ApplyHudVisibility(bool animate)
    {
        FadeHud(TopHudView, hudVisible, theme.IsLiquid ? 0 : -Dp(10), 220, animate);
        FadeHud(BottomHudView, hudVisible, theme.IsLiquid ? 0 : Dp(12), 220, animate);
        if (hudVisible) backdropHost?.NotifyBackdropChanged();
        UpdateQuietHeader(animate, force: true);
    }

    private void UpdateQuietHeader(bool animate, bool force = false)
    {
        bool visible = !hudVisible && layout != "split";
        if (!force && quietVisible == visible) return;
        quietVisible = visible;
        FadeHud(quietHeader, visible, 0, 200, animate);
    }

    private void FadeHud(View view, bool visible, int restingY, long duration, bool animate)
    {
        var motion = view.Animate()!;
        motion.Cancel();
        view.ImportantForAccessibility = visible ? ImportantForAccessibility.Auto : ImportantForAccessibility.NoHideDescendants;
        if (visible) view.Visibility = ViewStates.Visible;
        if (!animate)
        {
            view.Alpha = visible ? 1f : 0f;
            view.TranslationY = visible ? 0 : restingY;
            view.Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;
            return;
        }
        motion.Alpha(visible ? 1f : 0f)!.TranslationY(visible ? 0 : restingY)!.SetDuration(duration)!
            .SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        if (!visible) motion.WithEndAction(new Java.Lang.Runnable(() =>
        {
            if (!detached) view.Visibility = ViewStates.Invisible;
        }));
        motion.Start();
    }

    private AccessibilityManager? AccessibilityManager =>
        Context?.GetSystemService(global::Android.Content.Context.AccessibilityService) as AccessibilityManager;

    private long HudTimeoutMs()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && AccessibilityManager is { } manager)
            {
                int timeout = manager.GetRecommendedTimeoutMillis(4500, ContentMode.Controls | ContentMode.Text);
                if (timeout > 0) return timeout;
            }
        }
        catch (Exception) { /* Fall back when the accessibility service is unavailable. */ }
        return 4500;
    }

    private static bool HasAccessibilityFocus(View view)
    {
        if (view.IsAccessibilityFocused) return true;
        if (view is not ViewGroup group) return false;
        for (int i = 0, count = group.ChildCount; i < count; i++)
            if (group.GetChildAt(i) is { } child && HasAccessibilityFocus(child)) return true;
        return false;
    }

    private void HideHudIfIdle()
    {
        if (!hudVisible || detached) return;
        if (AccessibilityManager is { IsTouchExplorationEnabled: true } ||
            TopHudView.HasFocus || BottomHudView.HasFocus ||
            HasAccessibilityFocus(TopHudView) || HasAccessibilityFocus(BottomHudView))
            RestartHudTimeout();
        else SetHudVisible(false);
    }

    private void RestartHudTimeout()
    {
        handler.RemoveCallbacks(hideHud);
        if (!detached && hudVisible) handler.PostDelayed(hideHud, HudTimeoutMs());
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        if (detached) return;
        ViewTreeObserver?.AddOnPreDrawListener(preDraw);
        RestartHudTimeout();
        UpdateAtmosphereDrift();
    }

    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        if (IsAttachedToWindow && !detached) UpdateAtmosphereDrift();
    }

    protected override void OnVisibilityChanged(View changedView, ViewStates visibility)
    {
        base.OnVisibilityChanged(changedView, visibility);
        if (IsAttachedToWindow && !detached) UpdateAtmosphereDrift();
    }

    protected override void OnDetachedFromWindow()
    {
        Detach();
        base.OnDetachedFromWindow();
    }

    public void Detach()
    {
        if (detached) return;
        detached = true;
        handler.RemoveCallbacks(hideHud);
        handler.RemoveCallbacks(resumeAutoScroll);
        if (ViewTreeObserver is { IsAlive: true } observer) observer.RemoveOnPreDrawListener(preDraw);
        AndroidMotion.Cancel(ref scrollAnimator);
        AndroidMotion.Cancel(ref hudProgressAnimator);
        AndroidMotion.Cancel(ref stageProgressAnimator);
        AndroidMotion.Cancel(ref backgroundAnimator);
        AndroidMotion.Cancel(ref atmosphereDrift);
        measurementCache.Clear();
        languageVariants.Clear();
        if (backdropHost is { } scene) scene.CaptureEnabled = false;
        ClearRows();
        lyricsScroll = null;
        lyricsColumn = null;
        pendingConfirmKey = null;
        lines = null;
        AndroidMotion.ResetPressScales(this);
        Animate()?.Cancel();
        stage.Animate()?.Cancel();
        artFrame?.Animate()?.Cancel();
        quietHeader.Animate()?.Cancel();
        TopHudView.Animate()?.Cancel();
        BottomHudView.Animate()?.Cancel();
        artworkFade?.Dispose();
        artworkFade = null;
        previous.ClearGlyph();
        play.ClearGlyph();
        next.ClearGlyph();
        artwork = null;
        hideHud.Dispose();
        resumeAutoScroll.Dispose();
        preDraw.Dispose();
        touchBounds.Dispose();
    }

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        ApplyInsets(insets);
        return base.OnApplyWindowInsets(insets);
    }

    private void ApplyInsets(WindowInsets? insets)
    {
        int left = 0, right = 0, top = 0, bottom = 0;
        if (insets is not null && OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            int mask = WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() |
                WindowInsets.Type.MandatorySystemGestures();
            var visible = insets.GetInsets(mask);
            var cutout = insets.GetInsetsIgnoringVisibility(WindowInsets.Type.DisplayCutout());
            left = Math.Max(visible.Left, cutout.Left);
            top = Math.Max(visible.Top, cutout.Top);
            right = Math.Max(visible.Right, cutout.Right);
            bottom = Math.Max(visible.Bottom, cutout.Bottom);
        }
        else if (insets is not null && OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            var cutout = insets.DisplayCutout;
            left = cutout?.SafeInsetLeft ?? 0;
            top = cutout?.SafeInsetTop ?? 0;
            right = cutout?.SafeInsetRight ?? 0;
            bottom = cutout?.SafeInsetBottom ?? 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                var system = insets.SystemWindowInsets;
                var gestures = insets.MandatorySystemGestureInsets;
                left = Math.Max(left, Math.Max(system.Left, gestures.Left));
                top = Math.Max(top, Math.Max(system.Top, gestures.Top));
                right = Math.Max(right, Math.Max(system.Right, gestures.Right));
                bottom = Math.Max(bottom, Math.Max(system.Bottom, gestures.Bottom));
            }
        }
        stage.SetPadding(left + Dp(12), top, right + Dp(12), bottom);
        if (topIsland is { } topGlass && bottomIsland is { } bottomGlass)
        {
            ApplyIslandMargins(topGlass.Frame, left + Dp(12), top + Dp(8), right + Dp(12), Dp(8));
            ApplyIslandMargins(bottomGlass.Frame, left + Dp(12), Dp(8), right + Dp(12), bottom + Dp(8));
            topHud.SetPadding(Dp(14), Dp(8), Dp(14), Dp(8));
            bottomHud.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
            timeline.SetPadding(Dp(4), 0, Dp(4), 0);
            backdropHost?.NotifyBackdropChanged();
        }
        else
        {
            topHud.SetPadding(left + Dp(10), top + Dp(4), right + Dp(10), Dp(4));
            bottomHud.SetPadding(left + Dp(10), Dp(6), right + Dp(10), bottom + Dp(4));
            if (timeline.PaddingLeft != 0) timeline.SetPadding(0, 0, 0, 0);
        }
        quietHeader.SetPadding(left + Dp(14), top + Dp(8), right + Dp(14), Dp(8));
    }

    private static void ApplyIslandMargins(FrameLayout frame, int left, int top, int right, int bottom)
    {
        var size = (LayoutParams)frame.LayoutParameters!;
        if (size.LeftMargin == left && size.TopMargin == top && size.RightMargin == right && size.BottomMargin == bottom) return;
        size.SetMargins(left, top, right, bottom);
        frame.LayoutParameters = size;
    }

    private void ConfigureLiquidScene()
    {
        if ((topIsland is not null) == theme.IsLiquid) return;
        if (theme.IsLiquid)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                int index = IndexOfChild(stage);
                RemoveView(stage);
                backdropHost = new LiquidBackdropHostLayout(Context!) { CaptureEnabled = true };
                backdropHost.AddView(stage, -1, -1);
                AddView(backdropHost, index, new LayoutParams(-1, -1));
            }
            topIsland = AddIsland(topHud, GravityFlags.Top);
            bottomIsland = AddIsland(bottomHud, GravityFlags.Bottom);
        }
        else
        {
            var top = topIsland!;
            var bottom = bottomIsland!;
            topIsland = bottomIsland = null;
            RemoveIsland(top, topHud, GravityFlags.Top);
            RemoveIsland(bottom, bottomHud, GravityFlags.Bottom);
            if (backdropHost is { } scene)
            {
                int index = IndexOfChild(scene);
                scene.CaptureEnabled = false;
                scene.RemoveView(stage);
                RemoveView(scene);
                backdropHost = null;
                AddView(stage, index, new LayoutParams(-1, -1));
            }
            AndroidMotion.Cancel(ref atmosphereDrift);
            atmosphere = null;
        }
        ApplyInsets(RootWindowInsets);
        ApplyHudVisibility(animate: false);

        HudIsland AddIsland(LinearLayout hud, GravityFlags gravity)
        {
            int index = IndexOfChild(hud);
            hud.Animate()?.Cancel();
            RemoveView(hud);
            var frame = new FrameLayout(Context!);
            LiquidGlassLensView? lens = null;
            View surface = frame;
            if (backdropHost is { } scene)
            {
                lens = new LiquidGlassLensView(Context!, scene, Dp(20));
                frame.AddView(lens, new LayoutParams(-1, -1));
                frame.LayoutChange += (_, _) =>
                {
                    lens.Invalidate();
                    scene.NotifyBackdropChanged();
                };
                surface = new LiquidGlassLayerView(Context!);
                frame.AddView(surface, new LayoutParams(-1, -1));
            }
            hud.Background = null;
            hud.Visibility = ViewStates.Visible;
            hud.ImportantForAccessibility = ImportantForAccessibility.Auto;
            hud.Alpha = 1f;
            hud.TranslationY = 0;
            frame.AddView(hud, new LayoutParams(-1, -2));
            AddView(frame, index, new LayoutParams(-1, -2, gravity));
            var island = new HudIsland(frame, surface, lens);
            if (lens is not null) lens.BackdropActivityChanged += () => StyleIsland(island);
            return island;
        }

        void RemoveIsland(HudIsland island, LinearLayout hud, GravityFlags gravity)
        {
            int index = IndexOfChild(island.Frame);
            island.Frame.Animate()?.Cancel();
            island.Frame.RemoveView(hud);
            RemoveView(island.Frame);
            AddView(hud, index, new LayoutParams(-1, -2, gravity));
        }
    }

    private void StyleIsland(HudIsland island) =>
        island.Surface.Background = theme.FloatingIslandSurface(island.Lens?.IsRealBackdropActive == true);

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        ApplyVignette();
        UpdateTransportLayout();
    }

    protected override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (detached) return;
        UpdateTransportLayout();
        measurementCache.Clear();
        heightsDirty = true;
        QueueScroll(snap: true);
    }

    private void UpdateTransportLayout()
    {
        if (detached) return;
        int availableWidth = transportContainer.Width > 0 ? transportContainer.Width : Width;
        bool stack = availableWidth < Dp(420) || (Resources?.Configuration?.FontScale ?? 1f) > 1.15f;
        if (stackedTransport == stack) return;
        stackedTransport = stack;
        transportContainer.Orientation = stack ? Orientation.Vertical : Orientation.Horizontal;
        offsetGroup.LayoutParameters = stack
            ? new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(4) }
            : new LinearLayout.LayoutParams(0, -2, 1f);
        playbackGroup.LayoutParameters = stack
            ? new LinearLayout.LayoutParams(-1, -2)
            : new LinearLayout.LayoutParams(0, -2, 1f);
        backdropHost?.NotifyBackdropChanged();
    }

    private void ApplyVignette()
    {
        if (theme.IsLiquid)
        {
            vignette.Background = null;
            return;
        }
        var shade = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [Color.Transparent.ToArgb(), Color.Transparent.ToArgb(), (theme.Theme.IsDark ? 0x38000000 : 0x17000000)]);
        shade.SetGradientType(GradientType.RadialGradient);
        shade.SetGradientRadius(Math.Max(1, Math.Max(Width, Height) * .63f));
        vignette.Background = shade;
    }

    private void ApplyTheme()
    {
        ApplyBackground();
        ApplyVignette();
        if (topIsland is { } top && bottomIsland is { } bottom)
        {
            StyleIsland(top);
            StyleIsland(bottom);
        }
        else
        {
            topHud.Background = theme.Card(raised: true);
            bottomHud.Background = theme.Card(raised: true);
        }
        foreach (var label in new[] { hudTitle, quietTitle, quietClock, elapsed, duration, stageTitle, stageArtist, stageClock, stageTimes })
            label?.SetTextColor(theme.Text);
        stageArtist?.SetTextColor(theme.Muted);
        foreach (var row in mountedRows.Values)
        {
            row.Original.SetTextColor(theme.Text);
            row.Translation?.SetTextColor(theme.Accent);
        }
        emptyStatusView?.SetTextColor(theme.Muted);
        if (artFrame is not null)
        {
            if (theme.IsLiquid)
            {
                artFrame.Background = theme.DetailSurfaceBackground();
                artFrame.Foreground = theme.ArtworkFrameForeground();
            }
            else
            {
                artFrame.Background = theme.Shape(theme.DetailSurface, theme.ImmersiveArtCorner, theme.QuietBorder, Dp(1));
                artFrame.Foreground = null;
            }
            artPlaceholder?.SetTextColor(theme.Accent);
        }
        hudProgress.ProgressDrawable = theme.ProgressTrack();
        if (stageProgress is not null) stageProgress.ProgressDrawable = theme.ProgressTrack();
        foreach (var button in new[]
        {
            exitButton, splitButton, centeredButton, translationButton, scriptButton, smallerButton, largerButton,
            shiftEarlier, resetOffset, shiftLater, previous.Button, play.Button, next.Button
        })
            StyleButton(button, ReferenceEquals(button, play.Button) ? ButtonTone.Primary : ButtonTone.Tonal, button.Selected);
    }

    private void ApplyBackground()
    {
        if (theme.IsLiquid)
        {
            ApplyLiquidAtmosphere();
            return;
        }
        var target = theme.BackgroundColors();
        if (!MotionEnabled || Background is not GradientDrawable drawable || backgroundColors is not { } current)
        {
            AndroidMotion.Cancel(ref backgroundAnimator);
            Background = theme.Background();
            backgroundColors = target;
            return;
        }
        if (current.AsSpan().SequenceEqual(target))
        {
            AndroidMotion.Cancel(ref backgroundAnimator);
            return;
        }
        AndroidMotion.Cancel(ref backgroundAnimator);
        var start = (int[])current.Clone();
        var frame = new int[target.Length];
        var motion = backgroundAnimator = ValueAnimator.OfFloat(0f, 1f)!;
        motion.SetDuration(420);
        motion.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        motion.Update += (_, _) =>
        {
            for (int i = 0; i < frame.Length; i++)
                frame[i] = BlendArgb(start[i], target[i], motion.AnimatedFraction);
            drawable.SetColors(frame);
            backgroundColors = frame;
        };
        AndroidMotion.Start(motion, ended => { if (ReferenceEquals(backgroundAnimator, ended)) backgroundAnimator = null; });
    }

    private void ApplyLiquidAtmosphere()
    {
        var target = theme.AtmosphereColors();
        AndroidMotion.Cancel(ref backgroundAnimator);
        if (atmosphere is null)
        {
            var created = atmosphere = new LiquidAtmosphereDrawable(target);
            if (backdropHost is { } scene)
            {
                Background = null;
                scene.Atmosphere = created;
                scene.NotifyBackdropChanged(atmosphereChanged: true);
            }
            else Background = created;
            return;
        }
        var drawable = atmosphere;
        var start = drawable.Colors;
        if (!MotionEnabled || start == target)
        {
            drawable.UpdateColors(target);
            backdropHost?.NotifyBackdropChanged(atmosphereChanged: start != target);
            return;
        }
        var motion = backgroundAnimator = ValueAnimator.OfFloat(0f, 1f)!;
        motion.SetDuration(420);
        motion.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
        motion.Update += (_, _) =>
        {
            drawable.UpdateColors(start.BlendTo(target, motion.AnimatedFraction));
            backdropHost?.NotifyBackdropChanged(atmosphereChanged: true);
        };
        AndroidMotion.Start(motion, ended => { if (ReferenceEquals(backgroundAnimator, ended)) backgroundAnimator = null; });
    }

    private void UpdateAtmosphereDrift()
    {
        if (atmosphere is not { } drawable || !IsAttachedToWindow || !MotionEnabled || detached)
        {
            AndroidMotion.Cancel(ref atmosphereDrift);
            return;
        }
        if (WindowVisibility != ViewStates.Visible || !IsShown)
        {
            if (atmosphereDrift is { IsPaused: false } hidden) hidden.Pause();
            return;
        }
        if (atmosphereDrift is { } existing)
        {
            if (existing.IsPaused) existing.Resume();
            return;
        }
        int phaseStep = -1;
        var motion = atmosphereDrift = ValueAnimator.OfFloat(0f, 1f)!;
        motion.SetDuration(18_000);
        motion.RepeatCount = ValueAnimator.Infinite;
        motion.SetInterpolator(AndroidMotion.Linear);
        motion.Update += (_, _) =>
        {
            int step = (int)(motion.AnimatedFraction * 540);
            if (step == phaseStep) return;
            phaseStep = step;
            drawable.SetPhase(step / 540f);
            backdropHost?.InvalidateAtmosphereOnly();
        };
        AndroidMotion.Start(motion, ended => { if (ReferenceEquals(atmosphereDrift, ended)) atmosphereDrift = null; });
    }

    private static int BlendArgb(int start, int end, float fraction)
    {
        int result = 0;
        for (int shift = 0; shift <= 24; shift += 8)
        {
            int from = (start >> shift) & 255;
            int to = (end >> shift) & 255;
            result |= (from + (int)Math.Round((to - from) * fraction)) << shift;
        }
        return result;
    }

    private void SizeArtwork(LinearLayout column)
    {
        if (artFrame?.LayoutParameters is not LinearLayout.LayoutParams dimensions) return;
        int width = column.Width - column.PaddingLeft - column.PaddingRight;
        int height = column.Height - column.PaddingTop - column.PaddingBottom;
        int size = Math.Max(0, Math.Min(Dp(200), Math.Min(width, (int)(height * .40f))));
        if (dimensions.Width == size && dimensions.Height == size) return;
        dimensions.Width = dimensions.Height = size;
        artFrame.LayoutParameters = dimensions;
    }

    private void ChangeFontSize(int delta) => runtime.UpdateSettings(s => AndroidImmersiveFonts.ChangeFontSize(s, delta));

    private void CycleScript() => runtime.UpdateSettings(s => s with
    {
        ChineseScript = s.ChineseScript switch { "original" => "simplified", "simplified" => "traditional", _ => "original" }
    });

    private void Select(Button button, bool selected)
    {
        if (button.Selected == selected) return;
        StyleButton(button, ButtonTone.Tonal, selected);
    }

    private void StyleButton(Button button, ButtonTone tone, bool selected)
    {
        button.Selected = selected;
        theme.StyleButton(button, tone, selected);
        button.SetPadding(Dp(3), 0, Dp(3), 0);
    }

    private void Enable(Button button, bool enabled)
    {
        if (button.Enabled != enabled) button.Enabled = enabled;
        float alpha = enabled ? 1 : theme.DisabledButtonAlpha;
        if (button.Alpha != alpha) button.Alpha = alpha;
    }

    private sealed record TransportControl(Button Button, ImageView Icon)
    {
        public AndroidThemeRenderer.TransportGlyph? Glyph { get; set; }

        public void ClearGlyph()
        {
            Icon.Animate()?.Cancel();
            Icon.SetImageDrawable(null);
            Glyph?.Dispose();
            Glyph = null;
        }
    }

    private void SetTransport(TransportControl item, string action, string description, bool primary = false)
    {
        item.ClearGlyph();
        item.Icon.ScaleX = item.Icon.ScaleY = 1f;
        if (primary) item.Icon.Alpha = item.Button.Enabled ? 1f : .85f;
        item.Glyph = theme.TransportIcon(action, primary ? theme.AccentText : theme.Text);
        item.Icon.SetImageDrawable(item.Glyph);
        item.Button.ContentDescription = description;
    }

    private TransportControl AddTransportButton(LinearLayout row, Action action)
    {
        var cell = new FrameLayout(Context!);
        var dimensions = new LinearLayout.LayoutParams(0, Dp(48), 1);
        dimensions.SetMargins(Dp(2), 0, Dp(2), 0);
        row.AddView(cell, dimensions);
        var button = CreateButton("", action);
        cell.AddView(button, new LayoutParams(-1, -1));
        var icon = new ImageView(Context!) { ImportantForAccessibility = ImportantForAccessibility.No };
        icon.SetScaleType(ImageView.ScaleType.CenterInside);
        cell.AddView(icon, new LayoutParams(Dp(22), Dp(22), GravityFlags.Center));
        return new(button, icon);
    }

    private Button AddButton(LinearLayout row, string label, Action action, bool weighted = true)
    {
        var button = CreateButton(label, action);
        var size = weighted ? new LinearLayout.LayoutParams(0, Dp(44), 1) : new LinearLayout.LayoutParams(Dp(62), Dp(44));
        size.SetMargins(Dp(2), 0, Dp(2), 0);
        row.AddView(button, size);
        return button;
    }

    private Button CreateButton(string label, Action action)
    {
        var button = new Button(Context!);
        button.Text = label;
        button.TextSize = 13;
        button.Gravity = GravityFlags.Center;
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetSingleLine(true);
        button.SetAllCaps(false);
        button.Click += (_, _) =>
        {
            if (!hudVisible) return;
            RestartHudTimeout();
            action();
        };
        AndroidMotion.AttachPressScale(button);
        return button;
    }

    private TextView NewText(LinearLayout parent, float size, bool singleLine = false, bool weighted = false, bool bold = false)
    {
        var label = new TextView(Context!) { TextSize = size, Gravity = GravityFlags.Center };
        label.SetTextColor(theme.Text);
        label.SetIncludeFontPadding(false);
        if (bold) label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        if (singleLine)
        {
            label.SetSingleLine(true);
            label.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        }
        if (weighted) parent.AddView(label, new LinearLayout.LayoutParams(0, -2, 1));
        else parent.AddView(label, parent.Orientation == Orientation.Horizontal ? -2 : -1, -2);
        return label;
    }

    private static void ApplyLocale(TextView view, string tag)
    {
        using var locale = Java.Util.Locale.ForLanguageTag(tag);
        view.TextLocale = locale!;
        view.TextDirection = tag is "ar" or "he" ? TextDirection.Rtl : TextDirection.FirstStrongLtr;
    }

    private ProgressBar NewProgress() => new(Context, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
    private LinearLayout Horizontal() => new(Context) { Orientation = Orientation.Horizontal, BaselineAligned = false };
    private LinearLayout Vertical() => new(Context) { Orientation = Orientation.Vertical };
    private int Dp(float value) => theme.Dp(value);

    private LinearLayout AddRow(LinearLayout parent)
    {
        var row = Horizontal();
        row.SetGravity(GravityFlags.CenterVertical);
        parent.AddView(row, -1, -2);
        return row;
    }

    private static void Text(TextView? view, string value)
    {
        if (view is not null && view.Text != value) view.Text = value;
    }

    private static string Join(string left, string right) =>
        left.Length == 0 ? right : right.Length == 0 ? left : $"{left} · {right}";

    private static string FormatTime(double? milliseconds) =>
        milliseconds is >= 0 ? TimeSpan.FromMilliseconds(milliseconds.Value).ToString(@"m\:ss") : "—";

    private sealed class PreDrawListener(Func<bool> align) : Java.Lang.Object, ViewTreeObserver.IOnPreDrawListener
    {
        public bool OnPreDraw() => align();
    }
}
