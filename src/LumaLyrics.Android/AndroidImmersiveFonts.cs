using System.Runtime.CompilerServices;
using Android.Graphics;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial record AndroidSettings
{
    public ImmersiveFontSettings ImmersiveFont { get; init; } = new();
    public Dictionary<string, ImmersiveFontSettings> ImmersiveFontProfiles { get; init; } = [];
}

internal static class AndroidAppThemeTypography
{
    internal static (string Family, string Weight) Title(string themeId) =>
        ImmersiveFontProfiles.AppThemeTitleTypography(themeId);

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
    internal const string Custom = ImmersiveFontProfiles.Custom, AppPrefix = ImmersiveFontProfiles.AppPrefix,
        OverlayPrefix = ImmersiveFontProfiles.OverlayPrefix, ImmersivePrefix = ImmersiveFontProfiles.ImmersivePrefix;
    internal const int MinimumSize = ImmersiveFontProfiles.MinimumSize, MaximumSize = ImmersiveFontProfiles.MaximumSize,
        DefaultSize = ImmersiveFontProfiles.DefaultSize;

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

    internal static Typography Resolve(AndroidSettings settings) => Cache.GetValue(settings, s => Resolve(s, s.UiTheme));

    internal static Typography Resolve(AndroidSettings settings, string? themeId)
    {
        var preference = GetProfile(settings, themeId);
        string language = LyricFontLanguages.SystemLanguage;
        var fonts = preference.Languages;
        var appearance = new OverlayAppearance
        {
            FontLanguage = language, Font = fonts.Fonts.GetValueOrDefault(language) ?? "",
            LanguageFonts = fonts.Normalize(language), Weight = preference.Weight
        };
        return new(appearance, preference.SizeSp ?? DefaultSize, preference.UniversalFamily);
    }

    internal static ImmersiveFontSettings GetProfile(AndroidSettings settings, string? themeId = null) =>
        ImmersiveFontProfiles.Get(settings.ImmersiveFontProfiles, settings.UiTheme, themeId, settings.ImmersiveFont, settings.ImmersiveFontSizeSp);

    internal static bool IsCustomized(AndroidSettings settings, string? themeId = null) =>
        GetProfile(settings, themeId) != ImmersiveFontProfiles.DefaultProfile;

    private static AndroidSettings Apply(AndroidSettings settings, Dictionary<string, ImmersiveFontSettings> profiles,
        ImmersiveFontSettings active) => settings with
    {
        ImmersiveFontProfiles = profiles, ImmersiveFont = active, ImmersiveFontSizeSp = active.SizeSp ?? DefaultSize
    };

    internal static AndroidSettings UpdateProfile(AndroidSettings settings, string? themeId,
        Func<ImmersiveFontSettings, ImmersiveFontSettings> update)
    {
        var result = ImmersiveFontProfiles.Set(settings.ImmersiveFontProfiles, settings.UiTheme, themeId,
            update(GetProfile(settings, themeId)), settings.ImmersiveFont, settings.ImmersiveFontSizeSp);
        return Apply(settings, result.Profiles, result.ActiveProfile);
    }

    internal static AndroidSettings ResetProfile(AndroidSettings settings, string? themeId) =>
        UpdateProfile(settings, themeId, _ => ImmersiveFontProfiles.DefaultProfile);

    internal static AndroidSettings ChangeFontSize(AndroidSettings settings, int delta, string? themeId = null) =>
        UpdateProfile(settings, themeId, p => p with { SizeSp = (int)Math.Clamp((long)(p.SizeSp ?? DefaultSize) + delta, MinimumSize, MaximumSize) });

    private static OverlayAppearance? ResolveOverlay(AndroidSettings settings, string name)
    {
        var overlay = OverlayThemes.All.FirstOrDefault(theme => theme.Name == name);
        if (overlay is null) return null;
        var profile = settings.OverlayAppearance.Preset == name ? settings.OverlayAppearance :
            settings.OverlayThemeProfiles?.GetValueOrDefault(name) ?? overlay.Appearance;
        return AndroidAppRuntime.NormalizeOverlayAppearance(profile);
    }

    internal static AndroidSettings CopyTheme(AndroidSettings settings, string? source, string? targetThemeId = null)
    {
        var result = ImmersiveFontProfiles.CopyFromSource(settings.ImmersiveFontProfiles, settings.UiTheme, targetThemeId,
            source, settings.ImmersiveFont, settings.ImmersiveFontSizeSp, name => ResolveOverlay(settings, name));
        return result.Applied ? Apply(settings, result.Profiles, result.ActiveProfile) : settings;
    }

    internal static AndroidSettings Initialize(AndroidSettings settings)
    {
        var result = ImmersiveFontProfiles.Initialize(settings.ImmersiveFontProfiles, settings.UiTheme,
            settings.ImmersiveFont, settings.ImmersiveFontSizeSp, name => ResolveOverlay(settings, name));
        return result.Changed ? Apply(settings, result.Profiles, result.ActiveProfile) : settings;
    }

    internal static AndroidSettings SyncUiTheme(AndroidSettings previous, AndroidSettings next)
    {
        if (ImmersiveFontProfiles.CanonicalThemeId(previous.UiTheme) == ImmersiveFontProfiles.CanonicalThemeId(next.UiTheme)) return next;
        var result = ImmersiveFontProfiles.SwitchActiveTheme(previous.ImmersiveFontProfiles, previous.UiTheme,
            previous.ImmersiveFont, previous.ImmersiveFontSizeSp, next.ImmersiveFontProfiles, next.UiTheme);
        return Apply(next, result.Profiles, result.ActiveProfile);
    }
}
