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

    public void StyleButton(Button button, bool emphasized = false, bool? selected = null, float? cornerRadius = null)
    {
        bool filled = emphasized || selected == true;
        float radius = cornerRadius ?? (Corner >= 20 ? 28 : Corner);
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
        bool dark = Theme.IsDark;
        float alpha = dark ? .88f : .92f;
        var top = Blend(Tint(Theme.Raised, dark ? .16f : .12f), Color.White, dark ? .08f : .22f);
        var surface = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [WithAlpha(top, alpha).ToArgb(), WithAlpha(Tint(Theme.Panel, .14f), alpha).ToArgb()]);
        surface.SetCornerRadius(Dp(32));
        surface.SetStroke(Dp(1), WithAlpha(Tint(Theme.Border, .25f), dark ? .70f : .85f));

        var sheen = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [WithAlpha(Color.White, dark ? .09f : .20f).ToArgb(), Color.Transparent.ToArgb(), Color.Transparent.ToArgb()]);
        int inset = Dp(1);
        sheen.SetCornerRadius(Dp(32) - inset);
        sheen.SetStroke(inset, WithAlpha(Color.White, dark ? .20f : .65f));
        var layers = new LayerDrawable([surface, sheen]);
        layers.SetLayerInset(1, inset, inset, inset, inset);
        return layers;
    }

    public Drawable DockTabBackground(bool selected)
    {
        var content = selected ? Shape(WithAlpha(Tint(Theme.AccentSoft, .16f), Theme.IsDark ? .88f : .96f),
            26, WithAlpha(Accent, .28f), Dp(1)) : null;
        return new RippleDrawable(ColorStateList.ValueOf(WithAlpha(Text, .12f)), content, Shape(Color.White, 26));
    }

    public Color DockTabForeground(bool selected) => selected ? Accent : Muted;

    public Drawable DockBackdropScrim() => new GradientDrawable(GradientDrawable.Orientation.TopBottom,
        [Color.Transparent.ToArgb(), WithAlpha(Tint(Theme.WindowEnd, .21f), .84f).ToArgb()]);

    public Drawable DockIcon(int index, Color color, bool selected) => new DockGlyph(index, color, selected ? 2f : 1.7f, Dp(20));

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

    private static Color Blend(Color from, Color to, float amount)
    {
        return Color.Argb(from.A, Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
        int Channel(int start, int end) => (int)Math.Round(start + amount * (end - start));
    }

    private Color Tint(string hex, float amount)
    {
        var original = Color.ParseColor(hex);
        return cover is { } shade ? Blend(original, shade, amount) : original;
    }
}
