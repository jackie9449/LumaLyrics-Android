using System.Net;
using System.Text.Json;
using LumaLyrics.Core;

namespace LumaLyrics.Infrastructure.Tests;

public sealed class NetEaseAnchoredAlbumTests
{
    const long AppleAlbumId = 93001, NetEaseAlbumId = 94001;
    const string Album = "Synthetic Album R6", Artist = "Synthetic Artist R6";
    const string Original = "[00:02]Fixture signal seven\n[00:38]Fixture signal eight\n[01:29]Fixture signal nine";
    const string Translation = "[00:02]信号甲\n[00:38]信号乙\n[01:29]信号丙";
    static Track TrackAt(int n) => new($"Synthetic Track {n}", Artist, Album, 122000 + 17000 * n);

    [Theory]
    [InlineData("accepted", true)]
    [InlineData("no manual anchor", false)]
    [InlineData("wrong anchor position", false)]
    [InlineData("wrong album artist", false)]
    [InlineData("wrong album count", false)]
    [InlineData("swapped tracks", false)]
    [InlineData("missing duration", false)]
    [InlineData("duration off", false)]
    [InlineData("missing disc", false)]
    [InlineData("different edition", false)]
    [InlineData("conflicting anchors", false)]
    public async Task FetchesOnlyVerifiedAlbumPosition(string variant, bool accepted)
    {
        var http = new Handler(NetEase);
        using var provider = new NetEaseTranslationProvider(http, TimeSpan.Zero, new Handler(Apple));
        var answer = await provider.LookupAnchoredAlbumAsync(TrackAt(2), ReadBinding, default);
        if (accepted)
        {
            Assert.NotNull(answer);
            Assert.Equal(94102L, answer.Id);
            Assert.Equal(Translation, answer.Translated);
            Assert.Equal(1, http.Paths.Count(uri => uri.AbsolutePath == "/api/song/lyric"));
            Assert.Contains("id=94102", http.Paths.Single(uri => uri.AbsolutePath == "/api/song/lyric").Query);
            var provenance = answer.OriginalCandidate.RawJson;
            var binding = new LyricsBinding("1", "2", answer.Original, "NetEase album", false, 0, false, ProviderJson: provenance);
            Assert.True(LibraryPrefetcher.QualityOf(binding, TrackAt(2)));
        }
        else
        {
            Assert.Null(answer);
            Assert.DoesNotContain(http.Paths, uri => uri.AbsolutePath == "/api/song/lyric");
        }

        LyricsBinding? ReadBinding(Track local)
        {
            if (local == TrackAt(1) && variant != "no manual anchor") return Anchor(local, variant == "wrong anchor position" ? 94102 : 94101, NetEaseAlbumId);
            if (local == TrackAt(3) && variant == "conflicting anchors") return Anchor(local, 94501, 95001);
            return null;
        }

        object Apple(Uri uri)
        {
            var header = new { wrapperType = "collection", collectionId = AppleAlbumId, artistId = 93002,
                collectionName = Album, artistName = Artist, trackCount = 3, releaseDate = "2020-01-15T00:00:00Z" };
            object Song(int i) => new { kind = "song", collectionId = AppleAlbumId, trackId = 93100 + i,
                discNumber = 1, trackNumber = i, collectionName = Album, trackName = TrackAt(i).Title,
                artistName = Artist, trackTimeMillis = TrackAt(i).DurationMs };
            return uri.AbsolutePath == "/search"
                ? new { results = new[] { Song(2) } }
                : new { results = new[] { (object)header, Song(1), Song(2), Song(3) } };
        }

        object NetEase(Uri uri)
        {
            if (uri.AbsolutePath == "/api/song/lyric")
                return new { code = 200, lrc = new { lyric = Original }, tlyric = new { lyric = Translation } };
            Assert.Contains("/album/", uri.AbsolutePath);
            var album = new { id = NetEaseAlbumId, name = variant == "different edition" ? Album + " Deluxe" : Album,
                size = variant == "wrong album count" ? 4 : 3,
                artist = new { id = 94002, name = variant == "wrong album artist" ? "Another artist" : Artist } };
            object Song(int i) => new { id = 94100 + i, name = TrackAt(i).Title,
                no = variant == "swapped tracks" && i < 3 ? 3 - i : i,
                cd = i == 3 && variant == "missing disc" ? "" : "1",
                duration = i == 3 ? variant == "missing duration" ? null : TrackAt(i).DurationMs + (variant == "duration off" ? 3000 : 0) : TrackAt(i).DurationMs,
                artists = new[] { new { id = 94002, name = Artist } } };
            return new { code = 200, album, songs = new[] { Song(1), Song(2), Song(3) } };
        }
    }

    static LyricsBinding Anchor(Track track, long songId, long albumId)
        => new("manual", "track", Original, "NetEase", true, 0, false,
            ProviderJson: JsonSerializer.Serialize(new NetEaseOriginal("NetEase", songId, track, Original,
                "https://music.163.com/#/song?id=" + songId, CatalogAlbumId: albumId)));

    sealed class Handler(Func<Uri, object> respond) : HttpMessageHandler
    {
        internal List<Uri> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Paths.Add(uri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(respond(uri))) });
        }
    }
}
