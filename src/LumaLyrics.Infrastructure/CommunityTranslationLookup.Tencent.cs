using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LumaLyrics.Core;

namespace LumaLyrics.Infrastructure;

public sealed partial class CommunityTranslationLookup
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] KrcMask = [64, 71, 97, 119, 94, 50, 116, 71, 81, 54, 49, 45, 206, 210, 110, 105];

    private async IAsyncEnumerable<SourcePair> ReadQqAsync(Track target, Track query,
        [EnumeratorCancellation] CancellationToken token)
    {
        const CommunityTranslationSource source = CommunityTranslationSource.QqMusic;
        string keyword = Uri.EscapeDataString(SearchText(query));
        using var search = await GetAsync(source,
            $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&p=1&n={MaximumCatalogRows}&w={keyword}",
            token).ConfigureAwait(false);
        RequireStatus(search.RootElement, "code", 0);
        var catalog = Items(Field(Field(Field(search.RootElement, "data"), "song"), "list"));
        var recordings = catalog.Select(row =>
        {
            string artist = string.Join("、", Items(Field(row, "singer")).Select(credit => String(credit, "name")));
            return (Id: Id(row, "songid"), Mid: String(row, "songmid"), Track: new Track(String(row, "songname"),
                artist, String(row, "albumname"), Number(row, "interval") * 1000));
        }).Where(row => row.Mid.Length is > 0 and <= 40 && row.Mid.All(char.IsAsciiLetterOrDigit) &&
            CatalogMatches(target, row.Track)).DistinctBy(row => row.Id).Take(MaximumLyricCandidates);
        foreach (var entry in recordings)
        {
            if (!long.TryParse(entry.Id, NumberStyles.None, Invariant, out long numericId) || numericId <= 0) continue;
            var payload = JsonSerializer.Serialize(new
            {
                comm = new { ct = 24, cv = 0 },
                lyric = new
                {
                    module = "music.musichallSong.PlayLyricInfo",
                    method = "GetPlayLyricInfo",
                    param = new { songID = numericId, interval = (int)(entry.Track.DurationMs!.Value / 1000), qrc = 0, trans = 1, crypt = 0, type = 0 }
                }
            });
            using var lyrics = await GetAsync(source,
                $"https://u.y.qq.com/cgi-bin/musicu.fcg?format=json&data={Uri.EscapeDataString(payload)}", token).ConfigureAwait(false);
            RequireStatus(lyrics.RootElement, "code", 0);
            var response = Field(lyrics.RootElement, "lyric");
            var pair = Field(response, "data");
            if (Number(response, "code") != 0 || Id(pair, "songID") != entry.Id || Number(pair, "crypt") != 0) continue;
            string original, translated;
            try
            {
                original = ReadQqLrc(String(pair, "lyric"));
                translated = ReadQqLrc(String(pair, "trans"));
            }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { continue; }
            if (FromLrc(entry.Track, entry.Id, $"https://y.qq.com/n/ryqq/songDetail/{entry.Mid}",
                original, translated) is { } candidate) yield return candidate;
        }
    }

    private static string ReadQqLrc(string text) => WebUtility.HtmlDecode(
        text.StartsWith('[') ? text : StrictUtf8.GetString(Convert.FromBase64String(text)));

    private async IAsyncEnumerable<SourcePair> ReadKugouAsync(Track target, Track query,
        [EnumeratorCancellation] CancellationToken token)
    {
        const CommunityTranslationSource source = CommunityTranslationSource.Kugou;
        string keyword = Uri.EscapeDataString(SearchText(query));
        using var search = await GetAsync(source,
            $"https://mobiles.kugou.com/api/v3/search/song?keyword={keyword}&page=1&pagesize={MaximumCatalogRows}",
            token).ConfigureAwait(false);
        RequireStatus(search.RootElement, "status", 1);
        var catalog = Items(Field(Field(search.RootElement, "data"), "info"));
        var recordings = catalog.Select(row => (Hash: String(row, "hash"),
            Track: new Track(String(row, "songname"), String(row, "singername"), String(row, "album_name"),
                Number(row, "duration") * 1000)))
            .Where(row => row.Hash.Length == 32 && row.Hash.All(char.IsAsciiHexDigit) && CatalogMatches(target, row.Track))
            .DistinctBy(row => row.Hash, StringComparer.OrdinalIgnoreCase).Take(MaximumLyricCandidates);
        foreach (var recording in recordings)
        {
            string song = Uri.EscapeDataString($"{recording.Track.Artist} - {recording.Track.Title}");
            string duration = ((long)recording.Track.DurationMs!.Value).ToString(Invariant);
            using var list = await GetAsync(source,
                $"https://krcs.kugou.com/search?ver=1&man=yes&client=pc&keyword={song}&duration={duration}&hash={recording.Hash}",
                token).ConfigureAwait(false);
            RequireStatus(list.RootElement, "status", 200);
            foreach (var row in Items(Field(list.RootElement, "candidates")).Take(MaximumLyricCandidates))
            {
                string id = Id(row, "id"), key = String(row, "accesskey");
                var time = Number(row, "duration");
                if (id.Length is 0 or > 30 || !id.All(char.IsAsciiDigit) || key.Length is 0 or > 300 ||
                    time is not > 0 || Math.Abs(time.Value - recording.Track.DurationMs.Value) > 1200 ||
                    !CatalogMatches(target, recording.Track with { DurationMs = time })) continue;
                JsonDocument details;
                try
                {
                    details = await GetAsync(source,
                        $"https://lyrics.kugou.com/download?ver=1&client=pc&id={id}&accesskey={Uri.EscapeDataString(key)}&fmt=krc&charset=utf8",
                        token).ConfigureAwait(false);
                }
                catch (LyricsProviderException error) when (error.StatusCode == 404) { continue; }
                using (details)
                {
                    var result = details.RootElement;
                    if (Number(result, "status") != 200 || Id(result, "id") != id || String(result, "fmt") != "krc") continue;
                    SourcePair? candidate;
                    try
                    {
                        candidate = ReadKrcPair(recording.Track with { DurationMs = time }, id,
                            $"https://www.kugou.com/song/#hash={recording.Hash}", String(result, "content"), token);
                    }
                    catch (Exception error) when (error is FormatException or DecoderFallbackException or InvalidDataException or JsonException)
                    {
                        continue;
                    }
                    if (candidate is not null) yield return candidate;
                }
            }
        }
    }

    private static SourcePair? ReadKrcPair(Track track, string id, string url, string content, CancellationToken token)
    {
        var bytes = Convert.FromBase64String(content);
        if (bytes.Length <= 4 || !bytes.AsSpan(0, 4).SequenceEqual("krc1"u8)) return null;
        for (int index = 4; index < bytes.Length; index++) bytes[index] ^= KrcMask[(index - 4) % KrcMask.Length];
        using var payload = new MemoryStream(bytes, 4, bytes.Length - 4, writable: false);
        using var decoded = new ZLibStream(payload, CompressionMode.Decompress);
        using var reader = new StreamReader(decoded, StrictUtf8);
        var buffer = new char[8192];
        var text = new StringBuilder();
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (text.Length + count > MaximumDocumentSize) return null;
            text.Append(buffer, 0, count);
        }

        string[] lines = text.ToString().Split('\n', StringSplitOptions.TrimEntries);
        string? language = lines.FirstOrDefault(line => line.StartsWith("[language:", StringComparison.Ordinal) && line.EndsWith(']'));
        if (language is null) return null;
        using var metadata = JsonDocument.Parse(Convert.FromBase64String(language[10..^1]));
        var tracks = Items(Field(metadata.RootElement, "content")).Where(item => Number(item, "type") == 1).Take(2).ToArray();
        if (tracks.Length != 1) return null;
        var translations = Items(Field(tracks[0], "lyricContent")).ToArray();
        var original = new List<(double TimeMs, string Text)>();
        double offset = 0;
        foreach (string line in lines)
        {
            if (line.StartsWith("[offset:", StringComparison.Ordinal) && line.EndsWith(']') &&
                double.TryParse(line[8..^1], NumberStyles.Integer, Invariant, out double value) && Math.Abs(value) <= 3_600_000)
                offset = -value;
            var stamp = KrcLineStamp().Match(line);
            if (!stamp.Success) continue;
            if (original.Count == 2000 || !long.TryParse(stamp.Groups[1].Value, NumberStyles.None, Invariant, out long time) ||
                time > track.DurationMs + 1000) return null;
            string words = KrcWordStamp().Replace(line[stamp.Length..], "").Trim();
            original.Add((time, words));
        }
        // The provider's translation array follows physical KRC lines, including credits and blank lines.
        // Pair the rows before filtering, or a single missing credit could shift the entire translation.
        if (original.Count != translations.Length) return null;
        var rows = new List<SourceRow>(original.Count);
        for (int index = 0; index < original.Count; index++)
        {
            if (translations[index].ValueKind != JsonValueKind.Array ||
                translations[index].EnumerateArray().Any(word => word.ValueKind != JsonValueKind.String)) return null;
            string translation = string.Concat(translations[index].EnumerateArray().Select(word => word.GetString())).Trim();
            var line = original[index];
            if (line.Text.Length > 4000 || translation.Length > 4000) return null;
            rows.Add(new(line.TimeMs, line.Text, translation));
        }
        return FromRows(track, id, url, rows, offset);
    }

    [GeneratedRegex(@"^\[(\d+),\d+\]", RegexOptions.CultureInvariant)]
    private static partial Regex KrcLineStamp();

    [GeneratedRegex(@"<\d+,\d+,\d+>", RegexOptions.CultureInvariant)]
    private static partial Regex KrcWordStamp();
}
