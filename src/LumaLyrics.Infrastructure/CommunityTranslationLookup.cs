using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LumaLyrics.Core;

namespace LumaLyrics.Infrastructure;

public enum CommunityTranslationSource { NetEase, Amll, QqMusic, Kugou }

public sealed record CommunityTranslationCandidate(
    CommunityTranslationSource Source, Track Track, ChineseTranslation Translation);

public sealed record CommunityTranslationSearchResult(
    IReadOnlyList<CommunityTranslationCandidate> Candidates,
    IReadOnlyList<CommunityTranslationSource> UnavailableSources,
    bool HasUnalignedCandidates);

public sealed partial class CommunityTranslationLookup : IDisposable
{
    private const int MaximumCatalogRows = 12, MaximumLyricCandidates = 4, MaximumDocumentSize = 2 * 1024 * 1024;
    private static readonly CommunityTranslationSource[] AlternateSources =
        [CommunityTranslationSource.Amll, CommunityTranslationSource.QqMusic, CommunityTranslationSource.Kugou];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Uri QqReferer = new("https://y.qq.com/");
    private readonly ITranslationProvider netEase;
    private readonly HttpClient http;
    private readonly AppLog? log;
    private readonly long[] retryAfter = new long[4];

    public CommunityTranslationLookup(ITranslationProvider netEase, HttpMessageHandler? handler = null, AppLog? log = null)
    {
        this.netEase = netEase;
        this.log = log;
        http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LumaLyrics/1.3");
    }

    public static string SourceName(CommunityTranslationSource source) => source switch
    {
        CommunityTranslationSource.NetEase => "网易云音乐",
        CommunityTranslationSource.Amll => "AMLL TTML",
        CommunityTranslationSource.QqMusic => "QQ 音乐",
        CommunityTranslationSource.Kugou => "酷狗音乐",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static bool CanTranslate(LyricsDocument original) => original.IsSynced && !original.Instrumental &&
        !TranslationAlignment.IsChinese(string.Join("\n", original.Groups.Select(group => group.Text))) &&
        original.Groups.Any(group => TranslationAlignment.NeedsChineseTranslation(original, group.Text));

    public async Task<CommunityTranslationSearchResult> FindAlternateAsync(Track target, LyricsDocument original,
        CancellationToken token)
    {
        var results = new List<CommunityTranslationSearchResult>();
        if (CanTranslate(original))
        {
            var query = TrackMetadata.FromAppleSession(target);
            foreach (var source in AlternateSources)
            {
                var result = await SearchSourceAsync(query, original, query, source, limit: 1, token).ConfigureAwait(false);
                results.Add(result);
                if (result.Candidates.Count != 0) break;
            }
        }
        return Combine(results);
    }

    public async Task<CommunityTranslationSearchResult> SearchAsync(Track target, LyricsDocument original, Track query,
        CommunityTranslationSource? source, CancellationToken token)
    {
        if (!CanTranslate(original)) return Combine([]);
        CommunityTranslationSource[] sources = source is { } selected ? [selected] : [CommunityTranslationSource.NetEase, .. AlternateSources];
        target = TrackMetadata.FromAppleSession(target);
        var results = await Task.WhenAll(sources.Select(option =>
            SearchSourceAsync(target, original, query, option, MaximumLyricCandidates, token))).ConfigureAwait(false);
        return Combine(results);
    }

    private static CommunityTranslationSearchResult Combine(IEnumerable<CommunityTranslationSearchResult> results)
    {
        var batch = results.ToArray();
        return new(batch.SelectMany(result => result.Candidates).ToArray(),
            batch.SelectMany(result => result.UnavailableSources).ToArray(),
            batch.Any(result => result.HasUnalignedCandidates));
    }

    private async Task<CommunityTranslationSearchResult> SearchSourceAsync(Track target, LyricsDocument original, Track query,
        CommunityTranslationSource source, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var matches = new List<CommunityTranslationCandidate>();
        bool unaligned = false, unavailable = false;
        var local = WithoutTrackCredit(original, target);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var sourceToken = budget.Token;
        try
        {
            var results = source switch
            {
                CommunityTranslationSource.NetEase => ReadNetEaseAsync(target, query, sourceToken),
                CommunityTranslationSource.Amll => ReadAmllAsync(target, query, sourceToken),
                CommunityTranslationSource.QqMusic => ReadQqAsync(target, query, sourceToken),
                CommunityTranslationSource.Kugou => ReadKugouAsync(target, query, sourceToken),
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            await foreach (var pair in results.ConfigureAwait(false))
            {
                sourceToken.ThrowIfCancellationRequested();
                var providerOriginal = WithoutTrackCredit(pair.Original, pair.Track);
                bool qq = source == CommunityTranslationSource.QqMusic;
                var aligned = TranslationAlignment.Align(local, providerOriginal, pair.Translation,
                    $"{SourceName(source)}社区译文 #{pair.Id}", pair.Url, exactSourceTimes: pair.ExactTimes || qq,
                    maximumOriginalTimeDifferenceMs: source == CommunityTranslationSource.Amll ? 2000 : null,
                    allowUntranslatedSourceLines: qq);
                if (aligned is null)
                {
                    unaligned = true;
                    continue;
                }
                matches.Add(new(source, pair.Track, aligned));
                if (matches.Count == limit) break;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is LyricsProviderException or HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            unavailable = true;
            // Provider requests may contain catalog search text or a temporary lyric download key.
            log?.Warn("CommunityTranslations", $"{SourceName(source)} lookup unavailable ({error.GetType().Name}).");
        }
        token.ThrowIfCancellationRequested();
        return new(matches, unavailable ? [source] : [], unaligned);
    }

    private async IAsyncEnumerable<SourcePair> ReadNetEaseAsync(Track target, Track query,
        [EnumeratorCancellation] CancellationToken token)
    {
        var manual = netEase is NetEaseTranslationProvider provider
            ? await provider.SearchManualTranslationsAsync(query, token).ConfigureAwait(false) as LyricsLookupResult : null;
        var candidates = manual is null ? await netEase.LookupAsync(query, token).ConfigureAwait(false)
            : manual.TranslationCandidates ?? [];
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Translated) || !NetEaseTranslationProvider.RecordingMatches(target, candidate) ||
                !AutomaticLyricsMatcher.Assess(candidate.OriginalCandidate).Accepted) continue;
            if (FromLrc(candidate.Track, candidate.Id.ToString(Invariant), candidate.SourceUrl,
                candidate.Original, candidate.Translated) is { } pair) yield return pair;
        }
        if (manual?.UnavailableSources.Count > 0) throw new LyricsProviderException("网易云译文查询未完整完成。");
    }

    private static string SearchText(Track query) => $"{query.Title.Trim()} {query.Artist.Trim()}".Trim();

    private static bool CatalogMatches(Track target, Track candidate)
    {
        if (target.DurationMs is not > 0 || candidate.DurationMs is not > 0) return false;
        var difference = Math.Abs(target.DurationMs.Value - candidate.DurationMs.Value);
        var score = MatchRules.Score(target, new(0, candidate, null, null, false));
        return score.Eligible && score.Score >= .80 && difference <= 2000 &&
            (difference <= 1000 || MatchRules.AlbumMatches(target.Album, candidate.Album));
    }

    private async Task<JsonDocument> GetAsync(CommunityTranslationSource source, string url, CancellationToken token)
    {
        if (Interlocked.Read(ref retryAfter[(int)source]) > DateTimeOffset.UtcNow.UtcTicks)
            throw new LyricsProviderException("译文来源暂时限流。", 429);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (source == CommunityTranslationSource.QqMusic) request.Headers.Referrer = QqReferer;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            Interlocked.Exchange(ref retryAfter[(int)source],
                (retry?.Date ?? DateTimeOffset.UtcNow + (retry?.Delta ?? TimeSpan.FromMinutes(1))).UtcTicks);
        }
        if (!response.IsSuccessStatusCode)
            throw new LyricsProviderException("译文接口暂不可用。", (int)response.StatusCode);
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaximumDocumentSize) throw new InvalidDataException("译文来源响应过大。");
            buffer.Write(bytes, 0, count);
        }
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static IEnumerable<JsonElement> Items(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];

    private static string String(JsonElement row, string name)
    {
        var field = Field(row, name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    }

    private static string Id(JsonElement row, string name)
    {
        var field = Field(row, name);
        return field.ValueKind == JsonValueKind.Number ? field.GetRawText() : String(row, name);
    }

    private static double? Number(JsonElement row, string name) =>
        double.TryParse(Id(row, name), NumberStyles.Float, Invariant, out double value) && double.IsFinite(value) ? value : null;

    private static void RequireStatus(JsonElement row, string name, int status)
    {
        if (Number(row, name) != status) throw new LyricsProviderException("译文来源返回了不可用状态。");
    }

    private static SourcePair? FromLrc(Track track, string id, string url, string original, string translation)
    {
        var parser = new LrcParser();
        var source = parser.Parse(original);
        var translated = parser.Parse(translation);
        return source.IsSynced && translated.IsSynced ? new(track, id, url, source, translated) : null;
    }

    private static LyricsDocument WithoutTrackCredit(LyricsDocument document, Track track)
    {
        if (string.IsNullOrWhiteSpace(track.Title) || string.IsNullOrWhiteSpace(track.Artist)) return document;
        string credit = MatchRules.Normalize($"{track.Title} - {track.Artist}");
        var groups = document.Groups.Select(group => group.TimeMs <= 5000 && group.Lines.Length == 1 &&
            group.Lines[0].Contains(" - ", StringComparison.Ordinal) &&
            MatchRules.Normalize(group.Lines[0]) == credit ? group with { Lines = [""] } : group).ToArray();
        // Keep the exact raw original and group indexes used to bind the selected translation.
        return document with { Groups = groups };
    }

    private static SourcePair? FromRows(Track track, string id, string url, List<SourceRow> rows, double offset = 0)
    {
        if (rows.Count < 3) return null;
        var groups = rows.GroupBy(row => row.TimeMs).OrderBy(group => group.Key).ToArray();
        var source = groups.Select(g => new TimedLineGroup(g.Key, g.Select(row => row.Original).ToArray())).ToArray();
        var translated = groups.Select(g => new TimedLineGroup(g.Key,
            g.Select(row => row.Translation).Where(text => text.Length > 0).ToArray())).ToArray();
        if (translated.All(line => line.Lines.Length == 0)) return null;
        return new(track, id, url, new("", source, offset, []),
            new(string.Join("\n", translated.Select(g => g.Text)), translated, offset, []), ExactTimes: true);
    }

    public void Dispose() => http.Dispose();

    private sealed record SourcePair(Track Track, string Id, string Url, LyricsDocument Original, LyricsDocument Translation,
        bool ExactTimes = false);
    private sealed record SourceRow(double TimeMs, string Original, string Translation);
}
