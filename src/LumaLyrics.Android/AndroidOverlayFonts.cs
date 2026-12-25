using Android.Content;
using Android.Graphics;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using System.IO.Compression;
using System.Text;
using Path = System.IO.Path;

namespace LumaLyrics.Android;

public static class AndroidOverlayFonts
{
    public sealed record Option(string Id, string Name);

    public static IReadOnlyList<Option> BuiltIn { get; } =
        Array.AsReadOnly(AndroidOverlayFontCatalog.BuiltIn.Select(font => new Option(font.Id, font.Name)).ToArray());

    private static bool IsFontFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc";

    private static readonly string[] SystemDirectories = ["/system/fonts", "/product/fonts", "/system_ext/fonts", "/vendor/fonts"];
    private static readonly string[] VendorPrefixes =
        ["MiSans", "MiLanPro", "HarmonyOS_Sans", "OPPOSans", "OneSans", "vivoSans", "PingFang", "FangSong", "KaiTi",
         "STSong", "SourceHanSans", "SourceHanSerif", "SamsungOne", "Hiragino", "Motoya", "BIZUD", "Nanum",
         "HarmonyOS", "OnePlus", "SourceHan", "NotoSerif", "Flyme", "ColorOS", "HonorSans"];
    private static readonly Lazy<IReadOnlyDictionary<string, string>> VendorFonts = new(ReadVendorFonts);
    private static readonly LruCache<(string Root, string FontId, string LanguageTag), bool> GlyphCoverage = new(2048);
    private const int TypefaceCacheLimit = 256;
    private const int MinimumFontBytes = 1024;
    private const int MaximumFontBytes = 32 * 1024 * 1024;
    private const int MaximumArchiveFonts = 64;
    private const long MaximumArchiveBytes = MaximumArchiveFonts * (MaximumFontBytes + 64 * 1024L);
    private static readonly object CacheGate = new();
    private static readonly LruCache<(string DataRoot, string FontId, string Weight), Typeface> TypefaceCache = new(TypefaceCacheLimit);

    // All operations, including recency updates, run under CacheGate.
    private sealed class LruCache<TKey, TValue>(int limit) where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> entries = new();
        private readonly LinkedList<(TKey Key, TValue Value)> order = new();

        public bool TryGetValue(TKey key, out TValue value)
        {
            if (!entries.TryGetValue(key, out var node))
            {
                value = default!;
                return false;
            }
            order.Remove(node);
            order.AddFirst(node);
            value = node.Value.Value;
            return true;
        }

        public TValue GetOrAdd(TKey key, TValue value)
        {
            if (TryGetValue(key, out var cached)) return cached;
            entries.Add(key, order.AddFirst((key, value)));
            if (entries.Count > limit)
            {
                entries.Remove(order.Last!.Value.Key);
                order.RemoveLast();
            }
            return value;
        }

        public void Clear()
        {
            entries.Clear();
            order.Clear();
        }
    }

    private static int cacheVersion;
    internal static int Generation { get { lock (CacheGate) return cacheVersion; } }
    private static readonly Lazy<HashSet<string>> InstalledFallbacks = new(() => LyricFontLanguages.All
        .Select(language => language.Fallback).Distinct(StringComparer.Ordinal)
        .Where(id => AndroidOverlayFontCatalog.FindBuiltIn(id)?.AssetPath is not null ||
            FindSystemFont(id, 400) is not null).ToHashSet(StringComparer.Ordinal));

    public static IReadOnlyList<Option> GetAvailableFonts(string dataRoot) => GetAvailableFontsForLanguage(dataRoot, null);

    public static IReadOnlyList<Option> GetAvailableFontsForLanguage(string dataRoot, string? languageTag, string? currentSelectedId = null,
        IEnumerable<string>? downloadedIds = null)
    {
        var imported = FontFiles(Path.Combine(dataRoot, "fonts")).Select(path => Path.GetFileName(path)!);
        return AndroidOverlayFontCatalog.FilterForLanguage(languageTag, imported, VendorFonts.Value.Keys,
            (id, tag) => CoversLanguage(id, tag, dataRoot), currentSelectedId, downloadedIds ?? GetDownloadedPackIds(dataRoot))
            .Select(font => new Option(font.Id, font.Name)).ToArray();
    }

    private static bool CoversLanguage(string fontId, string languageTag, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(fontId)) return false;
        var key = (dataRoot, fontId, languageTag);
        int version;
        lock (CacheGate)
        {
            if (GlyphCoverage.TryGetValue(key, out bool cached)) return cached;
            version = cacheVersion;
        }
        bool result = CheckCoverage();
        lock (CacheGate)
            return version == cacheVersion ? GlyphCoverage.GetOrAdd(key, result) : result;

        bool CheckCoverage()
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
        }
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
        var files = paths.Distinct(StringComparer.Ordinal).Where(IsFontFile)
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
                if (++count == 8) break;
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

    public static bool TryGetCachedTypeface(string? fontId, string weight, string dataRoot, out Typeface? typeface)
    {
        lock (CacheGate)
            return TypefaceCache.TryGetValue((dataRoot, fontId ?? "", weight), out typeface);
    }

    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            cacheVersion++;
            TypefaceCache.Clear();
            GlyphCoverage.Clear();
        }
    }

    public static Typeface ResolveTypeface(string? fontId, string weight, string dataRoot)
    {
        var key = (dataRoot, fontId ?? "", weight);
        int version;
        lock (CacheGate)
        {
            if (TypefaceCache.TryGetValue(key, out var cached)) return cached;
            version = cacheVersion;
        }
        int numericWeight = weight switch { "Medium" => 500, "SemiBold" => 600, "Bold" => 700, "Black" => 900, _ => 400 };
        var spec = AndroidOverlayFontCatalog.FindBuiltIn(fontId);
        int effectiveWeight = spec?.FixedWeight ?? numericWeight;
        var face = string.IsNullOrWhiteSpace(fontId) ? null :
            LoadTypeface(fontId, spec, effectiveWeight, dataRoot, allowFamilyFallback: true);
        var resolved = Typeface.Create(face ?? Typeface.Default, effectiveWeight, false) ?? Typeface.Default!;
        lock (CacheGate)
        {
            return version == cacheVersion ? TypefaceCache.GetOrAdd(key, resolved) : resolved;
        }
    }

    private static Typeface? LoadTypeface(string fontId, OverlayFontSpec? spec, int weight, string dataRoot,
        bool allowFamilyFallback)
    {
        string personal = Path.Combine(dataRoot, "fonts", Path.GetFileName(fontId));
        if (IsFontFile(personal) && File.Exists(personal) && TryCreateFromFile(personal, weight) is { } imported)
            return imported;

        if (AndroidOverlayFontCatalog.FindDownloadable(fontId) is { } pack && IsDownloadedPackAvailable(dataRoot, pack)
            && TryCreateFromFile(Path.Combine(FontPacksDirectory(dataRoot), pack.FileName), weight) is { } downloaded)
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
            if (TryCreateFromFile(system, weight) is { } fileFont) return fileFont;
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
                foreach (string extension in new[] { ".ttf", ".otf", ".ttc" })
                {
                    string path = Path.Combine(directory, stem + suffix + extension);
                    if (File.Exists(path)) return path;
                }
        return null;
    }

    private static Typeface? TryCreateFromFile(string path, int weight)
    {
        bool variable = Path.GetFileNameWithoutExtension(path).EndsWith("-VF", StringComparison.OrdinalIgnoreCase);
        bool collection = Path.GetExtension(path).Equals(".ttc", StringComparison.OrdinalIgnoreCase);
        if (variable || collection)
        {
            try
            {
                using var builder = new Typeface.Builder(path);
                if (variable) builder.SetFontVariationSettings($"'wght' {weight}");
                if (collection) builder.SetTtcIndex(0);
                if (builder.Build() is { } face) return face;
            }
            catch (Java.Lang.RuntimeException) { }
        }
        try { return Typeface.CreateFromFile(path); }
        catch (Java.Lang.RuntimeException) { return null; }
    }

    internal static async Task<string> ImportAsync(Context context, string dataRoot, string pathOrUri) =>
        (await ImportBatchAsync(context, dataRoot, [pathOrUri]).ConfigureAwait(false))[0];

    internal static async Task<IReadOnlyList<string>> ImportBatchAsync(Context context, string dataRoot, IReadOnlyList<string> pathsOrUris)
    {
        string directory = Path.Combine(dataRoot, "fonts");
        Directory.CreateDirectory(directory);
        var imported = new List<string>();
        Exception? lastFailure = null;
        foreach (string source in pathsOrUris.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var (stream, name) = OpenImportSource(context, source);
                using var input = stream;
                byte[] header = await ReadImportHeaderAsync(input).ConfigureAwait(false);
                bool archive = Path.GetExtension(name).Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                    header.AsSpan().SequenceEqual("PK\x03\x04"u8);
                if (archive)
                    await ImportArchiveAsync(input, header, directory, imported).ConfigureAwait(false);
                else
                    imported.Add(await SaveImportedFontAsync(input, header, name, directory).ConfigureAwait(false));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or
                ArgumentException or Java.Lang.SecurityException or Java.IO.IOException)
            {
                lastFailure = e;
            }
        }
        if (imported.Count == 0)
            throw new InvalidDataException("未能导入字体。请选择 1 KiB 至 32 MiB 的有效 TTF、OTF、TTC 文件或包含字体的 ZIP。", lastFailure);
        return imported.AsReadOnly();
    }

    private static (Stream Stream, string Name) OpenImportSource(Context context, string pathOrUri)
    {
        bool isContent = pathOrUri.StartsWith("content://", StringComparison.OrdinalIgnoreCase);
        if (!isContent && !pathOrUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return (File.OpenRead(pathOrUri), Path.GetFileName(pathOrUri));

        using var uri = global::Android.Net.Uri.Parse(pathOrUri) ?? throw new IOException("无效的字体文件地址。");
        string name = uri.LastPathSegment ?? "";
        var resolver = context.ContentResolver!;
        if (isContent)
        {
            using var cursor = resolver.Query(uri, ["_display_name"], null, null, null);
            if (cursor?.MoveToFirst() == true) name = cursor.GetString(0) ?? name;
        }
        var input = resolver.OpenInputStream(uri) ?? throw new IOException("无法打开字体文件。");
        return (input, Path.GetFileName(name));
    }

    private static async Task<byte[]> ReadImportHeaderAsync(Stream input)
    {
        byte[] header = new byte[4];
        if (await input.ReadAtLeastAsync(header, header.Length, false).ConfigureAwait(false) != header.Length)
            throw new InvalidDataException("字体文件不完整。");
        return header;
    }

    private static async Task ImportArchiveAsync(Stream input, byte[] header, string directory, List<string> imported)
    {
        if (input.CanSeek)
        {
            input.Position = 0;
            await ExtractFontsAsync(input).ConfigureAwait(false);
            return;
        }

        // A document provider can return a pipe. Stage it on disk so ZipArchive can seek.
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        await using var archiveFile = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await CopyImportStreamAsync(input, archiveFile, header, MaximumArchiveBytes).ConfigureAwait(false);
        archiveFile.Position = 0;
        await ExtractFontsAsync(archiveFile).ConfigureAwait(false);

        async Task ExtractFontsAsync(Stream archiveStream)
        {
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
            int importedBeforeArchive = imported.Count;
            foreach (var entry in archive.Entries)
            {
                string path = entry.FullName.Replace('\\', '/');
                if (path.StartsWith('/') || path.Split('/').Contains("..") || path.Contains(':')) continue;
                string name = Path.GetFileName(path);
                if (!IsFontFile(name) || entry.Length is < MinimumFontBytes or > MaximumFontBytes) continue;
                try
                {
                    using var stream = entry.Open();
                    byte[] fontHeader = await ReadImportHeaderAsync(stream).ConfigureAwait(false);
                    imported.Add(await SaveImportedFontAsync(stream, fontHeader, name, directory).ConfigureAwait(false));
                }
                catch (InvalidDataException) { continue; }
                if (imported.Count - importedBeforeArchive == MaximumArchiveFonts) break;
            }
        }
    }

    private static async Task<string> SaveImportedFontAsync(Stream input, byte[] header, string name, string directory)
    {
        string extension = ImportedFontExtension(header);
        string stem = Path.GetFileNameWithoutExtension(name);
        stem = new string(stem.Where(c => !char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c) &&
            c is not ('/' or '\\' or ':' or '#' or ',')).Take(60).ToArray()).Trim(' ', '.');
        if (stem.Length == 0) stem = "字体";
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await CopyImportStreamAsync(input, output, header, MaximumFontBytes).ConfigureAwait(false);
                if (output.Length < MinimumFontBytes) throw new InvalidDataException("字体文件不能小于 1 KiB。");
            }
            using var face = TryCreateFromFile(temporary, 400) ?? throw new InvalidDataException("无法读取字体内容。");

            for (int suffix = 1; ; suffix++)
            {
                string id = stem + extension;
                if (suffix > 1)
                    id = stem.EndsWith("-VF", StringComparison.OrdinalIgnoreCase)
                        ? $"{stem[..^3]} ({suffix}){stem[^3..]}{extension}" : $"{stem} ({suffix}){extension}";
                string target = Path.Combine(directory, id);
                try { File.Move(temporary, target); return id; }
                catch (IOException) when (File.Exists(target)) { }
            }
        }
        finally { File.Delete(temporary); }
    }

    private static string ImportedFontExtension(ReadOnlySpan<byte> header)
    {
        if (header.SequenceEqual("OTTO"u8)) return ".otf";
        if (header.SequenceEqual("ttcf"u8)) return ".ttc";
        if (header.SequenceEqual("\0\u0001\0\0"u8) || header.SequenceEqual("true"u8)) return ".ttf";
        throw new InvalidDataException("请选择有效的 TrueType、OpenType 或字体集合文件。");
    }

    private static async Task CopyImportStreamAsync(Stream input, Stream output, byte[] header, long maximumBytes)
    {
        await output.WriteAsync(header).ConfigureAwait(false);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > maximumBytes) throw new InvalidDataException("导入文件超过大小上限。");
            await output.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
        }
    }
}
