using Android.Graphics;
using Android.Views;
using Android.Widget;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

public sealed partial class MainActivity
{
    private void OpenManualTranslationDialog(Track target, ManualTranslationRestore? restore = null)
    {
        if (restore is not null && !SamePickerTrack(target, restore.Target)) return;
        albumApplyConfirmDialog?.Dismiss();
        manualLyricsDialog?.Dismiss();
        var content = Column();
        content.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        content.FocusableInTouchMode = true;
        Label(content, "手动搜译文", 18, title: true).AccessibilityHeading = true;
        Label(content, $"{target.Title} · {target.Artist}", 12, muted: true);
        AlbumPreferenceBar(content, runtime.GetAlbumSourcePreference(target));
        var titleInput = Input(content, "歌名", restore?.Query ?? target.Title, trackTheme: false);
        var artistInput = Input(content, "歌手 / 关键词", restore?.Artist ?? target.Artist, trackTheme: false);
        var actions = Row(content);
        var search = Button(actions, "搜索", null, tone: ButtonTone.Tonal, trackTheme: false);
        var sourceButton = Button(actions, "全部来源", null, trackTheme: false);
        var close = Button(actions, "关闭", null, trackTheme: false);
        var sources = Column();
        content.AddView(sources, -1, -2);
        Show(sources, false);
        var searchStatus = Label(content, "", 12, muted: true);
        var candidates = Column();
        var candidateScroll = new MaxHeightDetailScrollView(this, Math.Min(Dp(340), Resources!.DisplayMetrics!.HeightPixels / 2));
        content.AddView(candidateScroll, ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        candidateScroll.AddView(candidates, -1, -2);
        Show(candidateScroll, false);
        var scroll = new ScrollView(this) { FillViewport = true };
        scroll.AddView(content, -1, -2);
        using var builder = CreateDialogBuilder();
        var dialog = manualLyricsDialog = builder.SetView(scroll)!.Create()!;
        var lifetime = new CancellationTokenSource();
        CancellationTokenSource? searchCts = null;
        (string Title, string Artist, CommunityTranslationSource? Source)? activeSearchKey = null;
        CommunityTranslationSource? selectedSource = restore?.Source;
        if (selectedSource is { } restoredSource) Set(sourceButton, CommunityTranslationLookup.SourceName(restoredSource));
        bool dismissed = false, saving = false;
        activePickerKind = ActivePickerKind.ManualTranslation;
        activePickerCapture = () => saving || dismissed || !dialog.IsShowing ? null :
            new ManualTranslationRestore(target, titleInput.Text ?? "", selectedSource)
            { Artist = artistInput.Text ?? "" };
        search.Click += (_, _) => _ = RunSearch();
        close.Click += (_, _) => dialog.Dismiss();
        sourceButton.Click += (_, _) => Show(sources, sources.Visibility != ViewStates.Visible);
        CommunityTranslationSource?[] options = [null, .. Enum.GetValues<CommunityTranslationSource>()];
        foreach (var option in options)
        {
            string name = option is { } source ? CommunityTranslationLookup.SourceName(source) : "全部来源";
            Button(Row(sources), name, () =>
            {
                if (dismissed || saving) return;
                selectedSource = option;
                Set(sourceButton, name);
                Show(sources, false);
                _ = RunSearch();
            }, trackTheme: false);
        }

        dialog.DismissEvent += (_, _) =>
        {
            dismissed = true;
            CancelSearch();
            lifetime.Cancel();
            lifetime.Dispose();
            if (manualLyricsDialog == dialog)
            {
                albumApplyConfirmDialog?.Dismiss();
                ClearPicker(ActivePickerKind.ManualTranslation);
                manualLyricsDialog = null;
            }
            dialog.Dispose();
        };
        ShowDialog(dialog, hasInput: true);
        content.RequestFocus();
        _ = RunSearch();

        async Task RunSearch()
        {
            if (dismissed || saving) return;
            string title = titleInput.Text?.Trim() ?? "", artist = artistInput.Text?.Trim() ?? "";
            var key = (title, artist, selectedSource);
            if (searchCts is not null && activeSearchKey == key) return;
            CancelSearch();
            activeSearchKey = key;
            Show(candidateScroll, false);
            candidates.RemoveAllViews();
            if (title.Length == 0 && artist.Length == 0)
            {
                Set(searchStatus, "请输入歌名或关键词");
                return;
            }
            var request = searchCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = request.Token;
            Set(searchStatus, "正在查找中文译文…");
            try
            {
                var query = target with { Title = title, Artist = artist };
                var lookup = await runtime.SearchManualTranslationAsync(target, query, selectedSource, token);
                if (dismissed || IsDestroyed || searchCts != request) return;
                var result = lookup.Results;
                var summary = new List<string>();
                if (result.Candidates.Count > 0) summary.Add($"找到 {result.Candidates.Count} 项对应译文");
                int available = result.PairedCandidates.Count(candidate => lookup.BlockReason(candidate) is null);
                if (available > 0) summary.Add($"有 {available} 项原词版本不同的双语可切换");
                if (result.PairedCandidates.Count > available)
                    summary.Add($"另有 {result.PairedCandidates.Count - available} 项原词版本受保护，无法切换");
                if (summary.Count == 0)
                    summary.Add(result.HasUnalignedCandidates ? "候选译文与当前原词无法逐行对应" : "未找到可用的中文译文");
                string message = string.Join("\n", summary);
                if (result.UnavailableSources.Count > 0)
                    message += "\n暂不可用：" + string.Join("、", result.UnavailableSources.Select(CommunityTranslationLookup.SourceName));
                Set(searchStatus, message);
                if (result.Candidates.Count > 0)
                {
                    Label(candidates, "与当前原词对应", 15, title: true).AccessibilityHeading = true;
                    foreach (var candidate in result.Candidates) AddCandidate(lookup, candidate);
                }
                if (result.PairedCandidates.Count > 0)
                {
                    Label(candidates, "原词版本不同 · 可同时切换", 15, title: true).AccessibilityHeading = true;
                    Label(candidates, "切换后将使用所选来源的原词、时间轴和译文。", 12, muted: true);
                    foreach (var candidate in result.PairedCandidates) AddPairedCandidate(lookup, candidate);
                }
                Show(candidateScroll, result.Candidates.Count + result.PairedCandidates.Count > 0);
                candidateScroll.ScrollTo(0, 0);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidDataException error)
            {
                if (!dismissed && !IsDestroyed && searchCts == request) Set(searchStatus, error.Message);
            }
            catch (Exception error)
            {
                runtime.Log.Warn("AndroidLyrics", $"Manual translation search failed ({error.GetType().Name}).");
                if (!dismissed && !IsDestroyed && searchCts == request) Set(searchStatus, "暂时无法搜索译文，请重试");
            }
            finally
            {
                if (searchCts == request)
                {
                    searchCts = null;
                    request.Dispose();
                }
            }
        }

        void AddCandidate(AndroidManualTranslationSearch lookup, CommunityTranslationCandidate candidate)
        {
            var card = DetailFrame(candidates);
            Label(card, $"{candidate.Track.Title} · {candidate.Track.Artist}", 14).SetTypeface(null, TypefaceStyle.Bold);
            var details = new[] { CommunityTranslationLookup.SourceName(candidate.Source), candidate.Track.Album,
                candidate.Track.DurationMs is > 0 ? Time(candidate.Track.DurationMs) : "", $"{candidate.Translation.Lines.Count} 组译文",
                candidate.MatchedLineCount is int matched && candidate.TotalLineCount is int total ? $"局部对应 {matched}/{total} 组" : "" };
            Label(card, string.Join(" · ", details.Where(item => item.Length > 0)), 12, muted: true);
            if (candidate.IsPlatformMachine) Label(card, "平台机翻来源", 12, muted: true);
            foreach (var line in candidate.Translation.Lines.Where(line => line.Text.Length > 0).Take(3))
            {
                Label(card, lookup.Original.Groups[line.GroupIndex].Text, 12, muted: true);
                Label(card, line.Text, 13);
            }
            var buttons = Row(card);
            CompactButton(buttons, "采用此译文", () => _ = Save(
                token => runtime.ApplyManualTranslationAsync(lookup, candidate, token), false), trackTheme: false, tone: ButtonTone.Tonal);
            if (!string.IsNullOrWhiteSpace(target.Album))
                CompactButton(buttons, "应用到整张专辑", () =>
                {
                    if (!saving && !dismissed) ConfirmAlbumTranslation(lookup,candidate);
                }, trackTheme:false);
        }

        void AddPairedCandidate(AndroidManualTranslationSearch lookup, CommunityPairedTranslationCandidate candidate)
        {
            var card = DetailFrame(candidates);
            Label(card, $"{candidate.Track.Title} · {candidate.Track.Artist}", 14).SetTypeface(null, TypefaceStyle.Bold);
            string duration = candidate.Track.DurationMs is > 0 ? Time(candidate.Track.DurationMs) : "来源未提供音频时长";
            string album = string.IsNullOrWhiteSpace(candidate.Track.Album) ? "专辑未知" : candidate.Track.Album;
            Label(card, $"{CommunityTranslationLookup.SourceName(candidate.Source)} · {album} · {duration}", 12, muted: true);
            Label(card, $"原词：来源 {candidate.CandidateLineCount} 组 / 当前 {candidate.LocalLineCount} 组 · 译文 {candidate.Translation.Lines.Count} 组", 12);
            if (candidate.IsPlatformMachine) Label(card, "平台机翻来源", 12, muted: true);
            if (candidate.HasSignificantTruncation)
                Label(card, "注意：该来源原词较当前原词明显缺段。", 13).SetTypeface(null, TypefaceStyle.Bold);
            foreach (var line in candidate.Translation.Lines.Where(line => line.Text.Length > 0).Take(3))
            {
                Label(card, candidate.OriginalDocument.Groups[line.GroupIndex].Text, 12, muted: true);
                Label(card, line.Text, 13);
            }
            string? reason = lookup.BlockReason(candidate);
            if (reason is not null) Label(card, reason, 12);
            var buttons = Row(card);
            var button = CompactButton(buttons, "改用此来源原词与译文", () => _ = Save(
                token => runtime.ApplyManualPairedTranslationAsync(lookup, candidate, token), true),
                trackTheme: false, tone: ButtonTone.Tonal);
            if (reason is not null) Enable(button, false);
            if (!string.IsNullOrWhiteSpace(target.Album))
            {
                button.SetSingleLine(false);
                var albumButton = CompactButton(buttons, "应用到整张专辑", () =>
                {
                    if (!saving && !dismissed) ConfirmAlbumPair(lookup,candidate);
                }, trackTheme:false);
                albumButton.SetSingleLine(false);
                Enable(albumButton, lookup.BlockReason(candidate,allowAlbumAppliedTarget:true) == null);
            }
        }

        async Task Save(Func<CancellationToken, Task> apply, bool paired)
        {
            if (dismissed || saving) return;
            saving = true;
            CancelSearch();
            Show(sources, false);
            Enable(search, false);
            Enable(sourceButton, false);
            Set(searchStatus, paired ? "正在切换原词与译文…" : "正在保存…");
            var token = lifetime.Token;
            try
            {
                await apply(token);
                if (!dismissed && !IsDestroyed)
                {
                    string saved = paired ? "已切换原词与译文" : "已保存中文译文";
                    ToastText(runtime.Settings.ShowChineseTranslation ? saved : saved + "，开启译文后显示");
                    dialog.Dismiss();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsManualWriteFailure(error))
            {
                if (dismissed || IsDestroyed) return;
                Set(searchStatus, error is InvalidDataException ? error.Message : "无法保存译文，请重试");
                if (error is InvalidDataException) Show(candidateScroll, false);
                Enable(search, true);
                Enable(sourceButton, true);
                saving = false;
            }
        }

        void CancelSearch()
        {
            var request = searchCts;
            searchCts = null;
            request?.Cancel();
            request?.Dispose();
        }
    }
}
