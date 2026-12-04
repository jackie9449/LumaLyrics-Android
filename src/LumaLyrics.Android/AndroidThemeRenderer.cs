using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

internal sealed class AndroidThemeRenderer(Context context, AppTheme theme)
{
    public AppTheme Theme { get; } = theme;
    public Color Text => Color.ParseColor(Theme.Text);
    public Color Muted => Color.ParseColor(Theme.Muted);
    public Color Accent => Tint(Theme.Accent, .17f);
    private Color? cover;
    private int Corner => Theme.Id switch
    {
        "paper" => 0, "bauhaus" => 2, "studio" => 4, "frost" => 22, "material" => 24, _ => 20
    };

    public int Dp(float value) => (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);

    public void SetArtwork(Bitmap? bitmap)
    {
        cover = null;
        if (bitmap is null || Theme.Id is not ("liquid" or "frost")) return;
        int red = 0, green = 0, blue = 0, n = 0;
        for (int y = 1; y <= 5; y++)
        for (int x = 1; x <= 5; x++)
        {
            uint argb = unchecked((uint)bitmap.GetPixel(x * bitmap.Width / 6, y * bitmap.Height / 6));
            if ((argb >> 24) < 128) continue;
            red += (int)((argb >> 16) & 0xff);
            green += (int)((argb >> 8) & 0xff);
            blue += (int)(argb & 0xff);
            n++;
        }
        if (n == 0) return;
        red /= n;
        green /= n;
        blue /= n;
        if (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue)) >= 10)
            cover = Color.Rgb(red, green, blue);
    }

    public GradientDrawable Background() => new(GradientDrawable.Orientation.TlBr,
        [Tint(Theme.WindowStart, .12f).ToArgb(), Tint(Theme.WindowEnd, .21f).ToArgb()]);

    public GradientDrawable Card(bool raised = false) => Shape(Tint(raised ? Theme.Raised : Theme.Panel, .12f),
        Corner, Tint(Theme.Border, .18f), Dp(1));

    public GradientDrawable PreviewBackdrop(Color fill) => Shape(fill, Corner, Tint(Theme.Border, .20f), Dp(1));

    public GradientDrawable Shape(Color fill, float radius, Color? border = null, int stroke = 0)
    {
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadius(Dp(radius));
        if (border is { } line) shape.SetStroke(stroke, line);
        return shape;
    }

    public GradientDrawable Swatch(AppTheme sample, bool selected) => Shape(Color.ParseColor(sample.WindowStart),
        Corner, selected ? Accent : Color.ParseColor(sample.Border), Dp(selected ? 2 : 1));

    public void StyleButton(Button button, bool emphasized = false, bool? selected = null)
    {
        bool filled = emphasized || selected == true;
        float radius = Corner >= 20 ? 28 : Corner;
        Color onAccent = Color.ParseColor(Theme.AccentText);
        var shape = Shape(filled ? Accent : Tint(Theme.Control, .13f), radius,
            filled ? null : Tint(Theme.Border, .12f), Dp(1));
        Color ink = filled ? onAccent : Text;
        var states = new[] { new[] { global::Android.Resource.Attribute.StateFocused }, Array.Empty<int>() };
        var colors = new[] { Color.Argb(70, ink.R, ink.G, ink.B).ToArgb(), Color.Argb(38, ink.R, ink.G, ink.B).ToArgb() };
        button.Background = new RippleDrawable(new ColorStateList(states, colors), shape, null);
        button.SetTextColor(ink);
        button.Alpha = button.Enabled ? 1 : .5f;
        if (selected is { } value) button.Selected = value;
    }

    public void StyleTitle(TextView title)
    {
        title.SetTypeface(Theme.Id == "paper" ? Typeface.Serif : Typeface.Default, TypefaceStyle.Bold);
        if (Theme.Id == "bauhaus")
        {
            title.SetTypeface(Typeface.Create(Typeface.Default, 900, false), TypefaceStyle.Normal);
            title.SetShadowLayer(.7f, 0, 0, Text);
        }
    }

    public void SetSystemBars(Window window)
    {
        const int lightStatusAndNavigation = 8 | 16;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            window.InsetsController?.SetSystemBarsAppearance(Theme.IsDark ? 0 : lightStatusAndNavigation, lightStatusAndNavigation);
        else
        {
#pragma warning disable CS0618
            window.SetStatusBarColor(Color.ParseColor(Theme.WindowStart));
            window.SetNavigationBarColor(Color.ParseColor(Theme.WindowEnd));
            window.DecorView.SystemUiVisibility = (StatusBarVisibility)(Theme.IsDark ? 0 : (8192 | 16));
#pragma warning restore CS0618
        }
    }

    private Color Tint(string hex, float amount)
    {
        var original = Color.ParseColor(hex);
        if (cover is not { } shade) return original;
        return Color.Argb(original.A, Blend(original.R, shade.R), Blend(original.G, shade.G), Blend(original.B, shade.B));
        int Blend(int from, int to) => (int)Math.Round(from + amount * (to - from));
    }
}
