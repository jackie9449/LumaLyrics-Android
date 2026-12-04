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
    private float surfaceOpacity = 1;
    private bool twoLines;

    public AndroidOverlayCard(Context context) : base(context)
    {
        Orientation = Orientation.Vertical;
        primary = Line();
        primary.SetTypeface(null, TypefaceStyle.Bold);
        translation = Line();
        next = Line();
    }

    private int Dp(float dp) => (int)Math.Round(dp * Resources!.DisplayMetrics!.Density);

    private TextView Line()
    {
        var line = new TextView(Context) { ImportantForAccessibility = ImportantForAccessibility.No };
        line.SetMaxLines(3);
        AddView(line, -1, -2);
        return line;
    }

    public void Apply(AndroidSettings settings, float windowAlpha = 1)
    {
        appearance = (OverlayThemes.All.FirstOrDefault(theme => theme.Name == settings.OverlayPreset)
            ?? OverlayThemes.All[0]).Appearance;
        int padding = Math.Clamp(settings.OverlayPaddingDp, 6, 24);
        SetPadding(Dp(padding + 4), Dp(padding), Dp(padding + 4), Dp(padding));
        surfaceOpacity = Math.Clamp(settings.OverlayOpacity / windowAlpha, 0, 1);
        twoLines = settings.OverlayTwoLines;
        float size = Math.Clamp(settings.OverlayFontSizeSp, 12, 36);
        Style(primary, size, appearance.Color, 1f);
        Style(translation, Math.Max(11, size - 3), appearance.Accent, 1f);
        Style(next, Math.Max(10, size - 5), appearance.Color, (float)appearance.NextOpacity);
        ApplySurface();

        void Style(TextView view, float font, string color, float alpha)
        {
            view.TextSize = font;
            view.Gravity = settings.OverlayCenterMode ? GravityFlags.CenterHorizontal : GravityFlags.Start;
            view.SetTextColor(Color.ParseColor(color));
            view.Alpha = alpha;
            view.SetShadowLayer(appearance.Shadow ? Dp(2) : 0, 0, Dp(1), Color.Black);
        }
    }

    public void ShowLines(string original, string translated, string following)
    {
        SetLine(primary, original);
        SetLine(translation, translated);
        SetLine(next, twoLines ? following : "");
    }

    private static void SetLine(TextView view, string text)
    {
        if (view.Text != text) view.Text = text;
        var visibility = text.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        if (view.Visibility != visibility) view.Visibility = visibility;
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        ApplySurface();
    }

    private void ApplySurface()
    {
        var background = new GradientDrawable();
        background.SetCornerRadius((float)appearance.ResolveCornerRadius(Width, Height));
        background.SetColor(Fade(appearance.Background, appearance.Transparent ? 0 : surfaceOpacity));
        if (appearance.Border && !appearance.Transparent)
            background.SetStroke(Dp(1), Fade(appearance.Accent, .38f * surfaceOpacity));
        Background = background;
    }

    private static Color Fade(string hex, float opacity)
    {
        var color = Color.ParseColor(hex);
        return Color.Argb((int)(255 * opacity), color.R, color.G, color.B);
    }
}
