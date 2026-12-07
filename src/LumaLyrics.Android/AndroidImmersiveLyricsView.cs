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

    private readonly AndroidAppRuntime runtime;
    private readonly Action<string> control;
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly Java.Lang.Runnable hideHud;
    private readonly PreDrawListener preDraw;
    private readonly View vignette;
    private readonly LinearLayout stage, topHud, bottomHud, quietHeader;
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
    private ProgressBar? stageProgress;
    private IReadOnlyList<ImmersiveLyricLine>? lines;
    private OverlayAppearance? fontAppearance;
    private Track? track;
    private string? layout, script, playIcon;
    private int fontSize, activeIndex = -1;
    private bool synced, hasTranslation, pendingScroll, snapScroll, hudVisible = true, detached, stageTouch, tapMoved;
    private float downX, downY;
    private readonly int touchSlop;
    private ObjectAnimator? scrollAnimator;

    public AndroidImmersiveLyricsView(Context context, AndroidAppRuntime runtime, Action exit, Action<string> control)
        : base(context)
    {
        this.runtime = runtime;
        this.control = control;
        theme = new(context, AppThemes.Find(runtime.Settings.UiTheme));
        touchSlop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
        hideHud = new Java.Lang.Runnable(() => SetHudVisible(false));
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
        var timeline = AddRow(bottomHud);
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
        ApplyInsets(null);
    }

    public void Refresh()
    {
        if (detached) return;
        var frame = runtime.ImmersiveFrame();
        var settings = runtime.Settings;
        var appearance = runtime.EffectiveOverlayAppearance;
        var newArtwork = runtime.Media.CurrentArtwork;
        var appTheme = AppThemes.Find(settings.UiTheme);
        bool changeTheme = theme.Theme.Id != appTheme.Id;
        if (changeTheme) theme = new(Context!, appTheme);
        bool changeArt = !ReferenceEquals(artwork, newArtwork);
        artwork = newArtwork;
        bool changeLayout = layout != settings.ImmersiveLayout;
        if (changeLayout)
        {
            layout = settings.ImmersiveLayout;
            BuildStage();
        }
        if (changeTheme || changeArt || changeLayout)
        {
            theme.SetArtwork(artwork);
            ApplyTheme();
        }
        if (cover is not null && (changeLayout || changeArt))
        {
            cover.SetImageBitmap(artwork);
            cover.Visibility = artwork is null ? ViewStates.Gone : ViewStates.Visible;
            artPlaceholder!.Visibility = artwork is null ? ViewStates.Visible : ViewStates.Gone;
        }

        bool newTrack = track != frame.CurrentTrack;
        track = frame.CurrentTrack;
        bool rebuild = changeLayout || newTrack || !ReferenceEquals(lines, frame.Lines) ||
            fontAppearance != appearance || script != settings.ChineseScript;
        bool resizing = fontSize != settings.ImmersiveFontSizeSp;
        fontSize = settings.ImmersiveFontSizeSp;
        synced = frame.IsSynced;
        if (rebuild)
        {
            lines = frame.Lines;
            hasTranslation = lines.Any(line => line.Translation.Length > 0);
            script = settings.ChineseScript;
            fontAppearance = appearance;
            BuildLyrics(frame, appearance);
        }
        else if (rows.Count == 0 && lyricsColumn?.GetChildAt(0) is TextView status)
            Text(status, frame.Instrumental ? "" : frame.StatusText);

        int previousIndex = activeIndex;
        activeIndex = frame.ActiveIndex;
        if (rebuild || resizing)
        {
            for (int i = 0; i < rows.Count; i++) StyleLine(i);
            QueueScroll(snap: true);
        }
        else if (previousIndex != activeIndex)
        {
            int begin = Math.Max(0, Math.Min(previousIndex, activeIndex));
            int end = Math.Min(rows.Count - 1, Math.Max(previousIndex, activeIndex));
            for (int i = begin; i <= end; i++) StyleLine(i);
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
        if (hudProgress.Progress != progress) hudProgress.Progress = progress;
        if (stageProgress is { } meter && meter.Progress != progress) meter.Progress = progress;

        var media = runtime.Media.Latest;
        bool playing = frame.PlayState == PlayState.Playing;
        Enable(previous.Button, media?.CanPrevious == true);
        Enable(play.Button, playing ? media?.CanPause == true : media?.CanPlay == true);
        Enable(next.Button, media?.CanNext == true);
        previous.Icon.Alpha = previous.Button.Alpha;
        play.Icon.Alpha = play.Button.Enabled ? 1 : .85f;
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
        Enable(smallerButton, fontSize > 22);
        Enable(largerButton, fontSize < 52);
        Select(splitButton, layout == "split");
        Select(centeredButton, layout == "centered");
        Select(translationButton, settings.ShowChineseTranslation);
        if (changeTheme || changeArt || changeLayout || playIcon != (playing ? "pause" : "play"))
        {
            playIcon = playing ? "pause" : "play";
            SetTransport(previous, "previous", "上一首");
            SetTransport(play, playIcon, playing ? "暂停" : "播放", primary: true);
            SetTransport(next, "next", "下一首");
        }
        quietHeader.Visibility = !hudVisible && layout == "centered" ? ViewStates.Visible : ViewStates.Gone;
    }

    private void BuildStage()
    {
        CancelScroll();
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
        viewport.LayoutChange += (_, _) => QueueScroll(snap: true);
    }

    private void BuildLyrics(ImmersiveLyricFrame frame, OverlayAppearance appearance)
    {
        CancelScroll();
        var column = lyricsColumn!;
        column.RemoveAllViews();
        rows.Clear();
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
        var translatedFont = AndroidOverlayFonts.ResolveTypeface(AndroidOverlayFonts.EffectiveFontId(appearance, translatedLanguage),
            appearance.Weight, runtime.DataRoot);
        foreach (var line in frame.Lines)
        {
            var container = Vertical();
            container.SetGravity(GravityFlags.Center);
            container.SetPadding(0, Dp(5), 0, Dp(5));
            column.AddView(container, -1, -2);
            var original = NewText(container, 18);
            var translation = NewText(container, 14);
            original.Text = line.Primary;
            translation.Text = line.Translation;
            translation.Visibility = string.IsNullOrEmpty(line.Translation) ? ViewStates.Gone : ViewStates.Visible;
            translation.SetTextColor(theme.Accent);
            string tag = AndroidOverlayFonts.DetectLanguage(line.Primary, originalFallback);
            if (tag is ("zh-Hans" or "zh-Hant") && script is ("simplified" or "traditional"))
                tag = translatedLanguage;
            ApplyLocale(original, tag);
            ApplyLocale(translation, translatedLanguage);
            var originalFont = AndroidOverlayFonts.ResolveTypeface(AndroidOverlayFonts.EffectiveFontId(appearance, tag),
                appearance.Weight, runtime.DataRoot);
            rows.Add(new(container, original, translation, originalFont, translatedFont));
        }
    }

    private void StyleLine(int index)
    {
        var row = rows[index];
        bool active = index == activeIndex;
        float size = fontSize + (layout == "centered" ? 4 : 0);
        float measured = active ? size : size * (synced ? .64f : .8f);
        row.Container.Alpha = active || !synced ? 1f : index < activeIndex ? .34f : .54f;
        row.Original.TextSize = measured;
        row.Translation.TextSize = measured * .66f;
        if (active) row.Original.SetTypeface(row.OriginalFace, TypefaceStyle.Bold);
        else row.Original.Typeface = row.OriginalFace;
        row.Translation.Typeface = row.TranslationFace;
        row.Container.Selected = active;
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
        if (!synced && !snap) return true;
        int target = 0;
        if (activeIndex >= 0 && activeIndex < rows.Count)
        {
            var row = rows[activeIndex].Container;
            target = Math.Clamp(row.Top + (row.Height - viewport.Height) / 2, 0, Math.Max(0, column.Height - viewport.Height));
        }
        CancelScroll();
        if (viewport.ScrollY == target) return true;
        if (snap || !MotionEnabled) viewport.ScrollTo(0, target);
        else
        {
            var animation = scrollAnimator = ObjectAnimator.OfInt(viewport, "scrollY", target);
            animation!.SetDuration(260);
            animation.AnimationEnd += (_, _) =>
            {
                if (ReferenceEquals(scrollAnimator, animation)) scrollAnimator = null;
                animation.Dispose();
            };
            animation.Start();
        }
        return true;
    }

    private bool MotionEnabled => runtime.EffectiveOverlayAppearance.Animations && ValueAnimator.AreAnimatorsEnabled();

    private void CancelScroll()
    {
        var animation = scrollAnimator;
        scrollAnimator = null;
        animation?.Cancel();
    }

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is null || detached) return base.DispatchTouchEvent(e);
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = e.GetX();
                downY = e.GetY();
                stageTouch = !hudVisible || (!Hit(topHud) && !Hit(bottomHud));
                tapMoved = false;
                if (hudVisible) RestartHudTimeout();
                if (stageTouch) CancelScroll();
                break;
            case MotionEventActions.PointerDown:
                tapMoved = true;
                break;
            case MotionEventActions.Move:
                tapMoved |= Math.Abs(e.GetX() - downX) > touchSlop || Math.Abs(e.GetY() - downY) > touchSlop;
                break;
        }
        bool handled = base.DispatchTouchEvent(e);
        if (!detached && e.ActionMasked == MotionEventActions.Up)
        {
            if (stageTouch && !tapMoved) SetHudVisible(!hudVisible);
            else if (hudVisible) RestartHudTimeout();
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
        FadeHud(topHud);
        FadeHud(bottomHud);
        quietHeader.Visibility = !visible && layout == "centered" ? ViewStates.Visible : ViewStates.Gone;
        if (visible) RestartHudTimeout();

        void FadeHud(View view)
        {
            view.Animate()?.Cancel();
            view.ImportantForAccessibility = visible ? ImportantForAccessibility.Auto : ImportantForAccessibility.NoHideDescendants;
            if (visible) view.Visibility = ViewStates.Visible;
            if (!MotionEnabled)
            {
                view.Alpha = visible ? 1 : 0;
                view.Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;
                return;
            }
            var animator = view.Animate()!.Alpha(visible ? 1 : 0)!.SetDuration(180)!;
            if (!visible) animator.WithEndAction(new Java.Lang.Runnable(() =>
            {
                if (!hudVisible && !detached) view.Visibility = ViewStates.Invisible;
            }));
            animator.Start();
        }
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
        if (ViewTreeObserver is { IsAlive: true } observer) observer.RemoveOnPreDrawListener(preDraw);
        CancelScroll();
        topHud.Animate()?.Cancel();
        bottomHud.Animate()?.Cancel();
        cover?.SetImageDrawable(null);
        previous.Icon.SetImageDrawable(null);
        play.Icon.SetImageDrawable(null);
        next.Icon.SetImageDrawable(null);
        artwork = null;
        hideHud.Dispose();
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
        topHud.SetPadding(left + Dp(10), top + Dp(4), right + Dp(10), Dp(4));
        bottomHud.SetPadding(left + Dp(10), Dp(6), right + Dp(10), bottom + Dp(4));
        quietHeader.SetPadding(left + Dp(14), top + Dp(8), right + Dp(14), Dp(8));
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        ApplyVignette();
    }

    private void ApplyVignette()
    {
        var shade = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [Color.Transparent.ToArgb(), Color.Transparent.ToArgb(), (theme.Theme.IsDark ? 0x38000000 : 0x17000000)]);
        shade.SetGradientType(GradientType.RadialGradient);
        shade.SetGradientRadius(Math.Max(1, Math.Max(Width, Height) * .63f));
        vignette.Background = shade;
    }

    private void ApplyTheme()
    {
        Background = theme.Background();
        ApplyVignette();
        topHud.Background = theme.Card(raised: true);
        bottomHud.Background = theme.Card(raised: true);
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
            artFrame.Background = theme.Shape(theme.DetailSurface, theme.ImmersiveArtCorner, theme.QuietBorder, Dp(1));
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
        { ImmersiveFontSizeSp = Math.Clamp(s.ImmersiveFontSizeSp + delta, 22, 52) });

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

    private static void Enable(Button button, bool enabled)
    {
        if (button.Enabled != enabled) button.Enabled = enabled;
        float alpha = enabled ? 1 : .5f;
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
        button.Click += (_, _) => { RestartHudTimeout(); action(); };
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
