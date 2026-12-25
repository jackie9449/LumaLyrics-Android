using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

internal enum ButtonTone { Neutral, Primary, Tonal, Ghost, Segment }

internal sealed class AndroidThemeRenderer(Context context, AppTheme theme)
{
    public AppTheme Theme { get; } = theme;
    public bool IsLiquid => Theme.Id == "liquid";
    public bool LiquidBackdropActive { get; set; }
    public float DisabledButtonAlpha => IsLiquid ? .56f : .5f;
    public Color Text => Color.ParseColor(Theme.Text);
    public Color Muted => palette.Muted;
    public Color Accent => palette.Accent;
    public Color AccentText => palette.AccentText;
    public Color SubtleSurface => Mix(palette.Panel, palette.Control, .62f);
    public Color DetailSurface => Mix(palette.Panel, palette.Control, .34f);
    public Color QuietBorder => WithAlpha(palette.Border, .30f);
    private Palette palette = CreatePalette(theme, null);
    private WeakReference<Bitmap>? lastArtwork;
    private Palette? lastArtworkPalette;

    private sealed record Palette(Color Start, Color End, Color Panel, Color Raised, Color Control,
        Color Soft, Color Border, Color Accent, Color Glow, Color GlowSecondary, Color Muted, Color AccentText);
    private int Corner => Theme.Id switch
    {
        "paper" => 0, "bauhaus" => 2, "studio" => 4, "frost" => 22, "material" or "liquid" => 24, _ => 20
    };

    public float InputCorner => Corner >= 20 ? 12 : Corner;
    public float ButtonRadius => InputCorner;
    public float MediaCorner => Corner >= 20 ? 14 : Corner;
    public float ImmersiveArtCorner => Corner >= 20 ? 22 : Corner;
    public float TrackCorner => Corner == 0 ? 0 : Corner >= 20 ? 5 : Math.Min(Corner, 2);
    public float SeekThumbCorner => Corner >= 20 ? 9 : Math.Min(Corner, 3);
    public float SwitchThumbCorner => Corner >= 20 ? 10 : Math.Max(0, Math.Min(ButtonRadius, 10) - (ButtonRadius >= 2 ? 1 : 0));
    public float SwatchCorner => Corner >= 20 ? 7 : Corner;
    public float SwatchRingCorner => Corner >= 20 ? 10 : Corner == 0 ? 0 : Corner + 1;
    public float SmallDotCorner => Corner == 0 ? 0 : Corner == 2 ? 1 : Corner < 20 ? 2 : 8;
    public float DockCorner => Corner >= 20 ? 32 : Corner;
    public float DockTabCorner => Corner >= 20 ? 26 : Math.Max(0, Corner - 1);
    public int CardElevation(bool raised) => Theme.IsDark || Theme.Id is "paper" or "bauhaus" ? 0 : Dp(raised ? 4 : 2);
    public int Dp(float value) => (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);

    public void SetArtwork(Bitmap? bitmap)
    {
        if (Theme.Id is not ("liquid" or "frost")) return;
        if (bitmap is null)
        {
            lastArtwork = null;
            lastArtworkPalette = null;
            palette = CreatePalette(Theme, null);
            return;
        }
        if (lastArtwork is null || !lastArtwork.TryGetTarget(out var last) || !ReferenceEquals(last, bitmap))
        {
            lastArtwork = new(bitmap);
            lastArtworkPalette = null;
        }
        if (lastArtworkPalette is { } cached)
        {
            palette = cached;
            return;
        }
        if (IsLiquid)
        {
            const int size = 12;
            var samples = new ArtworkColor[size * size];
            int width = bitmap.Width, height = bitmap.Height;
            // Sample the same coordinates/ARGB values as before, but transfer a
            // whole native row at a time (12 JNI calls rather than 144).
            var row = new int[width];
            for (int y = 0; y < size; y++)
            {
                bitmap.GetPixels(row, 0, width, 0, AndroidRenderPowerPolicy.CenterSample(y, height, size), width, 1);
                for (int x = 0; x < size; x++)
                {
                    var pixel = new Color(row[AndroidRenderPowerPolicy.CenterSample(x, width, size)]);
                    samples[y * size + x] = new ArtworkColor(pixel.R, pixel.G, pixel.B, pixel.A);
                }
            }
            var artworkTheme = ArtworkPalette.Extract(samples)?.ApplyTo(Theme) ?? Theme;
            palette = lastArtworkPalette = CreatePalette(artworkTheme, null);
            return;
        }

        // Frosted retains its existing cover tint and contrast.
        int red = 0, green = 0, blue = 0, n = 0;
        int coverWidth = bitmap.Width, coverHeight = bitmap.Height;
        var coverRow = new int[coverWidth];
        for (int y = 1; y <= 5; y++)
        {
            bitmap.GetPixels(coverRow, 0, coverWidth, 0, y * coverHeight / 6, coverWidth, 1);
            for (int x = 1; x <= 5; x++)
            {
                uint argb = unchecked((uint)coverRow[x * coverWidth / 6]);
                if ((argb >> 24) < 128) continue;
                red += (int)((argb >> 16) & 0xff);
                green += (int)((argb >> 8) & 0xff);
                blue += (int)(argb & 0xff);
                n++;
            }
        }
        Color? cover = null;
        if (n > 0)
        {
            red /= n;
            green /= n;
            blue /= n;
            if (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue)) >= 10)
                cover = Color.Rgb(red, green, blue);
        }
        palette = lastArtworkPalette = CreatePalette(Theme, cover);
    }

    public int[] BackgroundColors() => [palette.Start.ToArgb(), palette.End.ToArgb()];

    public LiquidAtmosphereColors AtmosphereColors() =>
        new(palette.Start, palette.End, palette.Glow, palette.GlowSecondary, palette.Accent);

    public Drawable Background() => IsLiquid ? new LiquidAtmosphereDrawable(AtmosphereColors()) :
        new GradientDrawable(GradientDrawable.Orientation.TlBr, BackgroundColors());

    public Drawable Card(bool raised = false) => IsLiquid
        ? Glass(raised ? LiquidGlassVariant.RaisedCard : LiquidGlassVariant.Card, Corner, raised ? palette.Raised : palette.Panel)
        : Shape(raised ? palette.Raised : palette.Panel, Corner,
            WithAlpha(palette.Border, Theme.IsDark || Theme.Id is "paper" or "bauhaus" ? .56f : .31f), Dp(1));

    public Drawable DialogSurface(bool backdropActive = false) =>
        IsLiquid ? Glass(LiquidGlassVariant.Dialog, Corner, palette.Panel, backdropActive) :
        Shape(palette.Panel, Corner, QuietBorder, Dp(1));

    private float Density => context.Resources!.DisplayMetrics!.Density;

    private LiquidGlassSurfaceDrawable Glass(LiquidGlassVariant variant, float radius, Color tint,
        bool backdropActive = false, bool focused = false) =>
        new(Dp(radius), variant, tint, Accent, palette.Glow, Density, backdropActive, focused: focused);

    private Drawable GlassRipple(LiquidGlassVariant variant, float radius, Color tint, bool focused = false) =>
        Ripple(Glass(variant, radius, tint, focused: focused), Text, Shape(Color.White, radius));

    public GradientDrawable PreviewBackdrop(Color fill) => Shape(fill, MediaCorner, QuietBorder, Dp(1));

    public Drawable PreviewBackdrop(int desktopIndex, string fallbackHex)
    {
        var fill = Color.ParseColor(fallbackHex);
        return desktopIndex switch
        {
            1 => new DesktopPreviewDrawable(fill, Color.Rgb(161, 186, 209), Color.White, Color.Rgb(39, 65, 95)),
            2 => new DesktopPreviewDrawable(fill, Color.Rgb(84, 44, 106), Color.Rgb(255, 173, 101), Color.Rgb(241, 245, 255)),
            _ => new DesktopPreviewDrawable(fill, Color.Rgb(12, 18, 40), Color.Rgb(110, 152, 245), Color.Rgb(218, 231, 255))
        };
    }

    private sealed class DesktopPreviewDrawable(Color start, Color end, Color light, Color contrast) : Drawable
    {
        private readonly Paint paint = new(PaintFlags.AntiAlias);
        private readonly LinearGradient gradient = new(0, 0, 1, 1, start, end, Shader.TileMode.Clamp!);
        private readonly RadialGradient leftGlow = Glow(.23f, .30f, .56f, light, .65f);
        private readonly RadialGradient rightGlow = Glow(.87f, .68f, .46f, contrast, .30f);
        private int opacity = 255;

        public override void Draw(Canvas canvas)
        {
            if (Bounds.IsEmpty) return;
            int saved = canvas.Save();
            canvas.Translate(Bounds.Left, Bounds.Top);
            canvas.Scale(Bounds.Width(), Bounds.Height());
            DrawGradient(gradient);
            DrawGradient(leftGlow);
            DrawGradient(rightGlow);
            paint.SetShader(null);
            DrawCard(.06f, .24f, .32f, .78f);
            DrawCard(.62f, .16f, .94f, .66f);
            canvas.RestoreToCount(saved);

            void DrawGradient(Shader shader)
            {
                paint.SetShader(shader);
                paint.Alpha = opacity;
                canvas.DrawRect(0, 0, 1, 1, paint);
            }

            void DrawCard(float x, float y, float right, float bottom)
            {
                paint.Color = WithAlpha(contrast, .22f * opacity / 255f);
                canvas.DrawRoundRect(x, y, right, bottom, .027f, .08f, paint);
                paint.Color = WithAlpha(contrast, .83f * opacity / 255f);
                canvas.DrawRoundRect(x + .028f, y + .12f, right - .04f, y + .158f, .009f, .02f, paint);
                paint.Color = WithAlpha(contrast, .48f * opacity / 255f);
                canvas.DrawRoundRect(x + .028f, y + .24f, right - .09f, y + .27f, .009f, .015f, paint);
                canvas.DrawRoundRect(x + .028f, y + .33f, right - .13f, y + .36f, .009f, .015f, paint);
            }
        }

        private static RadialGradient Glow(float x, float y, float radius, Color color, float alpha) =>
            new(x, y, radius, WithAlpha(color, alpha), WithAlpha(color, 0), Shader.TileMode.Clamp!);

        public override void SetAlpha(int alpha)
        {
            opacity = alpha;
            InvalidateSelf();
        }

        public override void SetColorFilter(ColorFilter? colorFilter) => paint.SetColorFilter(colorFilter);
        public override int Opacity => (int)Format.Translucent;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                paint.Dispose();
                gradient.Dispose();
                leftGlow.Dispose();
                rightGlow.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public GradientDrawable Shape(Color fill, float radius, Color? border = null, int stroke = 0)
    {
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadius(Dp(radius));
        if (border is { } line) shape.SetStroke(stroke, line);
        return shape;
    }

    public Drawable Swatch(AppTheme sample, bool selected) => sample.Id == "liquid" ? Ripple(
        new LiquidGlassSurfaceDrawable(Dp(InputCorner), LiquidGlassVariant.ThemeSwatch, Color.ParseColor(sample.WindowStart),
            Color.ParseColor(sample.Accent), Color.ParseColor(sample.Glow), Density, focused: selected),
        Color.ParseColor(sample.Text), Shape(Color.White, InputCorner)) : Ripple(
            Shape(Color.ParseColor(sample.WindowStart), InputCorner, selected ? Accent :
                WithAlpha(Color.ParseColor(sample.Border), .60f), Dp(selected ? 2 : 1)), Color.ParseColor(sample.Text));

    public Drawable SwatchDot(string hex, float radius, bool darkSurface)
    {
        const float ringOpacity = .18f;
        var baseRing = QuietBorder;
        float alpha = ringOpacity + baseRing.A / 255f * (1 - ringOpacity);
        var ring = Mix(baseRing, darkSurface ? Color.White : Color.Black, ringOpacity / alpha);
        return Shape(Color.ParseColor(hex), radius, WithAlpha(ring, alpha), Dp(1));
    }

    public Drawable SegmentTrack() => IsLiquid ? Glass(LiquidGlassVariant.RecessedWell, InputCorner, SubtleSurface) :
        Shape(SubtleSurface, InputCorner, QuietBorder, Dp(1));

    public Drawable Tile(bool selected) => IsLiquid
        ? GlassRipple(selected ? LiquidGlassVariant.SegmentActive : LiquidGlassVariant.ButtonNeutral, InputCorner,
            selected ? palette.Soft : DetailSurface, selected)
        : Ripple(Shape(selected ? palette.Soft : DetailSurface, InputCorner, selected ? Accent : QuietBorder,
            Dp(selected ? 2 : 1)), Text);

    public Drawable RowBackground() => IsLiquid ? GlassRipple(LiquidGlassVariant.ButtonNeutral, InputCorner, DetailSurface) :
        Ripple(Shape(DetailSurface, InputCorner), Text);

    public Drawable BadgeBackground() => IsLiquid ? Glass(LiquidGlassVariant.Badge, InputCorner, SubtleSurface) :
        Shape(SubtleSurface, InputCorner);

    public Drawable DetailSurfaceBackground() => IsLiquid ? Glass(LiquidGlassVariant.RaisedCard, InputCorner, DetailSurface) :
        Shape(DetailSurface, InputCorner);

    public Drawable FloatingIslandSurface(bool backdropActive) => IsLiquid
        ? Glass(LiquidGlassVariant.FloatingIsland, 20, palette.Panel, backdropActive) : Card(raised: true);

    public Drawable DividerDrawable() => IsLiquid
        ? new GradientDrawable(GradientDrawable.Orientation.LeftRight,
            [Color.Transparent.ToArgb(), WithAlpha(Mix(palette.Glow, Accent, .54f), .46f).ToArgb(),
                Color.Transparent.ToArgb()])
        : new ColorDrawable(QuietBorder);

    public Drawable ArtworkFrameForeground() => IsLiquid
        ? Glass(LiquidGlassVariant.RaisedCard, MediaCorner, palette.Panel).AsFrame()
        : Shape(Color.Transparent, MediaCorner, QuietBorder, Dp(1));

    public Drawable InputBackground()
    {
        var result = new StateListDrawable();
        result.AddState([global::Android.Resource.Attribute.StateFocused], IsLiquid
            ? Glass(LiquidGlassVariant.RecessedWell, InputCorner, SubtleSurface, focused: true)
            : Shape(SubtleSurface, InputCorner, Accent, Dp(1)));
        result.AddState([], IsLiquid ? Glass(LiquidGlassVariant.RecessedWell, InputCorner, SubtleSurface) :
            Shape(SubtleSurface, InputCorner, QuietBorder, Dp(1)));
        return result;
    }

    public static void RemoveElevation(View view)
    {
        view.StateListAnimator = null;
        view.Elevation = 0;
        view.TranslationZ = 0;
    }

    public void StyleButton(Button button, ButtonTone tone = ButtonTone.Neutral, bool? selected = null,
        float? cornerRadius = null)
    {
        bool active = selected == true;
        bool tonal = tone == ButtonTone.Tonal && selected != false;
        float radius = cornerRadius ?? (tone == ButtonTone.Segment ? Math.Max(0, InputCorner - 3) :
            tone == ButtonTone.Primary && Corner >= 20 ? 24 : ButtonRadius);
        Color fill = tone switch
        {
            ButtonTone.Primary => Accent,
            ButtonTone.Tonal when tonal => palette.Soft,
            ButtonTone.Segment when active => palette.Raised,
            ButtonTone.Ghost or ButtonTone.Segment => Color.Transparent,
            _ => palette.Control
        };
        Color? border = tone switch
        {
            ButtonTone.Tonal when tonal => WithAlpha(Accent, .24f),
            ButtonTone.Neutral or ButtonTone.Tonal => WithAlpha(palette.Border, .25f),
            _ => null
        };
        Color ink = tone switch
        {
            ButtonTone.Primary => AccentText,
            ButtonTone.Ghost when IsLiquid => Mix(Text, Muted, .35f),
            _ when active || tonal => Accent,
            ButtonTone.Ghost => Muted,
            _ => Text
        };
        button.BackgroundTintList = null;
        button.Background = Ripple(IsLiquid ? LiquidButton() : Shape(fill, radius, border, Dp(1)), ink, Shape(Color.White, radius));
        button.SetTextColor(ink);
        button.SetTypeface(Typeface.Default, tone == ButtonTone.Primary || active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        button.Alpha = button.Enabled ? 1 : DisabledButtonAlpha;
        if (selected is { } value) button.Selected = value;
        RemoveElevation(button);

        Drawable LiquidButton() => tone switch
        {
            ButtonTone.Primary => Glass(LiquidGlassVariant.ButtonPrimary, radius, fill),
            ButtonTone.Tonal => Glass(LiquidGlassVariant.ButtonTonal, radius, fill, focused: active),
            ButtonTone.Segment when active => Glass(LiquidGlassVariant.SegmentActive, radius, palette.Soft, focused: true),
            ButtonTone.Neutral => Glass(LiquidGlassVariant.ButtonNeutral, radius, fill, focused: active),
            _ => Shape(fill, radius)
        };
    }

    private Drawable Ripple(Drawable shape, Color ink, Drawable? mask = null) => new RippleDrawable(
        new ColorStateList([[global::Android.Resource.Attribute.StateFocused], []],
            [WithAlpha(ink, .27f).ToArgb(), WithAlpha(ink, .15f).ToArgb()]), shape, mask);

    public Drawable ProgressTrack()
    {
        Drawable well = IsLiquid ? Glass(LiquidGlassVariant.RecessedWell, TrackCorner, SubtleSurface) :
            Shape(SubtleSurface, TrackCorner);
        var fill = new ClipDrawable(IsLiquid ? Glass(LiquidGlassVariant.ButtonPrimary, TrackCorner, Accent) :
            Shape(Accent, TrackCorner), GravityFlags.Start, ClipDrawableOrientation.Horizontal);
        var secondary = new ClipDrawable(IsLiquid ? Glass(LiquidGlassVariant.ButtonTonal, TrackCorner, SubtleSurface) :
            Shape(SubtleSurface, TrackCorner), GravityFlags.Start, ClipDrawableOrientation.Horizontal);
        var track = new LayerDrawable([well, secondary, fill]);
        track.SetId(0, global::Android.Resource.Id.Background);
        track.SetId(1, global::Android.Resource.Id.SecondaryProgress);
        track.SetId(2, global::Android.Resource.Id.Progress);
        for (int i = 0; i < track.NumberOfLayers; i++)
        {
            track.SetLayerHeight(i, Dp(5));
            track.SetLayerGravity(i, GravityFlags.CenterVertical | GravityFlags.FillHorizontal);
        }
        return track;
    }

    public Drawable SeekThumb()
    {
        if (IsLiquid) return Glass(LiquidGlassVariant.ButtonPrimary, SeekThumbCorner, Accent).WithSize(Dp(18), Dp(18));
        var thumb = Shape(Accent, SeekThumbCorner, AccentText, Dp(1));
        thumb.SetSize(Dp(18), Dp(18));
        return thumb;
    }

    public void StyleSwitch(Switch toggle)
    {
        int inset = Dp(3);
        int width = Dp(46);
        var offTrack = Mix(palette.Control, Muted, Theme.IsDark ? .25f : .14f);
        var offThumb = Theme.IsDark ? Mix(Color.White, Muted, .28f) : Color.White;
        var offThumbBorder = Theme.IsDark ? (Color?)null : WithAlpha(Muted, .45f);
        var track = new StateListDrawable();
        track.AddState([global::Android.Resource.Attribute.StateChecked], IsLiquid
            ? Glass(LiquidGlassVariant.ButtonPrimary, 13, Accent).WithSize(width, Dp(26), inset) : Track(Accent));
        track.AddState([], IsLiquid ? Glass(LiquidGlassVariant.RecessedWell, 13, offTrack).WithSize(width, Dp(26), inset) :
            Track(offTrack, QuietBorder));
        var thumb = new StateListDrawable();
        thumb.AddState([global::Android.Resource.Attribute.StateChecked], Thumb(AccentText, isChecked: true));
        thumb.AddState([], Thumb(offThumb, offThumbBorder));

        toggle.ShowText = false;
        toggle.SwitchMinWidth = width;
        toggle.SplitTrack = false;
        toggle.TrackTintList = null;
        toggle.ThumbTintList = null;
        toggle.TrackDrawable = track;
        toggle.ThumbDrawable = thumb;
        RemoveElevation(toggle);

        Drawable Track(Color fill, Color? border = null)
        {
            float radius = Corner >= 20 ? 13 : Math.Min(ButtonRadius, 13);
            var shape = Shape(fill, radius, border, Dp(1));
            shape.SetSize(width, Dp(26));
            shape.SetPadding(inset, 0, inset, 0);
            return shape;
        }

        Drawable Thumb(Color fill, Color? border = null, bool isChecked = false)
        {
            var dot = IsLiquid ? Shape(isChecked ? Color.White : Color.Rgb(218, 229, 240), SwitchThumbCorner)
                : Shape(fill, SwitchThumbCorner, border, Dp(1));
            if (IsLiquid && isChecked)
            {
                dot.SetOrientation(GradientDrawable.Orientation.TopBottom!);
                dot.SetColors([Color.White.ToArgb(), Color.Rgb(236, 246, 255).ToArgb()]);
            }
            dot.SetSize(Dp(20), Dp(20));
            var layer = new LayerDrawable([dot]);
            layer.SetLayerInset(0, inset, inset, inset, inset);
            layer.SetPadding(inset, inset, inset, inset);
            return layer;
        }
    }

    public void StyleTitle(TextView title)
    {
        title.Typeface = AndroidAppThemeTypography.TitleTypeface(Theme.Id);
        if (Theme.Id == "bauhaus") title.SetShadowLayer(.7f, 0, 0, Text);
    }

    public void SetSystemBars(Window window)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            window.NavigationBarContrastEnforced = false;
#pragma warning disable CA1422
            window.StatusBarContrastEnforced = false;
#pragma warning restore CA1422
        }

        const int lightStatusAndNavigation = 8 | 16;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            window.InsetsController?.SetSystemBarsAppearance(Theme.IsDark ? 0 : lightStatusAndNavigation, lightStatusAndNavigation);
#pragma warning disable CS0618
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.SetStatusBarColor(Color.Transparent);
            window.SetNavigationBarColor(Color.Transparent);
        }
        if (!OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            const int layoutBehindBars = 256 | 512 | 1024;
            window.DecorView.SystemUiVisibility = (StatusBarVisibility)(layoutBehindBars | (Theme.IsDark ? 0 : (8192 | 16)));
        }
#pragma warning restore CS0618
    }

    public Drawable DockSurface()
    {
        if (IsLiquid) return Glass(LiquidGlassVariant.Dock, DockCorner, palette.Panel, LiquidBackdropActive);
        bool dark = Theme.IsDark;
        float alpha = dark ? .88f : .92f;
        var top = Mix(palette.Raised, Color.White, dark ? .06f : .22f);
        var surface = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [WithAlpha(top, alpha).ToArgb(), WithAlpha(palette.Panel, alpha).ToArgb()]);
        surface.SetCornerRadius(Dp(DockCorner));
        surface.SetStroke(Dp(1), WithAlpha(palette.Border, .58f));

        var sheen = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [WithAlpha(Color.White, dark ? .09f : .20f).ToArgb(), Color.Transparent.ToArgb(), Color.Transparent.ToArgb()]);
        int inset = Dp(1);
        sheen.SetCornerRadius(Math.Max(0, Dp(DockCorner) - inset));
        sheen.SetStroke(inset, WithAlpha(Color.White, dark ? .13f : .43f));
        var layers = new LayerDrawable([surface, sheen]);
        layers.SetLayerInset(1, inset, inset, inset, inset);
        return layers;
    }

    public Drawable DockTabBackground() =>
        new RippleDrawable(ColorStateList.ValueOf(WithAlpha(Text, .12f)), null, Shape(Color.White, DockTabCorner));

    public Drawable DockIndicator() =>
        IsLiquid ? Glass(LiquidGlassVariant.DockPill, DockTabCorner, palette.Soft) :
            Shape(WithAlpha(palette.Soft, Theme.IsDark ? .88f : .96f), DockTabCorner);

    public Color DockTabForeground(bool selected) => selected ? Accent : Muted;

    public Drawable DockBackdropScrim() => new GradientDrawable(GradientDrawable.Orientation.TopBottom,
        [Color.Transparent.ToArgb(), WithAlpha(palette.End, IsLiquid ? .08f : .84f).ToArgb()]);

    public Drawable DockIcon(int index, Color color, bool selected) => new DockGlyph(index, color, selected ? 2f : 1.7f, Dp(20));

    public TransportGlyph TransportIcon(string action, Color color) => new(action, color, Dp(22));

    internal sealed class TransportGlyph : Drawable
    {
        private readonly string action;
        private readonly Color color;
        private readonly int size;
        private readonly Paint paint;
        private readonly global::Android.Graphics.Path? triangle;
        private bool disposed;
        private float scale = 1f;
        private int opacity = 255;

        public TransportGlyph(string action, Color color, int size)
        {
            this.action = action;
            this.color = color;
            this.size = size;
            paint = new Paint(PaintFlags.AntiAlias) { Color = color };
            if (action == "pause") return;
            triangle = new global::Android.Graphics.Path();
            float left = action == "play" ? 7 : 4;
            triangle.MoveTo(left, 4.5f);
            triangle.LineTo(left + 12, 12);
            triangle.LineTo(left, 19.5f);
            triangle.Close();
        }

        public override int IntrinsicWidth => size;
        public override int IntrinsicHeight => size;
        public override int Opacity => (int)Format.Translucent;
        public override void SetAlpha(int alpha)
        {
            opacity = alpha;
            InvalidateSelf();
        }
        public override void SetColorFilter(ColorFilter? colorFilter) { }

        public void SetPulse(float value)
        {
            if (disposed) return;
            scale = .84f + .16f * value;
            SetAlpha((int)Math.Round(255 * (.55f + .45f * value)));
        }

        public override void Draw(Canvas canvas)
        {
            if (disposed) return;
            paint.Alpha = color.A * opacity / 255;
            int saved = canvas.Save();
            try
            {
                canvas.Translate(Bounds.Left, Bounds.Top);
                canvas.Scale(Bounds.Width() / 24f, Bounds.Height() / 24f);
                canvas.Scale(scale, scale, 12f, 12f);
                if (triangle is null)
                {
                    canvas.DrawRoundRect(6, 4, 10, 20, 1.25f, 1.25f, paint);
                    canvas.DrawRoundRect(14, 4, 18, 20, 1.25f, 1.25f, paint);
                    return;
                }
                if (action == "previous")
                {
                    canvas.Translate(24, 0);
                    canvas.Scale(-1, 1);
                }
                canvas.DrawPath(triangle, paint);
                if (action != "play") canvas.DrawRoundRect(17, 4.5f, 20, 19.5f, 1, 1, paint);
            }
            finally { canvas.RestoreToCount(saved); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposed) return;
            disposed = true;
            if (disposing)
            {
                triangle?.Dispose();
                paint.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class DockGlyph(int index, Color color, float strokeWidth, int size) : Drawable
    {
        private readonly Paint paint = new(PaintFlags.AntiAlias)
        {
            Color = color, StrokeWidth = strokeWidth, StrokeCap = Paint.Cap.Round, StrokeJoin = Paint.Join.Round
        };

        public override int IntrinsicWidth => size;
        public override int IntrinsicHeight => size;
        public override int Opacity => (int)Format.Translucent;

        public override void SetAlpha(int alpha)
        {
            paint.Alpha = alpha;
            InvalidateSelf();
        }

        public override void SetColorFilter(ColorFilter? colorFilter)
        {
            paint.SetColorFilter(colorFilter);
            InvalidateSelf();
        }

        public override void Draw(Canvas canvas)
        {
            var bounds = Bounds;
            int saved = canvas.Save();
            canvas.Translate(bounds.Left, bounds.Top);
            canvas.Scale(bounds.Width() / 24f, bounds.Height() / 24f);
            paint.SetStyle(Paint.Style.Stroke);
            switch (index)
            {
                case 0:
                    canvas.DrawLine(8.6f, 17.6f, 8.6f, 6.8f, paint);
                    canvas.DrawLine(19.2f, 15.1f, 19.2f, 4.3f, paint);
                    canvas.DrawLine(8.6f, 6.8f, 19.2f, 4.3f, paint);
                    canvas.DrawLine(8.6f, 9.1f, 19.2f, 6.6f, paint);
                    paint.SetStyle(Paint.Style.Fill);
                    canvas.DrawOval(3.1f, 16.1f, 9.3f, 20.7f, paint);
                    canvas.DrawOval(13.7f, 13.6f, 19.9f, 18.2f, paint);
                    break;
                case 1:
                    canvas.DrawLine(7.3f, 4.2f, 17.1f, 4.2f, paint);
                    canvas.DrawRoundRect(3.5f, 7.2f, 20.5f, 20.5f, 2.8f, 2.8f, paint);
                    canvas.DrawLine(12.3f, 11.7f, 16.9f, 11.7f, paint);
                    canvas.DrawLine(12.3f, 15.9f, 16.9f, 15.9f, paint);
                    canvas.DrawLine(8.7f, 11.7f, 8.7f, 15.6f, paint);
                    paint.SetStyle(Paint.Style.Fill);
                    canvas.DrawOval(6.2f, 14.7f, 9.4f, 17.2f, paint);
                    break;
                case 2:
                    Slider(5.5f, 9);
                    Slider(12, 15.5f);
                    Slider(18.5f, 10.5f);
                    break;
            }
            canvas.RestoreToCount(saved);

            void Slider(float y, float thumb)
            {
                const float radius = 2f;
                canvas.DrawLine(3.6f, y, thumb - radius, y, paint);
                canvas.DrawLine(thumb + radius, y, 20.4f, y, paint);
                canvas.DrawCircle(thumb, y, radius, paint);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) paint.Dispose();
            base.Dispose(disposing);
        }
    }

    private static Color WithAlpha(Color color, float alpha) =>
        Color.Argb((int)Math.Clamp(Math.Round(alpha * 255), 0, 255), color.R, color.G, color.B);

    private static Color Mix(Color from, Color to, float amount)
    {
        return Color.Rgb(Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
        int Channel(int start, int end) => (int)Math.Round(start + amount * (end - start));
    }

    private static Palette CreatePalette(AppTheme theme, Color? cover)
    {
        var text = Color.ParseColor(theme.Text);
        var muted = Color.ParseColor(theme.Muted);
        var onAccent = Color.ParseColor(theme.AccentText);
        var backing = theme.IsDark ? Color.Black : Color.White;
        var start = Surface(ThemeColor(theme.WindowStart), .12f);
        var end = Surface(ThemeColor(theme.WindowEnd), .21f);
        var panel = Surface(ThemeColor(theme.Panel, end), .12f);
        var raised = Surface(ThemeColor(theme.Raised, panel), .12f);
        var control = Surface(ThemeColor(theme.Control), .13f);
        var soft = Surface(ThemeColor(theme.AccentSoft), .16f);
        var border = Tint(ThemeColor(theme.Border, panel), .18f);
        var accent = Tint(ThemeColor(theme.Accent), .17f);
        if (theme.Id is "liquid" or "frost")
        {
            Color[] surfaces = [start, end, panel, raised, control, soft];
            accent = EnsureContrast(accent, theme.IsDark ? Color.White : Color.Black, candidate =>
                Math.Min(Contrast(candidate, onAccent), surfaces.Min(surface => Contrast(candidate, surface))));
        }
        return new Palette(start, end, panel, raised, control, soft, border, accent,
            ThemeColor(theme.Glow), ThemeColor(theme.GlowSecondary), muted, onAccent);

        Color ThemeColor(string hex, Color? behind = null)
        {
            Color original = Color.ParseColor(hex);
            return original.A == 255 ? original : Mix(behind ?? backing, original, original.A / 255f);
        }

        Color Tint(Color original, float amount) => cover is { } sample ? Mix(original, sample, amount) : original;
        Color Surface(Color original, float amount)
        {
            if (theme.Id is not ("liquid" or "frost")) return original;
            return EnsureContrast(Tint(original, amount), backing,
                candidate => Math.Min(Contrast(candidate, text), Contrast(candidate, muted)));
        }
    }

    private static Color EnsureContrast(Color color, Color toward, Func<Color, float> contrast)
    {
        const float minimum = 4.6f;
        for (int step = 0; step <= 32; step++)
        {
            var candidate = Mix(color, toward, step / 32f);
            if (contrast(candidate) >= minimum) return candidate;
        }
        return toward;
    }

    private static float Contrast(Color first, Color second)
    {
        float a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + .05f) / (Math.Min(a, b) + .05f);

        static float Luminance(Color color) => .2126f * Linear(color.R) + .7152f * Linear(color.G) + .0722f * Linear(color.B);
        static float Linear(int channel)
        {
            float component = channel / 255f;
            return component <= .04045f ? component / 12.92f : MathF.Pow((component + .055f) / 1.055f, 2.4f);
        }
    }
}
