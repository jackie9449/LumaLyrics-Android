using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using Android.Util;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using MediaController = global::Android.Media.Session.MediaController;
using PlayState = LumaLyrics.Core.PlayState;

namespace LumaLyrics.Android;

public sealed class AndroidMediaSessionSource(Context context, AppLog log, Func<string> preferredPackage) : IPlaybackSource
{
    private readonly Handler handler = new(Looper.MainLooper!);
    private readonly MediaSessionManager manager = (MediaSessionManager)context.GetSystemService(Context.MediaSessionService)!;
    private SessionListener? listener;
    private ControllerCallback? callback;
    private MediaController? controller;
    private long generation, revision, nativeTimeline;
    private DateTimeOffset? timelineUtc;

    public string? PackageName => controller?.PackageName;
    public PlaybackSnapshot? Latest { get; private set; }
    public Bitmap? CurrentArtwork { get; private set; }
    public event Action<PlaybackSnapshot?>? Changed;

    public Task StartAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (listener is not null) return Task.CompletedTask;
        listener = new(this);
        LyricsNotificationListenerService.ConnectionChanged += Refresh;
        Poll();
        return Task.CompletedTask;
    }

    private void Poll()
    {
        if (listener is null) return;
        Refresh();
        handler.PostDelayed(Poll, 1000);
    }

    internal void Refresh()
    {
        if (listener is null) return;
        try
        {
            if (!LyricsNotificationListenerService.IsConnected)
            {
                UnregisterListener();
                Select(null);
                return;
            }

            if (!listener.Registered)
            {
                manager.AddOnActiveSessionsChangedListener(listener, LyricsNotificationListenerService.ComponentName, handler);
                listener.Registered = true;
            }

            var sessions = manager.GetActiveSessions(LyricsNotificationListenerService.ComponentName);
            var preferred = preferredPackage();
            var selected = sessions.FirstOrDefault(item => item.PackageName == preferred &&
                    item.PlaybackState?.State == PlaybackStateCode.Playing)
                ?? sessions.FirstOrDefault(item => item.PackageName == preferred)
                ?? sessions.FirstOrDefault(item => item.PlaybackState?.State == PlaybackStateCode.Playing);
            Select(selected);
            Sample();
        }
        catch (Java.Lang.SecurityException)
        {
            UnregisterListener();
            Select(null);
        }
    }

    private void UnregisterListener()
    {
        if (listener is not { Registered: true }) return;
        listener.Registered = false;
        try { manager.RemoveOnActiveSessionsChangedListener(listener); }
        catch (Java.Lang.SecurityException) { }
    }

    private void Select(MediaController? selected)
    {
        if (controller is null ? selected is null : controller.SessionToken!.Equals(selected?.SessionToken)) return;
        if (controller is not null && callback is not null) controller.UnregisterCallback(callback);
        controller = selected;
        SetArtwork(null);
        callback = selected is null ? null : new(this);
        generation++;
        nativeTimeline = 0;
        timelineUtc = null;
        if (selected is not null && callback is not null) selected.RegisterCallback(callback, handler);
        Trace($"Session selected: {PackageName ?? "(none)"}");
        if (selected is null) Publish(null);
    }

    private void Sample()
    {
        if (controller is null) return;
        var metadata = controller.Metadata;
        var title = metadata?.GetString(MediaMetadata.MetadataKeyTitle);
        if (string.IsNullOrWhiteSpace(title))
        {
            SetArtwork(null);
            Publish(null);
            return;
        }

        var duration = metadata!.GetLong(MediaMetadata.MetadataKeyDuration);
        var track = new Track(title, metadata.GetString(MediaMetadata.MetadataKeyArtist) ?? "",
            metadata.GetString(MediaMetadata.MetadataKeyAlbum) ?? "", duration > 0 ? duration : null);
        if (PackageName == "com.apple.android.music") track = TrackMetadata.FromAppleSession(track);
        bool recordingChanged = Latest?.Track != track || Latest.Generation != generation;
        if (recordingChanged)
        {
            revision++;
            Trace($"Recording changed: revision={revision}");
        }
        bool artworkChanged = false;
        if (recordingChanged || CurrentArtwork is null)
        {
            using var cover = metadata.GetBitmap(MediaMetadata.MetadataKeyAlbumArt) ?? metadata.GetBitmap(MediaMetadata.MetadataKeyArt);
            Bitmap? artwork = null;
            if (cover is not null)
            {
                float scale = Math.Min(1f, 384f / Math.Max(cover.Width, cover.Height));
                artwork = scale < 1 ? Bitmap.CreateScaledBitmap(cover, Math.Max(1, (int)(cover.Width * scale)),
                    Math.Max(1, (int)(cover.Height * scale)), true) : cover.Copy(Bitmap.Config.Argb8888!, false);
            }
            artworkChanged = CurrentArtwork is not null || artwork is not null;
            SetArtwork(artwork);
        }

        var state = controller.PlaybackState;
        var status = state?.State switch
        {
            PlaybackStateCode.Playing => PlayState.Playing,
            PlaybackStateCode.Paused => PlayState.Paused,
            PlaybackStateCode.Stopped => PlayState.Stopped,
            _ => PlayState.Closed
        };
        var now = DateTimeOffset.UtcNow;
        bool available = state is { Position: >= 0, LastPositionUpdateTime: > 0 };
        if (available && nativeTimeline != state!.LastPositionUpdateTime)
        {
            nativeTimeline = state.LastPositionUpdateTime;
            var ageMs = Math.Max(0, SystemClock.ElapsedRealtime() - state.LastPositionUpdateTime);
            timelineUtc = now - TimeSpan.FromMilliseconds(ageMs);
        }
        long actions = state?.Actions ?? 0;
        bool Supports(long action) => (actions & action) != 0;
        Publish(new(PackageName ?? "", generation, revision, track, status, state?.PlaybackSpeed,
            available ? state!.Position : null, available ? timelineUtc : null, now, TimeProvider.System.GetTimestamp(),
            available ? PositionQuality.Reliable : PositionQuality.Unavailable,
            Supports(PlaybackState.ActionPlay | PlaybackState.ActionPlayPause),
            Supports(PlaybackState.ActionPause | PlaybackState.ActionPlayPause),
            Supports(PlaybackState.ActionSkipToNext), Supports(PlaybackState.ActionSkipToPrevious),
            Supports(PlaybackState.ActionSeekTo)), artworkChanged);
    }

    private void SetArtwork(Bitmap? artwork)
    {
        var previous = CurrentArtwork;
        CurrentArtwork = artwork;
        previous?.Dispose();
    }

    private void Publish(PlaybackSnapshot? snapshot, bool artworkChanged = false)
    {
        var previous = Latest;
        Latest = snapshot;
        if (!artworkChanged && (snapshot is null ? previous is null : snapshot.HasSameMediaState(previous))) return;
        if (previous is null || snapshot is null || previous.Generation != snapshot.Generation
            || previous.Revision != snapshot.Revision || previous.Status != snapshot.Status
            || previous.Quality != snapshot.Quality)
            Trace($"Playback changed: state={snapshot?.Status}, positionMs={snapshot?.PositionMs}");
        Changed?.Invoke(snapshot);
    }

    public Task ControlAsync(string action, long? seekMs = null)
    {
        Refresh();
        var state = Latest;
        var controls = controller?.GetTransportControls();
        if (state is null || controls is null) return Task.CompletedTask;
        switch (action)
        {
            case "play" when state.CanPlay: controls.Play(); break;
            case "pause" when state.CanPause: controls.Pause(); break;
            case "next" when state.CanNext: controls.SkipToNext(); break;
            case "previous" when state.CanPrevious: controls.SkipToPrevious(); break;
            case "seek" when state.CanSeek && seekMs is >= 0: controls.SeekTo(seekMs.Value); break;
        }
        return Task.CompletedTask;
    }

    private void Trace(string text)
    {
        Log.Info("LumaLyrics", text);
        log.Info("AndroidMedia", text);
    }

    public ValueTask DisposeAsync()
    {
        LyricsNotificationListenerService.ConnectionChanged -= Refresh;
        handler.RemoveCallbacksAndMessages(null);
        UnregisterListener();
        listener = null;
        Select(null);
        return ValueTask.CompletedTask;
    }

    private sealed class SessionListener(AndroidMediaSessionSource source) : Java.Lang.Object, MediaSessionManager.IOnActiveSessionsChangedListener
    {
        public bool Registered { get; set; }
        public void OnActiveSessionsChanged(IList<MediaController>? controllers) => source.Refresh();
    }

    private sealed class ControllerCallback(AndroidMediaSessionSource source) : MediaController.Callback
    {
        public override void OnMetadataChanged(MediaMetadata? metadata) => source.Refresh();
        public override void OnPlaybackStateChanged(PlaybackState? state) => source.Refresh();
        public override void OnSessionDestroyed()
        {
            if (source.callback != this) return;
            source.Select(null);
            source.Refresh();
        }
    }
}
