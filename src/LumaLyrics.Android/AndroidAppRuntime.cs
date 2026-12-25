using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using Microsoft.Data.Sqlite;
using OperationCanceledException = System.OperationCanceledException;

namespace LumaLyrics.Android;

public sealed partial record AndroidSettings
{
    private OverlayAppearance? appearance;
    public OverlayAppearance OverlayAppearance
    {
        get => appearance ?? OverlayThemes.All[0].Appearance;
        init => appearance = value;
    }
    public Dictionary<string, OverlayAppearance> OverlayThemeProfiles { get; init; } = [];
    internal bool HasOverlayAppearance => appearance is not null;
    public bool OverlayVisible { get; init; } = true;
    public bool OverlayLocked { get; init; } = true;
    public string UiTheme { get; init; } = AppThemes.Default;
    public string OverlayPreset { get; init; } = "液态玻璃";
    public int OverlayWidthPercent { get; init; } = 92;
    public int OverlayPaddingDp { get; init; } = 12;
    public int OverlayBlankHideSeconds { get; init; } = 10;
    public bool OverlayTwoLines { get; init; } = true;
    public bool OverlayCenterMode { get; init; } = true;
    public bool ShowChineseTranslation { get; init; }
    public string ChineseScript { get; init; } = "original";
    public double GlobalOffsetMs { get; init; }
    public float OverlayFontSizeSp { get; init; } = 20;
    public float OverlayOpacity { get; init; } = .78f;
    public float OverlayYFraction { get; init; } = .15f;
    public int? LandscapeOverlayWidthPercent { get; init; }
    public int? LandscapeOverlayX { get; init; }
    public int? LandscapeOverlayY { get; init; }
    public float? LandscapeOverlayYFraction { get; init; }
    public int? OverlayX { get; init; }
    public int? OverlayY { get; init; }
    public int? OverlayViewportHeight { get; init; }
    public float? OverlayViewportDensity { get; init; }
    public int? LandscapeOverlayViewportHeight { get; init; }
    public float? LandscapeOverlayViewportDensity { get; init; }
    public string PreferredPackage { get; init; } = "com.apple.android.music";
    public bool BatchWifiOnly { get; init; }
    public bool BatchPrefetchTranslations { get; init; }
    public int BatchMaxPerRun { get; init; }
    public bool VerboseDiagnostics { get; init; }
    public string ImmersiveLayout { get; init; } = "split";
    public int ImmersiveFontSizeSp { get; init; } = AndroidImmersiveFonts.DefaultSize;
    public bool AutoImmersiveOnLandscape { get; init; }
}

public sealed record LyricRenderFrame(string PrimaryLine, string TranslationLine, string NextLine,
    bool Instrumental, string StatusText, Track? CurrentTrack, PlayState PlayState, double? PositionMs, int ActiveIndex = -1);

public sealed record ImmersiveLyricLine(int Index, string Primary, string Translation);

public sealed record ImmersiveLyricFrame(IReadOnlyList<ImmersiveLyricLine> Lines, int ActiveIndex, bool IsSynced,
    bool Instrumental, string StatusText, Track? CurrentTrack, PlayState PlayState, double? PositionMs, string PrimaryLanguage);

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
        using (var file = File.Create(temporary)) JsonSerializer.Serialize(file, value);
        File.Move(temporary, path, overwrite: true);
    }
}

public sealed class PlaybackHistoryStore
{
    private readonly string path;
    private readonly HashSet<Track> tracks;
    private readonly AppLog log;
    private readonly object sync = new();
    private bool dirty;
    private bool writing;

    public PlaybackHistoryStore(string root, AppLog log)
    {
        this.log = log;
        path = Path.Combine(root, "playback-history.json");
        tracks = new(AndroidData.Read<Track[]>(path, [], log));
    }

    public void Add(Track track)
    {
        bool start;
        lock (sync)
        {
            if (!tracks.Add(track)) return;
            dirty = true;
            start = !writing;
            if (start) writing = true;
        }
        if (start) _ = Task.Run(FlushLoop);
    }

    public Track[] Snapshot()
    {
        lock (sync) return tracks.ToArray();
    }

    private void FlushLoop()
    {
        bool released = false;
        try
        {
            while (true)
            {
                Track[] snapshot;
                lock (sync)
                {
                    if (!dirty)
                    {
                        writing = false;
                        released = true;
                        return;
                    }
                    snapshot = tracks.ToArray();
                    dirty = false;
                }
                try { AndroidData.Write(path, snapshot); }
                catch (Exception e) { log.Warn("AndroidData", "Could not persist playback history.", e); }
            }
        }
        finally
        {
            // A normal exit may already have handed ownership to a new writer.
            if (!released)
            {
                bool restart;
                lock (sync)
                {
                    restart = dirty;
                    if (!restart) writing = false;
                }
                if (restart) _ = Task.Run(FlushLoop);
            }
        }
    }
}

// The activity, service and media callbacks share the main looper. Each lookup
// uses its own SQLite connections on a worker and publishes only current results.
public sealed partial class AndroidAppRuntime
{
    private static AndroidAppRuntime? instance;
    private static int crashHooksInstalled;
    public static AndroidAppRuntime Get(Context context) => instance ??= new(context.ApplicationContext!);

    private readonly Handler main = new(Looper.MainLooper!);
    internal AndroidPresentationDispatcher Presentation { get; }
    private readonly Context context;
    private readonly string settingsPath, databasePath;
    private readonly ResilientLyricsProvider provider;
    private readonly AndroidTranslationLookup translationLookup;
    private readonly AndroidAnchoredAlbumLookup anchoredAlbum;
    private readonly PlaybackClock clock = new();
    private readonly RequestVersion version = new();
    private readonly PlaybackHistoryStore history;
    private CancellationTokenSource? request;
    private PlaybackSnapshot? media;
    private LyricsBinding? binding;
    private LyricsDocument? document;
    private string? cachedPlainRaw;
    private string cachedPlainFirstLine = "";
    private LyricsDocument? cachedFrameDocument;
    private int cachedFrameIndex = int.MinValue;
    private string cachedFramePrimary = "", cachedFrameNext = "";
    private ChineseTranslation? translation;
    private string status = "等待播放器";
    private bool preserveOriginalScript;
    private (string Text, string Mode, bool Preserve, string Result) primaryDisplay, nextDisplay, translationDisplay;
    private sealed record ImmersiveLinesCache(LyricsDocument? Document, ChineseTranslation? Translation,
        string? Raw, bool ShowTranslation, string Script, IReadOnlyList<ImmersiveLyricLine> Lines, string FirstSample);
    private ImmersiveLinesCache? immersiveLines;
    private readonly ForegroundActivityGate foregroundLookup = new();
    private CancellationTokenSource? translationRequest;
    private IReadOnlyList<TranslationCandidate>? lastLookupTranslations;

    public string DataRoot { get; }
    public AppLog Log { get; }
    public string AppVersionLabel { get; }
    public AndroidSettings Settings { get; private set; }
    public OverlayAppearance EffectiveOverlayAppearance => NormalizeOverlayAppearance(Settings.OverlayAppearance);

    public int GetEffectiveOverlayWidthPercent(bool landscape) => landscape
        ? (Settings.LandscapeOverlayWidthPercent is int lw
            ? Math.Clamp(lw, 30, 100)
            : Math.Clamp((int)Math.Round(Settings.OverlayWidthPercent * 0.62), 35, 72))
        : Math.Clamp(Settings.OverlayWidthPercent, 45, 100);
    public AndroidMediaSessionSource Media { get; }
    private readonly object mediaConsumerGate = new();
    private int mediaConsumers;
    private long screenSuspends, screenResumes, overlayRenderAttempts, notificationPollAttempts, inactivePositionUpdates;
    private volatile bool overlayScreenInteractive = true;
    private long notificationBuilds, notificationSkips, notificationDeferrals;
    internal void RecordNotificationBuild() => Interlocked.Increment(ref notificationBuilds);
    internal void RecordNotificationSkipped() => Interlocked.Increment(ref notificationSkips);
    internal void RecordNotificationDeferred() => Interlocked.Increment(ref notificationDeferrals);

    internal void RecordOverlayScreenState(bool interactive)
    {
        if (overlayScreenInteractive == interactive) return;
        overlayScreenInteractive = interactive;
        if (interactive) Interlocked.Increment(ref screenResumes);
        else Interlocked.Increment(ref screenSuspends);
    }
    internal void RecordOverlayRenderAttempt() => Interlocked.Increment(ref overlayRenderAttempts);
    internal void RecordNotificationPollAttempt() => Interlocked.Increment(ref notificationPollAttempts);

    internal void RefreshMediaAfterScreenWake()
    {
        // Re-anchor using the actual native timestamp after a suspend. Do not
        // synthesize fresh position evidence for a stale player snapshot.
        clock.Invalidate();
        Media.Refresh(requestRebindIfNeeded: false, forcePublish: true);
        Notify();
    }

    public void AcquireMediaConsumer()
    {
        lock (mediaConsumerGate)
            if (++mediaConsumers == 1) Media.SetActiveMode(true);
    }

    public void ReleaseMediaConsumer()
    {
        lock (mediaConsumerGate)
            if (mediaConsumers > 0 && --mediaConsumers == 0) Media.SetActiveMode(false);
    }

    public AndroidBatchPrefetchController Batch { get; }
    public AndroidFontPackDownloader FontPacks { get; }
    public bool OverlayRunning { get; internal set; }
    public string? OverlayIssue { get; internal set; }
    public bool ImmersiveActive { get; private set; }
    public string? MatchSource => binding?.DisplaySource;
    public bool CurrentTrackIsManual => binding?.Manual == true;
    public Track? CurrentTrack => media?.Track;
    public bool CanAdjustSongOffset => binding is { Plain: false, Instrumental: false } && document is { IsSynced: true };
    public double SongOffsetMs => binding?.OffsetMs ?? 0;
    public double GlobalOffsetMs => Settings.GlobalOffsetMs;
    public string LastImportStatus { get; private set; } = "尚未导入";
    public bool Importing { get; private set; }
    public bool HasChineseOriginal { get; private set; }
    public event Action? Changed;
    internal event Action? TimelineChanged;
    private global::Android.Graphics.Bitmap? lastMediaArtwork;

    private AndroidAppRuntime(Context context)
    {
        this.context = context;
        Presentation = new(main);
        DataRoot = Path.Combine(context.FilesDir!.AbsolutePath, "LumaLyricsData");
        PersonalLibraryArchive.EnsureOutsideSoftware(DataRoot);
        Directory.CreateDirectory(DataRoot);
        settingsPath = Path.Combine(DataRoot, "android-settings.json");
        databasePath = Path.Combine(DataRoot, "lyrics.db");
        AppVersionLabel = GetAppVersionLabel(context);
        Log = new(DataRoot);
        FontPacks = new(DataRoot, Log);
        var savedSettings = AndroidData.Read(settingsPath, new AndroidSettings(), Log);
        Settings = NormalizeDisplaySettings(savedSettings);
        Log.VerboseEnabled = Settings.VerboseDiagnostics;
        Log.LogStartup($"Android {AppVersionLabel}", AutomaticLyricsMatcher.PolicyVersion, Settings.VerboseDiagnostics);
        InstallCrashHooks();
        if (!Settings.HasOverlayAppearance && File.Exists(settingsPath))
        {
            var legacy = FindOverlayTheme(Settings.OverlayPreset)?.Appearance ?? OverlayThemes.All[0].Appearance;
            Settings = WithOverlayAppearance(Settings, legacy with
            {
                Font = "",
                FontSize = Settings.OverlayFontSizeSp,
                Opacity = Settings.OverlayOpacity,
                Padding = Settings.OverlayPaddingDp,
                TwoLines = Settings.OverlayTwoLines
            });
        }
        var initialized = AndroidImmersiveFonts.Initialize(Settings);
        if (!ReferenceEquals(initialized, Settings))
        {
            Settings = initialized;
            PersistSettings();
        }
        history = new(DataRoot, Log);
        var community = new NetEaseTranslationProvider(log: Log) { EnablePersonalLabelLookup = true };
        var sharedLookup = new CommunityTranslationLookup(community, log: Log);
        provider = new(secondary: community, log: Log, preferNetEase: true, community: sharedLookup);
        anchoredAlbum = new(community);
        translationLookup = new(DataRoot, new TranslationWorkflow(DataRoot, community), anchoredAlbum,
            sharedLookup, Log);
        Media = new(context, Log, () => Settings.PreferredPackage);
        albumApplier = new(DataRoot,provider,sharedLookup);
        Batch = new(context, databasePath, provider, history, Log, foregroundLookup,
            translationLookup, anchoredAlbum, albumApplier, () => Settings.BatchWifiOnly, () => Settings.BatchPrefetchTranslations, () => Media.Latest?.Track,
            EnsureOverridesFlushedAsync, () => !HasPendingOverrideProtection);
        AlbumApply = new(albumApplier, new AppleAlbumCatalog(log:Log), history,
            foregroundLookup, () => Settings.BatchWifiOnly, Batch.IsOnWifi, main, Log,
            DataRoot, EnsureOverridesFlushedAsync, () => HasPendingOverrideProtection, Batch.NetworkMonitor.WatchAsync);
        AlbumApply.TrackUpdated += (track, originalChanged) =>
        {
            if (IsCurrentTrack(track)) BeginLookup(keepDisplay: !originalChanged);
            else Notify();
        };
        AlbumApply.Finished += () =>
        {
            AlbumPreferenceRevision++;
            Batch.ReloadSavedProgress();
            Notify();
        };
        Batch.Cached += track =>
        {
            if (track == media?.Track && (binding is null || binding.StaticFallback)) BeginLookup();
        };
        Batch.TranslationCached += track =>
        {
            if (IsCurrentTrack(track) && Settings.ShowChineseTranslation && request is null && translationRequest is null)
                BeginTranslationLookup(track, lastLookupTranslations);
        };
        Media.Changed += OnMediaChanged;
        Media.DiagnosticsChanged += Notify;
        _ = Media.StartAsync();
        main.Post(TryResumePendingAlbumApply);
    }

    private static string GetAppVersionLabel(Context context)
    {
        try
        {
            using var info = context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            if (info?.VersionName is { Length: > 0 } name) return $"{name} ({info.LongVersionCode})";
        }
        catch (PackageManager.NameNotFoundException) { }
        return "unknown";
    }

    private void InstallCrashHooks()
    {
        if (Interlocked.Exchange(ref crashHooksInstalled, 1) != 0) return;
        var log = Log;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                log.WriteCrash("UnhandledException", ex, "Fatal unhandled managed exception.");
            else if (args.ExceptionObject is not null)
                log.WriteCrash("UnhandledException", null, $"Fatal unhandled object: {args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
            log.WriteCrash("UnobservedTask", args.Exception, "Unobserved task exception.");
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
            log.WriteCrash("AndroidRuntime", args.Exception, "Unhandled Android runtime exception.");
    }

    internal void Notify() => Changed?.Invoke();

    public void SetImmersiveActive(bool active)
    {
        if (ImmersiveActive == active) return;
        ImmersiveActive = active;
        Notify();
    }

    // Desktop normalization has different size minima and a desktop font fallback.
    internal static OverlayAppearance NormalizeOverlayAppearance(OverlayAppearance value) => value.Normalize() with
    {
        Font = value.Font == "Microsoft YaHei UI" ? "" : value.Font?.Trim() ?? "",
        FontSize = double.IsFinite(value.FontSize) ? Math.Clamp(value.FontSize, 12, 48) : 20,
        Padding = double.IsFinite(value.Padding) ? Math.Clamp(value.Padding, 6, 28) : 12,
        LineGap = double.IsFinite(value.LineGap) ? Math.Clamp(value.LineGap, 0, 24) : 8
    };

    private static OverlayTheme? FindOverlayTheme(string name) =>
        OverlayThemes.All.FirstOrDefault(theme => theme.Name == (name == "极简透明" ? "纯净透明" : name));

    private static OverlayAppearance WithTypography(OverlayAppearance defaults, OverlayAppearance current) =>
        defaults with
        {
            Font = current.Font, FontLanguage = current.FontLanguage, LanguageFonts = current.LanguageFonts,
            FontSize = current.FontSize, Weight = current.Weight, Alignment = current.Alignment,
            TwoLines = current.TwoLines, Animations = current.Animations, TransitionMs = current.TransitionMs
        };

    public void SelectOverlayPreset(string presetName)
    {
        var theme = FindOverlayTheme(presetName);
        if (theme is null) return;
        var current = EffectiveOverlayAppearance;
        var profiles = new Dictionary<string, OverlayAppearance>(Settings.OverlayThemeProfiles ?? [], StringComparer.Ordinal)
        {
            [current.Preset] = current
        };
        var next = profiles.TryGetValue(theme.Name, out var saved) && saved is not null
            ? saved with { Preset = theme.Name } : WithTypography(theme.Appearance, current);
        UpdateSettings(s => WithOverlayAppearance(s with { OverlayThemeProfiles = profiles }, next));
    }

    public void ResetCurrentOverlayTheme()
    {
        var current = EffectiveOverlayAppearance;
        var theme = FindOverlayTheme(current.Preset) ?? OverlayThemes.All[0];
        UpdateOverlayAppearance(_ => WithTypography(theme.Appearance, current));
    }

    public void UpdateOverlayAppearance(Func<OverlayAppearance, OverlayAppearance> update, bool persist = true) =>
        UpdateSettings(s => WithOverlayAppearance(s, update(EffectiveOverlayAppearance)), persist);

    internal static AndroidSettings WithOverlayAppearance(AndroidSettings settings, OverlayAppearance value)
    {
        var next = NormalizeOverlayAppearance(value);
        var profiles = new Dictionary<string, OverlayAppearance>(settings.OverlayThemeProfiles ?? [], StringComparer.Ordinal)
        {
            [next.Preset] = next
        };
        return settings with
        {
            OverlayAppearance = next, OverlayThemeProfiles = profiles, OverlayPreset = next.Preset,
            OverlayFontSizeSp = (float)next.FontSize, OverlayOpacity = (float)next.Opacity,
            OverlayPaddingDp = (int)Math.Round(next.Padding), OverlayTwoLines = next.TwoLines
        };
    }

    public void SetDefaultFontLanguage(string languageTag)
    {
        if (LyricFontLanguages.NormalizeTag(languageTag) is not { } language) return;
        var current = EffectiveOverlayAppearance;
        if (language == current.FontLanguage) return;
        string font = current.LanguageFonts.Fonts.GetValueOrDefault(language) ?? "";
        var choices = current.LanguageFonts.Remove(language);
        if (LanguageFontPreferences.ValidFamily(current.Font))
            choices = choices.Set(current.FontLanguage, current.Font);
        UpdateOverlayAppearance(a => a with { Font = font, FontLanguage = language, LanguageFonts = choices });
    }

    public void SetFontForLanguage(string languageTag, string fontId)
    {
        if (LyricFontLanguages.NormalizeTag(languageTag) is not { } language) return;
        if (fontId.Length == 0)
        {
            RemoveLanguageFont(language);
            return;
        }
        if (!LanguageFontPreferences.ValidFamily(fontId)) return;
        UpdateOverlayAppearance(a => language == a.FontLanguage
            ? a with { Font = fontId }
            : a with { LanguageFonts = a.LanguageFonts.Set(language, fontId) });
    }

    public void RemoveLanguageFont(string languageTag)
    {
        if (LyricFontLanguages.NormalizeTag(languageTag) is not { } language) return;
        UpdateOverlayAppearance(a => language == a.FontLanguage
            ? a with { Font = "" }
            : a with { LanguageFonts = a.LanguageFonts.Remove(language) });
    }

    public async Task ImportFontFileAsync(string pathOrUri, string? languageTag = null)
    {
        await ImportFontFilesAsync([pathOrUri], languageTag).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ImportFontFilesAsync(IReadOnlyList<string> pathsOrUris, string? languageTag = null)
    {
        var imported = await Task.Run(() => AndroidOverlayFonts.ImportBatchAsync(context, DataRoot, pathsOrUris)).ConfigureAwait(false);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Post(() =>
        {
            try
            {
                AndroidOverlayFonts.InvalidateCache();
                SetFontForLanguage(languageTag ?? EffectiveOverlayAppearance.FontLanguage, imported[0]);
                completion.SetResult();
            }
            catch (Exception e) { completion.SetException(e); }
        });
        await completion.Task.ConfigureAwait(false);
        return imported;
    }

    public void UpdateSettings(Func<AndroidSettings, AndroidSettings> update, bool persist = true)
    {
        var old = Settings;
        var next = update(old);
        next = AndroidImmersiveFonts.SyncUiTheme(old, next);
        Settings = NormalizeDisplaySettings(next);
        if (persist) PersistSettings();
        if (old == Settings) return;
        if (old.VerboseDiagnostics != Settings.VerboseDiagnostics)
        {
            Log.VerboseEnabled = Settings.VerboseDiagnostics;
            Log.Info("Diagnostics", $"Verbose diagnostics {(Settings.VerboseDiagnostics ? "enabled" : "disabled")}.");
        }
        if (old.BatchWifiOnly != Settings.BatchWifiOnly) Batch.NetworkMonitor.SignalPolicyChanged();
        if (old.PreferredPackage != Settings.PreferredPackage) Media.Refresh();
        if (old.ShowChineseTranslation != Settings.ShowChineseTranslation && media is { } shown)
        {
            if (!Settings.ShowChineseTranslation) translationRequest?.Cancel();
            else if (request is null) BeginTranslationLookup(shown.Track, lastLookupTranslations);
        }
        Notify();
    }

    private static AndroidSettings NormalizeDisplaySettings(AndroidSettings settings) => settings with
    {
        OverlayBlankHideSeconds = NormalizeBlankHideSeconds(settings.OverlayBlankHideSeconds),
        ImmersiveLayout = settings.ImmersiveLayout == "centered" ? "centered" : "split",
        ImmersiveFontSizeSp = Math.Clamp(settings.ImmersiveFontSizeSp, AndroidImmersiveFonts.MinimumSize, AndroidImmersiveFonts.MaximumSize)
    };

    private static int NormalizeBlankHideSeconds(int seconds) => seconds == 0 ? 0 : Math.Clamp(seconds, 3, 60);

    private readonly AtomicSettingsWriter settingsWriter = new();

    internal void PersistSettings()
    {
        try { settingsWriter.Write(settingsPath, Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("AndroidData", "Could not save settings.", e); }
    }

    public Task<DesktopImportResult> ImportDesktopAsync(string pathOrUri, CancellationToken token = default)
    {
        var completion = new TaskCompletionSource<DesktopImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Post(() => Start());
        return completion.Task;

        async void Start()
        {
            if (Importing)
            {
                completion.TrySetException(new InvalidOperationException("已有桌面导入正在运行。"));
                return;
            }
            Importing = true;
            LastImportStatus = "正在导入…";
            Notify();
            DesktopImportResult? result = null;
            Exception? failure = null;
            try { result = await Task.Run(() => ImportLocalAsync(pathOrUri, token)).ConfigureAwait(false); }
            catch (Exception e) { failure = e; }
            main.Post(() =>
            {
                Importing = false;
                if (result is not null)
                {
                    LastImportStatus = $"已导入 {result.ImportedLyrics} 首原词、{result.ImportedTranslations} 条译文，跳过 {result.SkippedLyrics} 首原词、{result.SkippedTranslations} 条译文。";
                    if (result.ImportedAlbumPreferences > 0 || result.SkippedAlbumPreferences > 0)
                        LastImportStatus = LastImportStatus.TrimEnd('。') + $"，同步 {result.ImportedAlbumPreferences} 项专辑来源偏好"
                            + (result.SkippedAlbumPreferences > 0 ? $"（保留本机 {result.SkippedAlbumPreferences} 项）" : "") + "。";
                    if (result.ImportedFontPreferences is { } synced)
                    {
                        LastImportStatus = LastImportStatus.TrimEnd('。') + "，已同步桌面多语言字体。";
                        UpdateOverlayAppearance(a => a with
                        {
                            Font = synced.Font, FontLanguage = synced.FontLanguage, LanguageFonts = synced.LanguageFonts
                        });
                    }
                    completion.TrySetResult(result);
                }
                else if (failure is OperationCanceledException)
                {
                    LastImportStatus = "导入已取消。";
                    completion.TrySetCanceled(token);
                }
                else
                {
                    LastImportStatus = failure is InvalidDataException ? failure.Message : "导入失败，请检查文件及读取权限。";
                    Log.Warn("AndroidImport", "Desktop import failed.", failure!);
                    completion.TrySetException(failure!);
                }
                if (media is not null) BeginLookup(keepDisplay: true);
                Notify();
            });
        }
    }

    private async Task<DesktopImportResult> ImportLocalAsync(string path, CancellationToken token)
    {
        string? temporary = null;
        try
        {
            if (path.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
            {
                using var uri = global::Android.Net.Uri.Parse(path)!;
                var resolver = context.ContentResolver!;
                string? name = null;
                using (var cursor = resolver.Query(uri, ["_display_name"], null, null, null))
                    if (cursor?.MoveToFirst() == true) name = cursor.GetString(0);
                string extension = Path.GetExtension(name ?? uri.LastPathSegment ?? "").ToLowerInvariant();
                temporary = Path.Combine(context.CacheDir!.AbsolutePath, $"desktop-{Guid.NewGuid():N}{(extension == ".zip" ? ".zip" : ".db")}");
                using var input = resolver.OpenInputStream(uri) ?? throw new IOException("无法打开桌面文件。");
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                path = temporary;
            }
            return DesktopLyricsImport.Import(path, DataRoot, token);
        }
        finally
        {
            if (temporary is not null) File.Delete(temporary);
        }
    }

    public (int Tracks, int LyricsDocs, int Translations) GetCacheSummary()
    {
        return (Count(databasePath, "Tracks"), Count(databasePath, "LyricsDocuments"),
            Count(Path.Combine(DataRoot, "translations.db"), "Translations"));

        static int Count(string path, string table)
        {
            if (!File.Exists(path)) return 0;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = $"SELECT COUNT(*) FROM {table}";
            return Convert.ToInt32(query.ExecuteScalar());
        }
    }

    public string BuildDiagnosticSummary((bool Overlay, bool Listener, bool Notifications)? permissions = null)
    {
        var settings = Settings;
        var snapshot = Media.Latest;
        var batch = Batch.Progress;
        var files = Log.ListFiles();
        string listener = $"ListenerConnected={LyricsNotificationListenerService.IsConnected}";
        var fields = new Dictionary<string, string?>
        {
            ["Device"] = $"{Build.Manufacturer} {Build.Model} · Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt})",
            ["Permissions"] = permissions is { } access
                ? $"Overlay={access.Overlay} Listener={access.Listener} Notifications={access.Notifications} {listener}"
                : listener,
            ["Media"] = $"Preferred={settings.PreferredPackage} Active={Media.PackageName ?? "none"} " +
                $"Sessions={string.Join(",", Media.ActiveSessionPackages)} PlayState={snapshot?.Status ?? PlayState.Closed} " +
                $"PositionQuality={snapshot?.Quality ?? PositionQuality.Unavailable} LastRefreshIssue={Media.LastRefreshIssue ?? "none"}",
            ["PerformanceMedia"] = Media.PerformanceSummary,
            ["NotificationPerformance"] = $"Builds={Interlocked.Read(ref notificationBuilds)} Skips={Interlocked.Read(ref notificationSkips)} Deferred={Interlocked.Read(ref notificationDeferrals)}",
            ["PresentationDeadlines"] = $"Wakes={Presentation.Wakes} Callbacks={Presentation.Callbacks}",
            ["PerformanceOverlay"] = $"Interactive={overlayScreenInteractive} ScreenSuspends={Interlocked.Read(ref screenSuspends)} " +
                $"ScreenResumes={Interlocked.Read(ref screenResumes)} RenderAttempts={Interlocked.Read(ref overlayRenderAttempts)} " +
                $"NotificationPollAttempts={Interlocked.Read(ref notificationPollAttempts)} InactivePositionUpdates={Interlocked.Read(ref inactivePositionUpdates)}",
            ["Track"] = $"{(snapshot?.Track is { } track ? $"publicTitle={Log.SanitizePublicMetadata(track.Title)}; publicArtist={Log.SanitizePublicMetadata(track.Artist)}; publicAlbum={Log.SanitizePublicMetadata(track.Album)}" : "none")} " +
                $"MatchSource={MatchSource ?? "none"} Manual={CurrentTrackIsManual} SongOffsetMs={SongOffsetMs} GlobalOffsetMs={settings.GlobalOffsetMs}",
            ["Overlay"] = $"Running={OverlayRunning} Visible={settings.OverlayVisible} Locked={settings.OverlayLocked} " +
                $"Center={settings.OverlayCenterMode} Preset={settings.OverlayPreset} Issue={OverlayIssue ?? "none"}",
            ["Batch"] = $"Running={Batch.IsRunning} Total={batch.Total} Synced={batch.Synced} Instrumental={batch.Instrumental} " +
                $"Unavailable={batch.Unavailable} Errors={batch.Errors} Pending={batch.Pending} " +
                $"WifiOnly={settings.BatchWifiOnly} PrefetchTrans={settings.BatchPrefetchTranslations} Cap={settings.BatchMaxPerRun}",
            ["Logs"] = $"Verbose={settings.VerboseDiagnostics} Files={files.Count} Crashes={files.Count(file => file.IsCrash)} " +
                $"Bytes={files.Sum(file => file.SizeBytes)} RecentIssues={Log.RecentIssues().Count}"
        };
        return Log.BuildSanitizedSummary($"Android {AppVersionLabel}", AutomaticLyricsMatcher.PolicyVersion, fields, maxIssues: 25);
    }

    public Task<(IReadOnlyList<AppLogFileInfo> Files, string SelectedFile, IReadOnlyList<string> Lines, int TotalMatched, bool Truncated)>
        LoadLogViewAsync(string? fileName, AppLogLevel? minLevel, string? keyword, int maxLines = 250, CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var files = Log.ListFiles();
            string selected = files.FirstOrDefault(file => file.Name == fileName)?.Name
                ?? files.FirstOrDefault()?.Name ?? Path.GetFileName(Log.CurrentLogPath);
            token.ThrowIfCancellationRequested();
            var (lines, total, truncated) = Log.ReadFilteredLines(selected, minLevel, keyword, maxLines);
            token.ThrowIfCancellationRequested();
            return (files, selected, lines, total, truncated);
        }, token);

    public Task<string> BuildDiagnosticExportTextAsync((bool Overlay, bool Listener, bool Notifications)? permissions = null,
        CancellationToken token = default) => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string bundle = Log.BuildDiagnosticBundle(BuildDiagnosticSummary(permissions));
            token.ThrowIfCancellationRequested();
            return bundle;
        }, token);

    public async Task ExportDiagnosticsToUriAsync(global::Android.Net.Uri destinationUri,
        (bool Overlay, bool Listener, bool Notifications)? permissions = null, CancellationToken token = default)
    {
        string bundle = await BuildDiagnosticExportTextAsync(permissions, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var resolver = context.ContentResolver!;
        await using (var stream = resolver.OpenOutputStream(destinationUri, "wt") ??
            resolver.OpenOutputStream(destinationUri) ?? throw new IOException("Could not open the diagnostic export document."))
        {
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            await writer.WriteAsync(bundle.AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }
        Log.Info("Diagnostics", "Exported diagnostic log bundle.");
    }

    public async Task<int> ClearLogsAsync()
    {
        int deleted = await Task.Run(Log.ClearLogs).ConfigureAwait(false);
        main.Post(Notify);
        return deleted;
    }

    public async Task<LyricsLookupResult> SearchManualLyricsAsync(Track query, CancellationToken token,
        Track? target = null, string? sourceFilter = null)
    {
        var result = await Task.Run(() => provider.SearchManualAsync(query, target, sourceFilter, token), token).ConfigureAwait(false);
        return result as LyricsLookupResult ?? new LyricsLookupResult(result);
    }

    internal async Task<AndroidManualTranslationSearch> SearchManualTranslationAsync(Track track, Track query,
        CommunityTranslationSource? source, CancellationToken token)
    {
        foregroundLookup.Enter();
        try
        {
            return await Task.Run(() => translationLookup.SearchManualAsync(track, query, source, token), token)
                .ConfigureAwait(false);
        }
        finally { foregroundLookup.Exit(); }
    }

    internal async Task ApplyManualPairedTranslationAsync(AndroidManualTranslationSearch search,
        CommunityPairedTranslationCandidate candidate, CancellationToken token)
    {
        await IndividualAsync(search.Track, true, candidate.Translation.SourceHash, () =>
        {
            translationLookup.ApplyManualPaired(search, candidate, token);
            return true;
        }, token).ConfigureAwait(false);
        RefreshAfterManualChange(search.Track);
    }

    internal async Task ApplyManualTranslationAsync(AndroidManualTranslationSearch search,
        CommunityTranslationCandidate candidate, CancellationToken token)
    {
        await IndividualAsync(search.Track, false, candidate.Translation.SourceHash, () =>
        {
            translationLookup.ApplyManual(search, candidate, token);
            return true;
        }, token).ConfigureAwait(false);
        main.Post(() =>
        {
            if (IsCurrentTrack(search.Track) && Settings.ShowChineseTranslation) BeginLookup(keepDisplay: true);
            else Notify();
        });
    }

    public async Task<LyricsBinding> ApplyManualCandidateAsync(Track target, LyricsCandidate candidate)
    {
        var saved = await IndividualAsync(target, true, null, () =>
        {
            using var repo = new LyricsRepository(databasePath);
            bool plain = !candidate.Instrumental && string.IsNullOrWhiteSpace(candidate.SyncedLyrics);
            return repo.Save(target, candidate.Content, candidate.SourceLabel + " · 手动选用", manual: true,
                instrumental: candidate.Instrumental, plain: plain, providerJson: candidate.RawJson);
        }).ConfigureAwait(false);
        Log.Info("AndroidLyrics", $"Manually selected {Log.Sanitize(candidate.SourceLabel)} for {TrackLabel(target)}.");
        RefreshAfterManualChange(target);
        return saved;
    }

    public async Task MarkManualInstrumentalAsync(Track target)
    {
        await IndividualAsync(target, true, null, () =>
        {
            using var repo = new LyricsRepository(databasePath);
            return repo.Save(target, "", "手动标记纯音乐", manual: true, instrumental: true, plain: false);
        }).ConfigureAwait(false);
        Log.Info("AndroidLyrics", $"Manually marked instrumental for {TrackLabel(target)}.");
        RefreshAfterManualChange(target);
    }

    public async Task RestoreAutomaticLyricsAsync(Track target)
    {
        await IndividualAsync(target, true, null, () =>
        {
            using var repo = new LyricsRepository(databasePath);
            repo.RestoreAutomatic(target);
            return true;
        }).ConfigureAwait(false);
        Log.Info("AndroidLyrics", $"Restored automatic lyrics for {TrackLabel(target)}.");
        RefreshAfterManualChange(target);
    }

    private string TrackLabel(Track track) => $"{Log.Sanitize(track.Title)} · {Log.Sanitize(track.Artist)}";

    private void RefreshAfterManualChange(Track target) => main.Post(() =>
    {
        Batch.ReloadSavedProgress();
        if (IsCurrentTrack(target)) BeginLookup(keepDisplay: false);
        else Notify();
    });

    private bool IsCurrentTrack(Track target) => media?.Track is { } current &&
        TrackMetadata.FromAppleSession(current).Fingerprint == TrackMetadata.FromAppleSession(target).Fingerprint;

    private void OnMediaChanged(PlaybackSnapshot? snapshot)
    {
        var previous = media;
        bool newRecording = (previous?.Generation, previous?.Revision) != (snapshot?.Generation, snapshot?.Revision);
        media = snapshot;
        clock.Update(snapshot);
        if (snapshot is null || snapshot.Quality == PositionQuality.Unavailable) clock.Invalidate();
        if (newRecording)
        {
            if (snapshot is not null) history.Add(snapshot.Track);
            BeginLookup();
        }
        // Keep the authoritative clock and media actions current while idle,
        // but do not wake inactive UI/service subscribers on a position-only
        // callback. Structural changes still reach notification controls/history.
        bool structural = newRecording || previous?.Status != snapshot?.Status ||
            previous?.Rate != snapshot?.Rate || previous?.Quality != snapshot?.Quality ||
            previous?.CanPlay != snapshot?.CanPlay || previous?.CanPause != snapshot?.CanPause ||
            previous?.CanNext != snapshot?.CanNext || previous?.CanPrevious != snapshot?.CanPrevious ||
            previous?.CanSeek != snapshot?.CanSeek;
        bool artworkChanged = !ReferenceEquals(lastMediaArtwork, Media.CurrentArtwork);
        lastMediaArtwork = Media.CurrentArtwork;
        if (structural || artworkChanged) Notify();
        else if (Volatile.Read(ref mediaConsumers) > 0) TimelineChanged?.Invoke();
        else Interlocked.Increment(ref inactivePositionUpdates);
    }

    private void BeginLookup(bool keepDisplay = false)
    {
        var id = version.Next();
        request?.Cancel();
        request = null;
        translationRequest?.Cancel();
        translationRequest = null;
        lastLookupTranslations = null;
        if (!keepDisplay)
        {
            binding = null;
            document = null;
            translation = null;
            HasChineseOriginal = false;
            status = media is null ? "等待播放器" : "正在查找歌词…";
        }
        if (media is not { Track: var track }) return;
        var cancellation = new CancellationTokenSource();
        request = cancellation;
        _ = Task.Run(async () =>
        {
            var token = cancellation.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                using var lyrics = new LyricsRepository(databasePath);
                var current = lyrics.Find(track);
                IReadOnlyList<TranslationCandidate>? lookupTranslations = null;
                string cacheState = current is null ? "miss" : current.StaticFallback ? "static fallback" : "hit";
                Log.Debug("AndroidLyrics", $"Cached binding: {cacheState}.");
                PublishBinding(current, current is null ? "正在查找歌词…" : "");
                foregroundLookup.Enter();
                try
                {
                    if (await EnsureOverridesFlushedAsync(token))
                    {
                        var applied = await albumApplier.TryApplyOriginalPreferenceOnPlaybackAsync(track, token,
                            () => version.IsCurrent(id) && !HasPendingOverrideProtection);
                        token.ThrowIfCancellationRequested();
                        if (applied.Updated)
                        {
                            current = lyrics.Find(track);
                            PublishBinding(current, "");
                        }
                    }
                    else Log.Warn("AndroidAlbum", "Skipped original preference during playback: pending overrides.");
                }
                finally { foregroundLookup.Exit(); }
                if (current is null || current.StaticFallback)
                {
                    var previous = current;
                    IReadOnlyList<LyricsCandidate> candidates;
                    foregroundLookup.Enter();
                    try { candidates = await provider.LookupAsync(track, token); }
                    finally { foregroundLookup.Exit(); }
                    token.ThrowIfCancellationRequested();
                    if (candidates is LyricsLookupResult { TranslationCandidates: { Count: > 0 } translationsFound })
                        lookupTranslations = translationsFound;
                    var choice = AutomaticLyricsMatcher.Select(track, candidates, provider.PreferredProvider) ?? ExplicitInstrumentalMetadata.TryConfirm(track, candidates);
                    current = choice is { Candidate: var best }
                        ? lyrics.Save(track, best.Content, best.SourceLabel, false, best.Instrumental,
                            providerJson: best.RawJson, preserveReliable: true)
                        : lyrics.SaveStaticFallback(track, candidates, preferredProvider: provider.PreferredProvider) ?? lyrics.FindReadOnly(track);
                    if (current is null)
                    {
                        foregroundLookup.Enter();
                        try { current = await anchoredAlbum.TrySaveOriginalAsync(lyrics, track, token) ?? lyrics.FindReadOnly(track); }
                        finally { foregroundLookup.Exit(); }
                    }
                    string source = choice?.Candidate.SourceLabel ?? current?.DisplaySource ?? "none";
                    Log.Debug("AndroidLyrics", $"Lookup completed: candidates={candidates.Count}, source={Log.Sanitize(source)}.");
                    PublishBinding(current, current is null ? "暂无可用歌词" : "");
                    if (current is not null && current != previous) Publish(() =>
                    {
                        if (Batch.Progress.Total > 0 || Batch.IsRunning) Batch.ReloadSavedProgress();
                    });
                }

                main.Post(() =>
                {
                    if (version.IsCurrent(id))
                    {
                        lastLookupTranslations = lookupTranslations;
                        BeginTranslationLookup(track, lookupTranslations);
                    }
                });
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
                    HasChineseOriginal = !preserveOriginalScript && result?.Raw.Any(c => c is >= '\u3400' and <= '\u9fff') == true;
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

    private void BeginTranslationLookup(Track track, IReadOnlyList<TranslationCandidate>? lookupTranslations = null)
    {
        if (!Settings.ShowChineseTranslation || !IsCurrentTrack(track)) return;
        translationRequest?.Cancel();
        var cancellation = translationRequest = new CancellationTokenSource();
        var id = version.Current;
        _ = Task.Run(async () =>
        {
            var token = cancellation.Token;
            try
            {
                using var lyrics = new LyricsRepository(databasePath);
                var current = lyrics.FindReadOnly(track);
                if (current is { Plain: false, Instrumental: false })
                {
                    var original = new LrcParser().Parse(current.Raw);
                    if (!original.IsSynced) return;
                    using var translations = new TranslationRepository(DataRoot);
                    var active = translations.FindActive(track, original);
                    foregroundLookup.Enter();
                    try
                    {
                        if (await EnsureOverridesFlushedAsync(token))
                        {
                            var applied = await albumApplier.TryApplyTranslationPreferenceOnPlaybackAsync(track, true, token,
                                () => !token.IsCancellationRequested && version.IsCurrent(id) && !HasPendingOverrideProtection);
                            token.ThrowIfCancellationRequested();
                            if (applied.Updated) active = translations.FindActive(track, original);
                        }
                        else Log.Warn("AndroidAlbum", "Skipped translation preference during playback: pending overrides.");
                    }
                    finally { foregroundLookup.Exit(); }
                    if (active is null || (!active.Record.Manual && OfflineTranslationWorkflow.IsMachine(active.Record.Translation)))
                    {
                        if (active is not null)
                        {
                            var cached = active.Record.Translation;
                            Publish(() => translation = cached);
                        }
                        AndroidTranslationPreparation result;
                        foregroundLookup.Enter();
                        try { result = await translationLookup.PrepareAsync(lyrics, translations, track, token, lookupTranslations); }
                        finally { foregroundLookup.Exit(); }
                        token.ThrowIfCancellationRequested();
                        string message = $"Community translation: {result.Lookup.State}. {result.Lookup.Message}";
                        if (result.Lookup.State == TranslationLookupState.TransientError) Log.Warn("AndroidLyrics", message);
                        else Log.Debug("AndroidLyrics", message);

                        var fresh = lyrics.FindReadOnly(track);
                        if (fresh?.Id != current.Id || fresh.Raw != current.Raw)
                        {
                            current = fresh;
                            PublishBinding(current, "");
                            if (current is not { Plain: false, Instrumental: false }) return;
                            original = new LrcParser().Parse(current.Raw);
                        }
                        active = original.IsSynced ? translations.FindActive(track, original) : null;
                    }
                    Publish(() => translation = active?.Record.Translation);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) { Log.Warn("AndroidLyrics", "Translation lookup failed.", e); }
            finally
            {
                main.Post(() =>
                {
                    if (translationRequest == cancellation) translationRequest = null;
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
                    HasChineseOriginal = !preserveOriginalScript && result?.Raw.Any(c => c is >= '\u3400' and <= '\u9fff') == true;
                    status = message;
                });
            }

            void Publish(Action apply) => main.Post(() =>
            {
                if (!version.IsCurrent(id) || translationRequest != cancellation || token.IsCancellationRequested) return;
                apply();
                Notify();
            });
        });
    }

    public void SetSongOffset(double ms)
    {
        if (!CanAdjustSongOffset || binding is not { } current) return;
        double next = Math.Clamp(Math.Round(ms), -30000, 30000);
        try
        {
            using var lyrics = new LyricsRepository(databasePath);
            lyrics.SetOffset(current.Id, next);
        }
        catch (Exception e) when (e is IOException or SqliteException)
        {
            Log.Warn("AndroidData", "Could not save song offset.", e);
            return;
        }
        binding = current with { OffsetMs = next };
        Notify();
    }

    public void AdjustSongOffset(double deltaMs) => SetSongOffset(SongOffsetMs + deltaMs);

    public void SetGlobalOffset(double ms)
    {
        double next = Math.Clamp(Math.Round(ms), -30000, 30000);
        UpdateSettings(s => s with { GlobalOffsetMs = next });
    }

    public void AdjustGlobalOffset(double deltaMs) => SetGlobalOffset(Settings.GlobalOffsetMs + deltaMs);

    public static string FormatOffsetSeconds(double ms) => $"{ms / 1000.0:+0.0;-0.0;0.0} 秒";

    public static string FormatCompactOffsetSeconds(double ms) => $"{ms / 1000.0:+0.0;-0.0;0.0}s";

    public LyricRenderFrame Frame()
    {
        var track = media?.Track;
        var position = clock.PositionMs;
        var playing = media?.Status ?? PlayState.Closed;
        if (binding?.Instrumental == true) return new("", "", "", true, "纯音乐", track, playing, position);

        string primary = "", next = "", translated = "";
        int activeIndex = -1;
        if (binding?.Plain == true)
        {
            if (cachedPlainRaw != binding.Raw)
            {
                cachedPlainFirstLine = binding.Raw.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                cachedPlainRaw = binding.Raw;
            }
            primary = cachedPlainFirstLine;
        }
        else if (document is { IsSynced: true } && position is double time)
        {
            int index = activeIndex = document.FindIndex(time, binding!.OffsetMs, Settings.GlobalOffsetMs);
            if (!ReferenceEquals(cachedFrameDocument, document) || cachedFrameIndex != index)
            {
                cachedFrameDocument = document;
                cachedFrameIndex = index;
                cachedFramePrimary = index >= 0 ? document.Groups[index].Text : "";
                cachedFrameNext = index + 1 < document.Groups.Count ? document.Groups[index + 1].Text : "";
            }
            primary = cachedFramePrimary;
            next = cachedFrameNext;
            if (index >= 0 && Settings.ShowChineseTranslation) translated = translation?.TextAt(index) ?? "";
        }

        string message = document is { IsSynced: true } && position is null ? "等待播放进度"
            : binding?.Plain == true ? "静态歌词" : status;
        return new(Display(primary, preserveOriginalScript, ref primaryDisplay), Display(translated, false, ref translationDisplay),
            Display(next, preserveOriginalScript, ref nextDisplay), false, message, track, playing, position, activeIndex);
    }

    internal (Track? Track, PlayState State, double? Position, double Rate) ProgressFrame() =>
        (media?.Track, media?.Status ?? PlayState.Closed, clock.PositionMs, AndroidPresentationTiming.Rate(media?.Rate));

    internal int CurrentLyricIndex
    {
        get
        {
            var position = clock.PositionMs;
            return binding is { Plain: false, Instrumental: false } && document is { IsSynced: true } && position is double time
                ? document.FindIndex(time, binding.OffsetMs, Settings.GlobalOffsetMs) : -1;
        }
    }

    internal long? NextLyricDelayMs(int? presentedIndex = null, long? blankRemainingMs = null, bool? presentedPositionAvailable = null)
    {
        var position = clock.PositionMs;
        if (document is { IsSynced: true } && presentedPositionAvailable is bool shown && shown != position.HasValue) return 1;
        return AndroidPresentationTiming.LyricsDelay(binding is { Plain: false, Instrumental: false } ? document : null,
            position, SongOffsetMs, GlobalOffsetMs, media?.Rate, media?.Track.DurationMs, media?.Status == PlayState.Playing,
            document is { IsSynced: true } ? clock.EvidenceExpiryDelayMs : null, blankRemainingMs, presentedIndex);
    }

    internal long? NextProgressDelayMs(double? presentedPosition = null, bool checkPresented = false)
    {
        var position = clock.PositionMs;
        if (checkPresented && (position.HasValue != presentedPosition.HasValue ||
            position is double p && presentedPosition is double shown && Math.Floor(p / 1000) != Math.Floor(shown / 1000)))
            return 1;
        return AndroidPresentationTiming.ProgressDelay(position, media?.Track.DurationMs,
            media?.Rate, media?.Status == PlayState.Playing, clock.EvidenceExpiryDelayMs);
    }

    public ImmersiveLyricFrame ImmersiveFrame()
    {
        var track = media?.Track;
        var position = clock.PositionMs;
        var playing = media?.Status ?? PlayState.Closed;
        var defaultLanguage = AndroidImmersiveFonts.Resolve(Settings).Appearance.FontLanguage;
        if (binding?.Instrumental == true)
            return new([], -1, false, true, "", track, playing, position, defaultLanguage);

        bool synced = binding is { Plain: false } && document is { IsSynced: true };
        var cached = immersiveLines;
        var settings = Settings;
        if (cached is null || !ReferenceEquals(cached.Document, document) ||
            !ReferenceEquals(cached.Translation, translation) || cached.Raw != binding?.Raw ||
            cached.ShowTranslation != settings.ShowChineseTranslation || cached.Script != settings.ChineseScript)
        {
            IReadOnlyList<ImmersiveLyricLine> lines = [];
            if (binding?.Plain == true)
                lines = binding.Raw.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select((line, index) => new ImmersiveLyricLine(index, ConvertDisplay(line, preserveOriginalScript, settings.ChineseScript), ""))
                    .ToArray();
            else if (synced && document is { } timed)
            {
                var converted = new ImmersiveLyricLine[timed.Groups.Count];
                for (int i = 0; i < converted.Length; i++)
                {
                    string translated = settings.ShowChineseTranslation ? translation?.TextAt(i) ?? "" : "";
                    converted[i] = new(i, ConvertDisplay(timed.Groups[i].Text, preserveOriginalScript, settings.ChineseScript),
                        ConvertDisplay(translated, false, settings.ChineseScript));
                }
                lines = converted;
            }
            immersiveLines = cached = new(document, translation, binding?.Raw, settings.ShowChineseTranslation,
                settings.ChineseScript, lines, lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line.Primary))?.Primary ?? "");
        }

        int active = synced && position is double time ? document!.FindIndex(time, binding!.OffsetMs, settings.GlobalOffsetMs) : -1;
        string sample = active >= 0 && active < cached.Lines.Count ? cached.Lines[active].Primary : cached.FirstSample;
        string language = AndroidOverlayFonts.DetectLanguage(string.IsNullOrWhiteSpace(sample) ? cached.FirstSample : sample, defaultLanguage);
        string message = synced && position is null ? "等待播放进度" : binding?.Plain == true ? "静态歌词" : status;
        return new(cached.Lines, active, synced, false, message, track, playing, position, language);
    }

    private string Display(string value, bool preserve, ref (string Text, string Mode, bool Preserve, string Result) cache)
    {
        var mode = Settings.ChineseScript;
        if (cache.Text == value && cache.Mode == mode && cache.Preserve == preserve) return cache.Result;
        string result = ConvertDisplay(value, preserve, mode);
        cache = (value, mode, preserve, result);
        return result;
    }

    private string ConvertDisplay(string value, bool preserve, string mode)
    {
        if (preserve || value.Length == 0 || mode == "original") return value;
        try { return ChineseScript.Convert(value, mode); }
        catch (InvalidOperationException e)
        {
            Log.Warn("AndroidLyrics", "Chinese script conversion unavailable.", e);
            return value;
        }
    }
}
