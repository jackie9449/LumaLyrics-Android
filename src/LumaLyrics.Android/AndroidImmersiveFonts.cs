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
    public string? UniversalFamily { get; init; }
    public LanguageFontPreferences Languages { get; init; } = new();
}

internal static class AndroidAppThemeTypography
{
    internal static (string Family, string Weight) Title(string themeId) =>
        (themeId == "paper" ? "serif" : "sans-serif", themeId == "bauhaus" ? "Black" : "Bold");

    internal static Typeface TitleTypeface(string themeId)
    {
        var (family, weight) = Title(themeId);
        return CreateTypeface(family, weight);
    }

    internal static Typeface CreateTypeface(string family, string weight)
    {
        var face = family == "serif" ? Typeface.Serif : Typeface.Default;
        int number = weight switch { "Medium" => 500, "SemiBold" => 600, "Bold" => 700, "Black" => 900, _ => 400 };
        return Typeface.Create(face, number, false) ?? Typeface.Default!;
    }
}

internal static class AndroidImmersiveFonts
{
    internal const string Custom = "custom", AppPrefix = "app:", OverlayPrefix = "overlay:";

    internal const int MinimumSize = 22, MaximumSize = 52;

    internal sealed record Typography(OverlayAppearance Appearance, int SizeSp, string? UniversalFamily)
    {
        internal string FontId(string tag) =>
            UniversalFamily is { } family && !HasOverride(tag) ? family : AndroidOverlayFonts.EffectiveFontId(Appearance, tag);

        internal Typeface TypefaceFor(string tag, string dataRoot) =>
            AndroidOverlayFonts.ResolveTypeface(FontId(tag), Appearance.Weight, dataRoot);

        private bool HasOverride(string tag)
        {
            var language = LyricFontLanguages.Get(tag).Tag;
            return language == Appearance.FontLanguage ? Appearance.Font.Length > 0 :
                Appearance.LanguageFonts.Fonts.ContainsKey(language) ||
                (language == "zh-Hant" && (Appearance.FontLanguage == "zh-Hans" && Appearance.Font.Length > 0 ||
                    Appearance.LanguageFonts.Fonts.ContainsKey("zh-Hans")));
        }
    }

    private static readonly ConditionalWeakTable<AndroidSettings, Typography> Cache = new();

    internal static Typography Resolve(AndroidSettings settings) => Cache.GetValue(settings, ResolveCore);

    private static Typography ResolveCore(AndroidSettings settings)
    {
        var preference = settings.ImmersiveFont ?? new();
        string language = LyricFontLanguages.SystemLanguage;
        var fonts = preference.Languages ?? new();
        var appearance = new OverlayAppearance
        {
            FontLanguage = language, Font = fonts.Fonts?.GetValueOrDefault(language) ?? "",
            LanguageFonts = fonts.Normalize(language),
            Weight = preference.Weight is "Normal" or "Medium" or "SemiBold" or "Bold" or "Black"
                ? preference.Weight : "SemiBold"
        };
        // v1.3.26 stored the explicit system family as an empty ID. Canonicalize it
        // alongside new manual picks and title copies before resolving any typeface.
        string? family = preference.UniversalFamily == "" ? "sans-serif" : preference.UniversalFamily;
        return new(appearance, Math.Clamp(settings.ImmersiveFontSizeSp, MinimumSize, MaximumSize), family);
    }

    internal static AndroidSettings CopyTheme(AndroidSettings settings, string? source)
    {
        if (source?.StartsWith(OverlayPrefix, StringComparison.Ordinal) == true &&
            OverlayThemes.All.FirstOrDefault(theme => theme.Name == source[OverlayPrefix.Length..]) is { } overlay)
        {
            var profile = settings.OverlayAppearance.Preset == overlay.Name ? settings.OverlayAppearance :
                settings.OverlayThemeProfiles?.GetValueOrDefault(overlay.Name) ?? overlay.Appearance;
            profile = AndroidAppRuntime.NormalizeOverlayAppearance(profile);
            var fonts = profile.LanguageFonts;
            // A copied overlay default becomes a visible per-language pick, just as
            // if that language and face had been selected in the immersive editor.
            if (LanguageFontPreferences.ValidFamily(profile.Font))
                fonts = fonts.Set(profile.FontLanguage, profile.Font);
            return settings with
            {
                ImmersiveFont = new(Custom, profile.Weight) { Languages = fonts },
                ImmersiveFontSizeSp = Math.Clamp((int)Math.Round(profile.FontSize), MinimumSize, MaximumSize)
            };
        }

        if (source?.StartsWith(AppPrefix, StringComparison.Ordinal) == true &&
            AppThemes.All.FirstOrDefault(theme => theme.Id == source[AppPrefix.Length..]) is { } app)
        {
            // Application themes define title typography, not an immersive text size.
            var title = AndroidAppThemeTypography.Title(app.Id);
            return settings with { ImmersiveFont = new(Custom, title.Weight) { UniversalFamily = title.Family } };
        }

        return settings;
    }

    internal static AndroidSettings DetachLegacyTheme(AndroidSettings settings)
    {
        var font = settings.ImmersiveFont;
        if (font is null || font.Source == Custom) return settings;

        // Capture the linked theme as it stood on first launch after the upgrade, then write detached settings.
        var copied = CopyTheme(settings, font.Source);
        return ReferenceEquals(copied, settings)
            ? settings with { ImmersiveFont = font with { Source = Custom } }
            : copied;
    }
}
