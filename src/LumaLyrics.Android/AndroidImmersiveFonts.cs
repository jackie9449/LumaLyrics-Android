using System.Runtime.CompilerServices;
using Android.Graphics;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial record AndroidSettings
{
    public ImmersiveFontSettings ImmersiveFont { get; init; } = new();
}

public sealed record ImmersiveFontSettings(string Source = "custom", string Weight = "SemiBold")
{
    public LanguageFontPreferences Languages { get; init; } = new();
}

internal static class AndroidAppThemeTypography
{
    internal static (string Family, string Weight) Title(string themeId) =>
        (themeId == "paper" ? "serif" : "", themeId == "bauhaus" ? "Black" : "Bold");

    internal static Typeface TitleTypeface(string themeId)
    {
        var (family, weight) = Title(themeId);
        var face = family == "serif" ? Typeface.Serif : Typeface.Default;
        return (weight == "Black" ? Typeface.Create(face, 900, false) : Typeface.Create(face, TypefaceStyle.Bold))
            ?? Typeface.Default!;
    }
}

internal static class AndroidImmersiveFonts
{
    internal const string Custom = "custom", AppPrefix = "app:", OverlayPrefix = "overlay:";

    internal static string SourceName(string? source) => source switch
    {
        string id when id.StartsWith(AppPrefix, StringComparison.Ordinal) &&
            AppThemes.All.FirstOrDefault(theme => theme.Id == id[AppPrefix.Length..]) is { } app =>
            $"主界面主题 · {app.Name}",
        string id when id.StartsWith(OverlayPrefix, StringComparison.Ordinal) &&
            OverlayThemes.All.Any(theme => theme.Name == id[OverlayPrefix.Length..]) =>
            $"悬浮歌词主题 · {id[OverlayPrefix.Length..]}",
        _ => "独立设置"
    };

    internal sealed record Typography(OverlayAppearance Appearance, int SizeSp, bool FollowsSize, string? AppThemeId = null);
    private static readonly ConditionalWeakTable<AndroidSettings, Typography> Cache = new();

    internal static Typography Resolve(AndroidSettings settings) => Cache.GetValue(settings, ResolveCore);

    private static Typography ResolveCore(AndroidSettings settings)
    {
        var preference = settings.ImmersiveFont ?? new();
        var source = preference.Source;
        var standard = new OverlayAppearance { Font = "", FontLanguage = LyricFontLanguages.SystemLanguage };
        if (source?.StartsWith(OverlayPrefix, StringComparison.Ordinal) == true &&
            OverlayThemes.All.FirstOrDefault(theme => theme.Name == source[OverlayPrefix.Length..]) is { } overlay)
        {
            var profile = settings.OverlayAppearance.Preset == overlay.Name ? settings.OverlayAppearance :
                settings.OverlayThemeProfiles?.GetValueOrDefault(overlay.Name) ?? overlay.Appearance;
            profile = AndroidAppRuntime.NormalizeOverlayAppearance(profile);
            // Borrow typography only. The immersive scene keeps its own layout, colors, and materials.
            return new(standard with { Font = profile.Font, FontLanguage = profile.FontLanguage,
                LanguageFonts = profile.LanguageFonts, Weight = profile.Weight }, (int)Math.Round(profile.FontSize), true);
        }

        if (source?.StartsWith(AppPrefix, StringComparison.Ordinal) == true &&
            AppThemes.All.FirstOrDefault(theme => theme.Id == source[AppPrefix.Length..]) is { } app)
        {
            // Application themes define title typography, not editable language profiles.
            var title = AndroidAppThemeTypography.Title(app.Id);
            return new(standard with { Font = title.Family, Weight = title.Weight },
                settings.ImmersiveFontSizeSp, false, app.Id);
        }

        var fonts = preference.Languages ?? new();
        string language = standard.FontLanguage;
        return new(standard with { Font = fonts.Fonts?.GetValueOrDefault(language) ?? "",
            LanguageFonts = fonts.Normalize(language),
            Weight = preference.Weight is "Normal" or "Medium" or "SemiBold" or "Bold" ? preference.Weight : "SemiBold" },
            settings.ImmersiveFontSizeSp, false);
    }
}
