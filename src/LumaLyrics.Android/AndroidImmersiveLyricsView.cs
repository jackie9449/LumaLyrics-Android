using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Rect = Android.Graphics.Rect;

namespace LumaLyrics.Android;

internal sealed class AndroidImmersiveLyricsView : FrameLayout
{
    private sealed record LyricRow(LinearLayout Container, TextView Original, TextView Translation,
        Typeface OriginalFace, Typeface TranslationFace);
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
    private readonly List<LyricRow> rows = [];
    private readonly Rect touchBounds = new();
    private AndroidThemeRenderer theme;
    private Bitmap? artwork;
    private ScrollView? lyricsScroll;
    private LinearLayout? lyricsColumn;
    private TextView? stageTitle, stageArtist, stageClock, stageTimes, artPlaceholder;
    private FrameLayout? artFrame;
    private ImageView? cover;
    private AndroidMotion.ArtworkFade? artworkFade;
    private ProgressBar? stageProgress;
    private IReadOnlyList<ImmersiveLyricLine>? lines;
    private AndroidImmersiveFonts.Typography? fontTypography;
    private Track? track;
    private string? layout, script, playIcon;
    private int fontSize, activeIndex = -1, lastProgress = -1;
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

    public AndroidImmersiveLyricsView(Context context, AndroidAppRuntime runtime, Action exit, Action<string> control)
        : base(context)
    {
        this.runtime = runtime;
        this.control = control;
        theme = new(context, AppThemes.Find(runtime.Settings.UiTheme));
        touchSlop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
        hideHud = new Java.Lang.Runnable(() => SetHudVisible(false));
        resumeAutoScroll = new Java.Lang.Runnable(() =>
        {
            userScrolling = false;
            QueueScroll(snap: false);
        });
        preDraw = new PreDrawListener(AlignActiveLine);
        Clickable = true;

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
        var transport = AddRow(bottomHud);
        shiftEarlier = AddButton(transport, "-0.5s", () => runtime.AdjustSongOffset(-500));
        resetOffset = AddButton(transport, "", () => runtime.SetSongOffset(0));
        shiftLater = AddButton(transport, "+0.5s", () => runtime.AdjustSongOffset(500));
        previous = AddTransportButton(transport, () => this.control("previous"));
        play = AddTransportButton(transport, () => this.control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"));
        next = AddTransportButton(transport, () => this.control("next"));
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
        bool rebuild = changeLayout || newTrack || !ReferenceEquals(lines, frame.Lines) ||
            fontTypography?.Appearance != typography.Appearance ||
            fontTypography?.UniversalFamily != typography.UniversalFamily || script != settings.ChineseScript;
        bool resizing = fontSize != typography.SizeSp;
        fontSize = typography.SizeSp;
        synced = frame.IsSynced;
        if (rebuild)
        {
            lines = frame.Lines;
            hasTranslation = lines.Any(line => line.Translation.Length > 0);
            script = settings.ChineseScript;
            fontTypography = typography;
            BuildLyrics(frame, typography);
        }
        else if (rows.Count == 0 && lyricsColumn?.GetChildAt(0) is TextView status)
            Text(status, frame.Instrumental ? "" : frame.StatusText);

        int previousIndex = activeIndex;
        activeIndex = frame.ActiveIndex;
        if (rebuild || resizing || resetMotion)
        {
            for (int i = 0; i < rows.Count; i++) StyleLine(i, sizeChanged: rebuild || resizing);
            QueueScroll(snap: true);
        }
        else if (previousIndex != activeIndex)
        {
            bool nextLines = previousIndex >= 0 && activeIndex - previousIndex is >= 1 and <= 3;
            int begin = Math.Max(0, Math.Min(previousIndex, activeIndex) - 3);
            int end = Math.Min(rows.Count - 1, Math.Max(previousIndex, activeIndex) + 3);
            int stagger = 0;
            for (int i = begin; i <= end; i++)
            {
                var row = rows[i].Container;
                bool visible = lyricsScroll is { } viewport &&
                    row.Bottom > viewport.ScrollY && row.Top < viewport.ScrollY + viewport.Height;
                bool staggerLine = nextLines && visible && !userScrolling && Math.Abs(i - activeIndex) <= 2;
                StyleLine(i, animate: motion && visible, delay: staggerLine ? 24 * stagger++ : null);
            }
            QueueScroll(snap: false);
        }

        string time = DateTime.Now.ToString("HH:mm");
        string title = track?.Title ?? "等待播放";
        string artist = track?.Artist ?? "";
        string album = track?.Album ?? "";
        Text(hudTitle, Join(title, artist));
        Text(quietTitle, title);
        Text(quietClock, time);
        Text(stageTitle, title);
        Text(stageArtist, Join(artist, album));
        Text(stageClock, time);
        string positionText = FormatTime(frame.PositionMs);
        string durationText = FormatTime(track?.DurationMs);
        Text(elapsed, positionText);
        Text(duration, durationText);
        Text(stageTimes, $"{positionText}  /  {durationText}");
        int progress = track?.DurationMs is > 0 and var length && frame.PositionMs is double position
            ? (int)Math.Clamp(position * hudProgress.Max / length, 0, hudProgress.Max) : 0;
        if (lastProgress != progress || changeLayout || newTrack || resetMotion)
        {
            bool snap = changeLayout || newTrack || !motion || progress < lastProgress;
            lastProgress = progress;
            AndroidMotion.AnimateProgress(hudProgress, progress, snap, ref hudProgressAnimator,
                completed: ended => { if (ReferenceEquals(hudProgressAnimator, ended)) hudProgressAnimator = null; });
            if (stageProgress is { } meter)
                AndroidMotion.AnimateProgress(meter, progress, snap, ref stageProgressAnimator,
                    completed: ended => { if (ReferenceEquals(stageProgressAnimator, ended)) stageProgressAnimator = null; });
        }

        var media = runtime.Media.Latest;
        bool playing = frame.PlayState == PlayState.Playing;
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
        AndroidMotion.Reset(stage);
        stage.RemoveAllViews();
        cover = null;
        artPlaceholder = stageTitle = stageArtist = stageTimes = stageClock = null;
        stageProgress = null;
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
        lyricsColumn = Vertical();
        lyricsColumn.SetPadding(Dp(16), 0, Dp(16), 0);
        viewport.AddView(lyricsColumn, new ScrollView.LayoutParams(-1, -2));
        stage.AddView(viewport, new LinearLayout.LayoutParams(0, -1, layout == "split" ? .64f : 1));
        if (theme.IsLiquid)
            viewport.ScrollChange += (_, _) => backdropHost?.NotifyBackdropChanged();
        viewport.LayoutChange += (_, e) =>
        {
            if (viewport == lyricsScroll && (e.Right - e.Left != e.OldRight - e.OldLeft ||
                e.Bottom - e.Top != e.OldBottom - e.OldTop))
            {
                QueueScroll(snap: true);
                backdropHost?.NotifyBackdropChanged();
            }
        };
    }

    private void BuildLyrics(ImmersiveLyricFrame frame, AndroidImmersiveFonts.Typography typography)
    {
        AndroidMotion.Cancel(ref scrollAnimator);
        var column = lyricsColumn!;
        ClearRows();
        column.RemoveAllViews();
        if (frame.Lines.Count == 0)
        {
            column.SetGravity(GravityFlags.Center);
            if (!frame.Instrumental)
                NewText(column, 18).Text = frame.StatusText;
            return;
        }
        column.SetGravity(GravityFlags.Top);
        string originalFallback = frame.PrimaryLanguage;
        string translatedLanguage = script == "traditional" ? "zh-Hant" : "zh-Hans";
        var faces = new Dictionary<string, Typeface>(StringComparer.Ordinal);
        Typeface Face(string tag)
        {
            if (!faces.TryGetValue(tag, out var face))
                faces.Add(tag, face = typography.TypefaceFor(tag, runtime.DataRoot));
            return face;
        }
        var translatedFont = Face(translatedLanguage);
        foreach (var line in frame.Lines)
        {
            var container = Vertical();
            container.SetGravity(GravityFlags.Center);
            container.SetPadding(0, Dp(3), 0, Dp(3));
            container.LayoutChange += (_, _) =>
            {
                container.PivotX = container.Width * .5f;
                container.PivotY = container.Height * .5f;
            };
            column.AddView(container, -1, -2);
            var original = NewText(container, 18);
            var translation = NewText(container, 14);
            // Use Unicode line-break opportunities without automatic hyphenation.
            // Android still breaks a word that is itself wider than the viewport.
            original.BreakStrategy = translation.BreakStrategy = global::Android.Text.BreakStrategy.HighQuality;
            original.HyphenationFrequency = translation.HyphenationFrequency = global::Android.Text.HyphenationFrequency.None;
            original.Text = line.Primary;
            translation.Text = line.Translation;
            translation.Visibility = string.IsNullOrEmpty(line.Translation) ? ViewStates.Gone : ViewStates.Visible;
            translation.SetTextColor(theme.Accent);
            string tag = AndroidOverlayFonts.DetectLanguage(line.Primary, originalFallback);
            if (tag is ("zh-Hans" or "zh-Hant") && script is ("simplified" or "traditional"))
                tag = translatedLanguage;
            ApplyLocale(original, tag);
            ApplyLocale(translation, translatedLanguage);
            var originalFont = Face(tag);
            rows.Add(new(container, original, translation, originalFont, translatedFont));
        }
    }

    private void ClearRows()
    {
        foreach (var row in rows) row.Container.Animate()?.Cancel();
        rows.Clear();
    }

    private void StyleLine(int index, bool sizeChanged = false, bool animate = false, int? delay = null)
    {
        var row = rows[index];
        if (sizeChanged)
        {
            float size = fontSize;
            row.Original.TextSize = size;
            row.Translation.TextSize = size * .66f;
            row.Original.Typeface = row.OriginalFace;
            row.Translation.Typeface = row.TranslationFace;
        }
        int distance = index - activeIndex;
        float scale = !synced || distance == 0 ? 1f : .78f;
        float alpha = !synced ? 1f : distance switch
        {
            0 => 1f, -1 => .36f, < -1 => .24f, 1 => .54f, 2 => .40f, _ => .28f
        };
        var view = row.Container;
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
        if (!pendingScroll || detached || lyricsScroll is not { Height: > 0 } viewport || lyricsColumn is not { } column)
            return true;
        int padding = rows.Count == 0 ? 0 : (int)(viewport.Height * .42);
        int top = rows.Count == 0 ? 0 : Math.Max(padding, (viewport.Height - rows[0].Container.Height) / 2);
        int bottom = rows.Count == 0 ? 0 : Math.Max(padding, (viewport.Height - rows[^1].Container.Height) / 2);
        if (column.PaddingTop != top || column.PaddingBottom != bottom)
        {
            column.SetPadding(column.PaddingLeft, top, column.PaddingRight, bottom);
            return false;
        }

        pendingScroll = false;
        bool snap = snapScroll;
        snapScroll = false;
        if (userScrolling) return true;
        if (!synced && !snap) return true;
        int target = 0;
        if (activeIndex >= 0 && activeIndex < rows.Count)
        {
            var row = rows[activeIndex].Container;
            target = Math.Clamp(row.Top + (row.Height - viewport.Height) / 2, 0, Math.Max(0, column.Height - viewport.Height));
        }
        AndroidMotion.Cancel(ref scrollAnimator);
        if (viewport.ScrollY == target) return true;
        if (snap || !MotionEnabled) viewport.ScrollTo(0, target);
        else
        {
            var animation = scrollAnimator = ValueAnimator.OfInt(viewport.ScrollY, target)!;
            animation.SetDuration(420);
            animation.SetInterpolator(AndroidMotion.EmphasizedDecelerate);
            animation.Update += (_, _) => viewport.ScrollTo(0, ((Java.Lang.Integer)animation.AnimatedValue!).IntValue());
            AndroidMotion.Start(animation, ended =>
            {
                if (ReferenceEquals(scrollAnimator, ended)) scrollAnimator = null;
            });
        }
        return true;
    }

    private bool MotionEnabled => runtime.EffectiveOverlayAppearance.Animations && AndroidMotion.SystemEnabled;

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
            if (e.ActionMasked == MotionEventActions.Up && stageTouch && !tapMoved) SetHudVisible(!hudVisible);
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
        handler.RemoveCallbacks(hideHud);
        ApplyHudVisibility(MotionEnabled);
        if (visible) RestartHudTimeout();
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

    private void RestartHudTimeout()
    {
        handler.RemoveCallbacks(hideHud);
        if (!detached) handler.PostDelayed(hideHud, 4500);
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        if (detached) return;
        ViewTreeObserver?.AddOnPreDrawListener(preDraw);
        RestartHudTimeout();
        UpdateAtmosphereDrift();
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
        if (backdropHost is { } scene) scene.CaptureEnabled = false;
        ClearRows();
        AndroidMotion.ResetPressScales(this);
        Animate()?.Cancel();
        stage.Animate()?.Cancel();
        artFrame?.Animate()?.Cancel();
        quietHeader.Animate()?.Cancel();
        play.Icon.Animate()?.Cancel();
        TopHudView.Animate()?.Cancel();
        BottomHudView.Animate()?.Cancel();
        artworkFade?.Dispose();
        artworkFade = null;
        previous.Icon.SetImageDrawable(null);
        play.Icon.SetImageDrawable(null);
        next.Icon.SetImageDrawable(null);
        artwork = null;
        hideHud.Dispose();
        resumeAutoScroll.Dispose();
        preDraw.Dispose();
        touchBounds.Dispose();
    }

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        ApplyInsets(insets?.DisplayCutout);
        return base.OnApplyWindowInsets(insets);
    }

    private void ApplyInsets(DisplayCutout? cutout)
    {
        int left = cutout?.SafeInsetLeft ?? 0, right = cutout?.SafeInsetRight ?? 0;
        int top = cutout?.SafeInsetTop ?? 0, bottom = cutout?.SafeInsetBottom ?? 0;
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
        ApplyInsets(RootWindowInsets?.DisplayCutout);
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
        foreach (var row in rows)
        {
            row.Original.SetTextColor(theme.Text);
            row.Translation.SetTextColor(theme.Accent);
        }
        if (rows.Count == 0 && lyricsColumn?.GetChildAt(0) is TextView status) status.SetTextColor(theme.Muted);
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
        if (atmosphereDrift is not null) return;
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

    private void ChangeFontSize(int delta) => runtime.UpdateSettings(s => s with
        { ImmersiveFontSizeSp = Math.Clamp(s.ImmersiveFontSizeSp + delta, AndroidImmersiveFonts.MinimumSize, AndroidImmersiveFonts.MaximumSize) });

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

    private sealed record TransportControl(Button Button, ImageView Icon);

    private void SetTransport(TransportControl item, string action, string description, bool primary = false)
    {
        item.Icon.SetImageDrawable(theme.TransportIcon(action, primary ? theme.AccentText : theme.Text));
        item.Button.ContentDescription = description;
    }

    private TransportControl AddTransportButton(LinearLayout row, Action action)
    {
        var cell = new FrameLayout(Context!);
        var dimensions = new LinearLayout.LayoutParams(0, Dp(44), 1);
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
