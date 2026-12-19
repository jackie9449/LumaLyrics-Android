using System.Globalization;
using System.Text.Json;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Util;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Microsoft.Data.Sqlite;
using OperationCanceledException = System.OperationCanceledException;

namespace LumaLyrics.Android;

public sealed record AndroidLibraryTrackRow(string Source, string PersistentId, Track Track, string State,
    string LyricsKind, string Detail, bool Manual, bool Instrumental, bool Plain);

public enum BatchStartResult { Started, AlreadyRunning, MissingAlbum, WaitingForWifi, TrackChanged }

public sealed class AndroidBatchPrefetchController
{
    private const int MaxMusicDbBytes = 256 * 1024 * 1024;
    private readonly Context context;
    private readonly string database;
    private readonly PlaybackHistoryStore history;
    private readonly AppLog log;
    private readonly Func<Track?> currentTrack;
    private readonly AppleAlbumCatalog albumCatalog;
    private readonly LibraryPrefetcher prefetcher;
    private readonly AndroidTranslationLookup translationLookup;
    private readonly AlbumSourceApplier albumApplier;
    private readonly Func<CancellationToken, Task<bool>> ensureOverridesFlushed;
    private readonly Func<bool> canCommitAlbumPreference;
    private readonly Func<bool> foregroundBusy;
    private readonly Func<bool> wifiOnly;
    private readonly Func<bool> prefetchTranslations;
    private readonly Handler main = new(Looper.MainLooper!);
    private CancellationTokenSource? run;
    private Task retryReset = Task.CompletedTask;
    private bool reloadAfterRun;

    public LibraryProgress Progress { get; private set; } = new(0, 0, 0, 0, false, "未开始");
    internal int LibraryRevision { get; private set; }
    public bool IsRunning => run is not null;
    public event Action? Changed;
    public event Action<Track>? Cached;
    public event Action<Track>? TranslationCached;

    internal AndroidBatchPrefetchController(Context context, string database, ILyricsProvider provider,
        PlaybackHistoryStore history, AppLog log, Func<bool> foregroundBusy, AndroidTranslationLookup translationLookup, AndroidAnchoredAlbumLookup anchoredAlbum, AlbumSourceApplier albumApplier,
        Func<bool> wifiOnly, Func<bool> prefetchTranslations, Func<Track?> currentTrack,
        Func<CancellationToken, Task<bool>> ensureOverridesFlushed, Func<bool> canCommitAlbumPreference)
    {
        this.context = context;
        this.database = database;
        this.history = history;
        this.log = log;
        this.currentTrack = currentTrack;
        albumCatalog = new(log: log);
        this.translationLookup = translationLookup;
        this.albumApplier = albumApplier;
        this.ensureOverridesFlushed = ensureOverridesFlushed;
        this.canCommitAlbumPreference = canCommitAlbumPreference;
        this.foregroundBusy = foregroundBusy;
        this.wifiOnly = wifiOnly;
        this.prefetchTranslations = prefetchTranslations;
        prefetcher = new(database, provider, foregroundBusy, log: log, anchoredFallback: async (track, token) =>
        {
            using var lyrics = new LyricsRepository(database, readOnly: true);
            return await anchoredAlbum.FindMissingOriginalAsync(lyrics, track, token);
        });
        prefetcher.Cached += track => main.Post(() => Cached?.Invoke(track));
        ReloadSavedProgress();
    }

    public void ReloadSavedProgress()
    {
        int revision = ++LibraryRevision;
        if (run is not null)
        {
            reloadAfterRun = true;
            Changed?.Invoke();
            return;
        }
        if (!File.Exists(database)) return;

        string message = Progress.Total == 0 ? "已加载本地记录" : Progress.Message;
        var playing = currentTrack();
        var played = history.Snapshot();
        _ = Task.Run(() =>
        {
            try
            {
                var saved = ReadSavedProgress();
                main.Post(() =>
                {
                    if (run is null && LibraryRevision == revision) Report(saved);
                });
            }
            catch (Exception e) when (e is IOException or SqliteException or InvalidDataException)
            {
                log.Warn("AndroidBatch", "Could not restore batch progress.", e);
                main.Post(() =>
                {
                    if (run is null && LibraryRevision == revision) Changed?.Invoke();
                });
            }
        });

        LibraryProgress ReadSavedProgress()
        {
            using (var repo = new LyricsRepository(database, readOnly: true))
            {
                if (!repo.HasPotentialMislocalizedAlbumTracks()) return repo.GetLibraryProgress(message);
            }

            try
            {
                using var writable = new LyricsRepository(database);
                Track[] knownTracks = playing is null ? [.. played] : [.. played, playing];
                int repaired = writable.RepairMislocalizedAlbumTracks(knownTracks);
                if (repaired > 0) log.Info("AndroidBatch", $"Repaired {repaired} mislocalized album track(s).");
                return writable.GetLibraryProgress(message);
            }
            catch (Exception e) when (e is IOException or SqliteException)
            {
                log.Warn("AndroidBatch", "Could not repair saved album artists.", e);
                using var repo = new LyricsRepository(database, readOnly: true);
                return repo.GetLibraryProgress(message);
            }
        }
    }

    public Task<(IReadOnlyList<AndroidLibraryTrackRow> Rows, int TotalMatches)> LoadLibraryTracksAsync(
        string filter, CancellationToken token) => Task.Run<(IReadOnlyList<AndroidLibraryTrackRow>, int)>(() =>
    {
        if (!File.Exists(database)) return ([], 0);
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var repo = new LyricsRepository(database, readOnly: true);
            using var query = db.CreateCommand();
            query.CommandText = """
                SELECT l.Source,l.PersistentId,l.Title,l.Artist,l.Album,l.Duration,l.State,l.LyricsKind,COALESCE(l.Detail,'')
                FROM LibraryTracks l
                WHERE l.Active=1 AND EXISTS(SELECT 1 FROM LibraryMembership m WHERE m.Source=l.Source AND m.PersistentId=l.PersistentId)
                """;
            using var reader = query.ExecuteReader();
            var bindings = new Dictionary<Track, LyricsBinding?>();
            var matches = new List<AndroidLibraryTrackRow>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var track = new Track(reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetDouble(5));
                if (!bindings.TryGetValue(track, out var binding)) bindings[track] = binding = repo.FindReadOnly(track);
                var row = new AndroidLibraryTrackRow(reader.GetString(0), reader.GetString(1), track,
                    reader.GetString(6), reader.GetString(7), reader.GetString(8), binding?.Manual == true,
                    binding?.Instrumental == true, binding?.Plain == true);
                if (filter switch
                {
                    "unavailable" => row.State is "Missing" or "Incomplete",
                    "error" => row.State == "Error",
                    "synced" => row.State == "Cached" && row.LyricsKind == "Synced" || row.Manual && !row.Instrumental && !row.Plain,
                    "instrumental" => row.LyricsKind == "Instrumental" || row.Instrumental,
                    "all" => true,
                    _ => false
                }) matches.Add(row);
            }
            token.ThrowIfCancellationRequested();
            var ordered = matches.OrderBy(row => row.State switch
            {
                "Error" => 0,
                "Missing" or "Incomplete" => 1,
                "Pending" => 2,
                _ => 3
            }).ThenBy(row => row.Track.Artist).ThenBy(row => row.Track.Album).ThenBy(row => row.Track.Title)
                .Take(120).ToArray();
            token.ThrowIfCancellationRequested();
            return (ordered, matches.Count);
        }
        catch (Exception e) when (e is IOException or SqliteException or InvalidDataException)
        {
            token.ThrowIfCancellationRequested();
            log.Warn("AndroidBatch", "Could not read batch track details.", e);
            return ([], 0);
        }
    }, token);

    internal bool IsOnWifi()
    {
        try
        {
            var manager = context.GetSystemService(Context.ConnectivityService) as global::Android.Net.ConnectivityManager;
            using var network = manager?.ActiveNetwork;
            using var capabilities = network is null ? null : manager?.GetNetworkCapabilities(network);
            return capabilities?.HasTransport(global::Android.Net.TransportType.Wifi) == true;
        }
        catch (Java.Lang.RuntimeException e)
        {
            log.Warn("AndroidBatch", "Could not verify Wi-Fi connectivity.", e);
            return false;
        }
    }

    public Task<string> PreviewSourceAsync(string source, string? path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (source)
        {
            case "history":
                var tracks = history.Snapshot();
                return Task.Run(() => PreviewHistory(tracks, token), token);
            case "album":
                var track = currentTrack();
                return Task.FromResult(!HasValidAlbum(track)
                    ? "当前专辑：等待播放带专辑信息的曲目"
                    : $"当前专辑：{track.Album} · {track.Artist}（开始后将从公开目录查询曲目）");
            case "mediastore":
                return Task.Run(() => PreviewMediaStore(token), token);
            case "json":
            case "musicdb":
                return Task.FromResult(string.IsNullOrWhiteSpace(path) ? "请先选择清单或数据库文件"
                    : $"已选择：{(path.Length > 40 ? "…" + path[^39..] : path)}");
            default:
                return Task.FromResult("");
        }
    }

    private string PreviewHistory(Track[] tracks, CancellationToken token)
    {
        if (tracks.Length == 0) return "播放历史：暂无播放记录";
        int pending = tracks.Length;
        try
        {
            if (File.Exists(database))
            {
                using var repo = new LyricsRepository(database, readOnly: true);
                pending = tracks.Count(track =>
                {
                    token.ThrowIfCancellationRequested();
                    return repo.FindReadOnly(track) is not { } binding ||
                        !binding.Manual && !LibraryPrefetcher.QualityOf(binding, track);
                });
            }
        }
        catch (Exception e) when (e is IOException or SqliteException or InvalidDataException)
        {
            // The history count remains available when the cache can't be read.
        }
        token.ThrowIfCancellationRequested();
        return $"播放历史：共 {tracks.Length} 首（约 {pending} 首待获取）";
    }

    private string PreviewMediaStore(CancellationToken token)
    {
        using var signal = new CancellationSignal();
        using var registration = token.Register(signal.Cancel);
        try
        {
            using var cursor = context.ContentResolver!.Query(MediaStore.Audio.Media.ExternalContentUri!,
                ["_id"], "is_music != 0", null, null, signal);
            int count = cursor?.Count ?? 0;
            token.ThrowIfCancellationRequested();
            return $"本机音频：检测到 {count} 首音乐文件";
        }
        catch (Java.Lang.SecurityException) { return "本机音频：需授予读取音频权限"; }
        catch (global::Android.OS.OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    public Task ResetRetriesAsync()
    {
        if (IsRunning) return Task.CompletedTask;
        if (!retryReset.IsCompleted) return retryReset;
        return retryReset = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(database)) return;
                using var repo = new LyricsRepository(database);
                repo.ResetLibraryRetries();
                var updated = repo.GetLibraryProgress("已清除失败冷却，可重新开始获取");
                main.Post(() =>
                {
                    if (run is null)
                    {
                        ++LibraryRevision;
                        Report(updated);
                    }
                });
            }
            catch (Exception e) when (e is IOException or SqliteException or InvalidDataException)
            {
                log.Warn("AndroidBatch", "Could not reset batch retries.", e);
            }
        });
    }

    public static bool HasValidAlbum([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Track? track) =>
        track is not null && !string.IsNullOrWhiteSpace(track.Title) && !string.IsNullOrWhiteSpace(track.Album);

    internal static string AlbumStartMessage(BatchStartResult result) => result switch
    {
        BatchStartResult.Started => "已开始预缓存当前专辑",
        BatchStartResult.AlreadyRunning => "当前已有批量获取任务正在运行",
        BatchStartResult.MissingAlbum => "当前曲目缺少专辑信息，无法预缓存专辑",
        BatchStartResult.WaitingForWifi => "已开启仅 Wi-Fi 获取，当前未连接 Wi-Fi",
        BatchStartResult.TrackChanged => "当前播放曲目已切换，请重新预缓存专辑",
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    public BatchStartResult CheckStart(string source, Track? expectedTrack = null) =>
        CheckStart(source, expectedTrack, out _);

    private BatchStartResult CheckStart(string source, Track? expectedTrack, out Track? track)
    {
        track = null;
        if (run is not null) return BatchStartResult.AlreadyRunning;
        if (source == "album")
        {
            track = currentTrack();
            if (!HasValidAlbum(track)) return BatchStartResult.MissingAlbum;
            if (expectedTrack is not null &&
                (!string.Equals(track.Title, expectedTrack.Title, StringComparison.Ordinal) ||
                 !string.Equals(track.Artist, expectedTrack.Artist, StringComparison.Ordinal) ||
                 !string.Equals(track.Album, expectedTrack.Album, StringComparison.Ordinal)))
                return BatchStartResult.TrackChanged;
        }
        return wifiOnly() && !IsOnWifi() ? BatchStartResult.WaitingForWifi : BatchStartResult.Started;
    }

    public BatchStartResult Start(string source, string? path, int? maximum, Track? expectedTrack = null)
    {
        var result = CheckStart(source, expectedTrack, out var track);
        if (result is BatchStartResult.AlreadyRunning or BatchStartResult.TrackChanged) return result;
        ++LibraryRevision;
        if (result != BatchStartResult.Started)
        {
            Report(Progress with { Running = false, Message = AlbumStartMessage(result) });
            return result;
        }
        var cancellation = run = new();
        var previousProgress = Progress;
        var pendingReset = retryReset;
        var historyTracks = source == "history" ? history.Snapshot() : [];
        Report(new(0, 0, 0, 0, true, "正在读取批量来源…"));
        _ = Task.Run(async () =>
        {
            using var wifiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            var runToken = wifiCts.Token;
            bool stoppedByWifi = false;
            var monitor = MonitorWifiAsync();
            LibraryProgress? latest = null;
            string? terminalMessage = null;
            prefetcher.Progress += PublishLyricsProgress;
            try
            {
                await pendingReset.WaitAsync(runToken);
                var snapshot = source switch
                {
                    "history" => BuildSnapshot("android:history", historyTracks),
                    "album" => await ReadAlbumAsync(track, runToken),
                    "mediastore" => ReadMediaStore(runToken),
                    "json" => BuildSnapshot("android:json:" + path, await ReadJsonAsync(path, runToken)),
                    "musicdb" => await ReadMusicDbAsync(path, runToken),
                    _ => throw new InvalidDataException("未知的批量歌词来源。")
                };
                runToken.ThrowIfCancellationRequested();
                await prefetcher.RunAsync(snapshot, runToken, maximum);
                runToken.ThrowIfCancellationRequested();
                if (prefetchTranslations() && snapshot.Tracks.Count > 0 && latest is { Running: false } &&
                    !File.Exists(LibraryPrefetcher.PausePath(database)))
                    latest = await CacheTranslationsAsync(snapshot, maximum, latest, CheckWifi, runToken);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested) { terminalMessage = "已暂停"; }
            catch (Exception e)
            {
                terminalMessage = e is InvalidDataException ? e.Message : $"无法读取或处理批量来源（{e.GetType().Name}）";
                log.Warn("AndroidBatch", "Batch failed.", e);
            }
            finally
            {
                prefetcher.Progress -= PublishLyricsProgress;
                wifiCts.Cancel();
                await monitor;
                if (stoppedByWifi)
                {
                    terminalMessage = "已断开 Wi-Fi，批量获取已暂停";
                    log.Info("AndroidBatch", "Batch paused after losing Wi-Fi.");
                }
                main.Post(() =>
                {
                    run = null;
                    cancellation.Dispose();
                    var final = latest ?? previousProgress;
                    Report(final with { Running = false, Message = terminalMessage ?? final.Message });
                    if (reloadAfterRun)
                    {
                        reloadAfterRun = false;
                        ReloadSavedProgress();
                    }
                });
            }

            void PublishLyricsProgress(LibraryProgress progress)
            {
                latest = progress;
                if (progress.Running) main.Post(() => Report(progress));
            }

            void CheckWifi()
            {
                runToken.ThrowIfCancellationRequested();
                if (!wifiOnly() || IsOnWifi()) return;
                stoppedByWifi = true;
                wifiCts.Cancel();
                runToken.ThrowIfCancellationRequested();
            }

            async Task MonitorWifiAsync()
            {
                try
                {
                    while (true)
                    {
                        CheckWifi();
                        await Task.Delay(1500, runToken);
                    }
                }
                catch (OperationCanceledException) when (runToken.IsCancellationRequested) { }
            }
        });
        return BatchStartResult.Started;
    }

    public void Pause() => run?.Cancel();

    private async Task<LibrarySnapshot> ReadAlbumAsync(Track? track, CancellationToken token)
    {
        if (!HasValidAlbum(track))
            throw new InvalidDataException("当前没有可查询专辑目录的播放曲目。");

        main.Post(() => Report(new(0, 0, 0, 0, true, $"正在查询《{track.Album}》专辑曲目…")));
        var album = await albumCatalog.FindAlbumAsync(track, token);
        if (album is null || album.Tracks.Count == 0)
            throw new InvalidDataException("未在公开目录确认当前专辑曲目，可先通过播放历史或手动搜词获取。");

        return new LibrarySnapshot($"android:album:{album.AlbumId}", album.Tracks.Count,
            album.Tracks.Select((t, i) => new LibraryTrack($"{album.AlbumId}:{i + 1}", t)).ToArray(), "");
    }

    private async Task<LibraryProgress> CacheTranslationsAsync(LibrarySnapshot snapshot, int? maximum,
        LibraryProgress lyricProgress, Action checkWifi, CancellationToken token)
    {
        var unique = snapshot.Tracks.Select(item => item.Track).Distinct();
        var tracks = (maximum is > 0 ? unique.Take(maximum.Value) : unique).ToArray();
        using var lyrics = new LyricsRepository(database, readOnly: false);
        using var translations = new TranslationRepository(Path.GetDirectoryName(Path.GetFullPath(database))!);
        log.Info("AndroidBatch", $"Community translation pass started: tracks={tracks.Length}.");
        int translatedCount = 0;
        var states = Enum.GetValues<TranslationLookupState>()
            .Where(state => state != TranslationLookupState.Offline).ToDictionary(state => state, _ => 0);
        long lastReport = 0;
        for (int index = 0; index < tracks.Length; index++)
        {
            while (foregroundBusy()) await Task.Delay(250, token);
            checkWifi();
            long now = System.Environment.TickCount64;
            if (index == 0 || now - lastReport >= 500)
            {
                var progress = lyricProgress with { Running = true, Message = $"正在缓存社区中文译文 ({index + 1}/{tracks.Length})…" };
                main.Post(() => Report(progress));
                lastReport = now;
            }
            try
            {
                var track = tracks[index];
                if (await ensureOverridesFlushed(token))
                {
                    var preferred = await albumApplier.TryApplyTranslationPreferenceOnPlaybackAsync(track, true, token,
                        () => !token.IsCancellationRequested && canCommitAlbumPreference());
                    if (preferred.Updated)
                    {
                        states[TranslationLookupState.Found]++;
                        translatedCount++;
                        main.Post(() => TranslationCached?.Invoke(track));
                        continue;
                    }
                }
                else log.Warn("AndroidAlbum", "Skipped album preference during prefetch: pending overrides.");
                var result = await translationLookup.PrepareAsync(lyrics, translations, track, token);
                states[result.Lookup.State]++;
                if (result.Saved)
                {
                    translatedCount++;
                    main.Post(() => TranslationCached?.Invoke(track));
                }
            }
            catch (Exception e) when (e is IOException or SqliteException or InvalidDataException or HttpRequestException)
            {
                log.Warn("AndroidBatch", "Could not cache a community translation.", e);
            }
        }
        checkWifi();
        log.Info("AndroidBatch", $"Community translation pass finished: added={translatedCount}; " +
            string.Join(", ", states.Select(entry => $"{entry.Key}={entry.Value}")) + ".");
        return lyrics.GetLibraryProgress($"{lyricProgress.Message}；新增译文 {translatedCount} 条");
    }

    private void Report(LibraryProgress progress)
    {
        Progress = progress;
        string summary = $"Batch: total={progress.Total} synced={progress.Synced} instrumental={progress.Instrumental} " +
            $"manual={progress.Manual} pending={progress.Pending} unavailable={progress.Unavailable} errors={progress.Errors} running={progress.Running}";
        Log.Info("LumaLyrics", summary);
        log.Info("AndroidBatch", summary);
        Changed?.Invoke();
    }

    private LibrarySnapshot ReadMediaStore(CancellationToken token)
    {
        var tracks = new List<LibraryTrack>();
        using var signal = new CancellationSignal();
        using var registration = token.Register(signal.Cancel);
        try
        {
            using var cursor = context.ContentResolver!.Query(MediaStore.Audio.Media.ExternalContentUri!,
                ["_id", "title", "artist", "album", "duration"], "is_music != 0", null, "_id ASC", signal);
            if (cursor is null) throw new InvalidDataException("无法读取本机音乐，请检查音频读取权限。");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                var title = cursor.GetString(1);
                if (string.IsNullOrWhiteSpace(title)) continue;
                long duration = cursor.GetLong(4);
                tracks.Add(new(cursor.GetLong(0).ToString(CultureInfo.InvariantCulture),
                    new(title, Known(cursor.GetString(2)), Known(cursor.GetString(3)), duration > 0 ? duration : null)));
            }
        }
        catch (global::Android.OS.OperationCanceledException) when (token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
        }
        return new("android:mediastore", tracks.Count, tracks, "");

        static string Known(string? value) => value is null or "<unknown>" ? "" : value;
    }

    private async Task<Track[]> ReadJsonAsync(string? path, CancellationToken token)
    {
        using var stream = Open(path);
        var entries = await JsonSerializer.DeserializeAsync<Track?[]>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, token);
        if (entries is null) throw new InvalidDataException("JSON 清单必须是曲目数组。");
        return entries.OfType<Track>().Where(track => !string.IsNullOrWhiteSpace(track.Title))
            .Select(track => new Track(track.Title.Trim(), track.Artist ?? "", track.Album ?? "",
                track.DurationMs is > 0 ? track.DurationMs : null)).ToArray();
    }

    private async Task<LibrarySnapshot> ReadMusicDbAsync(string? path, CancellationToken token)
    {
        using var stream = Open(path);
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (bytes.Length + count > MaxMusicDbBytes) throw new InvalidDataException("资料库文件超过 256 MiB。");
            bytes.Write(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        return new AppleMusicLibraryReader().Parse(bytes.ToArray(), path!);
    }

    private Stream Open(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("请选择文件或输入可读取的路径。");
        if (path.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
            return context.ContentResolver!.OpenInputStream(global::Android.Net.Uri.Parse(path)!)
                ?? throw new InvalidDataException("无法打开所选文件。");
        return File.OpenRead(path);
    }

    private static LibrarySnapshot BuildSnapshot(string source, IEnumerable<Track> input)
    {
        var tracks = input.Distinct().Select(track => new LibraryTrack(JsonSerializer.Serialize(new
        {
            track.Title, track.Artist, track.Album, track.DurationMs
        }), track)).ToArray();
        return new(source, tracks.Length, tracks, "");
    }
}
