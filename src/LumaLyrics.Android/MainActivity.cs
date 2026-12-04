using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using Settings = Android.Provider.Settings;

namespace LumaLyrics.Android;

[Activity(Name = "com.lumalyrics.android.MainActivity", Label = "Luma Lyrics", MainLauncher = true, Exported = true)]
public sealed class MainActivity : Activity
{
    private const int MediaRequest = 1, NotificationRequest = 2, DocumentRequest = 3;
    private static readonly string[] Sources = ["history", "mediastore", "json", "musicdb"];
    private static readonly string[] Scripts = ["original", "simplified", "traditional"];
    private readonly Handler handler = new(Looper.MainLooper!);
    private AndroidAppRuntime runtime = null!;
    private LinearLayout panel = null!, fileInputs = null!;
    private TextView permissions = null!, metadata = null!, preview = null!, progress = null!, logs = null!;
    private Button service = null!, visible = null!, locked = null!, translated = null!;
    private Button previous = null!, play = null!, next = null!, begin = null!, pause = null!, notification = null!;
    private SeekBar font = null!, opacity = null!;
    private RadioGroup scripts = null!;
    private Spinner source = null!;
    private EditText path = null!;
    private bool updating, resumed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature(WindowFeatures.NoTitle);
        runtime = AndroidAppRuntime.Get(this);
        var scroll = new ScrollView(this) { FillViewport = true };
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                Window!.SetDecorFitsSystemWindows(false);
            scroll.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener());
        }
        else scroll.SetFitsSystemWindows(true);

        panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(18), Dp(12), Dp(18), Dp(28));
        scroll.AddView(panel);
        SetContentView(scroll);
        scroll.RequestApplyInsets();

        Heading("Luma Lyrics");
        Heading("权限与服务");
        permissions = Text();
        Button(panel, "悬浮窗授权", () => LaunchSettings(Settings.ActionManageOverlayPermission,
            global::Android.Net.Uri.Parse("package:" + PackageName)));
        Button(panel, "通知使用权", () => LaunchSettings(Settings.ActionNotificationListenerSettings));
        notification = Button(panel, "允许显示通知", () =>
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationRequest);
        });

        Heading("当前播放");
        metadata = Text();
        preview = Text(19);
        var transport = Row();
        previous = Button(transport, "上一首", () => Control("previous"));
        play = Button(transport, "播放", () => Control(runtime.Media.Latest?.Status == PlayState.Playing ? "pause" : "play"));
        next = Button(transport, "下一首", () => Control("next"));

        Heading("悬浮歌词");
        service = Button(panel, "启动悬浮服务", () =>
        {
            if (runtime.OverlayRunning) StopService(LyricsOverlayService.Command(this, LyricsOverlayService.StopAction));
            else StartServiceCommand(LyricsOverlayService.StartAction);
        });
        visible = Button(panel, "隐藏悬浮窗", () => runtime.UpdateSettings(s => s with { OverlayVisible = !s.OverlayVisible }));
        locked = Button(panel, "解锁拖拽", () => runtime.UpdateSettings(s => s with { OverlayLocked = !s.OverlayLocked }));
        translated = Button(panel, "开启中文译文", () => runtime.UpdateSettings(s => s with { ShowChineseTranslation = !s.ShowChineseTranslation }));
        scripts = new RadioGroup(this) { Orientation = Orientation.Horizontal };
        string[] scriptLabels = ["原文", "简体", "繁體"];
        for (int index = 0; index < Scripts.Length; index++)
            scripts.AddView(new RadioButton(this) { Id = index + 101, Text = scriptLabels[index] });
        scripts.CheckedChange += (_, args) =>
        {
            int index = args.CheckedId - 101;
            if (!updating && index >= 0 && index < Scripts.Length)
                runtime.UpdateSettings(s => s with { ChineseScript = Scripts[index] });
        };
        panel.AddView(scripts);
        font = Slider("字号", 32, value => runtime.UpdateSettings(s => s with { OverlayFontSizeSp = value + 12 }));
        opacity = Slider("背景透明度", 100, value => runtime.UpdateSettings(s => s with { OverlayOpacity = 1f - value / 100f }));

        Heading("批量获取歌词");
        source = new Spinner(this);
        var options = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem,
            new[] { "播放历史", "本机音频", "导入 JSON", "导入 Library.musicdb" });
        options.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        source.Adapter = options;
        panel.AddView(source);
        fileInputs = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        path = new EditText(this) { Hint = "/storage/emulated/0/Download/tracks.json" };
        path.SetSingleLine(true);
        fileInputs.AddView(path);
        Button(fileInputs, "选择文件", ChooseFile);
        panel.AddView(fileInputs);
        source.ItemSelected += (_, args) =>
        {
            fileInputs.Visibility = args.Position >= 2 ? ViewStates.Visible : ViewStates.Gone;
            path.Hint = args.Position == 3 ? "/storage/emulated/0/Download/Library.musicdb" : "/storage/emulated/0/Download/tracks.json";
        };
        var batch = Row();
        begin = Button(batch, "开始获取", StartBatch);
        pause = Button(batch, "暂停", runtime.Batch.Pause);
        progress = Text();
        Heading("最近日志");
        logs = Text(12);
    }

    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        runtime.Changed += Refresh;
        runtime.Batch.Changed += RefreshBatch;
        runtime.Media.Refresh();
        runtime.Notify();
        RefreshBatch();
    }

    protected override void OnPause()
    {
        resumed = false;
        handler.RemoveCallbacksAndMessages(null);
        runtime.Changed -= Refresh;
        runtime.Batch.Changed -= RefreshBatch;
        base.OnPause();
    }

    private void Refresh()
    {
        handler.RemoveCallbacksAndMessages(null);
        var notificationManager = (NotificationManager)GetSystemService(NotificationService)!;
        bool listener = notificationManager.IsNotificationListenerAccessGranted(LyricsNotificationListenerService.ComponentName);
        bool overlay = Settings.CanDrawOverlays(this);
        bool allowNotifications = notificationManager.AreNotificationsEnabled();
        permissions.Text = $"悬浮窗 {(overlay ? "已授权" : "未授权")} · 通知使用权 {(listener ? "已授权" : "未授权")}\n" +
            $"媒体监听 {(LyricsNotificationListenerService.IsConnected ? "已连接" : "未连接")} · 通知 {(allowNotifications ? "已允许" : "未允许")}\n" +
            $"悬浮服务 {(runtime.OverlayRunning ? "运行中" : "已停止")} {runtime.OverlayIssue}";
        notification.Visibility = OperatingSystem.IsAndroidVersionAtLeast(33) && !allowNotifications ? ViewStates.Visible : ViewStates.Gone;
        service.Text = runtime.OverlayRunning ? "停止悬浮服务" : "启动悬浮服务";
        var settings = runtime.Settings;
        visible.Text = settings.OverlayVisible ? "隐藏悬浮窗" : "显示悬浮窗";
        locked.Text = settings.OverlayLocked ? "解锁拖拽（当前穿透）" : "锁定穿透（当前可拖拽）";
        translated.Text = settings.ShowChineseTranslation ? "关闭中文译文" : "开启中文译文";
        var media = runtime.Media.Latest;
        previous.Enabled = media?.CanPrevious == true;
        next.Enabled = media?.CanNext == true;
        play.Enabled = media?.Status == PlayState.Playing ? media.CanPause : media?.CanPlay == true;
        play.Text = media?.Status == PlayState.Playing ? "暂停" : "播放";
        updating = true;
        scripts.Check(101 + Math.Max(0, Array.IndexOf(Scripts, settings.ChineseScript)));
        font.Progress = (int)settings.OverlayFontSizeSp - 12;
        opacity.Progress = 100 - (int)Math.Round(settings.OverlayOpacity * 100);
        updating = false;
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (!resumed) return;
        var frame = runtime.Frame();
        var track = frame.CurrentTrack;
        var status = frame.PlayState switch
        {
            PlayState.Playing => "播放中",
            PlayState.Paused => "已暂停",
            PlayState.Stopped => "已停止",
            _ => "未播放"
        };
        string details = track is null ? "等待播放器提供曲目信息"
            : $"{track.Title}\n{track.Artist} · {track.Album}\n{status} · {FormatTime(frame.PositionMs)} / {FormatTime(track.DurationMs)}\n{runtime.MatchSource ?? frame.StatusText}";
        SetText(metadata, $"{runtime.Media.PackageName ?? "未捕获播放器"}\n{details}");
        SetText(preview, frame.Instrumental ? "" : string.Join("\n", new[]
        {
            frame.PrimaryLine, frame.TranslationLine, frame.NextLine.Length == 0 ? "" : "下一句  " + frame.NextLine
        }.Where(text => text.Length > 0)));
        if (frame.PlayState == PlayState.Playing) handler.PostDelayed(RefreshPreview, 200);
    }

    private void RefreshBatch()
    {
        begin.Enabled = !runtime.Batch.IsRunning;
        pause.Enabled = runtime.Batch.IsRunning;
        progress.Text = runtime.Batch.Progress.ToString();
        try
        {
            using var file = new FileStream(runtime.Log.CurrentLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Seek(Math.Max(0, file.Length - 8192), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            if (file.Position > 0) reader.ReadLine();
            logs.Text = string.Join("\n", reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(8));
        }
        catch (IOException) { logs.Text = ""; }
    }

    private void StartBatch()
    {
        string selected = Sources[Math.Max(source.SelectedItemPosition, 0)];
        if (selected == "mediastore")
        {
            string permission = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? global::Android.Manifest.Permission.ReadMediaAudio : global::Android.Manifest.Permission.ReadExternalStorage;
            if (CheckSelfPermission(permission) != Permission.Granted)
            {
                RequestPermissions([permission], MediaRequest);
                return;
            }
        }

        using var intent = LyricsOverlayService.Command(this, LyricsOverlayService.BatchAction);
        intent.PutExtra("source", selected);
        if (selected is "json" or "musicdb") intent.PutExtra("path", path.Text?.Trim());
        StartCommand(intent);
    }

    private void ChooseFile()
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        StartActivityForResult(intent, DocumentRequest);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != DocumentRequest || resultCode != Result.Ok || data?.Data is not { } uri) return;
        try { ContentResolver!.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission); }
        catch (Java.Lang.SecurityException) { }
        path.Text = uri.ToString();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == MediaRequest && grantResults.FirstOrDefault() == Permission.Granted && grantResults.Length > 0
            && source.SelectedItemPosition == 1)
            StartBatch();
        Refresh();
    }

    private async void Control(string command)
    {
        try { await runtime.Media.ControlAsync(command); }
        catch (Java.Lang.RuntimeException e)
        {
            runtime.Log.Warn("AndroidMedia", "Transport control unavailable.", e);
            Toast.MakeText(this, "播放器暂不可控制", ToastLength.Short)?.Show();
        }
    }

    private void StartServiceCommand(string action)
    {
        using var intent = LyricsOverlayService.Command(this, action);
        StartCommand(intent);
    }

    private void StartCommand(Intent intent)
    {
        try { StartForegroundService(intent); }
        catch (Java.Lang.RuntimeException e)
        {
            runtime.Log.Warn("AndroidOverlay", "Could not start foreground service.", e);
            Toast.MakeText(this, "无法启动悬浮服务", ToastLength.Short)?.Show();
        }
    }

    private void LaunchSettings(string action, global::Android.Net.Uri? uri = null)
    {
        using var intent = uri is null ? new Intent(action) : new Intent(action, uri);
        StartActivity(intent);
    }

    private sealed class SystemBarInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                view.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
            }
            return insets;
        }
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
    private static string FormatTime(double? ms) => ms is >= 0 ? TimeSpan.FromMilliseconds(ms.Value).ToString(@"m\:ss") : "—";
    private static void SetText(TextView target, string text) { if (target.Text != text) target.Text = text; }

    private void Heading(string title)
    {
        var label = Text(20);
        label.SetPadding(0, Dp(18), 0, Dp(4));
        label.SetTypeface(null, TypefaceStyle.Bold);
        label.Text = title;
        label.AccessibilityHeading = true;
    }

    private TextView Text(int size = 15)
    {
        var label = new TextView(this) { TextSize = size };
        panel.AddView(label, -1, -2);
        return label;
    }

    private LinearLayout Row()
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        panel.AddView(row);
        return row;
    }

    private Button Button(LinearLayout parent, string caption, Action click)
    {
        var button = new Button(this) { Text = caption };
        button.Click += (_, _) => click();
        if (parent.Orientation == Orientation.Horizontal) parent.AddView(button, new LinearLayout.LayoutParams(0, -2, 1));
        else parent.AddView(button, -1, -2);
        return button;
    }

    private SeekBar Slider(string label, int max, Action<int> apply)
    {
        Text().Text = label;
        var slider = new SeekBar(this) { Max = max, ContentDescription = label };
        slider.StopTrackingTouch += (_, _) => apply(slider.Progress);
        slider.ProgressChanged += (_, args) =>
        {
            if (args.FromUser && slider.HasFocus && !slider.Pressed && !updating) apply(args.Progress);
        };
        panel.AddView(slider);
        return slider;
    }
}
