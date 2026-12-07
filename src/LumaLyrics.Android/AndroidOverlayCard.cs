using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

internal sealed class AndroidOverlayCard : LinearLayout
{
    private readonly TextView primary, translation, next;
    private OverlayAppearance appearance = OverlayThemes.All[0].Appearance;
    private float windowAlpha = 1;
    private const int TypefaceCacheLimit = 32;
    private readonly Dictionary<(string FontId, string Weight, string Root, string LanguageTag), Typeface> typefaces = new();
    private readonly Dictionary<TextView, string> renderedLines = new();
    private string dataRoot = "", chineseScript = "original";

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

    private TextView Line()
    {
        var line = new TextView(Context) { ImportantForAccessibility = ImportantForAccessibility.No };
        line.SetIncludeFontPadding(false);
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) line.FallbackLineSpacing = false;
        line.SetMinHeight(0);
        line.SetMaxLines(3);
        line.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        AddView(line, -1, -2);
        return line;
    }

    public void Apply(OverlayAppearance appearance, string dataRoot, float windowAlpha = 1, string chineseScript = "original")
    {
        if (this.appearance == appearance && this.dataRoot == dataRoot &&
            this.windowAlpha == windowAlpha && this.chineseScript == chineseScript) return;
        if (this.appearance.Font != appearance.Font || this.appearance.Weight != appearance.Weight ||
            this.appearance.FontLanguage != appearance.FontLanguage || this.appearance.LanguageFonts != appearance.LanguageFonts ||
            this.dataRoot != dataRoot || this.chineseScript != chineseScript) renderedLines.Clear();
        this.appearance = appearance;
        this.dataRoot = dataRoot;
        this.chineseScript = chineseScript;
        this.windowAlpha = windowAlpha;
        int padding = Dp((float)appearance.Padding);
        SetPadding(padding, padding, padding, padding);
        float size = Math.Clamp((float)appearance.FontSize, 12, 48);
        Style(primary, size, appearance.Color, 1f);
        float nextScale = (float)appearance.NextScale;
        Style(translation, Math.Max(11, size * Math.Clamp(nextScale + .1f, .55f, .95f)), appearance.Accent, 1);
        Style(next, size * nextScale, appearance.Color, (float)appearance.NextOpacity);
        if (!appearance.Animations || !AndroidMotion.SystemEnabled) ResetTransition();
        ApplySurface();

        void Style(TextView view, float font, string color, float alpha)
        {
            view.TextSize = font;
            view.Gravity = appearance.Alignment switch
            {
                "Left" => GravityFlags.Start, "Right" => GravityFlags.End, _ => GravityFlags.CenterHorizontal
            };
            view.SetTextColor(WithOpacity(Color.ParseColor(color), alpha));
            var parameters = (LayoutParams)view.LayoutParameters!;
            parameters.TopMargin = view == primary ? 0 : Dp((float)appearance.LineGap);
            view.LayoutParameters = parameters;
            float strength = appearance.Shadow ? (float)appearance.ShadowStrength : 0;
            view.SetShadowLayer(Dp(4) * strength, 0, Dp(2) * strength, WithOpacity(Color.Black, strength));
        }
    }

    public void ShowLines(string original, string translated, string following)
    {
        bool primaryChanged = SetLine(primary, original);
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
        if (primaryChanged && original.Length != 0) AndroidMotion.AnimateLyricTextIn(primary, 7, .15f, duration);
        if (translationChanged && translated.Length != 0)
            AndroidMotion.AnimateLyricTextIn(translation, 5, .15f, duration, primaryChanged && original.Length != 0 ? 25 : 0);
        if (nextChanged && nextText.Length != 0) AndroidMotion.AnimateLyricTextIn(next, 4, .25f, duration);
    }

    private bool SetLine(TextView view, string text)
    {
        if (renderedLines.TryGetValue(view, out var previous) && previous == text) return false;
        renderedLines[view] = text;
        bool changed = view.Text != text;
        if (text.Length > 0)
        {
            string language = view == translation
                ? AndroidOverlayFonts.DetectChineseLanguage(text, appearance.FontLanguage, chineseScript)
                : AndroidOverlayFonts.DetectLanguage(text, appearance.FontLanguage);
            if (view != translation && language is ("zh-Hans" or "zh-Hant") && chineseScript != "original")
                language = AndroidOverlayFonts.DetectChineseLanguage(text, appearance.FontLanguage, chineseScript);

            string font = AndroidOverlayFonts.EffectiveFontId(appearance, language);
            var key = (font, appearance.Weight, dataRoot, language);
            if (!typefaces.TryGetValue(key, out var typeface))
            {
                typeface = AndroidOverlayFonts.ResolveTypeface(font, appearance.Weight, dataRoot);
                if (typefaces.Count >= TypefaceCacheLimit) typefaces.Clear();
                typefaces.Add(key, typeface);
            }
            view.Typeface = typeface;
            using var locale = global::Java.Util.Locale.ForLanguageTag(language);
            view.TextLocale = locale!;
            view.TextDirection = LyricFontLanguages.Get(language).Script is "Arab" or "Hebr"
                ? TextDirection.Rtl : TextDirection.FirstStrongLtr;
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
        ApplySurface();
    }

    protected override void OnDetachedFromWindow()
    {
        ResetTransition();
        base.OnDetachedFromWindow();
    }

    private void ResetTransition()
    {
        AndroidMotion.Reset(primary);
        AndroidMotion.Reset(translation);
        AndroidMotion.Reset(next);
    }

    private void ApplySurface()
    {
        Background = Surface(appearance, Width, Height, Dp(1), Resources!.DisplayMetrics!.Density, windowAlpha);
        InvalidateOutline();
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

    internal static Drawable Surface(OverlayAppearance appearance, int width, int height, int stroke, float density, float windowAlpha = 1)
    {
        float effect = (float)appearance.BackgroundEffectOpacity();
        float opacity = Math.Clamp((float)appearance.Opacity / windowAlpha, 0, 1) * effect;
        var bottom = Color.ParseColor(appearance.Background);
        var accent = Color.ParseColor(appearance.Accent);
        if (appearance.Material == "liquid" && !appearance.Transparent && opacity > 0)
            return new LiquidOverlayGlassDrawable(appearance, bottom, accent, density, opacity);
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
