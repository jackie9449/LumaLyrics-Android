# Android Community Translations Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Add AMLL TTML, QQ Music and KuGou Chinese lyrics to Android lookup and let users search, preview and save a specific translation.

**Architecture:** Retain the NetEase lookup and album fallback, then look for paired source lyrics in AMLL, QQ Music and KuGou. Share matching between automatic and manual search, and keep both modes tied to the selected local dynamic original. The Android dialog uses the existing themed search controls.

**Tech Stack:** .NET 10, Android, C#, SQLite, HTTPS, xUnit.

**Spec:** The owner's 2026-12-11 request in this session and `AGENTS.md`.

## Global Constraints

- Bind translations to exact original SHA-256 and group indexes.
- Never retime by borrowing a different recording's timeline.
- Store translations in personal data and keep source provenance.
- Keep the alternate sources scoped to Android. Use the AMLL community service without fetching official Apple lyrics.

---

### Task 1: Read and match alternate source lyrics

**Files:** `src/LumaLyrics.Core/ChineseTranslations.cs`, `src/LumaLyrics.Infrastructure/CommunityTranslationLookup.cs`, `src/LumaLyrics.Infrastructure/CommunityTranslationLookup.Amll.cs`, `src/LumaLyrics.Infrastructure/CommunityTranslationLookup.Tencent.cs`, `tests/LumaLyrics.Infrastructure.Tests/CommunityTranslationLookupTests.cs`.

- [x] Add HTTP fixtures for the AMLL TTML pair, QQ Music's base64 LRC pair and KuGou's KRC translation rows. Check that a wrong recording and a shifted AMLL timeline cannot produce a candidate.
- [x] Implement `CommunityTranslationLookup.SearchAsync(Track target, LyricsDocument original, Track query, CommunityTranslationSource? source, CancellationToken token)` and `FindAlternateAsync(Track target, LyricsDocument original, CancellationToken token)`. Accept translated text only through `TranslationAlignment.Align`; verify the catalog duration for QQ Music and KuGou and verify the title, artist, album and source timeline for AMLL. Preserve independently paired, exact source timestamps for structured TTML/KRC.
- [x] Run `./.tools/dotnet/dotnet.exe test tests/LumaLyrics.Infrastructure.Tests -c Release -p:NuGetAudit=false --filter FullyQualifiedName~CommunityTranslationLookupTests` and use public recordings to check response formats without storing their lyrics.

### Task 2: Connect playback, batch prefetch and manual search

**Files:** `src/LumaLyrics.Android/AndroidAppRuntime.cs`, `src/LumaLyrics.Android/AndroidBatchPrefetchController.cs`, `src/LumaLyrics.Android/AndroidTranslationLookup.cs`, `src/LumaLyrics.Android/MainActivity.cs`, `src/LumaLyrics.Android/MainActivity.Translations.cs`.

- [x] Route playback and batch through the same Android lookup, preserving matched local translations and NetEase results. Re-read the original after any NetEase update and check the original again before saving another source with `TranslationRepository.SaveMissing`.
- [x] Add 「手动搜译文」 beside manual lyric search in playback and song details. Capture the target original and current translation, allow source/keyword selection, show paired original and translated lines, and save only after explicit selection. Cancel abandoned searches and reject a changed original before committing the manual choice.
- [x] Build Android x64 and exercise playback and library entry points, source selection and save on an isolated emulator fixture. Run the relevant shared tests and the ARM64 release build.

### Task 3: Record and deliver the Android update

**Files:** `src/LumaLyrics.Android/LumaLyrics.Android.csproj`, `README.md`, `docs/development-log.md`, local `HANDOFF.md`.

- [x] Set Android version `1.3.31` and version code `32`. Describe the sources, entry points, and observed validation in the README and development log.
- [x] Commit the feature and log with `feat(android): add community translation sources and manual search`, verify the local commit and working-tree status, and refresh the local handoff.
