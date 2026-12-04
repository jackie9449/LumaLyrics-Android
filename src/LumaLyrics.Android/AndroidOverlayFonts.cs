using Android.Content;
using Android.Graphics;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using System.Text;
using Path = System.IO.Path;

namespace LumaLyrics.Android;

public static class AndroidOverlayFonts
{
    public sealed record Option(string Id, string Name);

    public static IReadOnlyList<Option> BuiltIn { get; } = Array.AsReadOnly<Option>(
    [
        new("", "系统默认"),
        new("sans-serif", "无衬线标准"),
        new("sans-serif-thin", "无衬线极细"),
        new("sans-serif-light", "无衬线纤细"),
        new("sans-serif-medium", "无衬线中等"),
        new("sans-serif-black", "无衬线粗黑"),
        new("sans-serif-condensed", "窄体无衬线"),
        new("sans-serif-condensed-light", "窄体纤细"),
        new("sans-serif-smallcaps", "小型大写"),
        new("serif", "衬线体"),
        new("monospace", "等宽体"),
        new("serif-monospace", "衬线等宽"),
        new("casual", "手写随性"),
        new("cursive", "英文花体"),
        new("Source Sans Pro", "Source Sans Pro"),
        new("Carrois Gothic SC", "Carrois Gothic SC"),
        new("Noto Sans", "Noto Sans · 多语无衬线"),
        new("Noto Serif", "Noto Serif · 多语衬线"),
        new("Noto Sans CJK SC", "思源黑体 · 简体中文"),
        new("Noto Serif CJK SC", "思源宋体 · 简体中文"),
        new("Noto Sans CJK TC", "思源黑体 · 繁体中文"),
        new("Noto Serif CJK TC", "思源宋体 · 繁体中文"),
        new("Noto Sans CJK JP", "思源黑体 · 日文"),
        new("Noto Serif CJK JP", "思源宋体 · 日文"),
        new("Noto Sans CJK KR", "思源黑体 · 韩文"),
        new("Noto Serif CJK KR", "思源宋体 · 韩文"),
        new("Noto Sans Arabic", "Noto Sans Arabic · 阿拉伯文"),
        new("Noto Naskh Arabic", "Noto Naskh Arabic · 阿拉伯文"),
        new("Noto Sans Hebrew", "Noto Sans Hebrew · 希伯来文"),
        new("Noto Serif Hebrew", "Noto Serif Hebrew · 希伯来文"),
        new("Noto Sans Devanagari", "Noto Sans Devanagari · 印地文"),
        new("Noto Serif Devanagari", "Noto Serif Devanagari · 印地文"),
        new("Noto Sans Thai", "Noto Sans Thai · 泰文"),
        new("Noto Serif Thai", "Noto Serif Thai · 泰文"),
        new("Noto Sans Bengali", "Noto Sans Bengali · 孟加拉文"),
        new("Noto Serif Bengali", "Noto Serif Bengali · 孟加拉文"),
        new("Noto Sans Tamil", "Noto Sans Tamil · 泰米尔文"),
        new("Noto Serif Tamil", "Noto Serif Tamil · 泰米尔文")
    ]);

    private static bool IsFontFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf";

    private static readonly string[] SystemDirectories = ["/system/fonts", "/product/fonts"];
    private static readonly string[] VendorPrefixes =
        ["MiSans", "MiLanPro", "HarmonyOS_Sans", "OPPOSans", "vivoSans", "PingFang", "FangSong", "KaiTi",
         "STSong", "SourceHanSans", "SourceHanSerif"];
    private static readonly Lazy<IReadOnlyDictionary<string, string>> VendorFonts = new(ReadVendorFonts);
    private static readonly HashSet<string> BuiltInIds = BuiltIn.Select(option => option.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<HashSet<string>> InstalledFallbacks = new(() => LyricFontLanguages.All
        .Select(language => language.Fallback).Distinct(StringComparer.Ordinal)
        .Where(id => FindSystemFont(id, 400) is not null).ToHashSet(StringComparer.Ordinal));
    private static readonly Dictionary<string, string> LanguageSuffixes = new()
    {
        ["zh-Hans"] = "CJK SC", ["zh-Hant"] = "CJK TC", ["ja"] = "CJK JP", ["ko"] = "CJK KR",
        ["ar"] = "Arabic", ["he"] = "Hebrew", ["hi"] = "Devanagari", ["th"] = "Thai", ["bn"] = "Bengali", ["ta"] = "Tamil"
    };

    public static IReadOnlyList<Option> GetAvailableFonts(string dataRoot) => GetAvailableFontsForLanguage(dataRoot, null);

    public static IReadOnlyList<Option> GetAvailableFontsForLanguage(string dataRoot, string? languageTag)
    {
        string? tag = LyricFontLanguages.NormalizeTag(languageTag);
        string? suffix = tag is null ? null : LanguageSuffixes.GetValueOrDefault(tag);
        var imported = FontFiles(Path.Combine(dataRoot, "fonts")).Select(path => Path.GetFileName(path)!).ToArray();
        var vendors = VendorFonts.Value.Keys.Select(id => new Option(id, id));
        var options = imported.Select(id => new Option(id, id)).Concat(BuiltIn).Concat(vendors)
            .DistinctBy(option => option.Id, StringComparer.OrdinalIgnoreCase);
        if (tag is null) return options.OrderBy(option => !BuiltInIds.Contains(option.Id)).ToArray();

        var personalIds = imported.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return options.OrderBy(option =>
        {
            if (suffix is not null && option.Id.EndsWith(" " + suffix, StringComparison.Ordinal)) return 0;
            if (personalIds.Contains(option.Id)) return 1;
            if (suffix is null && option.Id is ("Noto Sans" or "Noto Serif" or "sans-serif" or "serif")) return 0;
            if (tag is ("zh-Hans" or "zh-Hant") && VendorFonts.Value.ContainsKey(option.Id)) return 2;
            return 3;
        }).ToArray();
    }

    private static string[] FontFiles(string directory)
    {
        try { return Directory.EnumerateFiles(directory).Where(IsFontFile).Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IReadOnlyDictionary<string, string> ReadVendorFonts()
    {
        var fonts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = SystemDirectories.SelectMany(FontFiles).Select(path => (Path: path, Id: Path.GetFileNameWithoutExtension(path))).ToArray();
        foreach (string prefix in VendorPrefixes)
        {
            int count = 0;
            foreach (var (path, id) in files.Where(file => file.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => !file.Id.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !file.Id.EndsWith("-Regular", StringComparison.OrdinalIgnoreCase) &&
                    !file.Id.EndsWith("-VF", StringComparison.OrdinalIgnoreCase)))
            {
                if (fonts.ContainsKey(id)) continue;
                try
                {
                    using var input = File.OpenRead(path);
                    if (input.Length == 0) continue;
                    fonts.Add(id, path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (++count == 2) break;
            }
        }
        return fonts;
    }

    public static string DetectLanguage(string text, string defaultLanguage)
    {
        bool hangul = false, han = false;
        string? other = null;
        foreach (var rune in text.EnumerateRunes())
        {
            int c = rune.Value;
            if (c is >= 0x3040 and <= 0x30ff or >= 0x31f0 and <= 0x31ff or >= 0xff66 and <= 0xff9f) return "ja";
            hangul |= c is >= 0x1100 and <= 0x11ff or >= 0x3130 and <= 0x318f or >= 0xa960 and <= 0xa97f or >= 0xac00 and <= 0xd7ff;
            han |= c is >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af;
            other ??= c switch
            {
                >= 0x0400 and <= 0x052f or >= 0x2de0 and <= 0x2dff or >= 0xa640 and <= 0xa69f => "ru",
                >= 0x0370 and <= 0x03ff or >= 0x1f00 and <= 0x1fff => "el",
                >= 0x0600 and <= 0x06ff or >= 0x0750 and <= 0x077f or >= 0x08a0 and <= 0x08ff
                    or >= 0xfb50 and <= 0xfdff or >= 0xfe70 and <= 0xfeff => "ar",
                >= 0x0590 and <= 0x05ff or >= 0xfb1d and <= 0xfb4f => "he",
                >= 0x0900 and <= 0x097f or >= 0xa8e0 and <= 0xa8ff => "hi",
                >= 0x0e00 and <= 0x0e7f => "th",
                >= 0x0980 and <= 0x09ff => "bn",
                >= 0x0b80 and <= 0x0bff => "ta",
                _ => null
            };
        }
        if (hangul) return "ko";
        if (han) return DetectChineseLanguage(text, defaultLanguage);
        var fallback = LyricFontLanguages.Get(defaultLanguage);
        return other ?? (fallback.Script == "Latn" ? fallback.Tag : "en");
    }

    public static string DetectChineseLanguage(string text, string defaultLanguage, string? chineseScript = null)
    {
        if (chineseScript == "simplified") return "zh-Hans";
        if (chineseScript == "traditional") return "zh-Hant";
        try
        {
            if (ChineseScript.Convert(text, "simplified") != text) return "zh-Hant";
            if (ChineseScript.Convert(text, "traditional") != text) return "zh-Hans";
        }
        catch (InvalidOperationException) { }
        return LyricFontLanguages.NormalizeTag(defaultLanguage) == "zh-Hant" ? "zh-Hant" : "zh-Hans";
    }

    public static string EffectiveFontId(OverlayAppearance appearance, string languageTag)
    {
        var language = LyricFontLanguages.Get(languageTag);
        var defaultLanguage = LyricFontLanguages.Get(appearance.FontLanguage);
        string font = appearance.Font == "Microsoft YaHei UI" ? "" : appearance.Font;
        if (language.Tag == defaultLanguage.Tag) return font;
        if (appearance.LanguageFonts.Fonts.TryGetValue(language.Tag, out string? selected)) return selected;
        if (language.Tag == "zh-Hant")
        {
            if (defaultLanguage.Tag == "zh-Hans" && font.Length > 0) return font;
            if (appearance.LanguageFonts.Fonts.TryGetValue("zh-Hans", out selected)) return selected;
        }
        if (language.Script == "Latn" && (defaultLanguage.Script == "Latn" ||
            font is "" or "sans-serif" or "serif" or "monospace" or "Noto Sans" or "Noto Serif")) return font;
        return InstalledFallbacks.Value.Contains(language.Fallback) ? language.Fallback : "";
    }

    public static Typeface ResolveTypeface(string? fontId, string weight, string dataRoot)
    {
        int numericWeight = weight switch { "Medium" => 500, "SemiBold" => 600, "Bold" => 700, _ => 400 };
        Typeface? face = null;
        if (!string.IsNullOrWhiteSpace(fontId))
        {
            string personal = Path.Combine(dataRoot, "fonts", Path.GetFileName(fontId));
            if (IsFontFile(personal) && File.Exists(personal)) face = TryCreateFromFile(personal);
            if (face is null && FindSystemFont(fontId, numericWeight) is { } system)
            {
                if (CjkIndex(fontId) is int index)
                {
                    try
                    {
                        using var builder = new Typeface.Builder(system);
                        builder.SetTtcIndex(index);
                        face = builder.Build();
                    }
                    catch (Java.Lang.RuntimeException) { }
                }
                face ??= TryCreateFromFile(system);
            }
            string family = CjkIndex(fontId) is null ? fontId :
                fontId.StartsWith("Noto Serif", StringComparison.Ordinal) ? "serif" : "sans-serif";
            try { face ??= Typeface.Create(family, TypefaceStyle.Normal); }
            catch (Java.Lang.RuntimeException) { }
        }
        return Typeface.Create(face ?? Typeface.Default, numericWeight, false) ?? Typeface.Default!;
    }

    private static int? CjkIndex(string id)
    {
        if (!id.StartsWith("Noto Sans CJK ", StringComparison.Ordinal) &&
            !id.StartsWith("Noto Serif CJK ", StringComparison.Ordinal)) return null;
        return id[^2..] switch { "JP" => 0, "KR" => 1, "SC" => 2, "TC" => 3, _ => null };
    }

    private static string? FindSystemFont(string id, int weight)
    {
        if (CjkIndex(id) is not null)
        {
            string name = id.StartsWith("Noto Serif", StringComparison.Ordinal) ? "NotoSerifCJK-Regular.ttc" : "NotoSansCJK-Regular.ttc";
            return SystemDirectories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
        }
        if (VendorFonts.Value.TryGetValue(id, out var vendor)) return vendor;
        if (!LanguageFontPreferences.ValidFamily(id) || BuiltInIds.Contains(id) && !id.Contains(' ')) return null;
        string stem = id.Replace(" ", "", StringComparison.Ordinal);
        string[] suffixes = weight >= 600 ? ["-Bold", "-VF", "-Regular", ""] : ["-Regular", "-VF", ""];
        foreach (string directory in SystemDirectories)
            foreach (string suffix in suffixes)
                foreach (string extension in new[] { ".ttf", ".otf" })
                {
                    string path = Path.Combine(directory, stem + suffix + extension);
                    if (File.Exists(path)) return path;
                }
        return null;
    }

    private static Typeface? TryCreateFromFile(string path)
    {
        try { return Typeface.CreateFromFile(path); }
        catch (Java.Lang.RuntimeException) { return null; }
    }

    internal static async Task<string> ImportAsync(Context context, string dataRoot, string pathOrUri)
    {
        const int maximumBytes = 32 * 1024 * 1024;
        using var uri = pathOrUri.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
            ? global::Android.Net.Uri.Parse(pathOrUri) : null;
        string name = Path.GetFileName(uri?.LastPathSegment ?? pathOrUri);
        if (uri is not null)
        {
            using var cursor = context.ContentResolver!.Query(uri, ["_display_name"], null, null, null);
            if (cursor?.MoveToFirst() == true)
                name = Path.GetFileName(cursor.GetString(0) ?? name);
        }

        using var input = (uri is null ? File.OpenRead(pathOrUri) : context.ContentResolver!.OpenInputStream(uri))
            ?? throw new IOException("无法打开字体文件。");
        byte[] header = new byte[4];
        if (await input.ReadAtLeastAsync(header, header.Length, false) != header.Length)
            throw new InvalidDataException("字体文件不完整。");
        bool openType = header.AsSpan().SequenceEqual("OTTO"u8);
        if (!openType && !header.AsSpan().SequenceEqual(new byte[] { 0, 1, 0, 0 }) &&
            !header.AsSpan().SequenceEqual("true"u8) && !header.AsSpan().SequenceEqual("ttcf"u8))
            throw new InvalidDataException("请选择有效的 TrueType 或 OpenType 字体。");

        string directory = Path.Combine(dataRoot, "fonts");
        Directory.CreateDirectory(directory);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "字体";
        stem = new string(stem.Where(c => !char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c) &&
            c is not ('/' or '\\' or ':' or '#' or ',')).Take(60).ToArray()).Trim();
        if (stem.Length == 0) stem = "字体";
        string extension = openType ? ".otf" : ".ttf";
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(header);
                byte[] buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer)) > 0)
                {
                    if (output.Length + count > maximumBytes)
                        throw new InvalidDataException("字体文件不能超过 32 MiB。");
                    await output.WriteAsync(buffer.AsMemory(0, count));
                }
            }

            for (int suffix = 1; ; suffix++)
            {
                string id = suffix == 1 ? stem + extension : $"{stem} ({suffix}){extension}";
                string target = Path.Combine(directory, id);
                try { File.Move(temporary, target); return id; }
                catch (IOException) when (File.Exists(target)) { }
            }
        }
        finally { File.Delete(temporary); }
    }
}
