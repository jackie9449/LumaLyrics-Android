using Android.Content;
using Android.Graphics;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using System.Collections.Concurrent;
using System.Text;
using Path = System.IO.Path;

namespace LumaLyrics.Android;

public static class AndroidOverlayFonts
{
    public sealed record Option(string Id, string Name);

    public static IReadOnlyList<Option> BuiltIn { get; } =
        Array.AsReadOnly(AndroidOverlayFontCatalog.BuiltIn.Select(font => new Option(font.Id, font.Name)).ToArray());

    private static bool IsFontFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf";

    private static readonly string[] SystemDirectories = ["/system/fonts", "/product/fonts", "/system_ext/fonts", "/vendor/fonts"];
    private static readonly string[] VendorPrefixes =
        ["MiSans", "MiLanPro", "HarmonyOS_Sans", "OPPOSans", "OneSans", "vivoSans", "PingFang", "FangSong", "KaiTi",
         "STSong", "SourceHanSans", "SourceHanSerif", "SamsungOne", "Hiragino", "Motoya", "BIZUD", "Nanum"];
    private static readonly Lazy<IReadOnlyDictionary<string, string>> VendorFonts = new(ReadVendorFonts);
    private static readonly ConcurrentDictionary<(string Root, string FontId, string LanguageTag), bool> GlyphCoverage = new();
    private const int TypefaceCacheLimit = 256;
    private static readonly object CacheGate = new();
    private static readonly ConcurrentDictionary<(string DataRoot, string FontId, string Weight), Typeface> TypefaceCache = new();
    private static int cacheVersion;
    private static readonly Lazy<HashSet<string>> InstalledFallbacks = new(() => LyricFontLanguages.All
        .Select(language => language.Fallback).Distinct(StringComparer.Ordinal)
        .Where(id => AndroidOverlayFontCatalog.FindBuiltIn(id)?.AssetPath is not null ||
            FindSystemFont(id, 400) is not null).ToHashSet(StringComparer.Ordinal));

    public static IReadOnlyList<Option> GetAvailableFonts(string dataRoot) => GetAvailableFontsForLanguage(dataRoot, null);

    public static IReadOnlyList<Option> GetAvailableFontsForLanguage(string dataRoot, string? languageTag, string? currentSelectedId = null)
    {
        var imported = FontFiles(Path.Combine(dataRoot, "fonts")).Select(path => Path.GetFileName(path)!);
        return AndroidOverlayFontCatalog.FilterForLanguage(languageTag, imported, VendorFonts.Value.Keys,
            (id, tag) => CoversLanguage(id, tag, dataRoot), currentSelectedId, GetDownloadedPackIds(dataRoot))
            .Select(font => new Option(font.Id, font.Name)).ToArray();
    }

    private static bool CoversLanguage(string fontId, string languageTag, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(fontId)) return false;
        var key = (dataRoot, fontId, languageTag);
        if (GlyphCoverage.TryGetValue(key, out bool cached)) return cached;
        if (GlyphCoverage.Count >= 2048) GlyphCoverage.Clear();
        return GlyphCoverage.GetOrAdd(key, static key =>
        {
            var (root, id, tag) = key;
            try
            {
                var spec = AndroidOverlayFontCatalog.FindBuiltIn(id);
                var face = LoadTypeface(id, spec, spec?.FixedWeight ?? 400, root, allowFamilyFallback: false);
                if (face is null || face.Equals(Typeface.Default)) return false;
                using var paint = new Paint();
                paint.SetTypeface(face);
                var alphabet = LyricFontLanguages.Get(tag).Alphabet.EnumerateRunes().Distinct().ToArray();
                return alphabet.Length > 0 && alphabet.Count(rune => paint.HasGlyph(rune.ToString())) * 100 >= alphabet.Length * 85;
            }
            catch (Java.Lang.RuntimeException) { return false; }
        });
    }

    private static string[] FontFiles(string directory)
    {
        try { return Directory.EnumerateFiles(directory).Where(IsFontFile).Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IReadOnlyDictionary<string, string> ReadVendorFonts()
    {
        var fonts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> paths = SystemDirectories.SelectMany(FontFiles);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                var registered = global::Android.Graphics.Fonts.SystemFonts.AvailableFonts
                    .Select(font => font.File?.AbsolutePath).OfType<string>().ToArray();
                paths = paths.Concat(registered);
            }
            catch (Java.Lang.RuntimeException) { }
        }
        var files = paths.Distinct(StringComparer.Ordinal)
            .Select(path => (Path: path, Id: Path.GetFileNameWithoutExtension(path))).ToArray();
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

    public static string FontPacksDirectory(string dataRoot) => Path.Combine(dataRoot, "font-packs");

    public static bool IsDownloadedPackAvailable(string dataRoot, DownloadableFontSpec spec) =>
        AndroidFontPackDownloader.ValidFontLength(Path.Combine(FontPacksDirectory(dataRoot), spec.FileName)) > 0;

    public static string[] GetDownloadedPackIds(string dataRoot) => AndroidOverlayFontCatalog.Downloadable
        .Where(spec => IsDownloadedPackAvailable(dataRoot, spec)).Select(spec => spec.Id).ToArray();

    public static bool TryGetCachedTypeface(string? fontId, string weight, string dataRoot, out Typeface? typeface) =>
        TypefaceCache.TryGetValue((dataRoot, fontId ?? "", weight), out typeface);

    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            cacheVersion++;
            TypefaceCache.Clear();
        }
        GlyphCoverage.Clear();
    }

    public static Typeface ResolveTypeface(string? fontId, string weight, string dataRoot)
    {
        var key = (dataRoot, fontId ?? "", weight);
        if (TypefaceCache.TryGetValue(key, out var cached)) return cached;
        int version = Volatile.Read(ref cacheVersion);
        int numericWeight = weight switch { "Medium" => 500, "SemiBold" => 600, "Bold" => 700, _ => 400 };
        var spec = AndroidOverlayFontCatalog.FindBuiltIn(fontId);
        int effectiveWeight = spec?.FixedWeight ?? numericWeight;
        var face = string.IsNullOrWhiteSpace(fontId) ? null :
            LoadTypeface(fontId, spec, effectiveWeight, dataRoot, allowFamilyFallback: true);
        var resolved = Typeface.Create(face ?? Typeface.Default, effectiveWeight, false) ?? Typeface.Default!;
        lock (CacheGate)
        {
            if (version != cacheVersion) return resolved;
            if (TypefaceCache.TryGetValue(key, out cached)) return cached;
            if (TypefaceCache.Count >= TypefaceCacheLimit) TypefaceCache.Clear();
            TypefaceCache.TryAdd(key, resolved);
        }
        return resolved;
    }

    private static Typeface? LoadTypeface(string fontId, OverlayFontSpec? spec, int weight, string dataRoot,
        bool allowFamilyFallback)
    {
        string personal = Path.Combine(dataRoot, "fonts", Path.GetFileName(fontId));
        if (IsFontFile(personal) && File.Exists(personal) && TryCreateFromFile(personal) is { } imported)
            return imported;

        if (AndroidOverlayFontCatalog.FindDownloadable(fontId) is { } pack && IsDownloadedPackAvailable(dataRoot, pack)
            && TryCreateFromFile(Path.Combine(FontPacksDirectory(dataRoot), pack.FileName)) is { } downloaded)
            return downloaded;

        string id = spec?.Id ?? fontId;
        int? cjkIndex = CjkIndex(id);
        bool indicLight = cjkIndex is null && spec?.FixedWeight == 300 && id.EndsWith(" Light", StringComparison.Ordinal);
        bool boldVariant = spec?.FixedWeight == 700 && id.EndsWith(" Bold", StringComparison.Ordinal);
        string family = indicLight ? id[..^" Light".Length] : boldVariant ? id[..^" Bold".Length] : id;
        if (FindSystemFont(family, weight, preferVariable: indicLight) is { } system)
        {
            if (cjkIndex is not null || indicLight)
            {
                try
                {
                    using var builder = new Typeface.Builder(system);
                    if (cjkIndex is int index) builder.SetTtcIndex(index);
                    builder.SetFontVariationSettings($"'wght' {weight}");
                    if (builder.Build() is { } built) return built;
                }
                catch (Java.Lang.RuntimeException) { }
            }
            if (TryCreateFromFile(system) is { } fileFont) return fileFont;
        }

        if (spec?.AssetPath is { } assetPath)
        {
            var assets = global::Android.App.Application.Context.Assets!;
            if (assetPath.EndsWith("-VF.ttf", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var builder = new Typeface.Builder(assets, assetPath);
                    builder.SetFontVariationSettings($"'wght' {weight}");
                    if (builder.Build() is { } variable) return variable;
                }
                catch (Java.Lang.RuntimeException) { }
            }
            try
            {
                if (Typeface.CreateFromAsset(assets, assetPath) is { } asset)
                    return asset;
            }
            catch (Java.Lang.RuntimeException) { }
        }

        // Unrecognized named families resolve to Android's default. Only real system aliases
        // may use the named-family path when measuring a font's coverage.
        if (!allowFamilyFallback && family is not ("monospace" or "serif-monospace" or "casual" or "cursive"))
            return null;
        if (cjkIndex is not null) family = IsSansCjk(id) ? "sans-serif" : "serif";
        else if (fontId.Equals("sans-serif-smallcaps", StringComparison.OrdinalIgnoreCase)) family = "sans-serif-smallcaps";
        try { return Typeface.Create(family, TypefaceStyle.Normal); }
        catch (Java.Lang.RuntimeException) { return null; }
    }

    private static bool IsSansCjk(string id) => id.StartsWith("Noto Sans CJK ", StringComparison.Ordinal);

    private static bool IsSerifCjk(string id) => id.StartsWith("Noto Serif CJK ", StringComparison.Ordinal);

    private static int? CjkIndex(string id)
    {
        string region;
        if (IsSansCjk(id)) region = id["Noto Sans CJK ".Length..];
        else if (IsSerifCjk(id)) region = id["Noto Serif CJK ".Length..];
        else return null;
        return region.Split(' ', 2)[0] switch { "JP" => 0, "KR" => 1, "SC" => 2, "TC" => 3, _ => null };
    }

    private static string? FindSystemFont(string id, int weight, bool preferVariable = false)
    {
        if (CjkIndex(id) is not null)
        {
            string name = IsSansCjk(id) ? "NotoSansCJK-Regular.ttc" : "NotoSerifCJK-Regular.ttc";
            return SystemDirectories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
        }
        var spec = AndroidOverlayFontCatalog.FindBuiltIn(id);
        if (spec is null && VendorFonts.Value.TryGetValue(id, out var vendor)) return vendor;
        if (!LanguageFontPreferences.ValidFamily(id) || !id.Contains(' ') && spec is not null) return null;
        string stem = id.Replace(" ", "", StringComparison.Ordinal);
        string[] suffixes = preferVariable ? ["-VF", "-Regular", ""] :
            weight >= 600 ? ["-Bold", "-Regular", "-VF", ""] : ["-Regular", "-VF", ""];
        foreach (string suffix in suffixes)
            foreach (string directory in SystemDirectories)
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
