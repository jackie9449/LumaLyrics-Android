using System.Globalization;
using System.Text.Json;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Util;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using OperationCanceledException = System.OperationCanceledException;

namespace LumaLyrics.Android;

public sealed class AndroidBatchPrefetchController
{
    private const int MaxMusicDbBytes = 256 * 1024 * 1024;
    private readonly Context context;
    private readonly PlaybackHistoryStore history;
    private readonly AppLog log;
    private readonly LibraryPrefetcher prefetcher;
    private readonly Handler main = new(Looper.MainLooper!);
    private CancellationTokenSource? run;

    public LibraryProgress Progress { get; private set; } = new(0, 0, 0, 0, false, "未开始");
    public bool IsRunning => run is not null;
    public event Action? Changed;
    public event Action<Track>? Cached;

    internal AndroidBatchPrefetchController(Context context, string database, ILyricsProvider provider,
        PlaybackHistoryStore history, AppLog log, Func<bool> foregroundBusy)
    {
        this.context = context;
        this.history = history;
        this.log = log;
        prefetcher = new(database, provider, foregroundBusy, log: log);
        prefetcher.Progress += progress => main.Post(() => Report(progress));
        prefetcher.Cached += track => main.Post(() => Cached?.Invoke(track));
    }

    public void Start(string source, string? path, int? maximum)
    {
        if (run is not null) return;
        var cancellation = run = new();
        var historyTracks = source == "history" ? history.Snapshot() : [];
        Report(new(0, 0, 0, 0, true, "正在读取批量来源…"));
        _ = Task.Run(async () =>
        {
            string? terminalMessage = null;
            try
            {
                var token = cancellation.Token;
                var snapshot = source switch
                {
                    "history" => BuildSnapshot("android:history", historyTracks),
                    "mediastore" => ReadMediaStore(token),
                    "json" => BuildSnapshot("android:json:" + path, await ReadJsonAsync(path, token)),
                    "musicdb" => await ReadMusicDbAsync(path, token),
                    _ => throw new InvalidDataException("未知的批量歌词来源。")
                };
                token.ThrowIfCancellationRequested();
                await prefetcher.RunAsync(snapshot, token, maximum);
                if (token.IsCancellationRequested) terminalMessage = "已暂停";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { terminalMessage = "已暂停"; }
            catch (Exception e)
            {
                terminalMessage = e is InvalidDataException ? e.Message : $"无法读取或处理批量来源（{e.GetType().Name}）";
                log.Warn("AndroidBatch", "Batch failed.", e);
            }
            finally
            {
                main.Post(() =>
                {
                    run = null;
                    cancellation.Dispose();
                    if (terminalMessage is not null || Progress.Running)
                        Report(Progress with { Running = false, Message = terminalMessage ?? "本轮结束" });
                    else Changed?.Invoke();
                });
            }
        });
    }

    public void Pause() => run?.Cancel();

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
