<div align="center">

<img src="frontend/public/logo-full.png" alt="Apple Music 桌面歌词 Logo" width="112" height="112" />

<h1>Apple Music 桌面歌词 v1.6.0</h1>

<p><strong>Windows 11 原生级 Apple Music 桌面歌词提取与双声部逐字展示器</strong></p>

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20x64-8AC04B?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/Stack-.NET%2010%20%2B%20React%2019-027DFD?style=flat-square&logo=dotnet&logoColor=white" alt="Stack" />
  <br />
  <img src="https://img.shields.io/badge/License-MIT%20(Zero%20GPL)-5CB85C?style=flat-square" alt="License" />
  <a href="https://github.com/SANAE518/apple-music-desktop-lyrics/releases/tag/v1.6.0">
    <img src="https://img.shields.io/badge/Release-v1.6.0-007EC6?style=flat-square" alt="Release" />
  </a>
</p>

<p><em>单文件便携 <code>.exe</code> · 零黑框 · 零快捷键冲突 · 严格仅监听 Apple Music · 60Hz / 120Hz 高刷</em></p>

</div>

---

## 简介

**Apple Music 桌面歌词** `v1.6.0` 是一款专为 Windows 11 打造的轻量级、低占用桌面歌词伴侣，基于 `.NET 10` WinForms + `WebView2` 与 `React 19` 构建，编译产出独立单文件便携版 `.exe`（免安装运行时、无黑框闪烁）。它严格按会话 ID 仅监听 Windows 版 Apple Music（绝不误抓浏览器或其他播放器），1:1 还原 Apple Music 原生 `ttm:agent` 对唱与 `x-bg` 副歌词逐字扫光、50% 垂直居中与阶梯景深模糊，同时完整兼容纯逐行歌词，内置 60Hz/120Hz 高刷切换、任务栏自动隐藏实时适配、全模式 50% 屏宽调节、安全官方登录、WASAPI 本地延迟自适应学习与 GitHub 一键自动更新。

---

## 核心特性

### 1. Apple Music 原生质感：双声部逐字 & 逐行全兼容渲染
- **双声部 1:1 还原**：完整解析 TTML 中的 `ttm:agent` 对唱与嵌套 `x-bg` 副歌词，自动按窗口贴边方向主副左右错位排布；副歌词随所属主行同显同隐（未唱灰白 → 唱中扫亮 → 主行切走后平滑淡出）。
- **单层柔边扫光 & 克制微浮起**：采用严格单层 DOM + 24% 柔边渐变扫光与克制微浮起，彻底消除重影、硬框截断与单字夸张跳动。
- **严格 50% 垂直居中 & 阶梯景深模糊**：当前演唱行始终锁定窗口垂直 50% 中心保持 `blur(0px)` 锐利高亮，非当前行按行距自然施加阶梯高斯模糊（悬停或滚轮浏览时自动全清）；**完整兼容逐行歌词与长间奏**，绝不出现全屏模糊无焦点行。
- **双动效模式 & 60Hz / 120Hz 刷新率切换**：支持「流体弹簧动效」与「平稳低负载（无跳动）」双模式，并可在设置中自由切换 **60Hz（节能通用）** 或 **120Hz（高刷丝滑）**。

### 2. 极简非侵入交互体验
- **严格直角多材质主窗口 & 任务栏智能适配**：支持 **左/右贴边停靠** 与 **自由悬浮** 布局，全模式支持滑块与边缘拖拽调宽（硬上限 ≤ 50% 屏宽），自由模式支持自由调高，停靠态通过双源检测实时适配 Windows 任务栏常驻/自动隐藏高度；提供 **正常 / 透明 / 不透明 / 模糊（0% 清透卸载 DWM 模糊 ～ 100% 强磨砂）/ 亚克力** 五态材质与防卡顿合帧预览，支持系统主题色联动、圆形色轮、HEX 输入与 5 格自选色槽。
- **非常驻左下角播控胶囊**：仅在鼠标悬停窗口时于左下角浮现半透明「上一首 / 播放·暂停 / 下一首」胶囊，底层定向仅控制 Windows 版 Apple Music SMTC 会话，绝不误触其他软件。
- **一体化无边框独立设置窗口**：独立系统窗口采用 44px 融合式顶栏与 5 大分页（`外观` / `歌词与延迟` / `授权与音源` / `维护` / `关于`），置顶模式下严格位于主歌词窗口上方绝不遮挡，内置「更新内容」离线/在线查看弹窗，零全局快捷键冲突。
- **3 秒就绪门控启动画面**：双击 `.exe` 无黑框，启动卡片最短展示 3 秒并等待当前曲目最终歌词解析完成、字体与布局就绪后无缝切入首帧，无需手动刷新。

### 3. 多源并发歌词管道 & 本地自动延迟校准
- **多源并发与质量优选**：内置独立 WebView2 安全登录 Apple Music 自动提取 `media-user-token` 与真实商店区（退出登录时同步彻底清空内置会话），支持跨区回退与 `syllable-lyrics` 自动降级；并发检索 **Apple 官方 API / 本地缓存 / AMLL TTML DB / 网易云 / QQ 音乐 / LRCLIB**，按质量评分自动优选并升级旧缓存，同时内置离线日语罗马音注音引擎与单曲手动搜索替换。
- **纯本地 WASAPI 自动校准 & 反馈学习**：不上传任何音频，通过本地环回人声包络估算歌词偏移；支持单曲/全局微调与「偏快 / 准确 / 偏慢」快捷反馈，按「歌词来源 + 音频输出设备」分维度通过 EMA 模型持续学习。

### 4. 自动更新、滚动备份与脱敏崩溃报告
- **应用内一键自动更新**：在「设置 → 关于」中可随时检查 GitHub Releases 新版本（支持启动后静默检查），自动执行 SHA-256 校验并一键下载替换重启。
- **独立无穿透崩溃报告与配置滚动备份**：配置原子写入并在 `%APPDATA%\AppleMusicLyrics\backups\` 自动保留最近 5 份滚动备份；发生未捕获异常时自动脱敏生成 `crash_YYYYMMDD_HHMMSS.log`，并通过独立无穿透置顶弹窗引导一键定位日志文件（主窗鼠标穿透锁定时同样可正常点击）。

---

## 快速开始

### 运行环境要求
- **操作系统**：Windows 10 / Windows 11（x64）
- **WebView2 Runtime**：Windows 11 已默认内置（Windows 10 若缺失可从微软官网安装 Edge WebView2 Runtime）
- **播放器**：Windows 版 Apple Music（Microsoft Store 官方版）

### 下载运行（推荐）
1. 前往本仓库 [Releases](https://github.com/SANAE518/apple-music-desktop-lyrics/releases) 页面，下载最新版的 `AppleMusicLyrics.exe`（独立单文件便携版，无需安装 .NET 运行时，无 UPX 加壳，附带 `SHA256SUMS.txt` 校验文件）。
2. 双击 `AppleMusicLyrics.exe` 启动，等待 3 秒启动页完成预加载后即自动跟随 Apple Music 播放展示歌词。
3. 鼠标移至歌词窗口顶部可展开快捷栏（靠左/靠右/自由拖拽/刷新歌词/穿透锁定/打开独立设置）；右键系统托盘图标可快速切换穿透锁定、打开设置或退出。

> **本地数据与隐私说明**：所有配置、歌词缓存、滚动备份与脱敏日志仅保存在本机 `%APPDATA%\AppleMusicLyrics\`；Apple Music 登录凭证单独隔离存储，绝不会写入日志或导出到配置备份文件。

---

## 从源码构建与打包

开发环境依赖：**.NET 10 SDK**、**Node.js 20+**。

```powershell
# 1. 安装前端依赖（首次）
cd frontend
npm install --legacy-peer-deps

# 2. 开发模式：编译前端与宿主并直接运行
cd ..
powershell -ExecutionPolicy Bypass -File .\scripts\build-and-run.ps1

# 3. 打包正式版独立单文件 .exe + 代码签名 + SHA256SUMS.txt + latest.json
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
```

打包完成后会输出：
- 根目录 `AppleMusicLyrics.exe` 与 `dist/AppleMusicLyrics.exe`（内嵌编译后前端资源的自包含单文件程序）
- `dist/SHA256SUMS.txt`（SHA-256 校验值）
- `dist/latest.json`（应用内自动更新清单）

> 公开分发推荐使用 [SignPath Foundation](https://signpath.org/) 或 Microsoft Azure Trusted Signing 传入 `-PfxPath` 进行公信代码签名；默认执行 `package-release.ps1` 会自动生成本机 SHA-256 证书完成签名。全部配置项示例见 [config.example.json](config.example.json)。

---

## 项目结构

```text
AppleMusicLyrics/
├── frontend/                  # React 19 + TypeScript + Vite 前端渲染层
│   ├── src/components/        # LyricsStage (AMLL 核心驱动)、SmoothLyricsView、SettingsPanel、播控/崩溃弹窗等
│   ├── src/services/          # 离线日语罗马音注音服务 (Kuroshiro + Kuromoji)
│   └── src/styles.css         # 主窗直角多材质、双声部排版、景深模糊与独立设置窗样式
├── host/                      # .NET 10 C# WinForms + 双 WebView2 宿主进程
│   ├── Models/                # AppConfig、LyricDocumentDto、PlaybackSnapshot 等数据模型
│   ├── Native/                # Win32 / DWM 材质、直角控制、穿透锁定与自启动封装
│   ├── Services/              # SMTC 精准监听、AppleMusicClock、多源歌词管道、WASAPI 延迟校准、自动更新与脱敏日志
│   └── UI/                    # 主歌词窗、独立无边框设置窗、内置 Apple 登录窗、启动画面与系统托盘
├── scripts/                   # 开发运行与单文件发布打包脚本
└── config.example.json        # 配置文件结构参考
```

---

## 更新日志 (1.6 更新 · v1.6.0)

完整版本记录请参阅 [CHANGELOG.md](CHANGELOG.md)，或在应用内 **「设置 → 关于 → 更新内容」** 中随时查看：

- **稳定性与底层重点修复（P0）**：
  - **模糊 0% 清透卸载**：模糊程度拉至 `0%` 时彻底卸载 DWM 模糊（`ACCENT_DISABLED` / `DWMSBT_NONE`），前端 `backdrop-filter: none`，白底网页透出清澈无灰雾。
  - **材质切换与滑块防卡顿**：DWM 状态缓存去重 + 100ms 节流 + 前端 rAF 合帧预览与松手统一落盘，拖动零卡顿。
  - **无穿透运行异常弹窗**：崩溃提示改为独立无穿透置顶小窗 + 主窗模态自动挂起穿透双保险。
  - **根治 `.NET 10 WinRT.IObjectReference.Finalize()` 闪退**：升级对齐 `Microsoft.Windows.SDK.NET.Ref 10.0.26100.87`，SMTC 重构为单例长生命周期 + 事件驱动，系统强调色改纯注册表零 WinRT 分配。
  - **任务栏自动隐藏实时适配**：双源校验 `SHAppBarMessage(ABM_GETSTATE)` 与 `GetMonitorInfoW` 物理像素 + 1.5s 轻量兜底，切换任务栏隐藏状态自动重算停靠高度。
  - **全模式调宽（≤ 50% 屏宽）+ 自由调高**：左/右停靠与自由浮动均支持滑块与边缘拖拽调宽且硬上限 50%；仅自由模式可手动调高。
  - **置顶层级修复**：主窗置顶时，独立设置窗口、登录窗与崩溃弹窗严格压在主歌词窗口上方绝不遮挡。
- **新增功能**：
  - **「关于」页新增「更新内容」弹窗**（内嵌 `CHANGELOG.md` 离线可读 + 同步展示 GitHub 最新说明）以及完整「开源协议与致谢」卡片。
  - **「授权与音源」页新增「默认歌词来源」选择**（默认 Apple Music 官方，支持自由切换并即时生效）。

---

## 开源协议、致谢与免责申明

本项目采用 [MIT License](LICENSE) 开源发布，仅合规引用 MIT / Apache-2.0 / CC0 许可依赖：

- [amll-dev/applemusic-like-lyrics](https://github.com/amll-dev/applemusic-like-lyrics) — Apple Music 风格逐字歌词渲染与弹簧排版核心
- [amll-dev/amll-ttml-db](https://github.com/amll-dev/amll-ttml-db) — 社区维护的高质量 TTML 逐字歌词、译文与音译库 (CC0 1.0)
- [kuroshiro](https://github.com/hexenq/kuroshiro) & [kuromoji.js](https://github.com/takuyaa/kuromoji.js) — 离线日语假名与 Hepburn 罗马音注音引擎
- [ElliottZhao666666/AM-Desktop-Lyrics](https://github.com/ElliottZhao666666/AM-Desktop-Lyrics) — Windows 版 Apple Music 歌词接口与 SMTC 同步方案参考
- [WXRIW/Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) — 多平台歌词检索与译文合并思路参考

> **免责申明**：本软件为作者个人自娱自乐开发的非商业开源工具，仅供技术交流与日常桌面歌词美化学习使用。请勿将本软件用于任何商业盈利、非法爬取或侵犯他人合法权益的用途；软件所展示的歌词、译文及音译内容均源自公开接口或第三方社区歌词库，其版权归原权利人所有。若您认为本项目内容涉及侵权，请随时联系作者，作者将在核实后第一时间处理或下架。
