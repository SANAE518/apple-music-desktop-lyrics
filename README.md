# Apple Music Desktop Lyrics (Windows 11 · v1.2.0)

轻量级、低占用的 Windows 11 **Apple Music 桌面歌词提取与展示器**。自动识别 Windows 版 Apple Music 当前播放曲目与时间轴，在桌面左右停靠区或自由浮动窗口内呈现原生级逐字歌词、日语罗马音与中文翻译。

## 核心特性 (v1.2.0)

- **严格直角透明窗口、缓出停靠与防误触拖拽**：
  - Win11 底层强制 `DWMWCP_DONOTROUND` + CSS `border-radius: 0`，全局无圆角、无残留边框或黑底阴影。
  - 支持 **左侧停靠 / 右侧停靠（18%–35%，默认 24%，自动避让任务栏）/ 自由浮动（四边与四角自由缩放，最小 260×240px）**；左右切换采用 `540ms` `cubic-bezier(0.16, 1, 0.3, 1)` 柔和缓出落位动画，自动按左/右半屏镜像主副歌词对齐方向。
  - 顶部歌曲信息区点击即可直接唤起或前置 Apple Music（防止误拖拽）；仅点击工具栏拖拽图标进入全窗变暗拖拽模式，再次点击退出并保存位置。
  - 支持 `WS_EX_LAYERED | WS_EX_TRANSPARENT` 鼠标穿透锁定、系统托盘控制与开机自启。
- **五种背景材质与自定义色调系统**：
  - 支持 **正常 / 透明 / 不透明 / 模糊 / 亚克力** 五态实时热切换，修复 Windows 11 22H2+ 下「模糊」黑屏问题，稳定透出并柔化底层壁纸。
  - 内置 **跟随 Windows 系统主题色**、**交互式圆形色轮 + HEX 输入 + 亮度/透明度滑块** 与 **5 个 FIFO 自动覆盖自选色槽**。
- **主副歌词并发逐字渲染 & 无裁切柔和发光**：
  - 修复主副歌词（`x-bg` 背景人声 / 对唱行）重叠时主歌词单字半亮卡死问题，所有在时间区间内的主副歌词行均独立并发推进逐字进度（`0% -> 100%`），副歌词高亮亮度调优至 `0.84` 清晰易读。
  - 解除容器 paint 裁切并以多层柔和 `text-shadow` 替代矩形 `drop-shadow` 滤镜，彻底消除歌词发光硬框。
  - 支持 **Apple 流体动效** 与 **正常平稳切换（零模糊低负载无跳动）** 双模式一键切换。
- **精准时间轴校准 & 切歌自动多源检索**：
  - 重校准 Windows Apple Music SMTC 区间交集时钟，默认 `0ms` 即精准对齐人声；支持 `-3000ms` 至 `+3000ms`（`±50ms` 步进）全局与单曲独立偏移记忆。
  - 支持可选配置 `media-user-token`（内置一键登录自动提取）直连 Apple Music 官方 `syllable-lyrics` 接口；未配置时切歌瞬间自动并发检索 **AMLL TTML DB / 网易云音乐 / QQ 音乐 / LRCLIB**，彻底摆脱手动在客户端点开歌词面板的限制。
  - 本地 `FileSystemWatcher` 静默热升级 + 离线 **Kuroshiro + Kuromoji** 日语罗马音兜底；手动搜索弹窗切歌自动清空旧结果并严格按关键词过滤本地缓存。
- **配置滚动备份、缓存清理与防崩溃加固**：
  - 配置文件采用原子写入并在 `%APPDATA%\AppleMusicLyrics\backups\` 自动保留最近 5 份滚动备份，主配置损坏启动时无感恢复；支持一键导出/导入配置、清除缓存（显示占用大小且保留核心配置）及重置所有设置（前置自动备份）。
  - 全链路异常捕获与 `%APPDATA%\AppleMusicLyrics\logs\` 崩溃日志，配合前端 React ErrorBoundary 保障长时稳定运行。

## 全局快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Ctrl + Alt + L` | 锁定 / 解锁鼠标穿透 |
| `Ctrl + Alt + ←` / `→` | 切换左侧 / 右侧停靠（带缓出平移动画） |
| `Ctrl + Alt + B` | 循环切换 5 种背景材质 |
| `Ctrl + Alt + H` | 显示 / 隐藏歌词窗口 |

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

> 公开分发推荐使用 [SignPath Foundation](https://signpath.org/) 或 Microsoft Azure Trusted Signing 传入 `-PfxPath` 进行公信代码签名；默认执行 `package-release.ps1` 会自动生成本机信任的 SHA-256 代码签名证书并完成签名。配置字段参考见 [config.example.json](config.example.json)。

## 开源协议与致谢

本项目采用 [MIT License](LICENSE) 开源发布。开发过程中参考与使用了以下优秀开源项目（仅合规引用 MIT / Apache-2.0 / CC0 依赖）：

- [amll-dev/applemusic-like-lyrics](https://github.com/amll-dev/applemusic-like-lyrics) — Apple Music 风格逐字歌词渲染与弹簧排版核心
- [amll-dev/amll-ttml-db](https://github.com/amll-dev/amll-ttml-db) — 社区维护的高质量 TTML 逐字歌词、译文与罗马音库 (CC0 1.0)
- [kuroshiro](https://github.com/hexenq/kuroshiro) & [kuromoji.js](https://github.com/takuyaa/kuromoji.js) — 离线日语假名与 Hepburn 罗马音注音引擎
- [ElliottZhao666666/AM-Desktop-Lyrics](https://github.com/ElliottZhao666666/AM-Desktop-Lyrics) — Windows 版 Apple Music 歌词接口与 SMTC 同步方案参考
- [WXRIW/Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) — 多平台歌词检索与译文合并思路参考
