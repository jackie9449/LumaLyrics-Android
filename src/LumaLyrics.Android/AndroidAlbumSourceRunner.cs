using System.Text.Json;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Handler = Android.OS.Handler;

namespace LumaLyrics.Android;

public enum AlbumSourceStartResult { Started, SavedOnlyWaitingForWifi }

public sealed record PersistedAlbumApplyJob(Track SeedTrack, string AlbumKey, string PreferenceId,
    long LyricsGeneration, long TranslationGeneration, AlbumSourceApplyMode Mode, bool TranslateSeed,
    DateTimeOffset CreatedUtc);

// Lifecycle and events belong to the main thread. Workers only post results for their own run.
public sealed class AndroidAlbumSourceRunner(AlbumSourceApplier applier, AppleAlbumCatalog catalog,
    PlaybackHistoryStore history, ForegroundActivityGate foregroundBusy, Func<bool> wifiOnly, Func<bool> isOnWifi,
    Handler main, AppLog log, string dataRoot, Func<CancellationToken, Task<bool>> ensureOverridesFlushed,
    Func<bool> hasPendingOverrides, Func<Action, CancellationToken, Task> monitorWifi)
{
    private sealed class OverrideProtectionBlockedException : Exception { }
    private const string BlockedMessage = "存在待同步的手动保护记录，整专辑应用已暂缓";
    private readonly string jobPath = Path.Combine(dataRoot, "album-apply-job.json");
    private readonly object jobLock = new();
    long activeRunId;
    CancellationTokenSource? run;
    string? albumKey;
    public AlbumSourceProgress? Progress { get; private set; }
    public bool IsRunning => run != null;
    public event Action? Changed;
    public event Action<Track, bool>? TrackUpdated;
    public event Action? Finished;

    internal PersistedAlbumApplyJob? ReadJob()
    {
        lock (jobLock)
        {
            try
            {
                var job = JsonSerializer.Deserialize<PersistedAlbumApplyJob>(File.ReadAllText(jobPath));
                if (job?.SeedTrack == null || string.IsNullOrWhiteSpace(job.AlbumKey) ||
                    string.IsNullOrWhiteSpace(job.PreferenceId) || job.CreatedUtc == default || !Enum.IsDefined(job.Mode))
                    throw new JsonException();
                return job;
            }
            catch (FileNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                log.Warn("AndroidAlbum", $"Could not read album job ({e.GetType().Name}).");
                return null;
            }
        }
    }

    internal bool MatchesJob(PersistedAlbumApplyJob job) => ReadJob() is { } current &&
        current.AlbumKey == job.AlbumKey && current.PreferenceId == job.PreferenceId &&
        current.LyricsGeneration == job.LyricsGeneration && current.TranslationGeneration == job.TranslationGeneration &&
        current.Mode == job.Mode && current.CreatedUtc == job.CreatedUtc;

    internal void DeleteJob(PersistedAlbumApplyJob job)
    {
        lock (jobLock)
        {
            if (!MatchesJob(job)) return;
            try { File.Delete(jobPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn("AndroidAlbum", $"Could not remove album job ({e.GetType().Name}).");
            }
        }
    }

    public AlbumSourceStartResult Start(Track seed, AlbumSourcePreference preference, AlbumSourceApplyMode mode, bool translateSeed,
        DateTimeOffset? existingCreatedUtc = null)
    {
        bool isResume = existingCreatedUtc.HasValue;
        Cancel(clearPersistedJob: !isResume);
        var job = new PersistedAlbumApplyJob(seed, preference.AlbumKey, preference.PreferenceId,
            preference.LyricsGeneration, preference.TranslationGeneration, mode, translateSeed,
            existingCreatedUtc ?? DateTimeOffset.UtcNow);
        try { lock (jobLock) AndroidData.Write(jobPath, job); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Warn("AndroidAlbum", $"Could not persist album job ({e.GetType().Name}).");
        }
        long id = Interlocked.Increment(ref activeRunId);
        var source = (mode == AlbumSourceApplyMode.TranslationOnly ? preference.TranslationSource : preference.LyricsSource)!.Value;
        var initial = new AlbumSourceProgress(true, preference.Album, source, mode, 0, 0, 0, 0, 0, 0,
            $"正在读取《{preference.Album}》专辑曲目…");
        if (wifiOnly() && !isOnWifi())
        {
            Progress = initial with { Running = false, Message = "已保存当前曲目与专辑偏好；已开启仅 Wi-Fi 获取，当前未连接 Wi-Fi" };
            Changed?.Invoke();
            Finished?.Invoke();
            return AlbumSourceStartResult.SavedOnlyWaitingForWifi;
        }
        var cancellation = run = new CancellationTokenSource();
        albumKey = preference.AlbumKey;
        var tracks = history.Snapshot();
        Progress = initial;
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            var token = cancellation.Token;
            using var monitor = CancellationTokenSource.CreateLinkedTokenSource(token);
            var current = initial;
            bool OwnsRun() => Volatile.Read(ref activeRunId) == id;
            bool blockedByOverrides = false;
            bool CanCommit()
            {
                if (!OwnsRun()) return false;
                if (hasPendingOverrides()) Volatile.Write(ref blockedByOverrides, true);
                return !Volatile.Read(ref blockedByOverrides);
            }
            void CheckWifi()
            {
                token.ThrowIfCancellationRequested();
                if (wifiOnly() && !isOnWifi()) cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            async Task BeforeTrack(CancellationToken ct)
            {
                await foregroundBusy.WaitAsync(ct);
                CheckWifi();
                if (!await ensureOverridesFlushed(ct))
                {
                    Volatile.Write(ref blockedByOverrides, true);
                    throw new OverrideProtectionBlockedException();
                }
                CheckWifi();
            }
            long lastProgressPost = long.MinValue;
            void Report(AlbumSourceProgress p)
            {
                current = p;
                long now = Environment.TickCount64;
                if (lastProgressPost != long.MinValue && now - lastProgressPost < 500 && p.Processed < p.Total) return;
                lastProgressPost = now;
                main.Post(() =>
                {
                    if (!OwnsRun()) return;
                    Progress = p with { Message = $"正在为《{p.Album}》应用{AlbumSourceInfo.DisplayName(p.Source)}{AlbumSourceInfo.ModeLabel(p.Mode)}（{p.Processed}/{p.Total}）…" };
                    Changed?.Invoke();
                });
            }
            var watching = monitorWifi(CheckWifi, monitor.Token);
            bool completed = false;
            string message;
            try
            {
                await BeforeTrack(token);
                current = await applier.ApplyAlbumBatchAsync(seed, new(preference, mode, CanCommit), catalog, tracks,
                    token, Report, BeforeTrack, (track, result) => main.Post(() =>
                    {
                        if (OwnsRun()) TrackUpdated?.Invoke(track, result.OriginalChanged);
                    }), translateSeed, message=>log.Info("AlbumBatch",message));
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref blockedByOverrides)) throw new OverrideProtectionBlockedException();
                completed = current.Failed == 0 && current.Processed == current.Total;
                message = Summary(current);
            }
            catch (OverrideProtectionBlockedException)
            {
                message = BlockedMessage;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                message = "已断开 Wi-Fi，整专辑应用已暂停";
            }
            catch (Exception error)
            {
                log.Warn("AndroidAlbum", $"Album apply failed ({error.GetType().Name}).");
                message = "整专辑应用中断；已处理 " + current.Processed + "/" + current.Total;
            }
            finally
            {
                monitor.Cancel();
                await watching;
            }
            main.Post(() =>
            {
                cancellation.Dispose();
                if (!OwnsRun()) return;
                if (completed && !Volatile.Read(ref blockedByOverrides) && !token.IsCancellationRequested)
                    DeleteJob(job);
                run = null;
                albumKey = null;
                Progress = current with { Running = false, Message = message };
                Changed?.Invoke();
                Finished?.Invoke();
            });
        });
        return AlbumSourceStartResult.Started;
    }

    static string Summary(AlbumSourceProgress p)
    {
        if (p.Total <= 1 && p.SeedSkipped == p.Total)
            return $"已保存当前曲目与《{p.Album}》来源偏好；暂未查到其余专辑曲目，后续播放本专辑新曲时将自动沿用";
        return $"《{p.Album}》已应用{AlbumSourceInfo.DisplayName(p.Source)}{AlbumSourceInfo.ModeLabel(p.Mode)}：更新 {p.Updated} 首"
            + (p.SkippedProtected > 0 ? $"，保留手动 {p.SkippedProtected} 首" : "")
            + (p.MissingOriginal > 0 ? $"，无可用原词 {p.MissingOriginal} 首" : "")
            + (p.MissingTranslation > 0 ? $"，无译文 {p.MissingTranslation} 首" : "")
            + (p.IncompatibleTranslation > 0 ? $"，译文未通过校验 {p.IncompatibleTranslation} 首" : "")
            + (p.OtherNotFound > 0 ? $"，未找到 {p.OtherNotFound} 首" : "")
            + (p.OtherMismatch > 0 ? $"，匹配或质量未通过 {p.OtherMismatch} 首" : "")
            + (p.Instrumental > 0 ? $"，纯音乐 {p.Instrumental} 首" : "")
            + (p.NotRequired > 0 ? $"，无需处理 {p.NotRequired} 首" : "")
            + (p.SeedSkipped > 0 ? $"，当前曲目已应用 {p.SeedSkipped} 首" : "")
            + (p.Failed > 0 ? $"，暂不可用 {p.Failed} 首" : "");
    }

    public void CancelIfAlbum(string key)
    {
        if (ReadJob() is { } job && job.AlbumKey == key) DeleteJob(job);
        if (albumKey == key) Cancel(clearPersistedJob: false);
    }

    public void Cancel(bool clearPersistedJob = true)
    {
        if (clearPersistedJob && ReadJob() is { } job) DeleteJob(job);
        StopRun(suspended: false);
    }

    public void SuspendForShutdown() => StopRun(suspended: true);

    private void StopRun(bool suspended)
    {
        if (run is not { } cancellation || Progress is not { } p) return;
        Interlocked.Increment(ref activeRunId);
        run = null;
        albumKey = null;
        cancellation.Cancel();
        Progress = p with { Running = false, Message = suspended ? "后台任务已中断，将在恢复后继续" : $"已停止《{p.Album}》的整专辑应用（已更新 {p.Updated} 首）" };
        Changed?.Invoke();
        Finished?.Invoke();
    }

    public void Dismiss()
    {
        if (IsRunning) return;
        Progress = null;
        Changed?.Invoke();
    }
}
