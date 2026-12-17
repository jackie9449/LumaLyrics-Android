# Android 多语言曲名检索与多平台歌词获取方案

2026-12-17 · **已按收敛方案在 Android `1.3.34`（`versionCode 35`）落地免密跨区逐曲别名与 QQ 音乐原词补查（已明确不启用 Apple Music API，酷狗单语自动原词延后，AMLL 仅接入手动搜词）** · [实施说明与验证记录](docs/development-log.md)

**建议先完成免密跨区检索和 QQ 音乐原词接入，给 Apple Music API 完整模式预留接口。** 首版无需部署令牌服务。等实测能区分“缺官方别名”和“歌词源缺词”后，再决定是否启用完整模式。

[详细实施计划与测试用例](docs/superpowers/plans/2026-12-17-apple-regional-lyrics.md) · [复现与来源验证记录](docs/development-log.md)

## 1. 为什么先做这两项

以鼠鼠鼠《where is my mice?》为例。Apple 美区和日区的 9 首曲目 ID 一致，网易云多收录了第 10 首。现有整碟核验要求曲数一致，跨平台匹配因此受阻。按 Apple 英文曲名跑现有检索，只有第 4 首自动选中同步歌词。

第 5 首的检索链路最能说明两个问题。Apple 曲目 6785454785 在美区叫 sad record store，在港区、台区和日区叫「傷心唱片店」。用简体名「伤心唱片店」能找到两个来源。

| 来源 | 歌曲 ID | 时间组数 | 最后正文时间 | 现有质量检查 |
|---|---|---:|---:|---|
| 网易云音乐 | 3390247896 | 22 | 01:10.510 | 末点不足来源时长的 55%，缺少独立全文 |
| QQ 音乐 | 686789303 | 24 | 02:10.900 | 通过 |

更换搜索名解决录音定位，更换来源有机会补齐后半段。保留现有质量门槛，不把其他来源的歌词拼到旧时间轴上。

## 2. 两种目录模式

| 能力 | 首版增强免密模式 | 可选完整模式 |
|---|---|---|
| 地区 | iTunes 按 country 查询，优先包括国区、港区、台区、日区、美区、韩区、新加坡等，支持扩展 | Apple Music API 动态读取全部可用店面 |
| 语言 | 依赖各区实际返回值，文档列出的 lang 仅英语、日语 | 按各店面 supportedLanguageTags 和 l 参数请求，保留简繁及地区差异 |
| 身份核验 | 曲目 ID、专辑 ID、艺人、版本、碟号、曲序、时长 | 增加 ISRC 交叉核验，仍需排除版本冲突和多候选 |
| 运行条件 | 无须开发者令牌，按现有接口限流 | 需要开发者令牌及安全签发、续期，私钥不进入 APK |

完整模式的主要收益是能明确选语言，并在不同发行版本间补充录音证据。只有对方也提供可靠 ISRC 时，才能直接按该字段跨平台比对。语言目录覆盖所有受支持组合，不保证每首歌都有译名。Apple 的 hasLyrics 也不提供歌词正文。

实测这张专辑的 20 个地区中，9 个返回英文标题，9 个返回繁体标题，国区和韩区只返回专辑头。遇到目录不完整应继续换区，不能判定为无词。该结果仅适用于本次免密查询。

## 3. 建议开发顺序

1. **曲名与身份核验。** 保留可靠缓存和常规搜索。失败后从播放地区或最相关店面确定唯一录音，允许美区无结果。按相同 Apple 曲目 ID 归并官方别名。保留整碟规则，另增逐曲分支，核对来源标题、艺人、专辑、版本、时长和唯一性。曲序只能辅助。不同 Apple ID 继续走原有严格核验。
2. **QQ 音乐原词。** 将现有译文读取中的原词解码独立出来，允许无译文的 LRC。检查返回歌曲 ID，使用来源实际时间精度。网易云新增路径建议先测 50 ms 容差，QQ 和酷狗整数秒目录沿用 1000 ms 上限，不能仅凭时长绑定。
3. **酷狗和 AMLL。** 复用 KRC、TTML 解析，分别验证来源 ID、正文、时间轴和偏移。保留网易云和 LRCLIB。每个来源上线前核实接入、展示、缓存和备份条件。Musixmatch、LyricFind 等待评估授权及净新增覆盖。
4. **响应与缓存。** 当前播放、批量预取及手动搜索共用已核验别名。首轮建议最多额外查询 3 个地区语言组合，共用 6 秒软预算。完整目录留给按需深度搜索。同专辑合并请求，按地区、语言和专辑缓存，切歌取消旧请求。手选、原始元数据、偏移和原词哈希保持不变。
5. **完整模式。** 首版预留目录接口，后续按需启用全部语言、ISRC 和令牌服务。凭证不可用时仍可使用免密路径。

## 4. 验收与待评审问题

- **实测边界。** QQ 的 9 首中 8 首含时间标签，7 首通过独立质量检查。酷狗有 9 首候选列表，正文尚未核验。AMLL 第 5 首中英文均未命中。未听音核对，也未在 Android 上验证新增来源自动选择。
- **样本目标。** 第 4 首维持直接命中，第 3、7、8 首用别名通过同步检查，第 1、5、6 首验证 QQ 补齐。第 2 首保留长尾检查，第 9 首核实静态内容。7/9 是集成验收目标，不是当前客户端成功率。
- **优先评审。** 逐曲规则能否排除同名翻唱、现场版和再版混淆？QQ、酷狗整数秒精度下是否需要更多证据？前台请求预算对弱网是否合适？完整模式能否通过多语言样本证明额外收益？
- **回归检查。** 分别记录各语言的候选命中、唯一录音、有效同步词净增、误配和首词等待时间。覆盖取消、限流、断网重启、手选保护、译文哈希与批量预取。

## 5. 审阅入口

目录发现见 [AppleReleaseCatalog.cs](src/LumaLyrics.Infrastructure/AppleReleaseCatalog.cs)，整碟核验见 [NetEaseLocalizedRelease.cs](src/LumaLyrics.Infrastructure/NetEaseLocalizedRelease.cs)，多源检索见 [ResilientLyricsProvider.cs](src/LumaLyrics.Infrastructure/ResilientLyricsProvider.cs)，现有双语入口见 [CommunityTranslationLookup.cs](src/LumaLyrics.Infrastructure/CommunityTranslationLookup.cs)，质量规则见 [AutomaticLyricsMatcher.cs](src/LumaLyrics.Core/AutomaticLyricsMatcher.cs)。

Apple 文档包括 [iTunes Search API](https://performance-partners.apple.com/search-api)、[店面与语言](https://developer.apple.com/documentation/applemusicapi/storefronts-and-localization)、[歌曲属性](https://developer.apple.com/documentation/applemusicapi/songs/attributes-data.dictionary) 和 [开发者令牌](https://developer.apple.com/documentation/applemusicapi/generating-developer-tokens)。
