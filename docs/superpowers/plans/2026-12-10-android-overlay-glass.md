# Android 液态玻璃悬浮歌词 Implementation Plan

**Goal**　让系统悬浮窗呈现 Dock 的清透中心和定向玻璃边缘，同时让原词、译文和下一句能在变化背景上辨读。

**Architecture**　系统窗口沿用有界的原生背景模糊。Android 13 起由卡片着色器按像素到圆角边界的距离绘制倒角光带。设置预览与系统悬浮窗共用表面和文字绘制。

**Tech Stack**　.NET for Android、Android Canvas、AGSL、API 37 模拟器。

**Spec**　本轮用户要求与根目录 `AGENTS.md` 的主题隔离、可读性及版本约定。

## 实施和验收

- [x] 在 `AndroidLiquidGlass.cs` 重做液态悬浮材质的边缘照明；复用轮廓半径，让高光随玻璃强度和背景透明度淡出。旧系统走渐变绘制。
- [x] 在 `LyricsOverlayService.cs` 调整液态材质跨窗口模糊，在 `AndroidOverlayCard.cs` 用原有字形布局绘制随字号调整的对比轮廓。
- [x] 在 `MainActivity.cs` 核对预览的模糊开关与零透明度表现；递增 Android 版本为 1.3.30 (31) 并更新 README。
- [x] 安装 x64 Release，在深、浅和强纹理背景显示同一组测试歌词，检查文字、圆角和清透度。构建 ARM64 Release，记录已测范围与余项并提交。
