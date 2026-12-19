using System.IO;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.App;

internal sealed class DesktopAlbumSourceRunner(string root, AlbumSourceApplier applier,
    AlbumOperationCoordinator ops, AppleAlbumCatalog catalog, Func<bool> online,
    Func<bool> foreground, AppLog log)
{
    readonly object sync = new();
    readonly AlbumApplyJobStore jobs = new(root);
    CancellationTokenSource? active;
    PersistedAlbumApplyJob? current;
    Task completion = Task.CompletedTask;
    volatile AlbumSourceProgress? progress;
    internal AlbumSourceProgress? Progress => progress;
    internal string? Title => progress?.Album;
    internal string? ProgressText => progress?.Message;
    internal double Fraction => progress is { Total: > 0 } p ? (double)p.Completed/p.Total : 0;
    internal bool CanStop => progress?.Running == true;
    internal bool CanDismiss => progress?.Running == false;
    internal Task Completion { get { lock(sync) return completion; } }
    internal event Action? Changed;
    internal event Action<Track>? TrackUpdated;

    internal void Start(Track seed, AlbumSourcePreference preference, AlbumSourceApplyMode mode, bool translateSeed)
    {
        var job = new PersistedAlbumApplyJob(seed,preference.AlbumKey,preference.PreferenceId,
            preference.LyricsGeneration,preference.TranslationGeneration,mode,translateSeed,DateTimeOffset.UtcNow,Guid.NewGuid());
        lock(sync)
        {
            jobs.Save(job);
            if(online()) Launch(job,preference);
            else SuspendForShutdown();
        }
    }

    internal void Resume()
    {
        lock(sync)
        {
            if (active != null || !online() || jobs.ReadJob() is not {} job) return;
            if (job.SeedTrack == null) { jobs.DeleteJob(job.JobInstanceId); return; }
            using var repo = new TranslationRepository(root,true);
            var preference = repo.FindForTrack(job.SeedTrack);
            if (preference == null || jobs.ReadValid(preference)?.JobInstanceId != job.JobInstanceId)
            {
                jobs.DeleteJob(job.JobInstanceId);
                return;
            }
            Launch(job,preference);
        }
    }

    void Launch(PersistedAlbumApplyJob job, AlbumSourcePreference preference)
    {
        active?.Cancel();
        var cancellation = active = new();
        current = job;
        var source = job.Mode == AlbumSourceApplyMode.TranslationOnly ? preference.TranslationSource : preference.LyricsSource;
        progress = new(true,preference.Album,source!.Value,job.Mode,0,0,0,0,0,0,"0/0");
        Changed?.Invoke();
        var prior = completion;
        completion = Task.Run(async () =>
        {
            await prior.ConfigureAwait(false);
            var token = cancellation.Token;
            bool Owns() => !token.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref current),job);
            bool CanCommit() => Owns() && online() && !ops.HasPendingOverrideProtection;
            async Task BeforeTrack(CancellationToken ct)
            {
                while (foreground()) await Task.Delay(200,ct).ConfigureAwait(false);
                if (!online() || !await ops.EnsureOverridesFlushedAsync(ct).ConfigureAwait(false) || !CanCommit())
                    throw new OperationCanceledException(ct);
            }
            void Report(AlbumSourceProgress p)
            {
                lock(sync)
                {
                    if (!Owns()) return;
                    progress = p with { Message=$"{p.Completed}/{p.Total}" };
                }
                Changed?.Invoke();
            }
            try
            {
                await BeforeTrack(token);
                using var library = new LyricsRepository(Path.Combine(root,"lyrics.db"),true);
                var tracks = library.GetLibraryQueue(true).Select(m=>m.Track)
                    .Where(track=>MatchRules.CatalogAlbumMatches(preference.Album,track.Album)).ToArray();
                var result = await applier.ApplyAlbumBatchAsync(job.SeedTrack,new(preference,job.Mode,CanCommit),
                    catalog,tracks,token,Report,BeforeTrack,(track,_)=>{if (Owns()) TrackUpdated?.Invoke(track);},job.TranslateSeed);
                lock(sync)
                {
                    if (CanCommit() && result.Completed == result.Total) jobs.DeleteJob(job.JobInstanceId);
                }
                Report(result);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.Warn("DesktopLyrics","Album application interrupted",ex); }
            finally
            {
                lock(sync)
                {
                    if (active == cancellation)
                    {
                        active = null;
                        if (progress is {} p) progress = p with { Running=false };
                    }
                    cancellation.Dispose();
                }
                Changed?.Invoke();
            }
        });
    }

    void Cancel(string? key, bool delete)
    {
        lock(sync)
        {
            if (key == null || current?.AlbumKey == key)
            {
                active?.Cancel();
                current = null;
                active = null;
                if (progress is {} p) progress = p with { Running=false };
            }
            if (delete && jobs.ReadJob() is {} job && (key == null || key == job.AlbumKey))
                jobs.DeleteJob(job.JobInstanceId);
        }
        Changed?.Invoke();
    }

    internal void Stop() => Cancel(null,true);
    internal void CancelIfAlbum(string key) => Cancel(key,true);
    internal void SuspendForShutdown() => Cancel(null,false);
    internal void Dismiss()
    {
        lock(sync) if (CanDismiss) progress = null;
        Changed?.Invoke();
    }
}
