using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using LumaLyrics.Infrastructure;
using Path = Android.Graphics.Path;

namespace LumaLyrics.Android;

internal enum LiquidGlassVariant
{
    Card, RaisedCard, Dialog, Dock, DockPill, FloatingIsland, RecessedWell,
    ButtonNeutral, ButtonTonal, ButtonPrimary, SegmentActive, Badge, ThemeSwatch
}

internal readonly record struct LiquidAtmosphereColors(
    Color WindowStart, Color WindowEnd, Color Glow, Color GlowSecondary, Color Accent)
{
    public LiquidAtmosphereColors BlendTo(LiquidAtmosphereColors target, float amount) => new(
        LiquidOptics.Mix(WindowStart, target.WindowStart, amount),
        LiquidOptics.Mix(WindowEnd, target.WindowEnd, amount),
        LiquidOptics.Mix(Glow, target.Glow, amount),
        LiquidOptics.Mix(GlowSecondary, target.GlowSecondary, amount),
        LiquidOptics.Mix(Accent, target.Accent, amount));
}

internal static class LiquidOptics
{
    public static Color Alpha(Color color, float opacity) =>
        Color.Argb((int)MathF.Round(255 * Math.Clamp(opacity, 0f, 1f)), color.R, color.G, color.B);

    public static Color Mix(Color from, Color to, float amount) =>
        Color.Rgb(Channel(from.R, to.R, amount), Channel(from.G, to.G, amount), Channel(from.B, to.B, amount));

    private static int Channel(int from, int to, float amount) => (int)MathF.Round(from + (to - from) * amount);
}

internal sealed class LiquidAtmosphereDrawable(LiquidAtmosphereColors colors) : Drawable
{
    private readonly Paint paint = new();
    private readonly Matrix drift = new();
    private Shader? baseShader, mainGlow, sideGlow, dockGlow, vignette;
    private LiquidAtmosphereColors colors = colors;
    private float phase;
    private int boundsWidth, boundsHeight;
    private int opacity = 255;
    public LiquidAtmosphereColors Colors => colors;
    public override int Opacity => (int)Format.Translucent;

    public void UpdateColors(LiquidAtmosphereColors value)
    {
        if (colors == value) return;
        colors = value;
        RebuildColors(Bounds);
        InvalidateSelf();
    }

    public void SetPhase(float value)
    {
        if (phase == value) return;
        phase = value;
        ApplyDrift();
        InvalidateSelf();
    }

    protected override void OnBoundsChange(Rect bounds)
    {
        base.OnBoundsChange(bounds);
        boundsWidth = bounds.Width();
        boundsHeight = bounds.Height();
        if (bounds.IsEmpty) return;
        RebuildColors(bounds);
        float w = bounds.Width(), h = bounds.Height();
        vignette?.Dispose();
        vignette = new RadialGradient(0, 0, 1,
            [0, 0, 0x20000510], [0f, .70f, 1f], Shader.TileMode.Clamp!);
        using var matrix = new Matrix();
        matrix.SetScale(w * .69f, h * .73f);
        matrix.PostTranslate(bounds.Left + w * .50f, bounds.Top + h * .46f);
        vignette.SetLocalMatrix(matrix);
    }

    private void RebuildColors(Rect bounds)
    {
        if (bounds.IsEmpty) return;
        float x = bounds.Left, y = bounds.Top, w = bounds.Width(), h = bounds.Height();
        float span = Math.Max(w, h);
        baseShader?.Dispose();
        baseShader = new LinearGradient(x, y, x + w * .28f, y + h,
            [colors.WindowStart.ToArgb(), LiquidOptics.Mix(colors.WindowStart, colors.WindowEnd, .43f).ToArgb(),
                colors.WindowEnd.ToArgb()], [0f, .53f, 1f], Shader.TileMode.Clamp!);
        mainGlow?.Dispose();
        sideGlow?.Dispose();
        dockGlow?.Dispose();
        mainGlow = Glow(x + w * .17f, y + h * .13f, span * .64f, colors.Glow, .58f);
        sideGlow = Glow(x + w * .93f, y + h * .62f, span * .54f, colors.GlowSecondary, .46f);
        dockGlow = Glow(x + w * .64f, y + h * .99f, span * .44f, colors.Accent, .24f);
        ApplyDrift();

        static RadialGradient Glow(float x, float y, float radius, Color color, float alpha) => new(x, y, radius,
            [LiquidOptics.Alpha(color, alpha).ToArgb(), LiquidOptics.Alpha(color, alpha * .40f).ToArgb(),
                LiquidOptics.Alpha(color, 0).ToArgb()], [0f, .45f, 1f], Shader.TileMode.Clamp!);
    }

    private void ApplyDrift()
    {
        float angle = phase * MathF.Tau;
        float dx = MathF.Sin(angle) * boundsWidth, dy = MathF.Sin(angle * 2) * boundsHeight;
        Shift(mainGlow, dx * .035f, dy * .018f);
        Shift(sideGlow, -dx * .045f, dy * .021f);
        Shift(dockGlow, dx * .025f, -dy * .009f);

        void Shift(Shader? shader, float x, float y)
        {
            drift.SetTranslate(x, y);
            shader?.SetLocalMatrix(drift);
        }
    }

    public override void Draw(Canvas canvas)
    {
        var bounds = Bounds;
        if (baseShader is null || bounds.IsEmpty) return;
        paint.Alpha = opacity;
        DrawLayer(baseShader);
        DrawLayer(mainGlow);
        DrawLayer(sideGlow);
        DrawLayer(dockGlow);
        DrawLayer(vignette);
        paint.SetShader(null);

        void DrawLayer(Shader? shader)
        {
            if (shader is null) return;
            paint.SetShader(shader);
            canvas.DrawRect(bounds, paint);
        }
    }

    public override void SetAlpha(int alpha)
    {
        opacity = alpha;
        InvalidateSelf();
    }

    public override void SetColorFilter(ColorFilter? filter)
    {
        paint.SetColorFilter(filter);
        InvalidateSelf();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            paint.Dispose();
            drift.Dispose();
            baseShader?.Dispose();
            mainGlow?.Dispose();
            sideGlow?.Dispose();
            dockGlow?.Dispose();
            vignette?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal class LiquidGlassSurfaceDrawable : Drawable
{
    private static readonly Color Ice = Color.Rgb(203, 234, 255);
    private static readonly Color Cold = Color.Rgb(136, 201, 232);
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private readonly RectF box = new();
    private readonly RectF inset = new();
    private readonly Path outline = new();
    private readonly float radius, density, alphaScale;
    private readonly LiquidGlassVariant variant;
    private readonly Color tint, accent, glow;
    private readonly bool backdropActive, focused, border;
    private readonly float? overlayIntensity;
    private readonly float? overlayBodyOpacity;
    private readonly bool overlayHasRefractionLens;
    private Shader? body, grazingSheen, meniscus, rim, bevel;
    private Shader? edgeRefraction;
    private RuntimeShader? overlayBevel;
    private bool bevelUnavailable;
    private float rimWidth;
    private int opacity = 255, intrinsicWidth = -1, intrinsicHeight = -1, horizontalPadding;
    private bool frameOnly;

    public LiquidGlassSurfaceDrawable(float cornerRadiusPx, LiquidGlassVariant variant, Color tintColor,
        Color accentColor, Color glowColor, float density, bool backdropActive = false,
        float alphaScale = 1f, bool focused = false)
        : this(cornerRadiusPx, variant, tintColor, accentColor, glowColor, density, backdropActive,
            alphaScale, focused, null, true, null, false) { }

    protected LiquidGlassSurfaceDrawable(float cornerRadiusPx, LiquidGlassVariant variant, Color tintColor,
        Color accentColor, Color glowColor, float density, bool backdropActive, float alphaScale,
        bool focused, float? overlayIntensity, bool border,
        float? overlayBodyOpacity = null, bool overlayHasRefractionLens = false)
    {
        radius = cornerRadiusPx;
        this.variant = variant;
        tint = tintColor;
        accent = accentColor;
        glow = glowColor;
        this.density = density;
        this.backdropActive = backdropActive;
        this.alphaScale = alphaScale;
        this.focused = focused;
        this.overlayIntensity = overlayIntensity;
        this.border = border;
        this.overlayBodyOpacity = overlayBodyOpacity;
        this.overlayHasRefractionLens = overlayHasRefractionLens;
    }

    public override int Opacity => (int)Format.Translucent;
    public override int IntrinsicWidth => intrinsicWidth;
    public override int IntrinsicHeight => intrinsicHeight;

    public override ConstantState GetConstantState() => new SurfaceConstantState(radius, variant, tint, accent, glow,
        density, backdropActive, alphaScale, focused, (intrinsicWidth, intrinsicHeight, horizontalPadding), frameOnly);

    internal sealed class SurfaceConstantState(float radius, LiquidGlassVariant variant, Color tint, Color accent,
        Color glow, float density, bool backdropActive, float alphaScale, bool focused,
        (int Width, int Height, int Padding) size, bool frameOnly) : ConstantState
    {
        public override ConfigChanges ChangingConfigurations => 0;

        public override Drawable NewDrawable() =>
            new LiquidGlassSurfaceDrawable(radius, variant, tint, accent, glow, density, backdropActive, alphaScale, focused)
            {
                intrinsicWidth = size.Width,
                intrinsicHeight = size.Height,
                horizontalPadding = size.Padding,
                frameOnly = frameOnly
            };
    }

    public LiquidGlassSurfaceDrawable WithSize(int width, int height, int padding = 0)
    {
        (intrinsicWidth, intrinsicHeight, horizontalPadding) = (width, height, padding);
        return this;
    }

    public LiquidGlassSurfaceDrawable AsFrame()
    {
        frameOnly = true;
        return this;
    }

    public override bool GetPadding(Rect padding)
    {
        padding.Set(horizontalPadding, 0, horizontalPadding, 0);
        return horizontalPadding != 0;
    }

    protected virtual float ResolveRadius(Rect bounds) => Math.Min(radius, Math.Min(bounds.Width(), bounds.Height()) / 2f);

    public override void GetOutline(Outline target)
    {
        if (!Bounds.IsEmpty) target.SetRoundRect(Bounds, ResolveRadius(Bounds));
        target.Alpha = 1f;
    }

    protected override void OnBoundsChange(Rect bounds)
    {
        base.OnBoundsChange(bounds);
        if (bounds.IsEmpty) return;
        ClearShaders();
        box.Set(bounds);
        float w = box.Width(), h = box.Height();
        outline.Reset();
        float r = ResolveRadius(bounds);
        outline.AddRoundRect(box, r, r, Path.Direction.Cw!);
        float x = box.Left, y = box.Top;
        bool recessed = variant is LiquidGlassVariant.RecessedWell or LiquidGlassVariant.Badge;
        bool selected = focused && variant is LiquidGlassVariant.ButtonNeutral or LiquidGlassVariant.ButtonTonal
            or LiquidGlassVariant.SegmentActive;
        var (top, bottom, topAlpha, bottomAlpha) = variant switch
        {
            _ when selected => (LiquidOptics.Mix(tint, accent, .36f), tint, .42f, .34f),
            LiquidGlassVariant.Dock when backdropActive => (glow, tint, .05f, .10f),
            LiquidGlassVariant.FloatingIsland when backdropActive => (glow, tint, .07f, .14f),
            LiquidGlassVariant.Dialog when backdropActive => (glow, tint, .24f, .34f),
            LiquidGlassVariant.Dock or LiquidGlassVariant.FloatingIsland => (LiquidOptics.Mix(tint, glow, .22f), tint, .42f, .52f),
            LiquidGlassVariant.Card => (LiquidOptics.Mix(tint, glow, .18f), tint, .24f, .34f),
            LiquidGlassVariant.RaisedCard => (LiquidOptics.Mix(tint, glow, .24f), tint, .30f, .40f),
            LiquidGlassVariant.Dialog => (LiquidOptics.Mix(tint, glow, .18f), tint, .54f, .64f),
            LiquidGlassVariant.DockPill => (LiquidOptics.Mix(glow, accent, .52f), tint, .16f, .24f),
            LiquidGlassVariant.RecessedWell or LiquidGlassVariant.Badge =>
                (LiquidOptics.Mix(tint, Color.Black, .52f), tint, .26f, .18f),
            LiquidGlassVariant.ButtonPrimary =>
                (LiquidOptics.Mix(accent, Color.White, .30f), LiquidOptics.Mix(accent, glow, .08f), .86f, .78f),
            LiquidGlassVariant.ButtonTonal => (LiquidOptics.Mix(tint, glow, .16f), tint, .34f, .26f),
            LiquidGlassVariant.ThemeSwatch => (tint, LiquidOptics.Mix(tint, glow, .65f), .92f, .86f),
            _ => (LiquidOptics.Mix(tint, glow, .18f), tint, .22f, .30f)
        };
        float opticalStrength = 1f;
        float finish = 1f, rimScale = 1f;
        if (overlayIntensity is { } intensity)
        {
            opticalStrength = Math.Clamp(intensity, 0f, 1f);
            finish = .35f + .65f * opticalStrength;
            rimScale = .45f + .55f * opticalStrength;
            float bodyLevel = Math.Clamp(overlayBodyOpacity ?? alphaScale, 0f, 1f);
            float bodyLift = MathF.Pow(bodyLevel, 1.35f);
            if (backdropActive)
            {
                top = LiquidOptics.Mix(accent, Color.White, .38f);
                bottom = tint;
                topAlpha = .025f + .55f * bodyLift;
                bottomAlpha = .05f + .68f * bodyLift;
            }
            else
            {
                top = LiquidOptics.Mix(tint, accent, .26f * finish);
                bottom = tint;
                topAlpha = .12f + .64f * bodyLift;
                bottomAlpha = .19f + .67f * bodyLift;
            }
        }
        body = Gradient(x, y, x + w * (variant == LiquidGlassVariant.ThemeSwatch ? .84f : .16f), y + h,
            [LiquidOptics.Alpha(top, topAlpha), LiquidOptics.Alpha(bottom, bottomAlpha)]);

        var (sheen, rimTop, rimSide, rimBottom, width, bevelStrength) = variant switch
        {
            _ when overlayIntensity is not null =>
                (.16f * finish, .90f * rimScale, .12f * rimScale, .44f * rimScale, 1.08f, .34f * finish),
            _ when selected => (.09f, .82f, .22f, .38f, 1.05f, .12f),
            LiquidGlassVariant.Dock or LiquidGlassVariant.FloatingIsland or LiquidGlassVariant.Dialog =>
                (.16f, .90f, .12f, .44f, 1.08f, .34f),
            LiquidGlassVariant.DockPill => (.16f, .86f, .16f, .38f, 1.05f, .32f),
            LiquidGlassVariant.ButtonPrimary => (.16f, .84f, .08f, .38f, 1.05f, .26f),
            LiquidGlassVariant.Card => (.065f, .48f, .09f, .22f, .92f, .10f),
            LiquidGlassVariant.RaisedCard => (.09f, .56f, .10f, .24f, .94f, .16f),
            LiquidGlassVariant.ThemeSwatch => (.14f, .74f, .09f, .28f, 1.04f, .12f),
            _ => (recessed ? 0f : .045f, .34f, .07f, .15f, .90f, 0f)
        };
        rimWidth = width;
        float layerScale = overlayIntensity is null ? opticalStrength : 1f;
        var ice = overlayIntensity is null ? Ice : LiquidOptics.Mix(Ice, LiquidOptics.Mix(Color.White, accent, .30f), .50f);
        var secondary = overlayIntensity is null ? Cold : LiquidOptics.Mix(Cold, accent, .55f);
        if (sheen > 0 && layerScale > 0)
            grazingSheen = Gradient(x, y, x,
                y + MathF.Min(h * (overlayIntensity is null ? .36f : .38f), (overlayIntensity is null ? 18f : 20f) * density),
                [LiquidOptics.Alpha(ice, sheen * layerScale), LiquidOptics.Alpha(ice, 0)]);
        if (variant is LiquidGlassVariant.Card or LiquidGlassVariant.RaisedCard or LiquidGlassVariant.Dialog
            or LiquidGlassVariant.Dock or LiquidGlassVariant.DockPill or LiquidGlassVariant.FloatingIsland)
        {
            var shadow = LiquidOptics.Mix(tint, Color.Black, .81f);
            float shadowAlpha = overlayIntensity is null ? .24f : (backdropActive ? .24f : .26f) * finish;
            meniscus = Gradient(x, y + h * .66f, x, y + h - density * 1.5f,
                [LiquidOptics.Alpha(shadow, 0), LiquidOptics.Alpha(shadow, shadowAlpha * layerScale)]);
        }
        if (border || overlayIntensity is null)
        {
            float diagonal = (w + h) * .5f;
            rim = Gradient(x, y, x + diagonal, y + diagonal,
                [LiquidOptics.Alpha(focused ? accent : Color.White, rimTop),
                    LiquidOptics.Alpha(focused ? accent : ice, rimTop * .625f),
                    LiquidOptics.Alpha(focused ? accent : Color.White, rimSide),
                    LiquidOptics.Alpha(focused ? accent : secondary, rimBottom)], [0f, .19f, .61f, 1f]);
        }
        if (bevelStrength > 0 && layerScale > 0)
            bevel = Gradient(x, y, x, y + h * .62f,
                [LiquidOptics.Alpha(ice, bevelStrength * layerScale), LiquidOptics.Alpha(ice, 0)]);
        if (overlayIntensity is not null && !overlayHasRefractionLens && finish > 0)
        {
            float diagonal = (w + h) * .5f;
            edgeRefraction = Gradient(x, y, x + diagonal, y + diagonal,
                [LiquidOptics.Alpha(ice, .14f * finish), LiquidOptics.Alpha(ice, .04f * finish),
                    LiquidOptics.Alpha(Color.White, .03f * finish), LiquidOptics.Alpha(secondary, .11f * finish)],
                [0f, .24f, .64f, 1f]);
        }
        if (overlayIntensity is > 0 && !bevelUnavailable && OperatingSystem.IsAndroidVersionAtLeast(33))
            ConfigureOverlayBevel(r);
    }

    // The compositor supplies cross-window blur. This shader lights the curved glass edge
    // using its rounded-rectangle normal, without needing pixels from the app underneath.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android33.0")]
    private void ConfigureOverlayBevel(float corner)
    {
        try
        {
            var shader = overlayBevel ??= new RuntimeShader("""
                uniform float2 center;
                uniform float2 extent;
                uniform float corner;
                uniform float band;
                uniform float strength;
                uniform float3 highlight;
                half4 main(float2 xy) {
                    float2 p = xy - center;
                    float2 q = abs(p) - extent + corner;
                    float2 outer = max(q, float2(0));
                    float d = length(outer) + min(max(q.x, q.y), 0.0) - corner;
                    if (d <= -band) return half4(0);
                    float depth = clamp(-d / band, 0.0, 1.0);
                    float2 axis = length(outer) > 0.001 ? outer / max(length(outer), 0.001)
                        : (q.x > q.y ? float2(1, 0) : float2(0, 1));
                    float facing = dot(sign(p) * axis, float2(-0.64, -0.768));
                    float light = max(facing, 0.0);
                    float reflected = max(-facing, 0.0);
                    float lip = 1.0 - smoothstep(0.0, 0.37, depth);
                    float inner = smoothstep(0.08, 0.46, depth) * (1.0 - smoothstep(0.46, 1.0, depth));
                    float bright = lip * (0.12 + 0.52 * light) + inner * reflected * 0.35;
                    float dark = lip * reflected * 0.37 + inner * light * 0.26;
                    float alpha = (bright + dark) * strength;
                    return half4((highlight * bright + float3(0.045, 0.08, 0.12) * dark) * strength, alpha);
                }
                """);
            shader.SetFloatUniform("center", box.CenterX(), box.CenterY());
            shader.SetFloatUniform("extent", box.Width() * .5f, box.Height() * .5f);
            shader.SetFloatUniform("corner", corner);
            shader.SetFloatUniform("band", Math.Max(1f, Math.Min(6f * density, box.Height() * .13f)));
            shader.SetFloatUniform("strength", overlayIntensity!.Value * (overlayHasRefractionLens ? .6f : 1f));
            var highlight = LiquidOptics.Mix(Color.White, accent, .28f);
            shader.SetFloatUniform("highlight", highlight.R / 255f, highlight.G / 255f, highlight.B / 255f);
        }
        catch (Java.Lang.RuntimeException error)
        {
            global::Android.Util.Log.Warn("LumaLiquidGlass", $"Overlay bevel unavailable: {error.Message}");
            bevelUnavailable = true;
            overlayBevel?.Dispose();
            overlayBevel = null;
        }
    }

    private static LinearGradient Gradient(float x0, float y0, float x1, float y1, Color[] colors, float[]? stops = null) =>
        new(x0, y0, x1, y1, Array.ConvertAll(colors, color => color.ToArgb()), stops, Shader.TileMode.Clamp!);

    public override void Draw(Canvas canvas)
    {
        if (body is null || Bounds.IsEmpty || alphaScale <= 0) return;
        float r = ResolveRadius(Bounds);
        int bodyAlpha = (int)MathF.Round(opacity * alphaScale);
        int highlightAlpha = bodyAlpha;
        if (!frameOnly)
        {
            paint.SetStyle(Paint.Style.Fill);
            paint.SetShader(body);
            paint.Alpha = bodyAlpha;
            canvas.DrawPath(outline, paint);
            if (grazingSheen is not null)
            {
                paint.SetShader(grazingSheen);
                paint.Alpha = highlightAlpha;
                canvas.DrawPath(outline, paint);
            }
        }

        bool drawBevel = overlayBevel is not null && canvas.IsHardwareAccelerated;
        if (drawBevel)
        {
            paint.SetStyle(Paint.Style.Fill);
            paint.SetShader(overlayBevel);
            paint.Alpha = highlightAlpha;
            canvas.DrawPath(outline, paint);
        }
        paint.SetStyle(Paint.Style.Stroke);
        if (!drawBevel && edgeRefraction is not null)
        {
            paint.Alpha = highlightAlpha;
            Stroke(edgeRefraction, 2.3f, 2.2f);
        }
        paint.Alpha = bodyAlpha;
        Stroke(meniscus, 1.5f, 1.25f);
        if (variant == LiquidGlassVariant.ThemeSwatch && focused)
        {
            paint.SetShader(null);
            paint.Color = LiquidOptics.Alpha(accent, .28f * opacity / 255f);
            paint.StrokeWidth = 2.6f * density;
            canvas.DrawPath(outline, paint);
        }
        paint.Alpha = highlightAlpha;
        Stroke(rim, rimWidth * .5f, rimWidth);
        Stroke(bevel, 1.25f, .75f);
        paint.SetShader(null);

        void Stroke(Shader? shader, float offsetDp, float widthDp)
        {
            if (shader is null) return;
            float offset = offsetDp * density;
            if (box.Width() <= 2 * offset || box.Height() <= 2 * offset) return;
            inset.Set(box);
            inset.Inset(offset, offset);
            paint.StrokeWidth = widthDp * density;
            paint.SetShader(shader);
            float corner = Math.Max(0, r - offset);
            canvas.DrawRoundRect(inset, corner, corner, paint);
        }
    }

    public override void SetAlpha(int alpha)
    {
        opacity = alpha;
        InvalidateSelf();
    }

    public override void SetColorFilter(ColorFilter? filter)
    {
        paint.SetColorFilter(filter);
        InvalidateSelf();
    }

    private void ClearShaders()
    {
        body?.Dispose();
        grazingSheen?.Dispose();
        meniscus?.Dispose();
        rim?.Dispose();
        bevel?.Dispose();
        edgeRefraction?.Dispose();
        body = grazingSheen = meniscus = rim = bevel = edgeRefraction = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearShaders();
            overlayBevel?.Dispose();
            paint.Dispose();
            box.Dispose();
            inset.Dispose();
            outline.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class LiquidOverlayGlassDrawable : LiquidGlassSurfaceDrawable
{
    private readonly OverlayAppearance appearance;
    private readonly Color tint, accent;
    private readonly float density, bodyOpacity, effectOpacity;
    private readonly bool backdropBlurActive, hasRefractionLens;

    public LiquidOverlayGlassDrawable(OverlayAppearance appearance, Color tint, Color accent, float density,
        float bodyOpacity, float effectOpacity, bool backdropBlurActive = false, bool hasRefractionLens = false)
        : base(0, LiquidGlassVariant.FloatingIsland, tint, accent, accent, density, backdropActive: backdropBlurActive,
            alphaScale: effectOpacity, focused: false, overlayIntensity: (float)appearance.GlassIntensity,
            border: appearance.Border, overlayBodyOpacity: bodyOpacity, overlayHasRefractionLens: hasRefractionLens)
    {
        this.appearance = appearance;
        this.tint = tint;
        this.accent = accent;
        this.density = density;
        this.bodyOpacity = bodyOpacity;
        this.effectOpacity = effectOpacity;
        this.backdropBlurActive = backdropBlurActive;
        this.hasRefractionLens = hasRefractionLens;
    }

    protected override float ResolveRadius(Rect bounds) =>
        (float)appearance.ResolveCornerRadius(bounds.Width(), bounds.Height());

    public override ConstantState GetConstantState() =>
        new OverlayConstantState(appearance, tint, accent, density, bodyOpacity, effectOpacity, backdropBlurActive,
            hasRefractionLens);

    private sealed class OverlayConstantState(OverlayAppearance appearance, Color tint, Color accent,
        float density, float bodyOpacity, float effectOpacity, bool backdropBlurActive = false,
        bool hasRefractionLens = false) : ConstantState
    {
        public override ConfigChanges ChangingConfigurations => 0;

        public override Drawable NewDrawable() =>
            new LiquidOverlayGlassDrawable(appearance, tint, accent, density, bodyOpacity, effectOpacity,
                backdropBlurActive, hasRefractionLens);
    }
}

internal sealed class LiquidBackdropHostLayout(Context context) : FrameLayout(context)
{
    private const long CaptureIntervalMs = 48L;
    private readonly List<LiquidGlassLensView> lenses = [];
    private RenderNode? backdropNode;
    private Java.Lang.Runnable? lensNotify, cooldownRefresh;
    private bool captureEnabled, isCapturing, captureFailed, lensNotifyQueued;
    private bool backdropDirty = true, captureCooldownQueued;
    private long lastCaptureUptimeMs;
    // Scratch geometry belongs to this UI-thread host. Reuse Java peers and managed
    // collections rather than allocate them on every dirty capture.
    private readonly Rect unionRect = new(), sampleRect = new();
    private readonly Path capturePath = new();
    private readonly List<(int Left, int Top, int Right, int Bottom)> lensRects = [];
    private readonly List<(int Left, int Top, int Right, int Bottom)> capturedRects = [];
    public LiquidAtmosphereDrawable? Atmosphere { get; set; }
    public bool HasBackdrop { get; private set; }
    public long BackdropGeneration { get; private set; }

    public bool CaptureEnabled
    {
        get => captureEnabled;
        set
        {
            if (captureEnabled == value) return;
            captureEnabled = value;
            if (!value && OperatingSystem.IsAndroidVersionAtLeast(31)) ReleaseBackdrop();
            NotifyBackdropChanged();
        }
    }

    internal void Register(LiquidGlassLensView lens)
    {
        if (!lenses.Contains(lens)) lenses.Add(lens);
        NotifyBackdropChanged();
    }

    internal void Unregister(LiquidGlassLensView lens) => lenses.Remove(lens);

    public void NotifyBackdropChanged(bool atmosphereChanged = false)
    {
        backdropDirty = true;
        if (atmosphereChanged) InvalidateAtmosphereOnly();
        if (!captureEnabled || captureFailed || !IsAttachedToWindow || !OperatingSystem.IsAndroidVersionAtLeast(31)
            || !lenses.Exists(static lens => lens.WantsBackdrop))
            return;

        long elapsed = global::Android.OS.SystemClock.UptimeMillis() - lastCaptureUptimeMs;
        if (elapsed >= CaptureIntervalMs)
        {
            if (!atmosphereChanged) Invalidate();
        }
        else QueueCaptureCooldown(CaptureIntervalMs - elapsed);
    }

    public void InvalidateAtmosphereOnly() => Invalidate();

    private void QueueCaptureCooldown(long delay)
    {
        if (captureCooldownQueued) return;
        captureCooldownQueued = true;
        cooldownRefresh ??= new Java.Lang.Runnable(() =>
        {
            captureCooldownQueued = false;
            if (backdropDirty && IsAttachedToWindow) Invalidate();
        });
        PostDelayed(cooldownRefresh, delay);
    }

    private void QueueLensRefresh()
    {
        if (!captureEnabled || captureFailed || lensNotifyQueued || lenses.Count == 0 || !IsAttachedToWindow) return;
        lensNotifyQueued = true;
        lensNotify ??= new Java.Lang.Runnable(() =>
        {
            lensNotifyQueued = false;
            if (!captureEnabled || !HasBackdrop) return;
            foreach (var lens in lenses)
                if (lens.WantsBackdrop) lens.Invalidate();
        });
        PostOnAnimation(lensNotify);
    }

    protected override void DispatchDraw(Canvas canvas)
    {
        DrawAtmosphere(canvas);
        base.DispatchDraw(canvas);

        if (isCapturing || !backdropDirty || !captureEnabled || captureFailed || Width <= 0 || Height <= 0
            || !canvas.IsHardwareAccelerated || !OperatingSystem.IsAndroidVersionAtLeast(31)
            || !lenses.Exists(static lens => lens.WantsBackdrop))
            return;

        // Other draws can arrive before the cooldown callback, including atmosphere-only updates.
        long now = global::Android.OS.SystemClock.UptimeMillis();
        long elapsed = now - lastCaptureUptimeMs;
        if (elapsed < CaptureIntervalMs)
        {
            QueueCaptureCooldown(CaptureIntervalMs - elapsed);
            return;
        }
        backdropDirty = false;
        lastCaptureUptimeMs = now;

        unionRect.SetEmpty();
        var rect = sampleRect;
        lensRects.Clear();
        long sumArea = 0;
        int margin = (int)MathF.Ceiling(32f * Resources!.DisplayMetrics!.Density);
        foreach (var lens in lenses)
        {
            if (!lens.WantsBackdrop) continue;
            var (x, y) = lens.SceneOffset();
            rect.Set((int)MathF.Floor(-x), (int)MathF.Floor(-y),
                (int)MathF.Ceiling(lens.Width - x), (int)MathF.Ceiling(lens.Height - y));
            rect.Inset(-margin, -margin);
            if (!rect.Intersect(0, 0, Width, Height) || rect.IsEmpty) continue;
            lensRects.Add((rect.Left, rect.Top, rect.Right, rect.Bottom));
            unionRect.Union(rect);
            sumArea += (long)rect.Width() * rect.Height();
        }
        if (lensRects.Count == 0) return;
        long unionArea = (long)unionRect.Width() * unionRect.Height();
        CaptureBackdrop(unionRect, lensRects, useClipPath: lensRects.Count >= 2 && sumArea < unionArea * 0.65);
    }

    internal bool CoversLens(float left, float top, int width, int height)
    {
        if (!HasBackdrop) return false;
        foreach (var rect in capturedRects)
            if (left >= rect.Left && top >= rect.Top && left + width <= rect.Right && top + height <= rect.Bottom)
                return true;
        return false;
    }

    private void DrawAtmosphere(Canvas canvas)
    {
        Atmosphere?.SetBounds(0, 0, Width, Height);
        Atmosphere?.Draw(canvas);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void CaptureBackdrop(Rect unionRect, List<(int Left, int Top, int Right, int Bottom)> lensRects, bool useClipPath)
    {
        isCapturing = true;
        try
        {
            var node = backdropNode ??= new RenderNode("Luma liquid scene");
            node.SetPosition(0, 0, Width, Height);
            var recording = node.BeginRecording(Width, Height);
            try
            {
                if (useClipPath)
                {
                    // Equal geometry keeps the exact previous winding path.
                    if (!capturedRects.SequenceEqual(lensRects))
                    {
                        capturePath.Rewind();
                        capturePath.SetFillType(Path.FillType.Winding!);
                        foreach (var rect in lensRects)
                            capturePath.AddRect(rect.Left, rect.Top, rect.Right, rect.Bottom, Path.Direction.Cw!);
                    }
                    recording.ClipPath(capturePath);
                }
                else recording.ClipRect(unionRect);
                DrawAtmosphere(recording);
                base.DispatchDraw(recording);
            }
            finally { node.EndRecording(); }
            capturedRects.Clear();
            if (useClipPath) capturedRects.AddRange(lensRects);
            else capturedRects.Add((unionRect.Left, unionRect.Top, unionRect.Right, unionRect.Bottom));
            BackdropGeneration++;
            HasBackdrop = true;
            QueueLensRefresh();
        }
        catch (Java.Lang.RuntimeException error)
        {
            global::Android.Util.Log.Warn("LumaLiquidGlass", $"Scene capture unavailable: {error.Message}");
            captureFailed = true;
            ReleaseBackdrop();
        }
        finally { isCapturing = false; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    internal bool DrawBackdropNode(Canvas canvas)
    {
        if (!HasBackdrop || !canvas.IsHardwareAccelerated || backdropNode is not { } node || !node.HasDisplayList)
            return false;
        canvas.DrawRenderNode(node);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void ReleaseBackdrop()
    {
        HasBackdrop = false;
        capturedRects.Clear();
        backdropDirty = true;
        foreach (var lens in lenses) lens.OnBackdropReleased();
        backdropNode?.DiscardDisplayList();
        backdropNode?.Dispose();
        backdropNode = null;
    }

    protected override void OnDetachedFromWindow()
    {
        if (cooldownRefresh is { } cooldown)
        {
            RemoveCallbacks(cooldown);
            cooldown.Dispose();
            cooldownRefresh = null;
        }
        captureCooldownQueued = false;
        if (lensNotify is { } callback)
        {
            RemoveCallbacks(callback);
            callback.Dispose();
            lensNotify = null;
        }
        lensNotifyQueued = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) ReleaseBackdrop();
        lenses.Clear();
        lensRects.Clear();
        capturePath.Rewind();
        base.OnDetachedFromWindow();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            unionRect.Dispose();
            sampleRect.Dispose();
            capturePath.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal class LiquidGlassLayerView : View
{
    public LiquidGlassLayerView(Context context) : base(context)
    {
        Clickable = false;
        Focusable = false;
        ImportantForAccessibility = ImportantForAccessibility.No;
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        // In wrap-content containers, only the controls determine the optical layers' size.
        SetMeasuredDimension(MeasureSpec.GetMode(widthMeasureSpec) == MeasureSpecMode.Exactly
            ? MeasureSpec.GetSize(widthMeasureSpec) : 0,
            MeasureSpec.GetMode(heightMeasureSpec) == MeasureSpecMode.Exactly
            ? MeasureSpec.GetSize(heightMeasureSpec) : 0);
    }
}

internal sealed class LiquidGlassLensView : LiquidGlassLayerView
{
    private readonly LiquidBackdropHostLayout host;
    private readonly float radius, density;
    private readonly Func<int, int, float>? radiusResolver;
    private RenderNode? lensNode;
    private RuntimeShader? refractionShader;
    private int effectWidth, effectHeight;
    private float effectRadius;
    private float recordedX, recordedY;
    private long recordedGeneration;
    private bool effectFailed, refractionFailed;
    private bool active;
    private Java.Lang.Runnable? outlineUpdate, activityNotification;
    private bool outlineUpdateQueued, activityNotificationQueued;

    public LiquidGlassLensView(Context context, LiquidBackdropHostLayout host, float cornerRadiusPx,
        Func<int, int, float>? radiusResolver = null) : base(context)
    {
        this.host = host;
        radius = cornerRadiusPx;
        this.radiusResolver = radiusResolver;
        density = context.Resources!.DisplayMetrics!.Density;
        ClipToOutline = true;
        OutlineProvider = new LensOutline(this);
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) Visibility = ViewStates.Gone;
    }

    public bool IsRealBackdropActive => active;
    public event Action? BackdropActivityChanged;
    internal bool WantsBackdrop => IsAttachedToWindow && IsHardwareAccelerated && IsShown && !effectFailed
        && Width > 0 && Height > 0;

    private float ResolveCornerRadius(int width, int height) =>
        Math.Clamp(radiusResolver?.Invoke(width, height) ?? radius, 0, Math.Min(width, height) * .5f);

    public void InvalidateCornerRadius()
    {
        InvalidateOutline();
        Invalidate();
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) host.Register(this);
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        InvalidateOutline();
    }

    protected override void OnDetachedFromWindow()
    {
        host.Unregister(this);
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) ReleaseLens();
        active = false;
        if (outlineUpdate is { } outline)
        {
            RemoveCallbacks(outline);
            outline.Dispose();
            outlineUpdate = null;
        }
        if (activityNotification is { } activity)
        {
            RemoveCallbacks(activity);
            activity.Dispose();
            activityNotification = null;
        }
        outlineUpdateQueued = activityNotificationQueued = false;
        base.OnDetachedFromWindow();
    }

    internal void OnBackdropReleased()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) ReleaseLens();
        SetActive(false);
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        SetActive(OperatingSystem.IsAndroidVersionAtLeast(31) && canvas.IsHardwareAccelerated && WantsBackdrop
            && host.HasBackdrop && Width > 0 && Height > 0 && DrawLens(canvas));
    }

    private void SetActive(bool value)
    {
        if (active == value) return;
        active = value;
        if (activityNotificationQueued) return;
        activityNotification ??= new Java.Lang.Runnable(() =>
        {
            activityNotificationQueued = false;
            BackdropActivityChanged?.Invoke();
        });
        activityNotificationQueued = Post(activityNotification);
    }

    internal (float X, float Y) SceneOffset()
    {
        // The scene and overlays share an ancestor, so its insets and entrance transforms cancel.
        var commonParent = host.Parent;
        float x = host.GetX() - GetX(), y = host.GetY() - GetY();
        for (var parent = Parent; parent is View ancestor && parent != commonParent; parent = ancestor.Parent)
        {
            x += ancestor.ScrollX - ancestor.GetX();
            y += ancestor.ScrollY - ancestor.GetY();
        }
        return (x, y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private bool DrawLens(Canvas canvas)
    {
        try
        {
            var (x, y) = SceneOffset();
            if (!host.CoversLens(-x, -y, Width, Height)) return false;
            var node = lensNode ??= new RenderNode("Luma liquid lens");
            bool resized = effectWidth != Width || effectHeight != Height;
            float cornerRadius = ResolveCornerRadius(Width, Height);
            bool radiusChanged = MathF.Abs(cornerRadius - effectRadius) > .5f;
            if (resized) node.SetPosition(0, 0, Width, Height);
            if (resized || radiusChanged)
            {
                ApplyEffect(node);
                effectWidth = Width;
                effectHeight = Height;
                effectRadius = cornerRadius;
                if (radiusChanged && !outlineUpdateQueued)
                {
                    outlineUpdate ??= new Java.Lang.Runnable(() =>
                    {
                        outlineUpdateQueued = false;
                        InvalidateOutline();
                    });
                    outlineUpdateQueued = Post(outlineUpdate);
                }
            }
            long generation = host.BackdropGeneration;
            if (resized || !node.HasDisplayList || x != recordedX || y != recordedY || generation != recordedGeneration)
            {
                var recording = node.BeginRecording(Width, Height);
                bool drawn;
                try
                {
                    recording.Translate(x, y);
                    drawn = host.DrawBackdropNode(recording);
                }
                finally { node.EndRecording(); }
                if (!drawn)
                {
                    node.DiscardDisplayList();
                    return false;
                }
                recordedX = x;
                recordedY = y;
                recordedGeneration = generation;
            }
            canvas.DrawRenderNode(node);
            return true;
        }
        catch (Java.Lang.RuntimeException error)
        {
            global::Android.Util.Log.Warn("LumaLiquidGlass", $"Lens unavailable: {error.Message}");
            effectFailed = true;
            ReleaseLens();
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void ApplyEffect(RenderNode node)
    {
        float blurRadius = 3.2f * density;
        using var blur = RenderEffect.CreateBlurEffect(blurRadius, blurRadius, Shader.TileMode.Clamp!);
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !refractionFailed)
        {
            try
            {
                ApplyRefraction(node, blur);
                return;
            }
            catch (Java.Lang.RuntimeException error)
            {
                global::Android.Util.Log.Warn("LumaLiquidGlass", $"Refraction unavailable, using blur: {error.Message}");
                refractionFailed = true;
            }
        }
        node.SetRenderEffect(blur);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android33.0")]
    private void ApplyRefraction(RenderNode node, RenderEffect blur)
    {
        var shader = refractionShader ??= new RuntimeShader(RefractionShader);
        shader.SetFloatUniform("resolution", Width, Height);
        shader.SetFloatUniform("cornerRadius", ResolveCornerRadius(Width, Height));
        shader.SetFloatUniform("refractionPx", 18f * density);
        shader.SetFloatUniform("dispersionPx", 1.45f * density);
        using var refraction = RenderEffect.CreateRuntimeShaderEffect(shader, "content");
        using var chain = RenderEffect.CreateChainEffect(refraction, blur);
        node.SetRenderEffect(chain);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("android31.0")]
    private void ReleaseLens()
    {
        lensNode?.DiscardDisplayList();
        lensNode?.Dispose();
        lensNode = null;
        refractionShader?.Dispose();
        refractionShader = null;
        effectWidth = effectHeight = 0;
    }

    private sealed class LensOutline(LiquidGlassLensView lens) : ViewOutlineProvider
    {
        public override void GetOutline(View? view, Outline? outline)
        {
            if (view is null || outline is null) return;
            outline.SetRoundRect(0, 0, view.Width, view.Height, lens.ResolveCornerRadius(view.Width, view.Height));
        }
    }

    private const string RefractionShader = """
        uniform shader content;
        uniform float2 resolution;
        uniform float cornerRadius;
        uniform float refractionPx;
        uniform float dispersionPx;

        half4 main(float2 fragCoord) {
            float2 b = resolution * 0.5;
            float2 p = fragCoord - b;
            float2 q = abs(p) - b + cornerRadius;
            float d = length(max(q, float2(0.0))) + min(max(q.x, q.y), 0.0) - cornerRadius;
            float2 g = (q.x > 0.0 || q.y > 0.0)
                ? max(q, float2(0.0))
                : (q.x > q.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
            float2 n = sign(p) * (g / max(length(g), 0.001));
            float bevel = min(min(resolution.x, resolution.y) * 0.42, max(cornerRadius * 1.15, 16.0));
            float t = clamp(1.0 + d / bevel, 0.0, 1.0);
            float refract = pow(t, 2.1) * refractionPx;
            float dispersion = pow(t, 2.1) * dispersionPx;
            float2 zoomed = b + p / 1.03;
            float2 center = zoomed - n * refract;
            float2 low = float2(0.5), high = resolution - low;
            half gChannel = content.eval(clamp(center, low, high)).g;
            half r = content.eval(clamp(center - n * dispersion, low, high)).r;
            half bChannel = content.eval(clamp(center + n * dispersion, low, high)).b;
            half3 rgb = half3(r, gChannel, bChannel);
            half luma = dot(rgb, half3(0.2126, 0.7152, 0.0722));
            rgb = clamp(mix(half3(luma), rgb, 1.28), half3(0.0), half3(1.0));
            rgb = clamp(rgb + half3(0.06, 0.08, 0.10) * half(pow(t, 3.0)), half3(0.0), half3(1.0));
            return half4(rgb, 1.0);
        }
        """;
}
