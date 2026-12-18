using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Handler = Android.OS.Handler;

namespace LumaLyrics.Android;

// Lifecycle and events belong to the main thread. Workers only post results for their own run.
public sealed class AndroidAlbumSourceRunner(AlbumSourceApplier applier, AppleAlbumCatalog catalog,
    PlaybackHistoryStore history, Func<bool> foregroundBusy, Func<bool> wifiOnly, Func<bool> isOnWifi,
    Handler main, AppLog log)
{
    long activeRunId;
    CancellationTokenSource? run;
    string? albumKey;
    public AlbumSourceProgress? Progress { get; private set; }
    public bool IsRunning => run != null;
    public event Action? Changed;
    public event Action<Track, bool>? TrackUpdated;
    public event Action? Finished;

    public void Start(Track seed, AlbumSourcePreference preference, AlbumSourceApplyMode mode, bool translateSeed)
    {
        Cancel();
        long id = Interlocked.Increment(ref activeRunId);
        var source = (mode == AlbumSourceApplyMode.TranslationOnly ? preference.TranslationSource : preference.LyricsSource)!.Value;
        var initial = new AlbumSourceProgress(true, preference.Album, source, mode, 0, 0, 0, 0, 0, 0,
            $"正在读取《{preference.Album}》专辑曲目…");
        if (wifiOnly() && !isOnWifi())
        {
            Progress = initial with { Running = false, Message = "已保存当前曲目与专辑偏好；已开启仅 Wi-Fi 获取，当前未连接 Wi-Fi" };
            Changed?.Invoke();
            Finished?.Invoke();
            return;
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
            void CheckWifi()
            {
                token.ThrowIfCancellationRequested();
                if (wifiOnly() && !isOnWifi()) cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            async Task WatchWifi()
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(1500, monitor.Token);
                        CheckWifi();
                    }
                }
                catch (OperationCanceledException) when (monitor.IsCancellationRequested) { }
            }
            async Task BeforeTrack(CancellationToken ct)
            {
                while (foregroundBusy()) await Task.Delay(250, ct);
                CheckWifi();
            }
            void Report(AlbumSourceProgress p)
            {
                current = p;
                main.Post(() =>
                {
                    if (!OwnsRun()) return;
                    Progress = p with { Message = $"正在为《{p.Album}》应用{AlbumSourceInfo.DisplayName(p.Source)}{AlbumSourceInfo.ModeLabel(p.Mode)}（{p.Completed}/{p.Total}）…" };
                    Changed?.Invoke();
                });
            }
            var watching = WatchWifi();
            string message;
            try
            {
                await BeforeTrack(token);
                current = await applier.ApplyAlbumBatchAsync(seed, new(preference, mode, OwnsRun), catalog, tracks,
                    token, Report, BeforeTrack, (track, result) => main.Post(() =>
                    {
                        if (OwnsRun()) TrackUpdated?.Invoke(track, result.OriginalChanged);
                    }), translateSeed);
                token.ThrowIfCancellationRequested();
                message = Summary(current);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                message = "已断开 Wi-Fi，整专辑应用已暂停";
            }
            catch (Exception error)
            {
                log.Warn("AndroidAlbum", $"Album apply failed ({error.GetType().Name}).");
                current = current with { Failed = current.Failed + 1 };
                message = Summary(current);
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
                run = null;
                albumKey = null;
                Progress = current with { Running = false, Message = message };
                Changed?.Invoke();
                Finished?.Invoke();
            });
        });
    }

    static string Summary(AlbumSourceProgress p)
    {
        if (p.Total <= 1 && p.Updated == 0 && p.SkippedProtected == 0 && p.Failed == 0)
            return $"已保存当前曲目与《{p.Album}》来源偏好；暂未查到其余专辑曲目，后续播放本专辑新曲时将自动沿用";
        return $"《{p.Album}》已应用{AlbumSourceInfo.DisplayName(p.Source)}{AlbumSourceInfo.ModeLabel(p.Mode)}：更新 {p.Updated} 首"
            + (p.SkippedProtected > 0 ? $"，保留手动 {p.SkippedProtected} 首" : "")
            + (p.NotFound > 0 ? $"，未匹配 {p.NotFound} 首" : "")
            + (p.Failed > 0 ? $"，暂不可用 {p.Failed} 首" : "");
    }

    public void CancelIfAlbum(string key)
    {
        if (albumKey == key) Cancel();
    }

    public void Cancel()
    {
        if (run is not { } cancellation || Progress is not { } p) return;
        Interlocked.Increment(ref activeRunId);
        run = null;
        albumKey = null;
        cancellation.Cancel();
        Progress = p with { Running = false, Message = $"已停止《{p.Album}》的整专辑应用（已更新 {p.Updated} 首）" };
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
