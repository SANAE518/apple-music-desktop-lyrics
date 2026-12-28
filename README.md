<div align="center">

<img src="frontend/public/logo-full.png" alt="Apple Music 桌面歌词 Logo" width="112" height="112" />

<h1>Apple Music 桌面歌词 v1.6.1</h1>

<p><strong>Windows 11 原生级 Apple Music 桌面歌词提取与双声部逐字展示器</strong></p>

<p>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20x64-8AC04B?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/Stack-.NET%2010%20%2B%20React%2019-027DFD?style=flat-square&logo=dotnet&logoColor=white" alt="Stack" />
  <br />
  <img src="https://img.shields.io/badge/License-MIT%20(Zero%20GPL)-5CB85C?style=flat-square" alt="License" />
  <a href="https://github.com/SANAE518/apple-music-desktop-lyrics/releases">
    <img src="https://img.shields.io/badge/Release-v1.6.1-007EC6?style=flat-square" alt="Release" />
  </a>
</p>

<p><em>单文件便携 <code>.exe</code> · 零黑框 · 零快捷键冲突 · 严格仅监听 Apple Music · 60Hz / 120Hz 高刷 · 支持自定义歌词源</em></p>

</div>

---

## 简介

**Apple Music 桌面歌词** `v1.6.1` 是一款专为 Windows 11 打造的轻量级、低占用桌面歌词伴侣，基于 `.NET 10` WinForms + `WebView2` 与 `React 19` 构建，编译产出独立单文件便携版 `.exe`（免安装运行时、无黑框闪烁）。它严格按会话 ID 仅监听 Windows 版 Apple Music（绝不误抓浏览器或其他播放器），1:1 还原 Apple Music 原生 `ttm:agent` 对唱与 `x-bg` 副歌词逐字扫光、50% 垂直居中与阶梯景深模糊，支持「自动 / 镜像 / 左 / 中 / 右」五态对齐与 540ms FLIP 平滑横向位移，默认优先检索 AMLL 逐字库并支持自由添加自定义歌词源，内置真 120Hz 防后台降频、任务栏自动隐藏实时适配、全模式 50% 屏宽调节、安全官方登录、WASAPI 本地延迟自适应学习与 GitHub 一键自动更新。

---

## 核心特性

### 1. Apple Music 原生质感：双声部逐字 & 逐行全兼容渲染
- **双声部 1:1 还原**：完整解析 TTML 中的 `ttm:agent` 对唱与嵌套 `x-bg` 副歌词，自动按窗口贴边方向主副左右错位排布；副歌词随所属主行同显同隐（未唱灰白 → 唱中扫亮 → 主行切走后平滑淡出）。
- **单层柔边扫光 & 克制微浮起**：采用严格单层 DOM + 24% 柔边渐变扫光与克制微浮起，彻底消除重影、硬框截断与单字夸张跳动。
- **严格 50% 垂直居中 & 阶梯景深模糊**：当前演唱行始终锁定窗口垂直 50% 中心保持 `blur(0px)` 锐利高亮，非当前行按行距自然施加阶梯高斯模糊（悬停或滚轮浏览时自动全清）；**完整兼容逐行歌词与长间奏**，绝不出现全屏模糊无焦点行。
- **双动效模式 & 真 60Hz / 120Hz 刷新率切换**：支持「流体弹簧动效」与「平稳低负载（保留逐字染色、零跳动、零模糊）」双模式，并可在设置中自由切换 **60Hz（节能通用）** 或 **120Hz（禁用后台节流与 EcoQoS，失焦/穿透满帧不降频）**。

### 2. 极简非侵入交互体验
- **严格直角多材质主窗口 & 任务栏智能适配**：支持 **左/右贴边停靠** 与 **自由悬浮** 布局，全模式支持滑块与边缘拖拽调宽（硬上限 ≤ 50% 屏宽），自由模式支持自由调高，停靠态通过双源检测实时适配 Windows 任务栏常驻/自动隐藏高度；提供 **正常 / 透明 / 不透明 / 模糊（0% 清透卸载 DWM 模糊 ～ 100% 强磨砂）/ 亚克力** 五态材质与防卡顿合帧预览，支持系统主题色联动、圆形色轮、HEX 输入与 5 格自选色槽。
- **非常驻左下角播控胶囊**：仅在鼠标悬停窗口时于左下角浮现半透明「上一首 / 播放·暂停 / 下一首」胶囊，底层定向仅控制 Windows 版 Apple Music SMTC 会话，绝不误触其他软件。
- **一体化无边框独立设置窗口**：独立系统窗口采用 44px 融合式顶栏与 5 大分页（`外观` / `歌词与延迟` / `授权与音源` / `维护` / `关于`），置顶模式下严格位于主歌词窗口上方绝不遮挡，内置「更新内容」离线/在线查看弹窗，零全局快捷键冲突。
- **3 秒就绪门控启动画面**：双击 `.exe` 无黑框，启动卡片最短展示 3 秒并等待当前曲目最终歌词解析完成、字体与布局就绪后无缝切入首帧，无需手动刷新。

### 3. 多源并发歌词管道 & 本地自动延迟校准
- **多源并发、AMLL 默认首选与自定义歌词源**：默认优先检索 **AMLL TTML DB（逐字）→ Apple 官方 API / 本地缓存 → 网易云 / QQ 音乐 / LRCLIB → 自定义歌词源**；支持在设置中添加、编辑、排序自定义 HTTP 歌词接口（支持 `{title}` / `{artist}` / `{album}` / `{duration}` / `{catalogId}` 模板、请求头与 TTML/LRC/JSON 路径映射）；内置独立 WebView2 安全登录 Apple Music 自动提取 `media-user-token` 与真实商店区，支持离线日语罗马音注音引擎与单曲手动搜索替换，前后端内存/磁盘缓存均采用有界 LRU 淘汰防泄漏。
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

## 更新日志 (v1.6.1)

完整版本记录请参阅 [CHANGELOG.md](CHANGELOG.md)，或在应用内 **「设置 → 关于 → 更新内容」** 中随时查看：

- **v1.6.1 重点修复与新功能**：
  - **材质透明链、无级连续模糊与系统主题色彻底修复**：主窗模糊底层升级为 Windows 11 原生 `Windows.UI.Composition` + `GaussianBlurEffect`（`0%–100%` 无级平滑过渡，消除 `0%→1%` 断崖跳变）；彻底修复「正常」「透明」「模糊 0%」发黑/不透明问题，开启「跟随系统主题色」后按亮度与透明度折算压暗，杜绝高模糊泛亮蓝。
  - **默认源顺位调整 + 自定义歌词源**：默认第一顺位调整为 **AMLL 逐字**，支持自由添加、编辑、排序自定义 HTTP 歌词源（TTML / LRC / JSON 映射 + 自定义请求头）。
  - **对齐方式新增「镜像」+ 540ms FLIP 平滑横向位移**：停靠左右切换与对齐/镜像切换时歌词行平滑滑动，零瞬跳。
  - **平稳模式保留逐字染色 + 真 120Hz 防降频**：平稳低负载模式完整保留逐字扫描染色；120Hz 模式注入防后台节流参数并关闭 Windows EcoQoS，失焦/穿透满帧不掉频。
  - **顶栏新增「重置窗口和文本位置大小」& 拖拽防误点**：移除顶栏特效按钮、新增一键重置按钮；拖拽模式激活时禁止点击歌曲信息跳转 Apple Music。
  - **切歌零延迟防串歌 + 重播即时复位 + 全链路 LRU 缓存上限**：切歌首帧清空旧歌词并加单调 `requestId` 校验，重播瞬移回首句；前端 800 条 / 后端 40 首 / 磁盘 50MB / 目录元数据 500 条严格封顶。
  - **精简软件内更新内容 + 一键查看详细 TXT 更新日志**：应用内更新弹窗改为简洁摘要展示，并在底部提供「查看详细更新内容」按钮，点击即可打开与 GitHub 一致的本地 `.txt` 完整更新日志。
- **v1.6.0 基础稳定性修复（均包含在内）**：
  - 根治 `.NET 10 WinRT.IObjectReference.Finalize()` 终结器闪退、无穿透独立崩溃弹窗、任务栏自动隐藏实时适配、全模式 ≤50% 屏宽调节、置顶层级严格压住主窗、滑块合帧防卡顿与离线「更新内容」弹窗。

---

## 开源协议、致谢与免责申明

本项目采用 [MIT License](LICENSE) 开源发布，仅合规引用 MIT / Apache-2.0 / CC0 许可依赖：

- [amll-dev/applemusic-like-lyrics](https://github.com/amll-dev/applemusic-like-lyrics) — Apple Music 风格逐字歌词渲染与弹簧排版核心
- [amll-dev/amll-ttml-db](https://github.com/amll-dev/amll-ttml-db) — 社区维护的高质量 TTML 逐字歌词、译文与音译库 (CC0 1.0)
- [kuroshiro](https://github.com/hexenq/kuroshiro) & [kuromoji.js](https://github.com/takuyaa/kuromoji.js) — 离线日语假名与 Hepburn 罗马音注音引擎
- [ElliottZhao666666/AM-Desktop-Lyrics](https://github.com/ElliottZhao666666/AM-Desktop-Lyrics) — Windows 版 Apple Music 歌词接口与 SMTC 同步方案参考
- [WXRIW/Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) — 多平台歌词检索与译文合并思路参考

> **免责申明**：本软件为作者个人自娱自乐开发的非商业开源工具，仅供技术交流与日常桌面歌词美化学习使用。请勿将本软件用于任何商业盈利、非法爬取或侵犯他人合法权益的用途；软件所展示的歌词、译文及音译内容均源自公开接口或第三方社区歌词库，其版权归原权利人所有。若您认为本项目内容涉及侵权，请随时联系作者，作者将在核实后第一时间处理或下架。
