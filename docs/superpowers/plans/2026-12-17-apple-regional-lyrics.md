# Apple Music 跨区曲名与逐曲搜词 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 Android 当前播放和批量搜词中，允许同一首歌用 Apple 不同地区的正式名称检索，保留原媒体信息和歌词质量检查。

**Architecture:** 复用 AppleReleaseCatalog 的目录发现和跨区验证。已有整碟核验优先，失败时增加按 Apple 曲目 ID 归并别名、按歌词源录音单独核验的后备路径。找到录音、允许自动显示、需要人工确认分别判定。

**Tech Stack:** .NET 10、.NET for Android、C#、System.Text.Json、xUnit、现有 Apple 目录、网易云与 LRCLIB 客户端。

**Spec:** [仓库约束](../../../AGENTS.md) 和 [2026-12-17 复现记录](../../development-log.md)。

## Global Constraints

- 只把别名用于搜索。播放器标题、曲库键、用户手选、时间偏移、原词哈希与译文组索引不变。原词与译文不得跨录音拼接。
- 正常命中不增加请求。地区按任务 A 动态扩展，沿用取消、缓存清理与超时处理。不得把取消、断网、限流缓存成永久无词。
- 不按歌名机器翻译、拼音、时长或曲序单独绑定。不同 Apple ID 继续走现有严格版本核验，不扩大到新后备路径。
- 本次仅规划。下方测试使用合成目录和歌词，真实响应、数据库、截图和日志留在本地。

---

### 2026-12-17 修订范围（优先于下文原方案）

目标扩展为覆盖 Apple 公开支持的全部地区和语言标签。地区、请求语言、响应实际文字分别记录。全语言覆盖指具备查询能力，发行方可能没有提供相应译名。歌曲标题、歌词语言、应用界面语言互相独立。

#### A  全球目录与查询预算（扩展 Task 1）

- [ ] 在 `src/LumaLyrics.Infrastructure/AppleStorefrontCatalog.cs` 新增地区目录接口和区域语言模型。为 `AppleReleaseCatalog.cs` 提供可注入的目录客户端。现有 `itunes.apple.com` 继续作为免密降级。其 [Search API 文档](https://performance-partners.apple.com/search-api) 只列出 en_us、ja_jp 两个 lang 值，country 选择店面，TW、HK 现有参数不能当作语言保证。按约每分钟 20 次的说明对该客户端统一限流，合并相同在途请求。
- [ ] 完整模式从 [Apple Music API 的店面目录](https://developer.apple.com/documentation/applemusicapi/storefronts-and-localization) 读取所有分页及 defaultLanguageTag、supportedLanguageTags。每一对可用的店面与语言均可选，使用 l 参数，保留文字和地区子标签。按天更新本地目录，失败沿用上次成功版本。需要 [开发者令牌](https://developer.apple.com/documentation/applemusicapi/generating-developer-tokens)，签名私钥只在受控服务端使用，APK 不嵌入私钥。未配置时明示当前降级能力，不宣称已查全语言。
- [ ] 首批内置 CN、HK、TW、MO、US、JP、KR、SG 等店面作为启动候选，其他地区按可用目录动态加载。支持从非美区开始，不能要求 US 首先有结果。用户可指定地区和目标语言，自动模式优先已知播放地区、文字和艺人线索及歌词源语言。中文优先考虑国区、港区、台区，日文优先日本，韩文优先韩国。仅返回专辑头的地区记为目录不完整，继续其他地区。首次无 ID 时逐区用现有元数据定位唯一曲目，有 ID 后直接查对应专辑或歌曲。
- [ ] 首轮前台建议最多额外查询 3 个地区语言组合、共用 6 秒软预算，命中可靠词即停，超时释放前台。剩余组合可在用户触发的深度查找中按语言去重、限流、分批续查，允许单独指定同语言其他地区。不可为每首歌遍历全球。按店面、语言、专辑 ID 缓存目录，曲名按曲目 ID 归并，保留所有来源。将现有布尔 Chinese 缓存扩展为地区语言键，失败和取消不能污染其他地区。不同 Apple ID 仍走原有严格规则。
- [ ] 新建 `tests/LumaLyrics.Infrastructure.Tests/AppleStorefrontCatalogTests.cs`。先测试完整分页、动态新增语言、zh-Hans 与 zh-Hant、同语言地区不同标题、无美区、国区只有专辑头、地区重试、请求合并、取消和限流。对合成目录验证每个支持的组合都能被选中，非法组合不发请求。现有测试按免密或完整模式分组。使用 Task 1 命令替换过滤器为 AppleStorefrontCatalogTests，先红后绿。

```csharp
internal sealed record StorefrontLanguage(string Country, string LanguageTag);
internal interface IAppleStorefrontCatalog
{
    Task<IReadOnlyList<StorefrontLanguage>> ListAsync(CancellationToken token);
}
[Fact]
public void RegionalVariantsRemainDistinct()
{
    StorefrontLanguage[] options = [new("cn","zh-Hans"),new("hk","zh-Hant"),
        new("tw","zh-Hant"),new("hk","zh-Hant")];
    Assert.Equal(3, options.Distinct().Count());
}
```

#### B  增加原词来源（接在 Task 2 之后）

现有 Android 自动原词主要来自网易云与 LRCLIB。CommunityTranslationLookup.FromLrc 要求原词和译文都同步，FromRows 排除无译文结果。直接复用译文入口会漏掉单语原词。

| 顺序 | 来源 | 接入建议与证据边界 |
|---|---|---|
| 1 | QQ 音乐 | 先分离原词读取，保留 LRC、歌曲 ID、MID、艺人、专辑、秒级时长。样本中直接补强 1、5、6，首选验证。 |
| 2 | 酷狗 | 复用录音哈希、候选 ID、KRC 解析与偏移校验。实测只有候选列表证据，需验证下载内容、同录音和正文。 |
| 3 | AMLL TTML | 放开原词必须有译文的入口要求，核对详情 ID、可用平台 ID 与时间轴。缺独立时长或身份依据时只作手选。该专辑第 5 首中英文检索均空。 |
| 可选 | [Musixmatch](https://github.com/musixmatch/musixmatch-sdk/blob/master/swagger/swagger.json)、[LyricFind](https://www.lyricfind.com/) | 先取得相应访问条件，再用同批样本测同步词净增量。未确认配额、费用、署名、离线存储、备份和分发范围，暂不计入可用覆盖。 |
| 目录 | [Apple Music 歌曲属性](https://developer.apple.com/documentation/applemusicapi/songs/attributes-data.dictionary) | hasLyrics 仅表示有词，不能当作可下载的歌词正文。 |

- [ ] 修改 `src/LumaLyrics.Infrastructure/CommunityTranslationLookup.cs`、同目录 `CommunityTranslationLookup.Tencent.cs` 和 `CommunityTranslationLookup.Amll.cs`。先将下载、解码、原词解析与构造双语 SourcePair 分开，译文入口维持现有对齐与覆盖规则。新增内部原词结果，允许 Translation 为空。来源键为平台加原生字符串 ID，酷狗哈希、QQ MID 不强转数值。每个来源发布前单独确认接口访问、展示、缓存与备份条件。

```csharp
internal sealed record CommunityOriginal(string Provider, string SourceId, Track Recording,
    LyricsDocument Original, LyricsDocument? Translation);
```

- [ ] 在 `src/LumaLyrics.Infrastructure/ResilientLyricsProvider.cs` 接入统一原词候选。保留已有可靠同步命中；无命中、长尾被拒或仅静态时，优先使用已核验别名补查 QQ，再酷狗、AMLL，独立失败可继续，避免地区乘以来源的请求组合。直接可用原词不等待所有后备。前台与预取共用取消和限流，手动搜索可显式选来源。
- [ ] 每个来源单独验证本地曲目和跨区身份，禁止套用网易云的证据。QQ 与酷狗搜索时长是整数秒，不能套用下方网易云 50 ms 建议值。仅在名称、艺人、专辑、版本、唯一性和返回 ID 已通过时，以现有 PlausibleDuration 的 1000 ms 上限检查秒级候选。来源若有更精细时长则额外核实。多个版本无法区分时手选。保留原时间轴，不把其他来源的文本补到旧轴上。
- [ ] 核对 `src/LumaLyrics.Infrastructure/LibraryPrefetcher.cs` 的 QualityOf 与 `LyricsRepository.cs` 的持久化回读。保留原词哈希和偏移，尊重手选。按来源能力决定是否允许落库、离线复用和导出。不保存鉴权参数。仅原词替换成功后重核译文。
- [ ] 新建 `tests/LumaLyrics.Infrastructure.Tests/CommunityOriginalTests.cs`，先用合成单语 LRC、KRC、TTML 证明缺译文不影响原词，用同名翻唱、错误 ID、无效时间轴、署名占尾、限流及离线回读验证拒绝与降级。复跑现有 CommunityTranslation 测试。下例为秒精度边界。

```csharp
[Theory]
[InlineData(134891,134000,true)]
[InlineData(135001,134000,false)]
public void SecondsAreOnlyOneGate(int apple, int source, bool expected) =>
    Assert.Equal(expected, CatalogRecordingMatch.PlausibleDuration(apple,source));
```

#### C  本地样本及增量验收（补充 Task 3）

2026-12-17 对专辑 6785454658 使用 iTunes lookup 的 country 默认返回值抽测 20 区。HK、TW、JP、BR、DE、ES、FR、IT、MX 第 5 首为繁体；US、GB、SG、ID、IN、SA、TH、TR、VN 为英文；CN、KR 只返回曲数为 9 的专辑头。18 个完整地区的 9 个曲目 ID 均与美区对应。没有验证付费开发者目录的全部语言。仅代表本次请求。

以网易云目录中的本地曲名加艺人查询 Apple 的 9 首。QQ、酷狗在同专辑、艺人、时差不超过 1 秒条件下各有 9 首目录候选。酷狗均有歌词候选列表，未验证正文。QQ 按歌曲 ID 回读，8 首有时间标签，使用 Apple 时长与现有 AutomaticLyricsMatcher.Assess 检查原始 LRC，1、3、4、5、6、7、8 通过，2 仍属长尾，9 为静态。第 5 首 QQ 686789303 共 24 组，最后正文 130900 ms。仅验证格式和时间范围，未听音核对、未通过 Android 自动选择全链路。

新增来源后的验收目标为 1、5、6 优先验证 QQ 同步原词，2 继续其他来源或人工确认，9 核实静态内容是否为有效歌词。下方 Task 3 表为只完成跨区别名时的基线。另按语言分别统计候选命中、唯一录音、可靠同步净增、误配、首词耗时与请求量，不把单张专辑推算为全库命中率。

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

- [ ] 复跑上方命令。按任务 A 选择地区。若第一个有效地区与播放名完全相同而常规检索失败，在已有预算内继续查有不同名称的地区。按曲目 ID 去重，复用同专辑目录，禁止用一个地区的空结果覆盖其他地区的成功结果。补测首区同名、次区有别名、同专辑第二首不重复下载目录。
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
