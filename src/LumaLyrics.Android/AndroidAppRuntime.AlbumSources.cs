using System.Text.Json;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Microsoft.Data.Sqlite;

namespace LumaLyrics.Android;

public sealed record PendingIndividualOverride(Track Track, bool LyricsSlot, string? TranslationOriginalHash,
    string? ExpectedPreferenceId, long ExpectedLyricsGeneration, long ExpectedTranslationGeneration,
    DateTimeOffset RecordedUtc);

public sealed partial class AndroidAppRuntime
{
    readonly AlbumSourceApplier albumApplier;
    public AndroidAlbumSourceRunner AlbumApply { get; }
    internal long AlbumPreferenceRevision { get; private set; }
    internal const string AlbumCommitError = "当前曲目使用本机 TTML、已有时间偏移或状态已变化，无法应用到整张专辑。";

    // Only the repository reads run off the main thread.
    private long cachedAllPrefsRev = -1;
    private IReadOnlyList<AlbumSourcePreference>? cachedAllPrefs;
    private long? loadingAllPrefsRev;
    private bool pendingAllPrefsReload;

    private readonly record struct TrackPrefKey(Track Track, long Revision);
    private TrackPrefKey? cachedTrackKey, loadingTrackKey, desiredTrackKey;
    private bool cachedTrackHasValue;
    private AlbumSourcePreference? cachedTrackPref;

    public AlbumSourcePreference? GetAlbumSourcePreference(Track? track)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Album)) return null;
        if (cachedTrackHasValue && cachedTrackKey == new TrackPrefKey(track, AlbumPreferenceRevision))
            return cachedTrackPref;
        return ReadPreferences<AlbumSourcePreference?>(repo => repo.FindForTrack(track), null, out _);
    }

    public IReadOnlyList<AlbumSourcePreference> GetAlbumSourcePreferences() =>
        cachedAllPrefsRev == AlbumPreferenceRevision && cachedAllPrefs is not null
            ? cachedAllPrefs
            : ReadPreferences<IReadOnlyList<AlbumSourcePreference>>(repo => repo.GetAllPreferences(), [], out _);

    public bool TryGetAlbumSourcePreferences(out IReadOnlyList<AlbumSourcePreference> preferences)
    {
        if (cachedAllPrefsRev == AlbumPreferenceRevision && cachedAllPrefs is not null)
        {
            preferences = cachedAllPrefs;
            return true;
        }
        RequestAllPreferencesLoad();
        preferences = [];
        return false;
    }

    private void RequestAllPreferencesLoad()
    {
        long loadedRev = AlbumPreferenceRevision;
        if (loadingAllPrefsRev is long active)
        {
            if (active != loadedRev) pendingAllPrefsReload = true;
            return;
        }
        loadingAllPrefsRev = loadedRev;
        _ = Task.Run(() =>
        {
            var result = ReadPreferences<IReadOnlyList<AlbumSourcePreference>>(
                repo => repo.GetAllPreferences(), [], out bool succeeded);
            main.Post(() =>
            {
                loadingAllPrefsRev = null;
                bool reload = pendingAllPrefsReload || loadedRev != AlbumPreferenceRevision;
                pendingAllPrefsReload = false;
                if (reload) RequestAllPreferencesLoad();
                else if (succeeded)
                {
                    cachedAllPrefs = result;
                    cachedAllPrefsRev = loadedRev;
                    Notify();
                }
            });
        });
    }

    public bool TryGetAlbumSourcePreference(Track? track, out AlbumSourcePreference? preference)
    {
        preference = null;
        if (track == null || string.IsNullOrWhiteSpace(track.Album))
        {
            desiredTrackKey = null;
            return true;
        }
        var key = new TrackPrefKey(track, AlbumPreferenceRevision);
        desiredTrackKey = key;
        if (cachedTrackHasValue && cachedTrackKey == key)
        {
            preference = cachedTrackPref;
            return true;
        }
        if (loadingTrackKey is null) RequestTrackPreferenceLoad(key);
        return false;
    }

    private void RequestTrackPreferenceLoad(TrackPrefKey loadedKey)
    {
        loadingTrackKey = loadedKey;
        _ = Task.Run(() =>
        {
            var result = ReadPreferences<AlbumSourcePreference?>(
                repo => repo.FindForTrack(loadedKey.Track), null, out bool succeeded);
            main.Post(() =>
            {
                loadingTrackKey = null;
                if (desiredTrackKey is not { } desired) return;
                var latest = new TrackPrefKey(desired.Track, AlbumPreferenceRevision);
                desiredTrackKey = latest;
                if (loadedKey != latest)
                {
                    if (!cachedTrackHasValue || cachedTrackKey != latest)
                        RequestTrackPreferenceLoad(latest);
                    return;
                }
                if (!succeeded) return;
                cachedTrackKey = loadedKey;
                cachedTrackHasValue = true;
                cachedTrackPref = result;
                Notify();
            });
        });
    }

    T ReadPreferences<T>(Func<TranslationRepository, T> read, T empty, out bool succeeded, bool requireDatabase = false)
    {
        succeeded = true;
        if (!File.Exists(Path.Combine(DataRoot, "translations.db")))
        {
            succeeded = !requireDatabase;
            return empty;
        }
        try
        {
            using var repo = new TranslationRepository(DataRoot, readOnly:true);
            return read(repo);
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            succeeded = false;
            Log.Warn("AndroidAlbum", $"Preference read failed ({error.GetType().Name}).");
            return empty;
        }
    }

    public async Task ClearAlbumSourcePreferenceAsync(string albumKey)
    {
        await albumOperationGate.WaitAsync();
        try
        {
            await RequireOverridesFlushedAsync(CancellationToken.None);
            AlbumApply.CancelIfAlbum(albumKey);
            await Task.Run(() => albumApplier.ClearPreferenceAsync(albumKey));
        }
        finally { albumOperationGate.Release(); }
        AlbumPreferenceRevision++;
        Notify();
    }

    internal Task<AlbumSourceStartResult> ApplyManualTranslationToAlbumAsync(AndroidManualTranslationSearch search,
        CommunityTranslationCandidate candidate, bool lockOriginal, CancellationToken token) =>
        ApplySeedAsync(search.Track, lockOriginal ? AlbumSourceApplyMode.LyricsAndTranslation : AlbumSourceApplyMode.TranslationOnly,
            false, () => albumApplier.ApplySeedTranslationAsync(search.Track,candidate,search.AlbumExpectation,lockOriginal,token),token);

    internal Task<AlbumSourceStartResult> ApplyManualPairedTranslationToAlbumAsync(AndroidManualTranslationSearch search,
        CommunityPairedTranslationCandidate candidate, AlbumSourceApplyMode mode, CancellationToken token) =>
        ApplySeedAsync(search.Track,mode,false,() =>
        {
            if (search.BlockReason(candidate,allowAlbumAppliedTarget:true) is {} reason)
                throw new InvalidDataException(reason);
            return albumApplier.ApplySeedPairedTranslationAsync(search.Track,candidate,search.AlbumExpectation,
                search.Targets[candidate].ExpectedRevision,token,mode:mode);
        },token);

    internal Task<AlbumSourceStartResult> ApplyManualLyricsToAlbumAsync(Track target, LyricsCandidate candidate, AlbumSourceApplyMode mode,
        CancellationToken token) => ApplySeedAsync(target,mode,mode == AlbumSourceApplyMode.LyricsAndTranslation,
            () => albumApplier.ApplySeedLyricsAsync(target,candidate,mode,token),token);

    // Entry points are invoked by MainActivity. Only the database operation runs off the main context.
    async Task<AlbumSourceStartResult> ApplySeedAsync(Track target, AlbumSourceApplyMode mode, bool translateSeed,
        Func<Task<AlbumSourceTrackResult>> save, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(target.Album))
            throw new InvalidDataException("当前曲目缺少专辑信息，无法应用到整张专辑。");
        AlbumSourceTrackResult result;
        await albumOperationGate.WaitAsync(token);
        try
        {
            await RequireOverridesFlushedAsync(token);
            result = await Task.Run(save, token);
        }
        finally { albumOperationGate.Release(); }
        if (!result.Updated || result.Preference == null) throw new InvalidDataException(AlbumCommitError);
        AlbumPreferenceRevision++;
        Batch.ReloadSavedProgress();
        if (IsCurrentTrack(target)) BeginLookup(keepDisplay: !result.OriginalChanged);
        else Notify();
        var started = AlbumApply.Start(target, result.Preference, mode, translateSeed);
        if (started == AlbumSourceStartResult.Started) EnsureForegroundForAlbumApply();
        return started;
    }

    private void EnsureForegroundForAlbumApply()
    {
        try
        {
            using var command = LyricsOverlayService.Command(context, LyricsOverlayService.AlbumApplyAction);
            context.StartForegroundService(command);
        }
        catch (Java.Lang.RuntimeException e)
        {
            Log.Warn("AndroidAlbum", $"Could not start foreground service ({e.GetType().Name}).");
        }
    }

    private int resumingAlbum;

    internal void TryResumePendingAlbumApply()
    {
        if (AlbumApply.IsRunning || HasPendingOverrideProtection ||
            Interlocked.CompareExchange(ref resumingAlbum, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var job = AlbumApply.ReadJob();
                if (job == null) return;
                if (DateTimeOffset.UtcNow - job.CreatedUtc > TimeSpan.FromHours(24))
                {
                    AlbumApply.DeleteJob(job);
                    return;
                }
                var preference = ReadPreferences<AlbumSourcePreference?>(
                    repo => repo.GetAllPreferences().FirstOrDefault(p => p.AlbumKey == job.AlbumKey),
                    null, out bool readOk, requireDatabase: true);
                if (!readOk) return;
                if (preference == null || preference.PreferenceId != job.PreferenceId ||
                    preference.LyricsGeneration != job.LyricsGeneration ||
                    preference.TranslationGeneration != job.TranslationGeneration ||
                    !ValidSource(preference, job.Mode))
                {
                    AlbumApply.DeleteJob(job);
                    return;
                }
                if (!await EnsureOverridesFlushedAsync(CancellationToken.None)) return;
                main.Post(() =>
                {
                    if (AlbumApply.IsRunning || HasPendingOverrideProtection ||
                        (Settings.BatchWifiOnly && !Batch.IsOnWifi()) || !AlbumApply.MatchesJob(job)) return;
                    var result = AlbumApply.Start(job.SeedTrack, preference, job.Mode, job.TranslateSeed,
                        existingCreatedUtc: job.CreatedUtc);
                    if (result == AlbumSourceStartResult.Started) EnsureForegroundForAlbumApply();
                });
            }
            catch (Exception e) when (OverrideFailure(e) || e is JsonException)
            {
                Log.Warn("AndroidAlbum", $"Album recovery deferred ({e.GetType().Name}).");
            }
            finally { main.Post(() => { Volatile.Write(ref resumingAlbum, 0); }); }
        });
    }

    private static bool ValidSource(AlbumSourcePreference preference, AlbumSourceApplyMode mode) => mode switch
    {
        AlbumSourceApplyMode.LyricsOnly => preference.LyricsSource != null,
        AlbumSourceApplyMode.TranslationOnly => preference.TranslationSource != null,
        AlbumSourceApplyMode.LyricsAndTranslation => preference.LyricsSource != null &&
            preference.LyricsSource == preference.TranslationSource,
        _ => false
    };

    private readonly SemaphoreSlim albumOperationGate = new(1, 1);
    private readonly List<PendingIndividualOverride> pendingOverrides = [];
    private bool overrideLoaded;
    private volatile bool overrideStoreCorrupted, overrideMemoryOnly;
    private int overridePendingCount;
    private string OverridePath => Path.Combine(DataRoot, "pending-individual-overrides.json");
    public int PendingIndividualOverrideCount => Volatile.Read(ref overridePendingCount);
    public bool HasPendingOverrideProtection =>
        overrideStoreCorrupted || overrideMemoryOnly || PendingIndividualOverrideCount != 0;

    private enum OverrideReadState { Missing, Loaded, ReadFailed }

    // The queue is accessed under albumOperationGate then Coordinator. Commit guards read only published state.
    private OverrideReadState LoadPendingOverridesLocked()
    {
        if (overrideLoaded) return OverrideReadState.Loaded;
        try
        {
            var saved = JsonSerializer.Deserialize<List<PendingIndividualOverride>>(File.ReadAllText(OverridePath));
            if (saved == null || saved.Any(x => x?.Track == null ||
                (!x.LyricsSlot && string.IsNullOrEmpty(x.TranslationOriginalHash)))) throw new JsonException();
            pendingOverrides.InsertRange(0, saved);
        }
        catch (FileNotFoundException)
        {
            overrideLoaded = true;
            overrideStoreCorrupted = false;
            return OverrideReadState.Missing;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            overrideStoreCorrupted = true;
            Log.Warn("AndroidAlbum", $"Cannot read override queue ({e.GetType().Name}).");
            return OverrideReadState.ReadFailed;
        }
        overrideLoaded = true;
        Volatile.Write(ref overridePendingCount, pendingOverrides.Count);
        overrideStoreCorrupted = false;
        return OverrideReadState.Loaded;
    }

    private void SavePendingOverridesLocked()
    {
        if (pendingOverrides.Count > 0) Volatile.Write(ref overridePendingCount, pendingOverrides.Count);
        if (overrideStoreCorrupted)
        {
            overrideMemoryOnly = true;
            return;
        }
        try
        {
            if (pendingOverrides.Count == 0) File.Delete(OverridePath);
            else AndroidData.Write(OverridePath, pendingOverrides);
            overrideMemoryOnly = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            overrideMemoryOnly = true;
            Log.Warn("AndroidAlbum", $"Cannot persist override queue ({e.GetType().Name}).");
        }
        Volatile.Write(ref overridePendingCount, pendingOverrides.Count);
    }

    private static bool OverrideFailure(Exception e) =>
        e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException;

    private bool TryFlushPendingIndividualOverridesLocked()
    {
        if (LoadPendingOverridesLocked() == OverrideReadState.ReadFailed) return false;
        if (pendingOverrides.Count == 0 && !overrideMemoryOnly) return true;
        var remaining = new List<PendingIndividualOverride>();
        foreach (var item in pendingOverrides)
        {
            try
            {
                using var repo = new TranslationRepository(DataRoot);
                var p = repo.FindForTrack(item.Track);
                if (p == null || item.ExpectedPreferenceId != null &&
                    (p.PreferenceId != item.ExpectedPreferenceId ||
                     p.LyricsGeneration != item.ExpectedLyricsGeneration ||
                     p.TranslationGeneration != item.ExpectedTranslationGeneration)) continue;
                repo.RecordIndividualOverride(item.Track, item.LyricsSlot, item.TranslationOriginalHash);
            }
            catch (Exception e) when (OverrideFailure(e))
            {
                remaining.Add(item);
                Log.Warn("AndroidAlbum", $"Override replay deferred ({e.GetType().Name}).");
            }
        }
        pendingOverrides.Clear();
        pendingOverrides.AddRange(remaining);
        SavePendingOverridesLocked();
        return !HasPendingOverrideProtection;
    }

    // Callers hold the outer gate. Release Coordinator before calling any serialized applier method.
    private async Task<T> WithCoordinatorAsync<T>(Func<T> work, CancellationToken token)
    {
        await albumApplier.Coordinator.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(work, token).ConfigureAwait(false); }
        finally { albumApplier.Coordinator.Release(); }
    }

    private async Task<bool> EnsureOverridesFlushedAsync(CancellationToken token)
    {
        await albumOperationGate.WaitAsync(token).ConfigureAwait(false);
        try { return await WithCoordinatorAsync(TryFlushPendingIndividualOverridesLocked, token).ConfigureAwait(false); }
        finally { albumOperationGate.Release(); }
    }

    private async Task RequireOverridesFlushedAsync(CancellationToken token)
    {
        if (!await WithCoordinatorAsync(TryFlushPendingIndividualOverridesLocked, token).ConfigureAwait(false))
            throw new InvalidDataException("存在未同步的手动修改保护记录，已暂缓专辑操作");
    }

    async Task<T> IndividualAsync<T>(Track track, bool lyricsSlot, string? hash, Func<T> update,
        CancellationToken token = default)
    {
        await albumOperationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await WithCoordinatorAsync(() =>
            {
                var result = update();
                TryFlushPendingIndividualOverridesLocked();
                AlbumSourcePreference? expected = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var repo = new TranslationRepository(DataRoot);
                        expected ??= repo.FindForTrack(track);
                        repo.RecordIndividualOverride(track, lyricsSlot, hash);
                        return result;
                    }
                    catch (Exception e) when (OverrideFailure(e))
                    {
                        if (attempt == 0) continue;
                        Log.Warn("AndroidAlbum", $"Manual override queued ({e.GetType().Name}).");
                    }
                }
                pendingOverrides.Add(new(track, lyricsSlot, hash, expected?.PreferenceId,
                    expected?.LyricsGeneration ?? 0, expected?.TranslationGeneration ?? 0, DateTimeOffset.UtcNow));
                SavePendingOverridesLocked();
                return result;
            }, token).ConfigureAwait(false);
        }
        finally { albumOperationGate.Release(); }
    }
}
