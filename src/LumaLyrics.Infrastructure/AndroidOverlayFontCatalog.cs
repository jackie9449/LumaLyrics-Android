namespace LumaLyrics.Infrastructure;

public sealed record OverlayFontSpec(string Id, string Name, IReadOnlyList<string> Languages, IReadOnlyList<string> Scripts,
    int? FixedWeight = null, string? AssetPath = null);

public static class AndroidOverlayFontCatalog
{
    private static readonly IReadOnlyList<string> WesternScripts = Array.AsReadOnly(new[] { "Latn", "Cyrl", "Grek" });
    private static readonly IReadOnlyList<string> LatinScript = Array.AsReadOnly(new[] { "Latn" });
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> DisplayAndMonoFonts = new(IdComparer)
        { "casual", "cursive", "Carrois Gothic SC", "serif-monospace", "monospace" };

    public static IReadOnlyList<OverlayFontSpec> BuiltIn { get; } = Array.AsReadOnly<OverlayFontSpec>(
    [
        new("", "系统默认", [], []),
        .. Cjk("zh-Hans", "SC", "简体中文", "简体"),
        .. Cjk("zh-Hant", "TC", "繁体中文", "繁体"),
        .. Cjk("ja", "JP", "日文", "日文"),
        .. Cjk("ko", "KR", "韩文", "韩文"),
        new("sans-serif", "无衬线标准", [], WesternScripts),
        new("sans-serif-thin", "无衬线极细", [], WesternScripts, FixedWeight: 100),
        new("sans-serif-light", "无衬线纤细", [], WesternScripts, FixedWeight: 300),
        new("sans-serif-medium", "无衬线中等", [], WesternScripts, FixedWeight: 500),
        new("sans-serif-black", "无衬线粗黑", [], WesternScripts, FixedWeight: 900),
        new("sans-serif-condensed", "窄体无衬线", [], WesternScripts),
        new("sans-serif-condensed-light", "窄体纤细", [], WesternScripts, FixedWeight: 300),
        new("serif", "衬线体", [], WesternScripts),
        new("Noto Sans", "Noto Sans · 多语无衬线", [], WesternScripts, AssetPath: "Fonts/NotoSans-Regular.ttf"),
        new("Noto Serif", "Noto Serif · 多语衬线", [], WesternScripts),
        new("Source Sans Pro", "Source Sans Pro", [], WesternScripts),
        new("monospace", "等宽体", [], LatinScript),
        new("serif-monospace", "衬线等宽", [], LatinScript),
        new("casual", "手写随性", [], LatinScript),
        new("cursive", "英文花体", [], LatinScript),
        new("Carrois Gothic SC", "Carrois Gothic SC · 小型大写", [], LatinScript),
        new("Noto Sans Arabic", "Noto Sans Arabic · 现代无衬线", ["ar"], [], AssetPath: "Fonts/NotoSansArabic-Regular.ttf"),
        new("Noto Naskh Arabic", "Noto Naskh Arabic · 传统纳斯赫", ["ar"], []),
        new("Noto Naskh Arabic UI", "Noto Naskh Arabic UI · 紧凑体", ["ar"], []),
        new("Noto Naskh Arabic Bold", "Noto Naskh Arabic · 粗体", ["ar"], [], FixedWeight: 700),
        new("Noto Sans Hebrew", "Noto Sans Hebrew · 无衬线", ["he"], []),
        new("Noto Sans Hebrew Bold", "Noto Sans Hebrew · 粗体", ["he"], [], FixedWeight: 700),
        new("Noto Serif Hebrew", "Noto Serif Hebrew · 衬线体", ["he"], []),
        new("Noto Serif Hebrew Bold", "Noto Serif Hebrew · 粗衬线", ["he"], [], FixedWeight: 700),
        new("Noto Sans Devanagari", "Noto Sans Devanagari · 无衬线", ["hi"], []),
        new("Noto Sans Devanagari Light", "Noto Sans Devanagari · 纤细", ["hi"], [], FixedWeight: 300),
        new("Noto Sans Devanagari UI", "Noto Sans Devanagari UI · 紧凑体", ["hi"], []),
        new("Noto Serif Devanagari", "Noto Serif Devanagari · 衬线体", ["hi"], []),
        new("Noto Sans Thai", "Noto Sans Thai · 无衬线", ["th"], []),
        new("Noto Sans Thai UI", "Noto Sans Thai UI · 紧凑体", ["th"], []),
        new("Noto Sans Thai Bold", "Noto Sans Thai · 粗体", ["th"], [], FixedWeight: 700),
        new("Noto Serif Thai", "Noto Serif Thai · 衬线体", ["th"], []),
        new("Noto Sans Bengali", "Noto Sans Bengali · 无衬线", ["bn"], []),
        new("Noto Sans Bengali Light", "Noto Sans Bengali · 纤细", ["bn"], [], FixedWeight: 300),
        new("Noto Sans Bengali UI", "Noto Sans Bengali UI · 紧凑体", ["bn"], []),
        new("Noto Serif Bengali", "Noto Serif Bengali · 衬线体", ["bn"], []),
        new("Noto Sans Tamil", "Noto Sans Tamil · 无衬线", ["ta"], []),
        new("Noto Sans Tamil Light", "Noto Sans Tamil · 纤细", ["ta"], [], FixedWeight: 300),
        new("Noto Sans Tamil UI", "Noto Sans Tamil UI · 紧凑体", ["ta"], []),
        new("Noto Serif Tamil", "Noto Serif Tamil · 衬线体", ["ta"], [])
    ]);

    private static readonly IReadOnlyDictionary<string, OverlayFontSpec> ById = BuiltIn.ToDictionary(font => font.Id, IdComparer);

    public static OverlayFontSpec? FindBuiltIn(string? id)
    {
        if (id is null) return null;
        if (IdComparer.Equals(id, "sans-serif-smallcaps")) id = "Carrois Gothic SC";
        return ById.GetValueOrDefault(id);
    }

    public static IReadOnlyList<OverlayFontSpec> FilterForLanguage(string? languageTag, IEnumerable<string> importedIds,
        IEnumerable<string> vendorIds, Func<string, string, bool>? coversLanguage = null, string? currentSelectedId = null)
    {
        var language = languageTag is null ? null : LyricFontLanguages.Get(languageTag);
        var options = new List<OverlayFontSpec>();
        var seen = new HashSet<string>(IdComparer);
        foreach (var font in BuiltIn)
            if (language is null || font.Id.Length == 0 ||
                (font.Languages.Contains(language.Tag) || font.Scripts.Contains(language.Script)) &&
                (!DisplayAndMonoFonts.Contains(font.Id) || coversLanguage?.Invoke(font.Id, language.Tag) != false))
                Add(font);

        foreach (string id in importedIds)
            if (FindBuiltIn(id) is null && !seen.Contains(id) && (language is null || IdComparer.Equals(id, currentSelectedId) ||
                coversLanguage?.Invoke(id, language.Tag) != false))
                Add(External(id));

        foreach (string id in vendorIds)
            if (FindBuiltIn(id) is null && !seen.Contains(id) && (language is null ||
                (coversLanguage?.Invoke(id, language.Tag) ?? (language.Tag is "zh-Hans" or "zh-Hant"))))
                Add(External(id));

        if (language is not null && !string.IsNullOrEmpty(currentSelectedId) && !seen.Contains(currentSelectedId))
            Add(FindBuiltIn(currentSelectedId) is { } saved ? saved with { Id = currentSelectedId } : External(currentSelectedId));
        return options;

        void Add(OverlayFontSpec font)
        {
            if (seen.Add(font.Id)) options.Add(font);
        }
    }

    private static OverlayFontSpec External(string id) => new(id, id, [], []);

    private static OverlayFontSpec[] Cjk(string tag, string region, string name, string shortName) =>
    [
        new($"Noto Sans CJK {region}", $"思源黑体 · {name}", [tag], []),
        new($"Noto Sans CJK {region} Light", $"思源黑体 · 纤细（{shortName}）", [tag], [], FixedWeight: 250),
        new($"Noto Sans CJK {region} Black", $"思源黑体 · 粗黑（{shortName}）", [tag], [], FixedWeight: 850),
        new($"Noto Serif CJK {region}", $"思源宋体 · {name}", [tag], [])
    ];
}
