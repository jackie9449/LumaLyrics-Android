using System.Text.Json;
using LumaLyrics.Core;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

internal sealed record AndroidTranslationPreparation(TranslationLookupResult Lookup, bool Saved);

internal sealed record AndroidManualTranslationSearch(Track Track, LyricsBinding Binding, LyricsDocument Original,
    string? ExpectedRevision, CommunityTranslationSearchResult Results);

internal sealed class AndroidTranslationLookup(string dataRoot, TranslationWorkflow netEase,
    AndroidAnchoredAlbumLookup anchoredAlbum, CommunityTranslationLookup community, AppLog log)
{
    internal async Task<AndroidTranslationPreparation> PrepareAsync(LyricsRepository lyrics, TranslationRepository translations,
        Track track, CancellationToken token, IReadOnlyList<TranslationCandidate>? previousLookup = null)
    {
        token.ThrowIfCancellationRequested();
        var before = ReadOriginal(lyrics, track);
        if (before is null) return State(TranslationLookupState.MissingOriginal, "没有可靠动态原词。");
        var existing = translations.FindActive(track, before.Value.Document);
        if (Keep(existing)) return State(TranslationLookupState.Found, "沿用已有译文。");

        TranslationLookupResult initial;
        try
        {
            initial = (await netEase.PrepareAsync(lyrics, translations, track, onlineLookup: true,
                createTaskIfMissing: false, token: token, previousLookup: previousLookup,
                allowReplaceAutomaticOriginal: true).ConfigureAwait(false)).Lookup;
            if (initial.State == TranslationLookupState.Found)
            {
                var after = ReadOriginal(lyrics, track);
                var active = after is null ? null : translations.FindActive(track, after.Value.Document);
                if (Keep(active)) return new(initial, active?.Revision != existing?.Revision);
            }
            if (initial.State is TranslationLookupState.NotRequired or TranslationLookupState.MissingOriginal)
                return new(initial, false);
            if (initial.State is TranslationLookupState.NotFound or TranslationLookupState.Mismatch &&
                await anchoredAlbum.TrySaveTranslationAsync(lyrics, translations, track, token).ConfigureAwait(false))
                return State(TranslationLookupState.Found, "采用专辑位置核验译文。", saved: true);
        }
        catch (Exception error) when (error is LyricsProviderException or HttpRequestException or IOException or JsonException)
        {
            log.Warn("AndroidLyrics", $"NetEase translation lookup unavailable ({error.GetType().Name}).");
            initial = new(track, TranslationLookupState.TransientError, "网易云译文暂不可用。");
        }

        var current = ReadOriginal(lyrics, track);
        if (current is not { } original) return State(TranslationLookupState.MissingOriginal, "没有可靠动态原词。");
        if (Keep(translations.FindActive(track, original.Document))) return State(TranslationLookupState.Found, "沿用已有译文。");
        var result = await community.FindAlternateAsync(track, original.Document, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Candidates.FirstOrDefault() is { } candidate)
        {
            var latest = ReadOriginal(lyrics, track);
            if (latest is null || latest.Value.Binding.Id != original.Binding.Id ||
                latest.Value.Document.Raw != original.Document.Raw)
                return State(TranslationLookupState.MissingOriginal, "原词已变化，请重新查找译文。");
            token.ThrowIfCancellationRequested();
            bool saved = translations.SaveMissing(track, candidate.Translation);
            if (saved) return State(TranslationLookupState.Found, $"采用{CommunityTranslationLookup.SourceName(candidate.Source)}译文。", true);
            if (Keep(translations.FindActive(track, original.Document)))
                return State(TranslationLookupState.Found, "沿用已有译文。");
        }
        if (initial.State == TranslationLookupState.TransientError || result.UnavailableSources.Count > 0)
            return State(TranslationLookupState.TransientError, "部分译文来源暂不可用。");
        if (initial.State == TranslationLookupState.Mismatch || result.HasUnalignedCandidates)
            return State(TranslationLookupState.Mismatch, "候选译文与当前原词的逐行对应未通过。");
        return State(TranslationLookupState.NotFound, "来源暂无可用译文。");

        AndroidTranslationPreparation State(TranslationLookupState state, string message, bool saved = false) =>
            new(new(track, state, message), saved);
    }

    internal async Task<AndroidManualTranslationSearch> SearchManualAsync(Track track, Track query,
        CommunityTranslationSource? source, CancellationToken token)
    {
        using var lyrics = new LyricsRepository(Path.Combine(dataRoot, "lyrics.db"), readOnly: true);
        var original = ReadOriginal(lyrics, track) ??
            throw new InvalidDataException("请先为这首歌获取可靠的动态原词。");
        if (!CommunityTranslationLookup.CanTranslate(original.Document))
            throw new InvalidDataException("当前原词无需查找中文译文。");

        using var translations = new TranslationRepository(dataRoot);
        var expected = translations.FindActive(track, original.Document)?.Revision;
        var results = await community.SearchAsync(track, original.Document, query, source, token).ConfigureAwait(false);
        return new(track, original.Binding, original.Document, expected, results);
    }

    internal void ApplyManual(AndroidManualTranslationSearch search, CommunityTranslationCandidate candidate, CancellationToken token)
    {
        using var lyrics = new LyricsRepository(Path.Combine(dataRoot, "lyrics.db"), readOnly: true);
        using var translations = new TranslationRepository(dataRoot);
        var current = ReadOriginal(lyrics, search.Track);
        if (current is null || current.Value.Binding.Id != search.Binding.Id || current.Value.Document.Raw != search.Original.Raw)
            throw new InvalidDataException("当前原词已变化，请重新搜索译文。");
        token.ThrowIfCancellationRequested();
        if (!translations.SaveManualSelection(search.Track, current.Value.Document, candidate.Translation, search.ExpectedRevision))
            throw new InvalidDataException("已保存的译文已变化，请重新搜索后再选择。");
    }

    private static (LyricsBinding Binding, LyricsDocument Document)? ReadOriginal(LyricsRepository lyrics, Track track)
    {
        if (lyrics.FindReadOnly(track) is not { Plain: false, Instrumental: false } binding ||
            !binding.Manual && !LibraryPrefetcher.QualityOf(binding, track)) return null;
        var document = new LrcParser().Parse(binding.Raw);
        return document.IsSynced ? (binding, document) : null;
    }

    private static bool Keep(ActiveTranslationRevision? active) =>
        active is not null && (active.Record.Manual || !OfflineTranslationWorkflow.IsMachine(active.Record.Translation));
}
