# Apple Music Desktop Lyrics (Windows 11 · v1.3.0)

轻量级、低占用的 Windows 11 **Apple Music 桌面歌词提取与展示器**。双击独立无黑框 `.exe` 即可启动，展示 3 秒微软风格居中启动画面并完成并行预加载；严格仅监听 Windows 版 Apple Music 会话（绝不误抓其他软件），支持独立桌面设置窗口、内置一键登录直连官方歌词与延迟反馈自适应学习。

## 核心特性 (v1.3.0)

- **无黑框独立 `.exe` 与 3 秒居中启动画面**：
  - 彻底移除 `.bat` 批处理启动方式，双击正式版 `.exe` 无 CMD 黑框闪烁。
  - 启动时弹出居中 3 秒深色卡片启动画面（展示高清「L词」图标与启动进度），后台并行完成配置读取、SMTC 初始化与当前曲目歌词预加载，3 秒后淡出并无缝切入主歌词窗口。
- **独立桌面设置窗口 & 零快捷键纯净控制**：
  - 设置界面彻底脱离主歌词窗口，改为独立系统窗口（`~720×620`，防重复多开，与主歌词窗口实时双向同步）。
  - 彻底移除所有全局快捷键与应用内快捷键，全部交互统一通过顶部悬浮工具栏与系统托盘菜单完成，绝不与其他桌面软件热键冲突。
- **严格 Apple Music 会话过滤 & 高命中率官方歌词直连**：
  - SMTC 严格按 `SourceAppUserModelId` 仅监听 Windows 版 Apple Music，未开启时清晰提示「未检测到 Apple Music 程序开启」（点击顶部栏可一键启动 Apple Music）。
  - 独立设置窗口内置 WebView 一键登录 Apple Music，自动提取 `media-user-token` 与真实商店区（`storefront`）；支持多轮歌名/歌手清洗匹配 `song_id`、跨区回退（账号区 → `jp` → `us` → `cn` → `hk`）与 `syllable-lyrics` 自动降级 `lyrics`，辅以 AMLL TTML DB / 网易云 / QQ 音乐 / LRCLIB 与本地缓存兜底。
- **延迟校准反馈与跨曲目自适应学习**：
  - 内置纯本地 WASAPI 音频环回人声包络相关性校准（不上传任何音频），校准完成后提供「偏快了（歌词提前）/ 很准确 / 偏慢了（歌词滞后）」快捷反馈，支持 `±150ms` 即时步进纠偏并按「歌词来源平台 + 音频输出设备」分维度写入本地 EMA 学习模型，越用越准。
- **严格直角透明窗口、五种背景材质与双模式动效**：
  - 主歌词窗口强制 `DWMWCP_DONOTROUND` + `border-radius: 0`，支持 **正常 / 透明 / 不透明 / 模糊 / 亚克力** 五态材质、模糊模式可调 **模糊程度（0%–100%，清透 → 标准毛玻璃 → 强雾化）**、Windows 系统主题色联动、圆形色轮 + HEX 输入 + 5 格 FIFO 自选色槽。
  - 主副歌词并发逐字推进、彻底消除长音单字强调错位/白雾与发光矩形硬框，支持 **Apple 流体动效** 与 **平稳无跳动（低负载）** 双模式。
- **配置滚动备份、缓存清理与防崩溃加固**：
  - 配置文件原子写入并在 `%APPDATA%\AppleMusicLyrics\backups\` 自动保留最近 5 份滚动备份（含延迟学习模型），损坏时启动无感恢复；支持导出/导入配置、清除缓存及一键重置所有设置。

## 运行环境要求

- **操作系统**：Windows 10 / Windows 11 (x64)
- **WebView2 Runtime**：Windows 11 默认内置（Windows 10 若缺失可安装 Microsoft Edge WebView2 Runtime）
- **单文件便携版**：Releases 提供的 `AppleMusicLyrics.exe` 为独立单文件可执行程序，无需安装 .NET 运行时即可双击运行（无 UPX 加壳，附 `SHA256SUMS.txt` 校验文件）。

## 从源码构建、打包单文件与签名

开发环境依赖：.NET 10 SDK、Node.js 20+。

```powershell
# 1. 安装前端依赖（首次）
cd frontend
npm install --legacy-peer-deps

# 2. 开发模式：编译并运行
cd ..
powershell -ExecutionPolicy Bypass -File .\scripts\build-and-run.ps1

# 3. 打包单文件 .exe + 本机 Authenticode 代码签名 + SHA256SUMS.txt
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
```

> 公开分发推荐使用 [SignPath Foundation](https://signpath.org/) 或 Microsoft Azure Trusted Signing 传入 `-PfxPath` 进行公信代码签名；默认执行 `package-release.ps1` 会自动生成本机 SHA-256 代码签名证书并完成签名。配置字段参考见 [config.example.json](config.example.json)。

## 开源协议与致谢

本项目采用 [MIT License](LICENSE) 开源发布（仅合规引用 MIT / Apache-2.0 / CC0 依赖）：

- [amll-dev/applemusic-like-lyrics](https://github.com/amll-dev/applemusic-like-lyrics) — Apple Music 风格逐字歌词渲染与弹簧排版核心
- [amll-dev/amll-ttml-db](https://github.com/amll-dev/amll-ttml-db) — 社区维护的高质量 TTML 逐字歌词、译文与罗马音库 (CC0 1.0)
- [kuroshiro](https://github.com/hexenq/kuroshiro) & [kuromoji.js](https://github.com/takuyaa/kuromoji.js) — 离线日语假名与 Hepburn 罗马音注音引擎
- [ElliottZhao666666/AM-Desktop-Lyrics](https://github.com/ElliottZhao666666/AM-Desktop-Lyrics) — Windows 版 Apple Music 歌词接口与 SMTC 同步方案参考
- [WXRIW/Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) — 多平台歌词检索与译文合并思路参考
