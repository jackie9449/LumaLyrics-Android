using System.Net;
using System.Text.Json;
using LumaLyrics.Core;

namespace LumaLyrics.Infrastructure.Tests;

public sealed class AppleAlbumCatalogTests
{
    private const long AlbumId = 7100;
    private const string AlbumName = "Paper Lanterns", LocalizedName = "紙の灯り", Artist = "Garden Choir";
    private static readonly Track FirstTrack = new("Evening Song", Artist, AlbumName, 180000);
    private static readonly Track SecondTrack = new("Morning Song", Artist, AlbumName, 192000);
    private static readonly Track LocalizedFirst = FirstTrack with { Title = "夕べの歌", Album = LocalizedName };
    private static readonly Track LocalizedSecond = SecondTrack with { Title = "朝の歌", Album = LocalizedName };

    [Fact]
    public async Task VerifiedReleaseReturnsTracksInThePlayingAlbumsLanguageAndCatalogOrder()
    {
        using var catalog = new AppleAlbumCatalog(new CatalogHandler(japaneseAvailable: true));

        var published = await catalog.FindAlbumAsync(FirstTrack, default);
        Assert.NotNull(published);
        Assert.Equal((AlbumId, AlbumName, Artist), (published.AlbumId, published.Name, published.Artist));
        Assert.Equal([FirstTrack, SecondTrack], published.Tracks);

        var localized = await catalog.FindAlbumAsync(LocalizedFirst, default);
        Assert.NotNull(localized);
        Assert.Equal((AlbumId, LocalizedName, Artist), (localized.AlbumId, localized.Name, localized.Artist));
        Assert.Equal([LocalizedFirst, LocalizedSecond], localized.Tracks);
    }

    [Fact]
    public async Task UsOnlyFallbackRequiresOneAlbumAndOneMatchingRecording()
    {
        using var catalog = new AppleAlbumCatalog(new CatalogHandler());
        var published = await catalog.FindAlbumAsync(FirstTrack, default);
        Assert.NotNull(published);
        Assert.Equal((AlbumId, AlbumName, Artist), (published.AlbumId, published.Name, published.Artist));
        Assert.Equal([FirstTrack, SecondTrack], published.Tracks);

        using var ambiguous = new AppleAlbumCatalog(new CatalogHandler(multipleAlbums: true));
        Assert.Null(await ambiguous.FindAlbumAsync(FirstTrack, default));

        using var repeated = new AppleAlbumCatalog(new CatalogHandler(repeatedRecording: true));
        Assert.Null(await repeated.FindAlbumAsync(FirstTrack, default));
    }

    private sealed class CatalogHandler(bool japaneseAvailable = false, bool multipleAlbums = false,
        bool repeatedRecording = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            bool japanese = uri.Query.Contains("country=jp&", StringComparison.Ordinal);
            var first = japanese ? LocalizedFirst : FirstTrack;
            var second = repeatedRecording ? first : japanese ? LocalizedSecond : SecondTrack;
            object[] rows = (uri.AbsolutePath, japanese && !japaneseAvailable) switch
            {
                (_, true) => [],
                ("/search", false) when multipleAlbums => [Song(AlbumId, first, 1), Song(AlbumId + 1, first, 1)],
                ("/search", false) => [Song(AlbumId, first, 1)],
                ("/lookup", false) when uri.Query.Contains($"id={AlbumId}&", StringComparison.Ordinal) =>
                    [Header(first.Album), Song(AlbumId, second, 2), Song(AlbumId, first, 1)],
                _ => throw new InvalidOperationException($"Unexpected test request: {uri}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { results = rows }))
            });
        }

        private static object Header(string album) => new
        {
            wrapperType = "collection", collectionId = AlbumId, artistId = 7300, artistName = Artist,
            collectionName = album, trackCount = 2
        };

        private static object Song(long albumId, Track track, int index) => new
        {
            kind = "song", collectionId = albumId, trackId = albumId * 10 + index, artistName = track.Artist,
            collectionName = track.Album, trackName = track.Title, discNumber = 1, trackNumber = index,
            trackTimeMillis = (long)track.DurationMs!.Value
        };
    }
}
