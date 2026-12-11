using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Xunit;

namespace LumaLyrics.Infrastructure.Tests;

public sealed class CommunityTranslationLookupTests
{
    private static readonly Track Song = new("Harbor Lights", "Sample Artist", "The Pier", 120_200);
    private static readonly string[] Original = ["We wait beside the harbor", "A lantern guides the tide", "The morning follows slowly"];
    private static readonly string[] Chinese = ["我们在港湾旁等候", "一盏灯引着潮水", "清晨缓缓降临"];
    private static readonly string[] Stamps = ["00:01.000", "00:04.000", "00:08.000"];

    [Fact]
    public async Task AutomaticLookupContinuesAfterAnUnavailableSourceAndRejectsLiveRecording()
    {
        var handler = new StubHandler(request => request.Host switch
        {
            "api.amll.dev" => new(HttpStatusCode.ServiceUnavailable),
            "c.y.qq.com" => Json(new
            {
                code = 0,
                data = new { song = new { list = new[] { QqSong(41, "Harbor Lights (Live)"), QqSong(42, Song.Title) } } }
            }),
            "u.y.qq.com" => Json(new
            {
                code = 0,
                lyric = new { code = 0, data = new { songID = 42, crypt = 0, lyric = Base64(Lrc(Original)), trans = Base64(Lrc(Chinese)) } }
            }),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var lookup = new CommunityTranslationLookup(new EmptyNetEase(), handler);
        var original = new LrcParser().Parse(Lrc(Original));

        var found = await lookup.FindAlternateAsync(Song, original, CancellationToken.None);

        Assert.Equal([CommunityTranslationSource.Amll], found.UnavailableSources);
        Assert.Equal(CommunityTranslationSource.QqMusic, Assert.Single(found.Candidates).Source);
        Assert.Equal(TranslationAlignment.Hash(original.Raw), found.Candidates[0].Translation.SourceHash);
        Assert.Equal(Chinese, found.Candidates[0].Translation.Lines.Select(line => line.Text));
        var request = Assert.Single(handler.Requests, uri => uri.Host == "u.y.qq.com");
        Assert.Contains("\"songID\":42", Uri.UnescapeDataString(request.Query));
    }

    [Fact]
    public async Task QqTranslationLeavesAProviderOmissionBlankAndIgnoresTheTimedTrackCredit()
    {
        string local = Lrc(Original) + "\n[00:12.000]A star shines through the cloudy sky\n[00:15.000]We turn to face the open sea" +
            "\n[00:18.000]The lighthouse burns until the dawn\n[00:21.000]A shadow moves across the shore";
        string source = $"[00:00.000]{Song.Title} - {Song.Artist}\n{local}";
        string translated = Lrc(Chinese) + "\n[00:12.000]一颗星照亮阴云\n[00:15.000]我们转身望向大海\n[00:18.000]灯塔亮到天明";
        var handler = new StubHandler(request => request.Host == "c.y.qq.com"
            ? Json(new { code = 0, data = new { song = new { list = new[] { QqSong(42, Song.Title) } } } })
            : Json(new { code = 0, lyric = new { code = 0, data = new { songID = 42, crypt = 0, lyric = Base64(source), trans = Base64(translated) } } }));
        using var lookup = new CommunityTranslationLookup(new EmptyNetEase(), handler);
        var original = new LrcParser().Parse(local);

        var found = await lookup.SearchAsync(Song, original, Song, CommunityTranslationSource.QqMusic, CancellationToken.None);

        var match = Assert.Single(found.Candidates);
        Assert.Equal(6, match.Translation.Lines.Count);
        Assert.Equal("", match.Translation.TextAt(6));
        Assert.Equal(TranslationAlignment.Hash(local), match.Translation.SourceHash);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3000, false)]
    public async Task AmllChecksOriginalTimelineAndUsesChineseInlineAndSidecarTranslation(int shift, bool accepted)
    {
        var handler = new StubHandler(request => request.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)
            ? Json(new { status = 200, data = new { items = new[] { AmllRecord() } } })
            : Json(new { status = 200, data = AmllRecord(Ttml(shift)) }));
        using var lookup = new CommunityTranslationLookup(new EmptyNetEase(), handler);
        var original = new LrcParser().Parse(Lrc(Original, ["00:01.000", "00:01.160", "00:01.320"]));

        var found = await lookup.SearchAsync(Song, original, Song, CommunityTranslationSource.Amll,
            CancellationToken.None);

        if (!accepted)
        {
            Assert.Empty(found.Candidates);
            Assert.True(found.HasUnalignedCandidates);
            return;
        }
        var match = Assert.Single(found.Candidates);
        Assert.Equal(CommunityTranslationSource.Amll, match.Source);
        Assert.Equal(Chinese, match.Translation.Lines.Select(line => line.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KugouChecksPhysicalRowsBeforePairingTranslation(bool complete)
    {
        const string hash = "0123456789ABCDEF0123456789ABCDEF";
        var handler = new StubHandler(request => request.Host switch
        {
            "mobiles.kugou.com" => Json(new
            {
                status = 1,
                data = new { info = new[] { new { hash, songname = Song.Title, singername = Song.Artist, album_name = Song.Album, duration = 120 } } }
            }),
            "krcs.kugou.com" => Json(new { status = 200, candidates = new[] { new { id = "12", accesskey = "fixture", duration = 120_200 } } }),
            "lyrics.kugou.com" => Json(new { status = 200, id = "12", fmt = "krc", content = Krc(complete) }),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var lookup = new CommunityTranslationLookup(new EmptyNetEase(), handler);
        var original = new LrcParser().Parse(Lrc(Original));

        var found = await lookup.SearchAsync(Song, original, Song, CommunityTranslationSource.Kugou,
            CancellationToken.None);

        if (!complete) Assert.Empty(found.Candidates);
        else
        {
            var match = Assert.Single(found.Candidates);
            Assert.Equal(Chinese, match.Translation.Lines.Select(line => line.Text));
            Assert.DoesNotContain("fixture", match.Translation.SourceUrl);
        }
    }

    [Fact]
    public void ManualSelectionChecksRevisionAndIsProtectedFromAutomaticWrites()
    {
        var root = Directory.CreateTempSubdirectory("luma-manual-translation-test");
        try
        {
            var parser = new LrcParser();
            var original = parser.Parse(Lrc(Original));
            var source = TranslationAlignment.Align(original, original, parser.Parse(Lrc(Chinese)),
                "Fixture", "https://example.invalid/translation")!;
            using var translations = new TranslationRepository(root.FullName);
            Assert.True(translations.SaveMissing(Song, source));
            var previous = translations.FindActive(Song, original)!;
            var selected = source with { Source = "Manual fixture" };

            Assert.False(translations.SaveManualSelection(Song, original, selected, expectedRevision: null));
            Assert.True(translations.SaveManualSelection(Song, original, selected, previous.Revision));
            Assert.False(translations.SaveManualSelection(Song, original, source, previous.Revision));
            Assert.False(translations.SaveMissing(Song, source));
            Assert.True(translations.FindActive(Song, original)!.Record.Manual);
            Assert.Null(translations.FindActive(Song, parser.Parse(original.Raw + "\n[00:19.000]The tide turns")));
            Assert.Single(translations.ReadHistory(Song, source.SourceHash));
        }
        finally { root.Delete(recursive: true); }
    }

    private static object QqSong(int id, string title) => new
    {
        songid = id, songmid = $"QQ{id}", songname = title, albumname = Song.Album, singer = new[] { new { name = Song.Artist } }, interval = 120
    };

    private static object AmllRecord(string lyrics = "") => new
    {
        id = 355, musicNames = new[] { Song.Title }, artistNames = new[] { Song.Artist },
        albumNames = new[] { Song.Album }, lyrics
    };

    private static string Ttml(int shift) => $"""
        <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata" xmlns:itunes="http://music.apple.com/lyric-ttml-internal">
          <head><metadata><itunes:iTunesMetadata><itunes:translations><itunes:translation xml:lang="zh-Hans">
            <itunes:text for="L3">{Chinese[2]}</itunes:text>
          </itunes:translation></itunes:translations></itunes:iTunesMetadata></metadata></head>
          <body dur="2.000s"><div>
            <p begin="{1000 + shift}ms" itunes:key="L1">{Original[0]}<span ttm:role="x-bg">Harmony<span ttm:role="x-translation" xml:lang="zh-CN">和声</span></span><span ttm:role="x-translation" xml:lang="zh-CN">{Chinese[0]}</span></p>
            <p begin="{1160 + shift}ms" itunes:key="L2">{Original[1]}<span ttm:role="x-roman" xml:lang="ja-Latn">kana</span><span ttm:role="x-translation" xml:lang="ja">潮が動く</span><span ttm:role="x-translation" xml:lang="zh-Hans">{Chinese[1]}</span></p>
            <p begin="{1320 + shift}ms" itunes:key="L3">{Original[2]}</p>
          </div></body>
        </tt>
        """;

    private static string Krc(bool complete)
    {
        string[][] rows = complete ? [[], .. Chinese.Select(line => new[] { line })] : Chinese.Select(line => new[] { line }).ToArray();
        var languages = JsonSerializer.Serialize(new { content = new[] { new { type = 1, lyricContent = rows } } });
        string payload = $"[language:{Base64(languages)}]\n[0,400]<0,300,0>Lyrics by: Sample\n" +
            string.Join("\n", Original.Select((line, index) => $"[{new[] { 1000, 4000, 8000 }[index]},500]<0,500,0>{line}"));
        using var buffer = new MemoryStream();
        buffer.Write("krc1"u8);
        using (var compressed = new ZLibStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            compressed.Write(Encoding.UTF8.GetBytes(payload));
        var bytes = buffer.ToArray();
        byte[] mask = [64, 71, 97, 119, 94, 50, 116, 71, 81, 54, 49, 45, 206, 210, 110, 105];
        for (int index = 4; index < bytes.Length; index++) bytes[index] ^= mask[(index - 4) % mask.Length];
        return Convert.ToBase64String(bytes);
    }

    private static string Lrc(string[] text, string[]? stamps = null) =>
        string.Join("\n", (stamps ?? Stamps).Zip(text, (stamp, line) => $"[{stamp}]{line}"));
    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class EmptyNetEase : ITranslationProvider
    {
        public Task<IReadOnlyList<TranslationCandidate>> LookupAsync(Track track, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TranslationCandidate>>([]);
    }

    private sealed class StubHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
