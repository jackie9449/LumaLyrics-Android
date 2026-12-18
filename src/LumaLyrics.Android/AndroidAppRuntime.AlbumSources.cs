using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Microsoft.Data.Sqlite;

namespace LumaLyrics.Android;

public sealed partial class AndroidAppRuntime
{
    readonly AlbumSourceApplier albumApplier;
    public AndroidAlbumSourceRunner AlbumApply { get; }
    internal long AlbumPreferenceRevision { get; private set; }
    internal const string AlbumCommitError = "当前曲目使用本机 TTML、已有时间偏移或状态已变化，无法应用到整张专辑。";

    public AlbumSourcePreference? GetAlbumSourcePreference(Track? track)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Album)) return null;
        return ReadPreferences<AlbumSourcePreference?>(repo => repo.FindForTrack(track), null);
    }

    public IReadOnlyList<AlbumSourcePreference> GetAlbumSourcePreferences() =>
        ReadPreferences<IReadOnlyList<AlbumSourcePreference>>(repo => repo.GetAllPreferences(), []);

    T ReadPreferences<T>(Func<TranslationRepository,T> read, T empty)
    {
        if (!File.Exists(Path.Combine(DataRoot, "translations.db"))) return empty;
        try
        {
            using var repo = new TranslationRepository(DataRoot, readOnly:true);
            return read(repo);
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException)
        {
            Log.Warn("AndroidAlbum", $"Preference read failed ({error.GetType().Name}).");
            return empty;
        }
    }

    public async Task ClearAlbumSourcePreferenceAsync(string albumKey)
    {
        AlbumApply.CancelIfAlbum(albumKey);
        await Task.Run(() => albumApplier.ClearPreferenceAsync(albumKey));
        AlbumPreferenceRevision++;
        Notify();
    }

    internal Task ApplyManualTranslationToAlbumAsync(AndroidManualTranslationSearch search,
        CommunityTranslationCandidate candidate, bool lockOriginal, CancellationToken token) =>
        ApplySeedAsync(search.Track, lockOriginal ? AlbumSourceApplyMode.LyricsAndTranslation : AlbumSourceApplyMode.TranslationOnly,
            false, () => albumApplier.ApplySeedTranslationAsync(search.Track,candidate,search.AlbumExpectation,lockOriginal,token),token);

    internal Task ApplyManualPairedTranslationToAlbumAsync(AndroidManualTranslationSearch search,
        CommunityPairedTranslationCandidate candidate, AlbumSourceApplyMode mode, CancellationToken token) =>
        ApplySeedAsync(search.Track,mode,false,() =>
        {
            if (search.BlockReason(candidate,allowAlbumAppliedTarget:true) is {} reason)
                throw new InvalidDataException(reason);
            return albumApplier.ApplySeedPairedTranslationAsync(search.Track,candidate,search.AlbumExpectation,
                search.Targets[candidate].ExpectedRevision,token,mode:mode);
        },token);

    internal Task ApplyManualLyricsToAlbumAsync(Track target, LyricsCandidate candidate, AlbumSourceApplyMode mode,
        CancellationToken token) => ApplySeedAsync(target,mode,mode == AlbumSourceApplyMode.LyricsAndTranslation,
            () => albumApplier.ApplySeedLyricsAsync(target,candidate,mode,token),token);

    // Entry points are invoked by MainActivity. Only the database operation runs off the main context.
    async Task ApplySeedAsync(Track target, AlbumSourceApplyMode mode, bool translateSeed,
        Func<Task<AlbumSourceTrackResult>> save, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(target.Album))
            throw new InvalidDataException("当前曲目缺少专辑信息，无法应用到整张专辑。");
        var result = await Task.Run(save,token);
        if (!result.Updated || result.Preference == null) throw new InvalidDataException(AlbumCommitError);
        AlbumPreferenceRevision++;
        Batch.ReloadSavedProgress();
        if (IsCurrentTrack(target)) BeginLookup(keepDisplay: !result.OriginalChanged);
        else Notify();
        AlbumApply.Start(target,result.Preference,mode,translateSeed);
    }

    async Task<T> IndividualAsync<T>(Track track, bool lyricsSlot, string? hash, Func<T> update,
        CancellationToken token = default)
    {
        await albumApplier.Coordinator.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var result = update();
                using var translations = new TranslationRepository(DataRoot);
                translations.RecordIndividualOverride(track,lyricsSlot,hash);
                return result;
            },token).ConfigureAwait(false);
        }
        finally { albumApplier.Coordinator.Release(); }
    }
}
