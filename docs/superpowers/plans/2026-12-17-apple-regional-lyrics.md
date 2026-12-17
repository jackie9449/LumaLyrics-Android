# Apple Music 跨区曲名与逐曲搜词 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 Android 当前播放和批量搜词中，允许同一首歌用 Apple 不同地区的正式名称检索，保留原媒体信息和歌词质量检查。

**Architecture:** 复用 AppleReleaseCatalog 的目录发现和跨区验证。已有整碟核验优先，失败时增加按 Apple 曲目 ID 归并别名、按歌词源录音单独核验的后备路径。找到录音、允许自动显示、需要人工确认分别判定。

**Tech Stack:** .NET 10、.NET for Android、C#、System.Text.Json、xUnit、现有 Apple 目录、网易云与 LRCLIB 客户端。

**Spec:** [仓库约束](../../../AGENTS.md) 和 [2026-12-17 复现记录](../../development-log.md)。

## Global Constraints

- 只把别名用于搜索。播放器标题、曲库键、用户手选、时间偏移、原词哈希与译文组索引不变。原词与译文不得跨录音拼接。
- 正常命中不增加请求。限现有地区和请求预算，沿用取消、缓存清理与超时处理。不得把取消、断网、限流缓存成永久无词。
- 不按歌名机器翻译、拼音、时长或曲序单独绑定。不同 Apple ID 继续走现有严格版本核验，不扩大到新后备路径。
- 本次仅规划。下方测试使用合成目录和歌词，真实响应、数据库、截图和日志留在本地。

---

### Task 1  提取可复核的跨区曲名

修改 `src/LumaLyrics.Infrastructure/AppleReleaseCatalog.cs`，测试写入 `tests/LumaLyrics.Infrastructure.Tests/ChineseStorefrontReleaseTests.cs`。消费现有 `AppleCatalogSong` 和 `AppleLocalizedRelease`，新增内部方法返回一对已核实的曲目。

- [ ] 加入同 ID 不同语言、错 ID、重复行、错误碟号及 Live 版本测试。核心正反例放入现有测试类。

```csharp
[Fact]
public void AliasNeedsTheSameAppleSong()
{
    var a = new AppleCatalogSong(SongId, AlbumId, 1, 1, Us[0]);
    var b = a with { Track = Tw[0] };
    AppleCatalogAlbum AlbumOf(AppleCatalogSong s) =>
        new(AlbumId, 842001, s.Track.Album, s.Track.Artist, 1, null, [s]);
    Assert.NotNull(new AppleLocalizedRelease(AlbumOf(a), AlbumOf(b)).VerifiedPair(Us[0]));
    Assert.Null(new AppleLocalizedRelease(AlbumOf(a), AlbumOf(b with { Id = SongId+1 })).VerifiedPair(Us[0]));
}
```

- [ ] 在仓库根目录加载 SDK 并运行测试。首次应因缺少 VerifiedPair 编译失败。

```powershell
. ./scripts/common.ps1
$project = 'tests/LumaLyrics.Infrastructure.Tests/LumaLyrics.Infrastructure.Tests.csproj'
& $Dotnet test $project -c Release -p:NuGetAudit=false --filter 'FullyQualifiedName~ChineseStorefrontReleaseTests'
```

- [ ] 在 AppleLocalizedRelease 添加以下方法。仅消费 VerifyRelease 已核验的专辑。媒体会话缺少 ID 时先由现有 FindAsync 用标题、艺人、专辑、时长锁定唯一条目。无唯一解则停止。

```csharp
internal (AppleCatalogSong Display, AppleCatalogSong Alias)? VerifiedPair(Track input)
{
    if (Published.Id != Localized.Id || Published.ArtistId != Localized.ArtistId) return null;
    var pairs = (from a in Published.Songs
                 join b in Localized.Songs on a.Id equals b.Id
                 where a.Id > 0 && a.AlbumId == Published.Id && b.AlbumId == Localized.Id
                    && a.Disc == b.Disc && a.Number == b.Number
                    && CatalogRecordingMatch.PlausibleDuration(a.Track.DurationMs,b.Track.DurationMs)
                    && MatchRules.SameRecordingVersion(a.Track,b.Track)
                    && CatalogRecordingMatch.MatchesLocal(input,a.Track,b.Track)
                 select (a,b)).Take(2).ToArray();
    return pairs.Length == 1 ? pairs[0] : null;
}
```

- [ ] 复跑上方命令。保留 US、TW、HK、JP 现有顺序策略。若第一个有效地区与播放名完全相同而常规检索失败，在已有预算内继续查有不同名称的地区。按曲目 ID 去重，复用同专辑目录，禁止用一个地区的空结果覆盖其他地区的成功结果。补测首区同名、次区有别名、同专辑第二首不重复下载目录。
- [ ] 测试通过后提交 `feat: verify storefront aliases by Apple song identity`。

### Task 2  歌词源曲数不同时单独验证录音

修改 `src/LumaLyrics.Infrastructure/NetEaseLocalizedRelease.cs` 和 `src/LumaLyrics.Infrastructure/NetEaseTranslationProvider.cs`。新增 `src/LumaLyrics.Infrastructure/NetEaseTrackAliasEvidence.cs` 保存独立证据。沿用 ChineseStorefrontReleaseTests 的 Fixture、Provider 和 HTTP 拦截器。

- [ ] 将 Fixture 增加 extra 模式。Apple 仍用 Us/Tw 两首，网易云用 Tw 名称与艺人，末尾另加一首不同名曲目，size 改为实际长度。type=1 仅在本地名查询时返回对应录音。duplicate 模式额外加入同名同长不同 ID，live 模式给目标加 (Live)。在改生产代码前执行任务 1 的命令，extra 应失败。

```csharp
[Theory]
[InlineData("extra", true)]
[InlineData("duplicate", false)]
[InlineData("live", false)]
public async Task AliasMustResolveUniquely(string mode, bool accept)
{
    var fixture = new Fixture(mode);
    using var p = fixture.Provider();
    var found = await p.LookupAsync(Us[0], default);
    var selected = AutomaticLyricsMatcher.Select(Us[0], found);
    if (accept) Assert.Equal(SourceSongId, Assert.IsType<AutomaticLyricsChoice>(selected).Candidate.Id);
    else Assert.Null(selected);
}
```

- [ ] 保持 SameRelease、ConfirmNumberedTimings 和现有整碟证据不变。在 FindLocalizedSongAsync 取得已验证 Apple 目录、整碟无匹配后，对目标调用 VerifiedPair。先复用目录候选，缺失时用别名和该区艺人做一次 SearchSongsAsync，并核对候选所指专辑详情。不同曲数不得沿用整碟已通过标记。整碟空缓存不能短路逐曲分支。
- [ ] 在新增证据类内实现严格筛选。下面的 50 ms 为首版建议值，限新增路径，测试 50 和 51 ms 边界。SameName 已通过 MatchRules.Normalize 调用 ChineseScript.FoldTraditional，保留原字段，先查版本标记，转换碰撞拒绝自动绑定。

```csharp
internal static bool Allows(Track alias, Track source) =>
    MatchRules.SameRecordingVersion(alias,source)
    && CatalogRecordingMatch.SameName(alias.Title,source.Title)
    && CatalogRecordingMatch.SameName(alias.Artist,source.Artist)
    && CatalogRecordingMatch.SameName(alias.Album,source.Album)
    && alias.DurationMs is > 0 && source.DurationMs is > 0
    && Math.Abs(alias.DurationMs.Value-source.DurationMs.Value) <= 50;
```

- [ ] 逐一检查来源专辑 ID、艺人、曲名、版本和时长。按来源歌曲 ID 去重，缺详情、候选截断、多个合格 ID 或已知碟号曲序冲突时只供手选。禁止按返回顺序取首项。验证通过才用 ReadLyricsAsync 读取歌词。
- [ ] 为 NetEaseReleaseEvidence 增加可空且为空时不序列化的逐曲证据。保存两区曲目和专辑 ID、位置、来源 ID、双方真实曲数和原始 Track。Confirm 在普通整碟分支前复核，禁止混用其他证据类型。复用任务 1 的配对规则和 Allows。测试序列化回读、篡改 ID、替换来源版本、手动绑定保护。沿用原有 LRCLIB LookupLocalizedAsync，不允许不同源共享录音 ID。
- [ ] 对 `ChineseStorefrontReleaseTests|CrossStorefrontReleaseTests|LocalizedReleaseLookupTests|LocalizedCompanionEpTests` 分别用任务 1 命令的 FullyQualifiedName~ 过滤器执行，四组通过后提交 `feat: verify localized recordings independently of source album size`。

### Task 3  验收显示结果及缓存行为

核对 `src/LumaLyrics.Infrastructure/ResilientLyricsProvider.cs`、`src/LumaLyrics.Core/AutomaticLyricsMatcher.cs`、`src/LumaLyrics.Android/AndroidAppRuntime.cs` 和 `src/LumaLyrics.Android/AndroidBatchPrefetchController.cs`。只在测试揭示接口衔接缺口时调整调用方。

- [ ] 在 ChineseStorefrontReleaseTests 加入质量门槛回归，先确认现有检查通过。逐曲别名只提升录音识别，不能把内容不完整的候选提升成可靠同步词。

```csharp
[Fact]
public void AliasDoesNotOverrideLongTailReview()
{
    var c = new LyricsCandidate(SourceSongId, Tw[0] with { DurationMs = 134890 },
        "[00:01]alpha\n[00:30]beta\n[01:10.510]gamma", null, false);
    Assert.False(AutomaticLyricsMatcher.Assess(c).Accepted);
}
```

- [ ] 用 Fixture.ApplePaths 和 ReleaseReads 验证同专辑第二首复用目录，逐曲缓存键包含 Apple 曲目 ID 和地区。取消后重试可成功，切曲后旧结果不覆盖新曲，离线重启 QualityOf 仍可验证。译文只匹配已选原词哈希与组索引。手动搜词可按别名获得候选，不能自动覆盖已手选记录。
- [ ] 使用独立测试数据分别跑 Android 模拟媒体会话和批量预取，记录来源 ID、同步或静态、拒绝原因与请求次数。下表基于 2026-12-17 的来源快照，若源数据变动须重核。

| Apple 曲序 | 预期 |
|---|---|
| 3、7、8 | 英文输入可定位中文录音并通过同步检查 |
| 4 | 保持原有直接命中，不增加跨区调用 |
| 9 | 保留静态原词并允许以后升级 |
| 1、2、5、6 | 能定位对应录音，缺独立全文时继续人工确认 |
| 网易云额外第 10 首 | 不绑定给 Apple 前 9 首 |

- [ ] 检查 ResilientLyricsProvider.SearchManualAsync 的独立入口。仅当查询仍等于当前曲目且存在已核验的别名时，合并别名候选，按来源和歌曲 ID 去重。用户修改过的关键词原样搜索。手选长尾候选仍记录为手动绑定。
- [ ] 重点核对第 5 首 sad record store → 傷心唱片店 → 伤心唱片店，Apple 6785454785、网易云 3390247896。另行核实尾奏及全文，若有同录音独立文本，先按现有覆盖、顺序和时间分布规则复核。无依据不降低全局 55% 门槛。
- [ ] 实施发版时同步递增 `src/LumaLyrics.Android/LumaLyrics.Android.csproj` 两个版本字段，更新 README.md 与 docs/development-log.md。运行下方构建，记录真机是否验证。提交 `test(android): verify regional lyric lookup and cache behavior`。本地 Git 保存，不发布。

```powershell
./scripts/build-android.ps1 -Configuration Debug -Rid android-x64
./scripts/build-android.ps1 -Configuration Release -Rid android-arm64
git diff --check
git status -sb
```
