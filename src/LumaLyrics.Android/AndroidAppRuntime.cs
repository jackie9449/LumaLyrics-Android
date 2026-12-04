using System.Text.Json;
using Android.Content;
using Android.OS;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using OperationCanceledException = System.OperationCanceledException;

namespace LumaLyrics.Android;

public sealed record AndroidSettings
{
    public bool OverlayVisible { get; init; } = true;
    public bool OverlayLocked { get; init; } = true;
    public bool ShowChineseTranslation { get; init; }
    public string ChineseScript { get; init; } = "original";
    public float OverlayFontSizeSp { get; init; } = 20;
    public float OverlayOpacity { get; init; } = .78f;
    public float OverlayYFraction { get; init; } = .15f;
    public int? OverlayX { get; init; }
    public int? OverlayY { get; init; }
    public string PreferredPackage { get; init; } = "com.apple.android.music";
}

public sealed record LyricRenderFrame(string PrimaryLine, string TranslationLine, string NextLine,
    bool Instrumental, string StatusText, Track? CurrentTrack, PlayState PlayState, double? PositionMs);

internal static class AndroidData
{
    public static T Read<T>(string path, T fallback, AppLog log)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? fallback : fallback; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Warn("AndroidData", $"Could not read {Path.GetFileName(path)}.", e);
            return fallback;
        }
    }

    public static void Write<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, overwrite: true);
    }
}

public sealed class PlaybackHistoryStore
{
    private readonly string path;
    private readonly HashSet<Track> tracks;

    public PlaybackHistoryStore(string root, AppLog log)
    {
        path = Path.Combine(root, "playback-history.json");
        tracks = new(AndroidData.Read<Track[]>(path, [], log));
    }

    public void Add(Track track)
    {
        if (!tracks.Add(track)) return;
        try { AndroidData.Write(path, tracks); }
        catch { tracks.Remove(track); throw; }
    }

    public Track[] Snapshot() => tracks.ToArray();
}

// The activity, service and media callbacks share the main looper. Each lookup
// uses its own SQLite connections on a worker and publishes only current results.
public sealed class AndroidAppRuntime
{
    private static AndroidAppRuntime? instance;
    public static AndroidAppRuntime Get(Context context) => instance ??= new(context.ApplicationContext!);

    private readonly Handler main = new(Looper.MainLooper!);
    private readonly string settingsPath, databasePath;
    private readonly ResilientLyricsProvider provider;
    private readonly TranslationWorkflow workflow;
    private readonly PlaybackClock clock = new();
    private readonly RequestVersion version = new();
    private readonly PlaybackHistoryStore history;
    private CancellationTokenSource? request;
    private PlaybackSnapshot? media;
    private LyricsBinding? binding;
    private LyricsDocument? document;
    private ChineseTranslation? translation;
    private string status = "等待播放器";
    private bool preserveOriginalScript;
    private (string Text, string Mode, bool Preserve, string Result) primaryDisplay, nextDisplay, translationDisplay;
    private int foregroundLookup;

    public string DataRoot { get; }
    public AppLog Log { get; }
    public AndroidSettings Settings { get; private set; }
    public AndroidMediaSessionSource Media { get; }
    public AndroidBatchPrefetchController Batch { get; }
    public bool OverlayRunning { get; internal set; }
    public string? OverlayIssue { get; internal set; }
    public string? MatchSource => binding?.DisplaySource;
    public event Action? Changed;

    private AndroidAppRuntime(Context context)
    {
        DataRoot = Path.Combine(context.FilesDir!.AbsolutePath, "LumaLyricsData");
        PersonalLibraryArchive.EnsureOutsideSoftware(DataRoot);
        Directory.CreateDirectory(DataRoot);
        settingsPath = Path.Combine(DataRoot, "android-settings.json");
        databasePath = Path.Combine(DataRoot, "lyrics.db");
        Log = new(DataRoot);
        Settings = AndroidData.Read(settingsPath, new AndroidSettings(), Log);
        history = new(DataRoot, Log);
        var community = new NetEaseTranslationProvider();
        provider = new(secondary: community, log: Log);
        workflow = new(DataRoot, community);
        Media = new(context, Log, () => Settings.PreferredPackage);
        Batch = new(context, databasePath, provider, history, Log, () => Volatile.Read(ref foregroundLookup) != 0);
        Batch.Cached += track =>
        {
            if (track == media?.Track && (binding is null || binding.StaticFallback)) BeginLookup();
        };
        Media.Changed += OnMediaChanged;
        _ = Media.StartAsync();
    }

    internal void Notify() => Changed?.Invoke();

    public void UpdateSettings(Func<AndroidSettings, AndroidSettings> update)
    {
        var old = Settings;
        Settings = update(old);
        if (old == Settings) return;
        try { AndroidData.Write(settingsPath, Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("AndroidData", "Could not save settings.", e); }
        if (old.PreferredPackage != Settings.PreferredPackage) Media.Refresh();
        if (old.ShowChineseTranslation != Settings.ShowChineseTranslation && media is not null)
            BeginLookup(keepDisplay: true);
        Notify();
    }

    private void OnMediaChanged(PlaybackSnapshot? snapshot)
    {
        bool newRecording = (media?.Generation, media?.Revision) != (snapshot?.Generation, snapshot?.Revision);
        media = snapshot;
        clock.Update(snapshot);
        if (snapshot is null || snapshot.Quality == PositionQuality.Unavailable) clock.Invalidate();
        if (newRecording)
        {
            if (snapshot is not null)
            {
                try { history.Add(snapshot.Track); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("AndroidData", "Could not save playback history.", e); }
            }
            BeginLookup();
        }
        Notify();
    }

    private void BeginLookup(bool keepDisplay = false)
    {
        var id = version.Next();
        request?.Cancel();
        request = null;
        if (!keepDisplay)
        {
            binding = null;
            document = null;
            translation = null;
            status = media is null ? "等待播放器" : "正在查找歌词…";
        }
        if (media is not { Track: var track }) return;
        var cancellation = new CancellationTokenSource();
        request = cancellation;
        bool showTranslation = Settings.ShowChineseTranslation;
        _ = Task.Run(async () =>
        {
            var token = cancellation.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                using var lyrics = new LyricsRepository(databasePath);
                var current = lyrics.Find(track);
                PublishBinding(current, current is null ? "正在查找歌词…" : "");
                if (current is null || current.StaticFallback)
                {
                    IReadOnlyList<LyricsCandidate> candidates;
                    Interlocked.Increment(ref foregroundLookup);
                    try { candidates = await provider.LookupAsync(track, token); }
                    finally { Interlocked.Decrement(ref foregroundLookup); }
                    token.ThrowIfCancellationRequested();
                    var choice = AutomaticLyricsMatcher.Select(track, candidates) ?? ExplicitInstrumentalMetadata.TryConfirm(track, candidates);
                    current = choice is { Candidate: var best }
                        ? lyrics.Save(track, best.Content, best.SourceLabel, false, best.Instrumental,
                            providerJson: best.RawJson, preserveReliable: true)
                        : lyrics.SaveStaticFallback(track, candidates) ?? lyrics.FindReadOnly(track);
                    PublishBinding(current, current is null ? "暂无可用歌词" : "");
                }

                if (showTranslation && current is { Plain: false, Instrumental: false })
                {
                    var original = new LrcParser().Parse(current.Raw);
                    if (!original.IsSynced) return;
                    using var translations = new TranslationRepository(DataRoot);
                    var active = translations.FindActive(track, original);
                    if (active is null)
                    {
                        await workflow.PrepareAsync(lyrics, translations, track, onlineLookup: true,
                            createTaskIfMissing: false, token: token);
                        token.ThrowIfCancellationRequested();
                        active = translations.FindActive(track, original);
                    }
                    var result = active?.Record.Translation;
                    Publish(() => translation = result);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                Log.Warn("AndroidLyrics", "Lyric lookup failed.", e);
                Publish(() => status = binding is null ? "歌词暂不可用" : status);
            }
            finally
            {
                main.Post(() =>
                {
                    if (request == cancellation) request = null;
                    cancellation.Dispose();
                });
            }

            void PublishBinding(LyricsBinding? result, string message)
            {
                var parsed = result is { Plain: false, Instrumental: false } ? new LrcParser().Parse(result.Raw) : null;
                Publish(() =>
                {
                    if (binding?.Raw != result?.Raw) translation = null;
                    binding = result;
                    document = parsed;
                    preserveOriginalScript = result?.Raw.Any(c => char.IsLetter(c) && c is
                        >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff' or >= '\uff66' and <= '\uff9f'
                        or >= '\u1100' and <= '\u11ff' or >= '\u3130' and <= '\u318f' or >= '\uac00' and <= '\ud7af') == true;
                    status = message;
                });
            }

            void Publish(Action apply) => main.Post(() =>
            {
                if (!version.IsCurrent(id)) return;
                apply();
                Notify();
            });
        });
    }

    public LyricRenderFrame Frame()
    {
        var track = media?.Track;
        var position = clock.PositionMs;
        var playing = media?.Status ?? PlayState.Closed;
        if (binding?.Instrumental == true) return new("", "", "", true, "纯音乐", track, playing, position);

        string primary = "", next = "", translated = "";
        if (binding?.Plain == true)
        {
            primary = binding.Raw.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        }
        else if (document is { IsSynced: true } && position is double time)
        {
            int index = document.FindIndex(time, binding!.OffsetMs);
            if (index >= 0)
            {
                primary = document.Groups[index].Text;
                if (Settings.ShowChineseTranslation) translated = translation?.TextAt(index) ?? "";
            }
            if (index + 1 < document.Groups.Count) next = document.Groups[index + 1].Text;
        }

        string message = document is { IsSynced: true } && position is null ? "等待播放进度"
            : binding?.Plain == true ? "静态歌词" : status;
        return new(Display(primary, preserveOriginalScript, ref primaryDisplay), Display(translated, false, ref translationDisplay),
            Display(next, preserveOriginalScript, ref nextDisplay), false, message, track, playing, position);
    }

    private string Display(string value, bool preserve, ref (string Text, string Mode, bool Preserve, string Result) cache)
    {
        var mode = Settings.ChineseScript;
        if (cache.Text == value && cache.Mode == mode && cache.Preserve == preserve) return cache.Result;
        string result = value;
        if (!preserve)
        {
            try { result = ChineseScript.Convert(value, mode); }
            catch (InvalidOperationException e) { Log.Warn("AndroidLyrics", "Chinese script conversion unavailable.", e); }
        }
        cache = (value, mode, preserve, result);
        return result;
    }
}
