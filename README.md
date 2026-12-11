# 浮光歌词 LumaLyrics Android

基于 .NET for Android 构建的 Android 悬浮歌词与沉浸歌词应用，复用 [LumaLyrics 桌面端](https://github.com/jackie9449/LumaLyrics) 的歌词匹配、中文译文与本地词库核心。

[下载已发布版本](https://github.com/jackie9449/LumaLyrics-Android/releases) · [Windows 桌面版](https://github.com/jackie9449/LumaLyrics) · [开发记录](docs/development-log.md) · [问题反馈](https://github.com/jackie9449/LumaLyrics-Android/issues)

## 下载与安装

支持 **Android 10（API 29）及以上，ARM64（`arm64-v8a`）** 设备。

| 文件 | 下载 | 说明 |
| --- | --- | --- |
| ARM64 安装包 | [发布附件](https://github.com/jackie9449/LumaLyrics-Android/releases)中的 `LumaLyrics-android-arm64-*-Signed.apk` | 签名安装包。 |
| SHA-256 校验 | 对应版本发布附件中的 `SHA256SUMS.txt` | 安装包完整性校验摘要。 |

安装后打开应用，授予 **通知使用权** 与 **悬浮窗权限**（Android 13 及以上需同时授予 **通知权限**），即可启动悬浮歌词服务。常驻通知栏快捷中枢适配系统浅色与深色模式（含 OEM ROM 显式对比度配色兜底）：收起态提供显隐、锁定穿透、译文与播放/暂停 4 个快捷按键；展开态提供 3×4 共 12 个快捷操作，涵盖显隐、锁定、居中、译文、播控、直达横屏沉浸歌词、本曲偏移微调（`-0.5s` / `+0.5s`）、外观设置及暂停批量/停止服务。

## 主要功能

- **悬浮歌词与控制菜单**：提供 8 套独立悬浮主题与各自状态记忆；支持主行字号、横竖屏宽度、内边距、透明度、文字描边、字重、字距与居中对齐调节；支持短暂器乐段隐藏阈值（默认 10 秒，可设为「不隐藏」），已确认的纯音乐立即隐藏。解锁后轻触悬浮卡片打开控制菜单（包含译文、水平居中、上一曲、播放/暂停、下一曲、外观编辑、锁定、打开主窗与隐藏；闲置 6 秒或点击外部自动收起），锁定后保持点击穿透；横屏下支持刘海安全区居中边界，并独立记忆横屏宽度与位置。
- **6 套应用主题与几何造型统一**：提供液态玻璃（12×12 封面双色取色流光场、三档光学层级玻璃材质、底部 Dock 与横屏沉浸控制岛在 Android 13+ 支持基于 `RenderNode` + `RenderEffect`/AGSL 的实景模糊与边缘折射色散，Android 12 支持实景模糊，低版本自动降级）、雾白、柔塑、纸间（0dp）、构成（2dp）与夜航（4dp）六套主题，全应用统一开关滑块、进度/滑条轨道与摇杆、选色块与选中环、封面框及自适应底部胶囊 Dock/标签（适配全面屏手势区、屏幕圆角与软键盘自动隐藏）造型；禁用系统强制反色（`forceDarkAllowed=false`），原生适配系统深浅色。
- **竖屏与横屏沉浸歌词**：播放页不再内嵌随歌词变化的预览卡片，可分别进入竖屏或横屏沉浸歌词。横屏可选分栏封面或居中布局，歌词按自然断行机会换行，关闭自动连字符。沉浸歌词的字体和字号按应用主题独立保存，横竖屏共用。可复制其他主题的沉浸歌词设置、主界面标题字体或悬浮歌词字体，再单独调整。进入时暂隐悬浮歌词，退出后恢复。
- **多语言字体与本地导入**：统一通过「多语言字体配置」管理各语种与中文原词/译文字体（含简体、繁体译文配置与回退），支持按 30 个语种标签及文字系统筛选。内置 104 个离线 `.ttf` 字体资源（含 55 款精选开源西文字体），支持 85 款可下载 CJK 扩展字体（全部下载、按语种下载或单款下载，保存在私有目录离线复用）、按字形覆盖探测厂商字体、候选字体实时搜索与自预览，以及选择器底部「导入本地字体」（支持 `.ttf`/`.otf`/`.ttc`/`.zip` 多选批量导入）。
- **专辑/批量查词与手动搜词**：播放页支持一键「预缓存本专辑」（从 Apple 公开目录核验当前专辑，并依据本地播放记录与词库修正有明确依据的旧专辑艺人名）；词库页支持按播放历史、当前专辑、本机音频、JSON 清单或 `Library.musicdb` 批量预取（支持仅 Wi-Fi、同步社区中文译文与单次曲目上限）。「曲目明细与补齐」支持按待补齐、重试、动态、纯音乐或全部筛选并查看未采用原因、清除冷却重试、「手动搜词」预览锁定及「恢复自动」。
- **查词来源与专辑补齐**：自动查词优先采用经过核验的网易云歌词，LRCLIB 作为回退；已手选结果不覆盖。若常规查找失败，可借助同一专辑的手选网易云锚点，核对 Apple 和网易云的盘号、曲序、艺人、曲名和时长，补齐缺失的原歌词及可与已选原文对齐的中文译文。
- **中文译文**：播放和批量预取先查网易云，再依次补查 AMLL TTML 社区词库、QQ 音乐和酷狗音乐。译文必须对应同一录音和当前动态原词。播放页及「词库 → 曲目明细与补齐」提供「手动搜译文」，可按来源和关键词查找、预览双语对照并保存所选译文。
- **桌面端备份导入与同步偏移**：在「词库」中支持导入 Windows 桌面端导出的个人资料 ZIP、目录、`lyrics.db` 或 `translations.db`（合并原词、同步偏移与译文并保留手动记录，同时支持同步 `settings.json` 多语言字体配置）。支持在播放页与悬浮菜单按 `-0.5s`、`-0.1s`、`+0.1s`、`+0.5s` 或重置调整单曲偏移（写入 `SyncOffsets`），以及全局同步偏移（适用于蓝牙音频延迟）。
- **诊断与日志**：运行期自动记录启动信息与未捕获崩溃快照，可在「设置 → 诊断与日志」与「词库 → 本地缓存与日志」开启详细诊断日志、按级别或关键词检索、复制脱敏摘要，并通过系统文档选择器导出文本诊断包。

## 版本说明

当前源码版本为 `1.3.31`（`versionCode 32`），可在应用内「设置」页脚查看。

- 新增 AMLL TTML、QQ 音乐、酷狗音乐译文来源及安卓端手动搜索。手选译文随当前原词版本写入个人词库，可离线使用。

- 液态玻璃悬浮歌词采用与底部 Dock 相近的微模糊和清透底色。Android 13 起沿圆角绘制随朝向变化的亮边和内侧反光，Android 12 起在系统允许时对卡片内的真实背景做模糊。设置预览可折射应用自己的背景。中文歌词保留对比描边，开启自适应对比度后，外文原词和下一句也会按字号绘制细轮廓。调到完全透明时仍保留文字轮廓。
- 液态玻璃对话框采用更宽的半透明圆角窗口与有界背景模糊。「文字与排版」统一使用「多语言字体配置」，移除「默认歌词语言」与「默认字体」两行，继续兼容旧版配置。

桌面与抽屉启动图标派生自 `src/LumaLyrics.App/Assets/luma.ico`。完整变更记录与验证说明见 [docs/development-log.md](docs/development-log.md)。

## 从源码构建与验证

构建环境需要 **.NET 10 SDK**（含 `.NET for Android` 工作负载）、**Android SDK（API 36）** 与 **JDK 21**：

```powershell
# 运行共享 Core / Infrastructure 单元测试
./scripts/test.ps1

# 构建模拟器调试包（android-x64）
./scripts/build-android.ps1 -Configuration Debug -Rid android-x64

# 构建 ARM64 签名发布包（输出至 artifacts/）
./scripts/build-android.ps1 -Configuration Release -Rid android-arm64
```

本仓库基于 [LumaLyrics 桌面端](https://github.com/jackie9449/LumaLyrics) 派生并复用共享核心库；如需 Windows x64 桌面版，请访问主仓库。

## 许可与致谢

- 第三方组件与开源许可说明：[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- 内置开源西文字体声明：[src/LumaLyrics.Android/Assets/Fonts/OFL-Western-Notices.txt](src/LumaLyrics.Android/Assets/Fonts/OFL-Western-Notices.txt)
- 字体来源清单：[src/LumaLyrics.Android/Assets/Fonts/sources.json](src/LumaLyrics.Android/Assets/Fonts/sources.json)
