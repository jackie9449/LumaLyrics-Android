using Android.App;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;
using static LumaLyrics.Infrastructure.AlbumSourceApplyMode;
using static LumaLyrics.Infrastructure.AlbumSourceInfo;

namespace LumaLyrics.Android;

public sealed partial class MainActivity
{
    private AlertDialog? albumApplyConfirmDialog;

    private static string AlbumSummary(AlbumSourcePreference p) => (p.LyricsSource,p.TranslationSource) switch
    {
        ({} l, {} t) when l == t => $"专辑来源偏好：{DisplayName(l)}（原词与译文）",
        ({} l, {} t) => $"专辑来源偏好：原词 {DisplayName(l)} · 译文 {DisplayName(t)}",
        ({} l, null) => $"专辑来源偏好：{DisplayName(l)}（仅原词）",
        (null, {} t) => $"专辑来源偏好：{DisplayName(t)}（仅译文）",
        _ => ""
    };

    private void AlbumPreferenceBar(LinearLayout parent, AlbumSourcePreference? preference, bool library = false)
    {
        if (preference is not {} p) return;
        var bar = DetailFrame(parent);
        if (library) Label(bar, $"《{p.Album}》 · {p.Artist}", 14, title:true);
        Label(bar, AlbumSummary(p), 13);
        var clear = CompactButton(Row(bar), library ? "清除" : "清除偏好", null, trackTheme:false);
        clear.Click += async (_, _) =>
        {
            Enable(clear,false);
            try
            {
                await runtime.ClearAlbumSourcePreferenceAsync(p.AlbumKey);
                if (IsDestroyed) return;
                Show(bar,false);
                ToastText($"已清除《{p.Album}》的来源偏好");
            }
            catch (Exception e) when (IsManualWriteFailure(e))
            {
                if (IsDestroyed) return;
                Enable(clear,true);
                ReportManualWriteFailure(e);
            }
        };
    }

    private Action PlaybackAlbumControls(LinearLayout parent)
    {
        var preferences = Column();
        parent.AddView(preferences,-1,-2);
        var progress = DetailFrame(parent);
        var message = Label(progress,"",13);
        var action = CompactButton(Row(progress),"",() =>
        {
            if (runtime.AlbumApply.IsRunning) runtime.AlbumApply.Cancel();
            else runtime.AlbumApply.Dismiss();
        });
        Track? displayed = null;
        long renderedRevision = -1;
        return () =>
        {
            var track = runtime.CurrentTrack;
            long revision = runtime.AlbumPreferenceRevision;
            if (track != displayed || revision != renderedRevision)
            {
                Show(preferences, false);
                preferences.RemoveAllViews();
                renderedRevision = -1;
                if (runtime.TryGetAlbumSourcePreference(track, out var pref))
                {
                    displayed = track;
                    renderedRevision = revision;
                    AlbumPreferenceBar(preferences, pref);
                    Show(preferences, pref != null);
                }
            }
            var state = runtime.AlbumApply.Progress;
            Show(progress,state != null);
            if (state == null) return;
            Set(message,state.Message);
            Set(action,state.Running ? "停止" : "关闭");
        };
    }

    private Action LibraryAlbumControls(LinearLayout parent)
    {
        var card = CardIn(parent,"专辑来源偏好");
        var list = Column();
        card.AddView(list,-1,-2);
        long renderedRevision = -1;
        bool expanded = false, renderedExpanded = false;
        Show(card, false);
        return RefreshList;

        void RefreshList()
        {
            long revision = runtime.AlbumPreferenceRevision;
            if (!runtime.TryGetAlbumSourcePreferences(out var prefs) ||
                (renderedRevision == revision && renderedExpanded == expanded)) return;
            renderedRevision = revision;
            renderedExpanded = expanded;
            list.RemoveAllViews();
            int count = expanded ? prefs.Count : Math.Min(20, prefs.Count);
            for (int i = 0; i < count; i++) AlbumPreferenceBar(list, prefs[i], library: true);
            if (prefs.Count > 20)
            {
                CompactButton(Row(list), expanded ? "收起偏好列表" : $"展开其余 {prefs.Count - 20} 条", () =>
                {
                    expanded = !expanded;
                    RefreshList();
                }, trackTheme: false);
            }
            Show(card, prefs.Count > 0);
        }
    }

    private sealed record AlbumOption(string Text, Func<CancellationToken, Task<AlbumSourceStartResult>> Submit,
        bool Tonal = true, string? Reason = null);

    private void ConfirmAlbum(Track target, string source, string explanation, params AlbumOption[] options)
    {
        if (manualLyricsDialog is not {} parent || albumApplyConfirmDialog != null) return;
        var content = Column();
        content.SetPadding(Dp(16),Dp(14),Dp(16),Dp(14));
        Label(content,"应用到整张专辑",18,title:true).AccessibilityHeading = true;
        Label(content,$"专辑：《{target.Album}》 · 来源：{source}",13,muted:true);
        Label(content,explanation,14);
        var status = Label(content,"",13);
        Show(status,false);
        var scroll = new ScrollView(this);
        scroll.AddView(content,-1,-2);
        using var builder = CreateDialogBuilder();
        var dialog = albumApplyConfirmDialog = builder.SetView(scroll)!.Create()!;
        var lifetime = new CancellationTokenSource();
        bool saving = false, dismissed = false;
        var buttons = new List<(Button Button, bool Available)>();
        foreach (var option in options)
        {
            var button = Button(content,option.Text,() => _ = Submit(option),trackTheme:false,
                tone:option.Tonal ? ButtonTone.Tonal : ButtonTone.Neutral);
            button.SetSingleLine(false);
            buttons.Add((button,option.Reason == null));
            if (option.Reason == null) continue;
            Enable(button,false);
            Label(content,option.Reason,12,muted:true);
        }
        buttons.Add((Button(content,"取消",dialog.Dismiss,trackTheme:false),true));
        dialog.DismissEvent += (_,_) =>
        {
            dismissed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            if (albumApplyConfirmDialog == dialog) albumApplyConfirmDialog = null;
            dialog.Dispose();
        };
        ShowDialog(dialog);

        async Task Submit(AlbumOption option)
        {
            if (saving || dismissed || option.Reason != null || manualLyricsDialog != parent) return;
            saving = true;
            dialog.SetCancelable(false);
            foreach (var item in buttons) Enable(item.Button,false);
            Show(status,true);
            Set(status,"正在保存当前曲目…");
            try
            {
                var result = await option.Submit(lifetime.Token);
                if (dismissed || IsDestroyed) return;
                dialog.Dismiss();
                if (manualLyricsDialog == parent) parent.Dismiss();
                ToastText(result == AlbumSourceStartResult.Started
                    ? $"已保存当前曲目，正在后台应用到《{target.Album}》"
                    : "已保存当前曲目与专辑偏好；已开启仅 Wi-Fi 获取，当前未连接 Wi-Fi");
            }
            catch (OperationCanceledException) when (dismissed) { }
            catch (Exception e) when (IsManualWriteFailure(e) || e is System.Text.Json.JsonException or ArgumentException)
            {
                if (dismissed || IsDestroyed) return;
                runtime.Log.Warn("AndroidAlbum",$"Seed commit failed ({e.GetType().Name}).");
                Set(status,e is InvalidDataException ? e.Message : AndroidAppRuntime.AlbumCommitError);
                saving = false;
                dialog.SetCancelable(true);
                foreach (var item in buttons) Enable(item.Button,item.Available);
            }
        }
    }

    private void ConfirmAlbumLyrics(Track target, LyricsCandidate candidate, AlbumLyricSource source)
    {
        Task<AlbumSourceStartResult> Apply(AlbumSourceApplyMode mode,CancellationToken token) =>
            runtime.ApplyManualLyricsToAlbumAsync(target,candidate,mode,token);
        if (!SupportsTranslation(source))
            ConfirmAlbum(target,DisplayName(source),
                "LRCLIB 仅提供原词。将先锁定当前曲目歌词，再在后台为整张专辑匹配 LRCLIB 原词，并记住该专辑偏好。其他曲目已单独手动选过的歌词会保留。",
                new AlbumOption("将此来源歌词应用到整张专辑",ct => Apply(LyricsOnly,ct)));
        else
            ConfirmAlbum(target,DisplayName(source),
                "将先锁定当前曲目歌词，再在后台为整张专辑匹配此来源，并记住该专辑偏好。其他曲目已单独手动选过的歌词与译文会保留。",
                new("仅将此来源歌词应用到整张专辑",ct => Apply(LyricsOnly,ct)),
                new("将此来源歌词与译文应用到整张专辑",ct => Apply(LyricsAndTranslation,ct)));
    }

    private void ConfirmAlbumTranslation(AndroidManualTranslationSearch lookup, CommunityTranslationCandidate candidate)
    {
        var sameReason = lookup.BlockReasonForSameOriginal(candidate);
        var pairedReason = candidate.Paired == null ? null : lookup.BlockReason(candidate.Paired,allowAlbumAppliedTarget:true);
        bool same = candidate.SameOriginalSource != null && sameReason == null;
        bool paired = candidate.Paired != null && pairedReason == null;
        string? reason = same || paired ? null : pairedReason ?? (candidate.SameOriginalSource != null ? sameReason :
            "当前来源原词未通过质量或对齐核验，仅可应用译文到整张专辑");
        ConfirmAlbum(lookup.Track,CommunityTranslationLookup.SourceName(candidate.Source),
            "将先保存当前曲目，再在后台为整张专辑匹配此来源，并记住该专辑偏好。其他曲目已单独手动选过的歌词与译文会保留。",
            new("仅将此来源译文应用到整张专辑",ct => runtime.ApplyManualTranslationToAlbumAsync(lookup,candidate,false,ct)),
            new("将此来源原词与译文应用到整张专辑",ct => same
                ? runtime.ApplyManualTranslationToAlbumAsync(lookup,candidate,true,ct)
                : runtime.ApplyManualPairedTranslationToAlbumAsync(lookup,candidate.Paired!,LyricsAndTranslation,ct),Reason:reason));
    }

    private void ConfirmAlbumPair(AndroidManualTranslationSearch lookup, CommunityPairedTranslationCandidate candidate) =>
        ConfirmAlbum(lookup.Track,CommunityTranslationLookup.SourceName(candidate.Source),
            "当前曲目原词版本不同，将先切换当前曲目的原词与译文，再按以下方式处理整张专辑并记住该专辑偏好。其他曲目已单独手动选过的歌词与译文会保留。",
            new("将此来源原词与译文应用到整张专辑",ct => runtime.ApplyManualPairedTranslationToAlbumAsync(lookup,candidate,LyricsAndTranslation,ct)),
            new("仅将此来源译文应用到整张专辑",ct => runtime.ApplyManualPairedTranslationToAlbumAsync(lookup,candidate,TranslationOnly,ct),Tonal:false));
}
