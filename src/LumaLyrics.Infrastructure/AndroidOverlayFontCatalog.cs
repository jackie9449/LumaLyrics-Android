namespace LumaLyrics.Infrastructure;

public sealed record OverlayFontSpec(string Id, string Name, IReadOnlyList<string> Languages, IReadOnlyList<string> Scripts,
    int? FixedWeight = null, string? AssetPath = null);

public sealed record DownloadableFontSpec(string Id, string Name, string StyleTag, IReadOnlyList<string> Languages,
    string FileName, string RepoPath, long ApproxBytes);

public static class AndroidOverlayFontCatalog
{
    private static readonly IReadOnlyList<string> WesternScripts = Array.AsReadOnly(new[] { "Latn", "Cyrl", "Grek" });
    private static readonly IReadOnlyList<string> LatinScript = Array.AsReadOnly(new[] { "Latn" });
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> DisplayAndMonoFonts = new(IdComparer)
        { "casual", "cursive", "Carrois Gothic SC", "serif-monospace", "monospace", "Caveat" };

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
        new("Oswald", "Oswald · 窄体标题", [], ["Latn", "Cyrl"], AssetPath: "Fonts/Oswald-VF.ttf"),
        new("JetBrains Mono", "JetBrains Mono · 现代等宽", [], WesternScripts, AssetPath: "Fonts/JetBrainsMono-VF.ttf"),
        new("Comfortaa", "Comfortaa · 圆润几何", [], WesternScripts, AssetPath: "Fonts/Comfortaa-VF.ttf"),
        new("Lora", "Lora · 优雅衬线", [], ["Latn", "Cyrl"], AssetPath: "Fonts/Lora-VF.ttf"),
        new("Playfair Display", "Playfair Display · 古典衬线", [], ["Latn", "Cyrl"], AssetPath: "Fonts/PlayfairDisplay-VF.ttf"),
        new("Caveat", "Caveat · 手写体", [], ["Latn", "Cyrl"], AssetPath: "Fonts/Caveat-VF.ttf"),
        new("Noto Sans Arabic", "Noto Sans Arabic · 现代无衬线", ["ar"], [], AssetPath: "Fonts/NotoSansArabic-Regular.ttf"),
        new("Noto Naskh Arabic", "Noto Naskh Arabic · 传统纳斯赫", ["ar"], []),
        new("Noto Naskh Arabic UI", "Noto Naskh Arabic UI · 紧凑体", ["ar"], []),
        new("Noto Naskh Arabic Bold", "Noto Naskh Arabic · 粗体", ["ar"], [], FixedWeight: 700),
        new("Tajawal", "Tajawal", ["ar"], [], AssetPath: "Fonts/Tajawal-Regular.ttf"),
        new("Reem Kufi", "Reem Kufi", ["ar"], [], AssetPath: "Fonts/ReemKufi-VF.ttf"),
        new("Marhey", "Marhey", ["ar"], [], AssetPath: "Fonts/Marhey-VF.ttf"),
        new("Lateef", "Lateef", ["ar"], [], AssetPath: "Fonts/Lateef-Regular.ttf"),
        new("Readex Pro", "Readex Pro", ["ar"], [], AssetPath: "Fonts/ReadexPro-VF.ttf"),
        new("Amiri", "Amiri", ["ar"], [], AssetPath: "Fonts/Amiri-Regular.ttf"),
        new("Noto Sans Hebrew", "Noto Sans Hebrew · 无衬线", ["he"], [], AssetPath: "Fonts/NotoSansHebrew-Regular.ttf"),
        new("Noto Sans Hebrew Bold", "Noto Sans Hebrew · 粗体", ["he"], [], FixedWeight: 700),
        new("Noto Serif Hebrew", "Noto Serif Hebrew · 衬线体", ["he"], []),
        new("Noto Serif Hebrew Bold", "Noto Serif Hebrew · 粗衬线", ["he"], [], FixedWeight: 700),
        new("Suez One", "Suez One", ["he"], [], AssetPath: "Fonts/SuezOne-Regular.ttf"),
        new("Secular One", "Secular One", ["he"], [], AssetPath: "Fonts/SecularOne-Regular.ttf"),
        new("Assistant", "Assistant", ["he"], [], AssetPath: "Fonts/Assistant-VF.ttf"),
        new("Heebo", "Heebo", ["he"], [], AssetPath: "Fonts/Heebo-VF.ttf"),
        new("David Libre", "David Libre", ["he"], [], AssetPath: "Fonts/DavidLibre-Regular.ttf"),
        new("Frank Ruhl Libre", "Frank Ruhl Libre", ["he"], [], AssetPath: "Fonts/FrankRuhlLibre-VF.ttf"),
        new("Noto Sans Devanagari", "Noto Sans Devanagari · 无衬线", ["hi"], [], AssetPath: "Fonts/NotoSansDevanagari-Regular.ttf"),
        new("Noto Sans Devanagari Light", "Noto Sans Devanagari · 纤细", ["hi"], [], FixedWeight: 300),
        new("Noto Sans Devanagari UI", "Noto Sans Devanagari UI · 紧凑体", ["hi"], []),
        new("Noto Serif Devanagari", "Noto Serif Devanagari · 衬线体", ["hi"], []),
        new("Yatra One", "Yatra One", ["hi"], [], AssetPath: "Fonts/YatraOne-Regular.ttf"),
        new("Teko", "Teko", ["hi"], [], AssetPath: "Fonts/Teko-VF.ttf"),
        new("Hind", "Hind", ["hi"], [], AssetPath: "Fonts/Hind-Regular.ttf"),
        new("Rozha One", "Rozha One", ["hi"], [], AssetPath: "Fonts/RozhaOne-Regular.ttf"),
        new("Karma", "Karma", ["hi"], [], AssetPath: "Fonts/Karma-Regular.ttf"),
        new("Kalam", "Kalam", ["hi"], [], AssetPath: "Fonts/Kalam-Regular.ttf"),
        new("Noto Sans Thai", "Noto Sans Thai · 无衬线", ["th"], [], AssetPath: "Fonts/NotoSansThai-Regular.ttf"),
        new("Noto Sans Thai UI", "Noto Sans Thai UI · 紧凑体", ["th"], []),
        new("Noto Sans Thai Bold", "Noto Sans Thai · 粗体", ["th"], [], FixedWeight: 700),
        new("Noto Serif Thai", "Noto Serif Thai · 衬线体", ["th"], []),
        new("Chakra Petch", "Chakra Petch", ["th"], [], AssetPath: "Fonts/ChakraPetch-Regular.ttf"),
        new("Sarabun", "Sarabun", ["th"], [], AssetPath: "Fonts/Sarabun-Regular.ttf"),
        new("Mali", "Mali", ["th"], [], AssetPath: "Fonts/Mali-Regular.ttf"),
        new("Charm", "Charm", ["th"], [], AssetPath: "Fonts/Charm-Regular.ttf"),
        new("Prompt", "Prompt", ["th"], [], AssetPath: "Fonts/Prompt-Regular.ttf"),
        new("Kanit", "Kanit", ["th"], [], AssetPath: "Fonts/Kanit-Regular.ttf"),
        new("Noto Sans Bengali", "Noto Sans Bengali · 无衬线", ["bn"], [], AssetPath: "Fonts/NotoSansBengali-Regular.ttf"),
        new("Noto Sans Bengali Light", "Noto Sans Bengali · 纤细", ["bn"], [], FixedWeight: 300),
        new("Noto Sans Bengali UI", "Noto Sans Bengali UI · 紧凑体", ["bn"], []),
        new("Noto Serif Bengali", "Noto Serif Bengali · 衬线体", ["bn"], []),
        new("Mina", "Mina", ["bn"], [], AssetPath: "Fonts/Mina-Regular.ttf"),
        new("Galada", "Galada", ["bn"], [], AssetPath: "Fonts/Galada-Regular.ttf"),
        new("Atma", "Atma", ["bn"], [], AssetPath: "Fonts/Atma-Regular.ttf"),
        new("Hind Siliguri", "Hind Siliguri", ["bn"], [], AssetPath: "Fonts/HindSiliguri-Regular.ttf"),
        new("Tiro Bangla", "Tiro Bangla", ["bn"], [], AssetPath: "Fonts/TiroBangla-Regular.ttf"),
        new("Baloo Da 2", "Baloo Da 2", ["bn"], [], AssetPath: "Fonts/BalooDa2-VF.ttf"),
        new("Noto Sans Tamil", "Noto Sans Tamil · 无衬线", ["ta"], [], AssetPath: "Fonts/NotoSansTamil-Regular.ttf"),
        new("Noto Sans Tamil Light", "Noto Sans Tamil · 纤细", ["ta"], [], FixedWeight: 300),
        new("Noto Sans Tamil UI", "Noto Sans Tamil UI · 紧凑体", ["ta"], []),
        new("Noto Serif Tamil", "Noto Serif Tamil · 衬线体", ["ta"], []),
        new("Kavivanar", "Kavivanar", ["ta"], [], AssetPath: "Fonts/Kavivanar-Regular.ttf"),
        new("Hind Madurai", "Hind Madurai", ["ta"], [], AssetPath: "Fonts/HindMadurai-Regular.ttf"),
        new("Catamaran", "Catamaran", ["ta"], [], AssetPath: "Fonts/Catamaran-VF.ttf"),
        new("Tiro Tamil", "Tiro Tamil", ["ta"], [], AssetPath: "Fonts/TiroTamil-Regular.ttf"),
        new("Mukta Malar", "Mukta Malar", ["ta"], [], AssetPath: "Fonts/MuktaMalar-Regular.ttf"),
        new("Baloo Thambi 2", "Baloo Thambi 2", ["ta"], [], AssetPath: "Fonts/BalooThambi2-VF.ttf"),
    ]);

    public static IReadOnlyList<DownloadableFontSpec> Downloadable { get; } = Array.AsReadOnly<DownloadableFontSpec>(
    [
        new("ZCOOL KuaiLe", "站酷快乐体", "圆润趣味", ["zh-Hans"],
            "ZCOOLKuaiLe-Regular.ttf", "ofl/zcoolkuaile/ZCOOLKuaiLe-Regular.ttf", 1_515_000),
        new("Zhi Mang Xing", "芝麻行书", "灵动行书", ["zh-Hans"],
            "ZhiMangXing-Regular.ttf", "ofl/zhimangxing/ZhiMangXing-Regular.ttf", 4_063_500),
        new("Liu Jian Mao Cao", "流江毛草", "毛笔草书", ["zh-Hans"],
            "LiuJianMaoCao-Regular.ttf", "ofl/liujianmaocao/LiuJianMaoCao-Regular.ttf", 4_951_700),
        new("Long Cang", "龙藏体", "手写行楷", ["zh-Hans"],
            "LongCang-Regular.ttf", "ofl/longcang/LongCang-Regular.ttf", 5_162_500),
        new("Ma Shan Zheng", "马善政楷书", "豪迈楷书", ["zh-Hans"],
            "MaShanZheng-Regular.ttf", "ofl/mashanzheng/MaShanZheng-Regular.ttf", 5_857_900),
        new("ZCOOL XiaoWei", "站酷小薇体", "优雅衬线", ["zh-Hans"],
            "ZCOOLXiaoWei-Regular.ttf", "ofl/zcoolxiaowei/ZCOOLXiaoWei-Regular.ttf", 6_313_800),
        new("Huninn", "粉圓體", "圓潤手寫", ["zh-Hant"],
            "Huninn-Regular.ttf", "ofl/huninn/Huninn-Regular.ttf", 4_684_000),
        new("Chocolate Classical Sans", "台北黑體古典", "典雅黑體", ["zh-Hant"],
            "ChocolateClassicalSans-Regular.ttf", "ofl/chocolateclassicalsans/ChocolateClassicalSans-Regular.ttf", 12_183_000),
        new("LXGW WenKai TC", "霞鶩文楷 繁體", "溫潤楷體", ["zh-Hant"],
            "LXGWWenKaiTC-Regular.ttf", "ofl/lxgwwenkaitc/LXGWWenKaiTC-Regular.ttf", 13_110_500),
        new("Dela Gothic One", "Dela Gothic", "極太ゴシック", ["ja"],
            "DelaGothicOne-Regular.ttf", "ofl/delagothicone/DelaGothicOne-Regular.ttf", 2_508_800),
        new("Zen Maru Gothic", "Zen 丸ゴシック", "やわらか丸文字", ["ja"],
            "ZenMaruGothic-Regular.ttf", "ofl/zenmarugothic/ZenMaruGothic-Regular.ttf", 3_832_700),
        new("Yomogi", "よもぎ", "手書きペン字", ["ja"],
            "Yomogi-Regular.ttf", "ofl/yomogi/Yomogi-Regular.ttf", 4_045_900),
        new("Kaisei Decol", "解星デコール", "装飾明朝", ["ja"],
            "KaiseiDecol-Regular.ttf", "ofl/kaiseidecol/KaiseiDecol-Regular.ttf", 4_503_100),
        new("Kiwi Maru", "キウイ丸", "丸み明朝", ["ja"],
            "KiwiMaru-Regular.ttf", "ofl/kiwimaru/KiwiMaru-Regular.ttf", 5_065_500),
        new("Shippori Mincho", "しっぽり明朝", "クラシック明朝", ["ja"],
            "ShipporiMincho-Regular.ttf", "ofl/shipporimincho/ShipporiMincho-Regular.ttf", 8_677_300),
        new("Do Hyeon", "도현체", "레트로 타이틀", ["ko"],
            "DoHyeon-Regular.ttf", "ofl/dohyeon/DoHyeon-Regular.ttf", 879_700),
        new("Black Han Sans", "검은고딕", "극태 고딕", ["ko"],
            "BlackHanSans-Regular.ttf", "ofl/blackhansans/BlackHanSans-Regular.ttf", 998_400),
        new("Song Myung", "송명체", "전통 명조", ["ko"],
            "SongMyung-Regular.ttf", "ofl/songmyung/SongMyung-Regular.ttf", 2_035_300),
        new("Jua", "주아체", "손글씨 둥근체", ["ko"],
            "Jua-Regular.ttf", "ofl/jua/Jua-Regular.ttf", 2_119_400),
        new("Nanum Myeongjo", "나눔명조", "단정한 명조", ["ko"],
            "NanumMyeongjo-Regular.ttf", "ofl/nanummyeongjo/NanumMyeongjo-Regular.ttf", 3_058_400),
        new("Gaegu", "개구체", "귀엽고 편안한 손글씨", ["ko"],
            "Gaegu-Regular.ttf", "ofl/gaegu/Gaegu-Regular.ttf", 3_165_800),
    ]);

    private static readonly IReadOnlyDictionary<string, DownloadableFontSpec> DownloadableById =
        Downloadable.ToDictionary(font => font.Id, IdComparer);

    public static DownloadableFontSpec? FindDownloadable(string? id) =>
        id is null ? null : DownloadableById.GetValueOrDefault(id);

    public static IReadOnlyList<DownloadableFontSpec> GetDownloadableForLanguage(string? languageTag) =>
        languageTag is null ? Downloadable :
            LyricFontLanguages.NormalizeTag(languageTag) is { } tag
                ? Downloadable.Where(font => font.Languages.Contains(tag)).ToArray() : [];

    public static string DisplayName(string? id) => FindBuiltIn(id)?.Name ?? FindDownloadable(id)?.Name ?? id ?? "";

    public static IReadOnlyList<string> BuildMirrorUrls(DownloadableFontSpec spec) =>
    [
        $"https://fastly.jsdelivr.net/gh/google/fonts@main/{spec.RepoPath}",
        $"https://cdn.jsdelivr.net/gh/google/fonts@main/{spec.RepoPath}",
        $"https://raw.githubusercontent.com/google/fonts/main/{spec.RepoPath}"
    ];

    private static readonly IReadOnlyDictionary<string, OverlayFontSpec> ById = BuiltIn.ToDictionary(font => font.Id, IdComparer);

    public static OverlayFontSpec? FindBuiltIn(string? id)
    {
        if (id is null) return null;
        if (IdComparer.Equals(id, "sans-serif-smallcaps")) id = "Carrois Gothic SC";
        return ById.GetValueOrDefault(id);
    }

    public static IReadOnlyList<OverlayFontSpec> FilterForLanguage(string? languageTag, IEnumerable<string> importedIds,
        IEnumerable<string> vendorIds, Func<string, string, bool>? coversLanguage = null, string? currentSelectedId = null,
        IEnumerable<string>? downloadedIds = null)
    {
        var language = languageTag is null ? null : LyricFontLanguages.Get(languageTag);
        var options = new List<OverlayFontSpec>();
        var seen = new HashSet<string>(IdComparer);
        foreach (var font in BuiltIn)
            if (language is null || font.Id.Length == 0 ||
                (font.Languages.Contains(language.Tag) || font.Scripts.Contains(language.Script)) &&
                (!DisplayAndMonoFonts.Contains(font.Id) || coversLanguage?.Invoke(font.Id, language.Tag) != false))
                Add(font);

        foreach (string id in downloadedIds ?? [])
            if (FindDownloadable(id) is { } font && (language is null || font.Languages.Contains(language.Tag)))
                Add(FromDownload(font));

        foreach (string id in importedIds)
            if (FindBuiltIn(id) is null && FindDownloadable(id) is null && !seen.Contains(id) && (language is null || IdComparer.Equals(id, currentSelectedId) ||
                coversLanguage?.Invoke(id, language.Tag) != false))
                Add(External(id));

        foreach (string id in vendorIds)
            if (FindBuiltIn(id) is null && FindDownloadable(id) is null && !seen.Contains(id) && (language is null ||
                (coversLanguage?.Invoke(id, language.Tag) ?? (language.Tag is "zh-Hans" or "zh-Hant"))))
                Add(External(id));

        if (!string.IsNullOrEmpty(currentSelectedId) && !seen.Contains(currentSelectedId))
        {
            var pack = FindDownloadable(currentSelectedId);
            if (language is not null || pack is not null)
                Add((FindBuiltIn(currentSelectedId) ?? (pack is null ? External(currentSelectedId) : FromDownload(pack)))
                    with { Id = currentSelectedId });
        }
        return options;

        void Add(OverlayFontSpec font)
        {
            if (seen.Add(font.Id)) options.Add(font);
        }
    }

    private static OverlayFontSpec FromDownload(DownloadableFontSpec font) => new(font.Id, font.Name, font.Languages, []);

    private static OverlayFontSpec External(string id) => new(id, id, [], []);

    private static OverlayFontSpec[] Cjk(string tag, string region, string name, string shortName) =>
    [
        new($"Noto Sans CJK {region}", $"思源黑体 · {name}", [tag], []),
        new($"Noto Sans CJK {region} Thin", $"思源黑体 · 极细（{shortName}）", [tag], [], FixedWeight: 100),
        new($"Noto Sans CJK {region} Light", $"思源黑体 · 纤细（{shortName}）", [tag], [], FixedWeight: 250),
        new($"Noto Sans CJK {region} Medium", $"思源黑体 · 中等（{shortName}）", [tag], [], FixedWeight: 500),
        new($"Noto Sans CJK {region} Bold", $"思源黑体 · 粗体（{shortName}）", [tag], [], FixedWeight: 700),
        new($"Noto Sans CJK {region} Black", $"思源黑体 · 粗黑（{shortName}）", [tag], [], FixedWeight: 850),
        new($"Noto Serif CJK {region}", $"思源宋体 · {name}", [tag], []),
        new($"Noto Serif CJK {region} Light", $"思源宋体 · 纤细（{shortName}）", [tag], [], FixedWeight: 300),
        new($"Noto Serif CJK {region} Bold", $"思源宋体 · 粗体（{shortName}）", [tag], [], FixedWeight: 700),
        new($"Noto Serif CJK {region} Black", $"思源宋体 · 特粗（{shortName}）", [tag], [], FixedWeight: 900),
    ];
}
