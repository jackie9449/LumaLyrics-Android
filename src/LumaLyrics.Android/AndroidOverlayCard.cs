using System.Text;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

internal sealed class AndroidOverlayCard : LinearLayout
{
    private readonly OverlayLyricTextView primary, translation, next;
    private OverlayAppearance appearance = OverlayThemes.All[0].Appearance;
    private float windowAlpha = 1;
    private bool backdropBlurActive, drawSurfaceOnSelf = true;
    private bool refractionLensActive;
    private Java.Lang.Runnable? surfaceUpdate;
    private bool surfaceUpdateQueued;
    private Drawable? hostedSurface;
    public Action<Drawable>? SurfaceUpdated { get; set; }
    private const int TypefaceCacheLimit = 32;
    private readonly Dictionary<(string FontId, string Weight, string Root, string LanguageTag), Typeface> typefaces = new();
    private int fontGeneration = -1;
    private bool transitionActive;
    private readonly Dictionary<TextView, string> renderedLines = new();
    private string dataRoot = "", chineseScript = "original";
    private string? originalLanguage;

    public AndroidOverlayCard(Context context) : base(context)
    {
        Orientation = Orientation.Vertical;
        SetGravity(GravityFlags.CenterVertical);
        OutlineProvider = new RoundedOutline(this);
        ClipToOutline = true;
        ImportantForAccessibility = ImportantForAccessibility.Yes;
        ScreenReaderFocusable = true;
        primary = Line();
        translation = Line();
        next = Line();
    }

    private int Dp(float dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);

    private OverlayLyricTextView Line()
    {
        var line = new OverlayLyricTextView(Context!) { ImportantForAccessibility = ImportantForAccessibility.No };
        line.SetIncludeFontPadding(false);
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) line.FallbackLineSpacing = false;
        line.SetMinHeight(0);
        line.SetMaxLines(3);
        line.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        AddView(line, -1, -2);
        return line;
    }

    public void Apply(OverlayAppearance appearance, string dataRoot, float windowAlpha = 1,
        string chineseScript = "original", bool backdropBlurActive = false, bool drawSurfaceOnSelf = true,
        bool refractionLensActive = false)
    {
        if (this.appearance == appearance && this.dataRoot == dataRoot &&
            this.windowAlpha == windowAlpha && this.chineseScript == chineseScript &&
            this.backdropBlurActive == backdropBlurActive && this.drawSurfaceOnSelf == drawSurfaceOnSelf &&
            this.refractionLensActive == refractionLensActive) return;
        if (this.appearance.Font != appearance.Font || this.appearance.Weight != appearance.Weight ||
            this.appearance.FontLanguage != appearance.FontLanguage || this.appearance.LanguageFonts != appearance.LanguageFonts ||
            this.dataRoot != dataRoot || this.chineseScript != chineseScript) renderedLines.Clear();
        this.appearance = appearance;
        this.dataRoot = dataRoot;
        this.chineseScript = chineseScript;
        this.windowAlpha = windowAlpha;
        this.backdropBlurActive = backdropBlurActive;
        this.drawSurfaceOnSelf = drawSurfaceOnSelf;
        this.refractionLensActive = refractionLensActive;
        int padding = Dp((float)appearance.Padding);
        if (PaddingLeft != padding || PaddingTop != padding || PaddingRight != padding || PaddingBottom != padding)
            SetPadding(padding, padding, padding, padding);
        float size = Math.Clamp((float)appearance.FontSize, 12, 48);
        Style(primary, size, appearance.Color, 1f);
        float nextScale = (float)appearance.NextScale;
        Style(translation, Math.Max(11, size * Math.Clamp(nextScale + .1f, .55f, .95f)), appearance.Accent, 1);
        Style(next, size * nextScale, appearance.Color, (float)appearance.NextOpacity);
        if (!appearance.Animations || !AndroidMotion.SystemEnabled) ResetTransition();
        ApplySurface();

        void Style(OverlayLyricTextView view, float font, string color, float alpha)
        {
            view.TextSize = font;
            view.Gravity = appearance.Alignment switch
            {
                "Left" => GravityFlags.Start, "Right" => GravityFlags.End, _ => GravityFlags.CenterHorizontal
            };
            var textColor = Color.ParseColor(color);
            view.SetTextColor(WithOpacity(textColor, alpha));
            var parameters = (LayoutParams)view.LayoutParameters!;
            int expectedTopMargin = view == primary ? 0 : Dp((float)appearance.LineGap);
            if (parameters.TopMargin != expectedTopMargin)
            {
                parameters.TopMargin = expectedTopMargin;
                view.LayoutParameters = parameters;
            }
            ApplyTextContrast(view, textColor, alpha);
        }
    }

    private void ApplyTextContrast(OverlayLyricTextView view, Color color, float alpha)
    {
        float density = Resources!.DisplayMetrics!.Density;
        float strength = appearance.Shadow ? (float)appearance.ShadowStrength : 0;
        bool liquid = appearance.Material == "liquid";
        bool outline = liquid && (view.HasChineseText || appearance.AdaptiveContrast);
        var contrast = RelativeLuminance(color) > .179f ? Color.Black : Color.White;
        // The fill covers the inner half of the stroke. Scale the remaining edge to
        // the actual glyph size so small secondary lines keep their counters open.
        float stroke = view.HasChineseText ? (2.4f + .5f * strength) * density
            : Math.Clamp(view.TextSize * .105f, 1.25f * density, 2.65f * density);
        view.SetContrastOutline(outline ? stroke : 0,
            WithOpacity(contrast, (.91f + .09f * strength) * MathF.Sqrt(alpha)));
        if (outline)
        {
            // Feather the glyph edge against intricate wallpapers. Both the outline
            // and this halo follow the text, leaving the rest of the glass clear.
            float halo = appearance.AdaptiveContrast ? strength : 0;
            view.SetShadowLayer(2f * density * halo, 0, 0, WithOpacity(contrast, .42f * halo * alpha));
        }
        else
        {
            view.SetShadowLayer(Dp(4) * strength, 0, Dp(2) * strength, WithOpacity(Color.Black, strength));
        }
    }

    private sealed class OverlayLyricTextView(Context context) : TextView(context)
    {
        private float outlineWidth;
        private Color outlineColor;
        public bool HasChineseText { get; set; }
        public Typeface? BoundTypeface { get; set; }
        public string? BoundLanguage { get; set; }

        public void SetContrastOutline(float width, Color color)
        {
            if (width == outlineWidth && color.ToArgb() == outlineColor.ToArgb()) return;
            bool previous = outlineWidth > 0;
            outlineWidth = width;
            outlineColor = color;
            bool enabled = width > 0;
            if (previous != enabled)
            {
                SetIncludeFontPadding(enabled);
                if (OperatingSystem.IsAndroidVersionAtLeast(28)) FallbackLineSpacing = enabled;
            }
            int inset = (int)MathF.Ceiling(width / 2);
            if (PaddingLeft != inset || PaddingRight != inset)
                SetPadding(inset, 0, inset, 0);
            Invalidate();
        }

        protected override void OnDraw(Canvas canvas)
        {
            if (outlineWidth > 0 && Layout is { } layout && Paint is { } paint)
            {
                // Reuse TextView's exact shaped and wrapped layout. Its vertical gravity is TOP.
                // Draw only the stroke here; the normal fill on top leaves inner glyph detail intact.
                var color = paint.Color;
                var style = paint.GetStyle();
                var width = paint.StrokeWidth;
                var join = paint.StrokeJoin;
                int save = canvas.Save();
                try
                {
                    canvas.Translate(CompoundPaddingLeft, ExtendedPaddingTop);
                    paint.Color = outlineColor;
                    paint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
                    paint.StrokeWidth = outlineWidth;
                    paint.StrokeJoin = global::Android.Graphics.Paint.Join.Round;
                    layout.Draw(canvas);
                }
                finally
                {
                    paint.Color = color;
                    paint.SetStyle(style);
                    paint.StrokeWidth = width;
                    paint.StrokeJoin = join;
                    canvas.RestoreToCount(save);
                }
            }

            base.OnDraw(canvas);
        }
    }

    private static float RelativeLuminance(Color color)
    {
        static float Linear(int channel)
        {
            float value = channel / 255f;
            return value <= .04045f ? value / 12.92f : MathF.Pow((value + .055f) / 1.055f, 2.4f);
        }

        return .2126f * Linear(color.R) + .7152f * Linear(color.G) + .0722f * Linear(color.B);
    }

    public void ShowLines(string original, string translated, string following, string? originalLanguage = null)
    {
        int generation = AndroidOverlayFonts.Generation;
        if (fontGeneration != generation)
        {
            // Keep visible Java TextView references alive; only forget cached lookup results.
            typefaces.Clear();
            renderedLines.Clear();
            fontGeneration = generation;
        }
        if (this.originalLanguage != originalLanguage)
        {
            this.originalLanguage = originalLanguage;
            renderedLines.Remove(primary);
        }
        bool primaryChanged = SetLine(primary, original, originalLanguage);
        bool translationChanged = SetLine(translation, translated);
        string nextText = appearance.TwoLines ? following : "";
        bool nextChanged = SetLine(next, nextText);
        string description = original.Length == 0 ? translated : translated.Length == 0 ? original : $"{original}\n{translated}";
        if (ContentDescription != description) ContentDescription = description;
        if (!IsAttachedToWindow || !appearance.Animations || !AndroidMotion.SystemEnabled)
        {
            ResetTransition();
            return;
        }
        long duration = Math.Clamp((long)appearance.TransitionMs, 120, 600);
        if (primaryChanged && original.Length != 0)
        {
            transitionActive = true;
            AndroidMotion.AnimateLyricTextIn(primary, 7, .15f, duration);
        }
        if (translationChanged && translated.Length != 0)
        {
            transitionActive = true;
            AndroidMotion.AnimateLyricTextIn(translation, 5, .15f, duration, primaryChanged && original.Length != 0 ? 25 : 0);
        }
        if (nextChanged && nextText.Length != 0)
        {
            transitionActive = true;
            AndroidMotion.AnimateLyricTextIn(next, 4, .25f, duration);
        }
    }

    private bool SetLine(OverlayLyricTextView view, string text, string? originalLanguage = null)
    {
        if (renderedLines.TryGetValue(view, out var previous) && previous == text) return false;
        renderedLines[view] = text;
        bool changed = view.Text != text;
        if (text.Length > 0)
        {
            string language = view == translation
                ? AndroidOverlayFonts.DetectChineseLanguage(text, appearance.FontLanguage, chineseScript)
                : originalLanguage ?? AndroidOverlayFonts.DetectLanguage(text, appearance.FontLanguage);
            if (view != translation && language is ("zh-Hans" or "zh-Hant") && chineseScript != "original")
                language = AndroidOverlayFonts.DetectChineseLanguage(text, appearance.FontLanguage, chineseScript);

            bool chinese = false;
            if (language is not ("ja" or "ko"))
            {
                foreach (var rune in text.EnumerateRunes())
                {
                    if (rune.Value is not (>= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af))
                        continue;
                    chinese = true;
                    break;
                }
            }
            if (view.HasChineseText != chinese)
            {
                view.HasChineseText = chinese;
                ApplyTextContrast(view, Color.ParseColor(view == translation ? appearance.Accent : appearance.Color),
                    view == next ? (float)appearance.NextOpacity : 1);
            }

            string font = AndroidOverlayFonts.EffectiveFontId(appearance, language);
            var key = (font, appearance.Weight, dataRoot, language);
            if (!typefaces.TryGetValue(key, out var typeface))
            {
                typeface = AndroidOverlayFonts.ResolveTypeface(font, appearance.Weight, dataRoot);
                if (typefaces.Count >= TypefaceCacheLimit) typefaces.Clear();
                typefaces.Add(key, typeface);
            }
            if (!ReferenceEquals(view.BoundTypeface, typeface))
            {
                view.Typeface = typeface;
                view.BoundTypeface = typeface;
            }
            if (view.BoundLanguage != language)
            {
                using var locale = global::Java.Util.Locale.ForLanguageTag(language);
                view.TextLocale = locale!;
                view.TextDirection = LyricFontLanguages.Get(language).Script is "Arab" or "Hebr"
                    ? TextDirection.Rtl : TextDirection.FirstStrongLtr;
                view.BoundLanguage = language;
            }
        }
        if (changed) view.Text = text;
        var visibility = text.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        if (view.Visibility != visibility) view.Visibility = visibility;
        if (changed && text.Length == 0) AndroidMotion.Reset(view);
        return changed;
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (drawSurfaceOnSelf)
        {
            if (Background is GradientDrawable gradient)
            {
                gradient.SetCornerRadius((float)appearance.ResolveCornerRadius(w, h));
                Invalidate();
            }
            return;
        }

        // The host window derives its clip/blur corner radius from the surface outline before the next draw pass,
        // so the radius must already match the new size (otherwise corners stay square for a frame).
        SyncHostedSurfaceBounds(w, h);
        if (surfaceUpdateQueued) return;
        surfaceUpdate ??= new Java.Lang.Runnable(() =>
        {
            surfaceUpdateQueued = false;
            if (!drawSurfaceOnSelf) ApplySurface();
        });
        surfaceUpdateQueued = Post(surfaceUpdate);
    }

    protected override void OnDetachedFromWindow()
    {
        if (surfaceUpdate is { } callback)
        {
            RemoveCallbacks(callback);
            callback.Dispose();
            surfaceUpdate = null;
        }
        surfaceUpdateQueued = false;
        hostedSurface = null;
        ResetTransition(force: true);
        base.OnDetachedFromWindow();
    }

    private void ResetTransition(bool force = false)
    {
        if (!force && !transitionActive) return;
        transitionActive = false;
        AndroidMotion.Reset(primary);
        AndroidMotion.Reset(translation);
        AndroidMotion.Reset(next);
    }

    internal void ApplySurface()
    {
        var surface = Surface(appearance, Width, Height, Dp(1), Resources!.DisplayMetrics!.Density,
            windowAlpha, backdropBlurActive, refractionLensActive);
        if (drawSurfaceOnSelf)
        {
            hostedSurface = null;
            Background = surface;
        }
        else
        {
            Background = null;
            hostedSurface = surface;
            SyncHostedSurfaceBounds(Width, Height);
            SurfaceUpdated?.Invoke(surface);
        }
        InvalidateOutline();
    }

    private void SyncHostedSurfaceBounds(int w, int h)
    {
        if (hostedSurface is null || w <= 0 || h <= 0) return;
        var bounds = hostedSurface.Bounds;
        if (bounds.Left != 0 || bounds.Top != 0 || bounds.Right != w || bounds.Bottom != h)
        {
            hostedSurface.SetBounds(0, 0, w, h);
            RootView?.InvalidateOutline();
        }
    }

    private sealed class RoundedOutline(AndroidOverlayCard card) : ViewOutlineProvider
    {
        public override void GetOutline(View? view, Outline? outline)
        {
            if (view is null || outline is null) return;
            outline.SetRoundRect(0, 0, view.Width, view.Height,
                (float)card.appearance.ResolveCornerRadius(view.Width, view.Height));
        }
    }

    internal static Drawable Surface(OverlayAppearance appearance, int width, int height, int stroke, float density,
        float windowAlpha = 1, bool backdropBlurActive = false, bool refractionLensActive = false)
    {
        float effect = (float)appearance.BackgroundEffectOpacity();
        float bodyOpacity = Math.Clamp((float)appearance.Opacity / windowAlpha, 0, 1);
        float opacity = bodyOpacity * effect;
        var bottom = Color.ParseColor(appearance.Background);
        var accent = Color.ParseColor(appearance.Accent);
        if (appearance.Material == "liquid" && !appearance.Transparent && effect > 0)
            return new LiquidOverlayGlassDrawable(appearance, bottom, accent, density, bodyOpacity, effect,
                backdropBlurActive, refractionLensActive);
        float light = .26f * (float)appearance.GlassIntensity;
        var top = Color.Rgb(
            (int)(bottom.R + (accent.R - bottom.R) * light),
            (int)(bottom.G + (accent.G - bottom.G) * light),
            (int)(bottom.B + (accent.B - bottom.B) * light));
        var drawable = new GradientDrawable();
        if (light > 0 && opacity > 0)
        {
            drawable.SetOrientation(GradientDrawable.Orientation.TopBottom!);
            drawable.SetColors([WithOpacity(top, opacity).ToArgb(), WithOpacity(bottom, opacity).ToArgb()]);
        }
        else drawable.SetColor(WithOpacity(bottom, opacity));
        drawable.SetCornerRadius((float)appearance.ResolveCornerRadius(width, height));
        if (appearance.Border && opacity > 0)
            drawable.SetStroke(stroke, WithOpacity(accent, .45f * opacity));
        return drawable;
    }

    internal static Color WithOpacity(Color color, float opacity) =>
        Color.Argb((int)Math.Round(255 * opacity), color.R, color.G, color.B);
}
