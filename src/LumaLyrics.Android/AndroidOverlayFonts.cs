using Android.Content;
using Android.Graphics;
using Path = System.IO.Path;

namespace LumaLyrics.Android;

public static class AndroidOverlayFonts
{
    public sealed record Option(string Id, string Name);

    public static IReadOnlyList<Option> BuiltIn { get; } = Array.AsReadOnly<Option>(
    [
        new("", "系统默认"),
        new("sans-serif", "无衬线 (Sans)"),
        new("serif", "衬线体 (Serif)"),
        new("monospace", "等宽体 (Mono)"),
        new("sans-serif-light", "纤细体 (Light)"),
        new("sans-serif-condensed", "窄体 (Condensed)"),
        new("casual", "手写体 (Casual)"),
        new("cursive", "花体 (Cursive)")
    ]);

    private static bool IsFontFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf";

    public static IReadOnlyList<Option> GetAvailableFonts(string dataRoot)
    {
        try
        {
            string directory = Path.Combine(dataRoot, "fonts");
            return BuiltIn.Concat(Directory.EnumerateFiles(directory).Where(IsFontFile)
                .Select(Path.GetFileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => new Option(name!, name!))).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return BuiltIn;
        }
    }

    public static Typeface ResolveTypeface(string? fontId, string weight, string dataRoot)
    {
        Typeface? face = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(fontId))
            {
                var path = Path.Combine(dataRoot, "fonts", Path.GetFileName(fontId));
                face = IsFontFile(path) && File.Exists(path)
                    ? Typeface.CreateFromFile(path) : Typeface.Create(fontId, TypefaceStyle.Normal);
            }
        }
        catch (Java.Lang.RuntimeException) { }

        int numericWeight = weight switch { "Medium" => 500, "SemiBold" => 600, "Bold" => 700, _ => 400 };
        return Typeface.Create(face ?? Typeface.Default, numericWeight, false) ?? Typeface.Default!;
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
        stem = new string(stem.Where(c => !char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c)).Take(60).ToArray());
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
