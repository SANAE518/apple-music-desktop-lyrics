# Apple Music Desktop Lyrics (Windows 11 · v1.1)

轻量级 Windows 11 **Apple Music 桌面歌词提取与展示器**，采用 **.NET 10 (C#) + WebView2** 原生桌面宿主 + **React / TypeScript (`@applemusic-like-lyrics/core`)** 前端架构。

## 核心特性 (v1.1)

- **严格直角透明窗口 & 鼠标穿透**：Win11 底层强制 `DWMWCP_DONOTROUND` + CSS `border-radius: 0`；支持左侧停靠 / 右侧停靠（18%–35% 宽，默认 24%，自动避让任务栏）/ 自由浮动四边缩放，位置与 DPI 自动持久化；支持 `WS_EX_LAYERED | WS_EX_TRANSPARENT` 鼠标穿透锁定与系统托盘控制。
- **五种背景材质（参照 TranslucentTB）**：支持 **正常 (Normal) / 透明 (Clear) / 不透明 (Opaque) / 模糊 (Blur) / 亚克力 (Acrylic)** 五态实时热切换，显式清除 DWM 残留材质，并提供 ARGB 颜色/透明度选择器与文字投影强度滑块。
- **Apple Liquid Glass 交互控件**：悬浮顶栏、右下角控制条、设置面板与手动搜索弹窗采用 SVG 位移折射滤镜 + 高光边缘层次设计（主歌词滚动层不叠加复杂折射滤镜）。
- **低延迟 SMTC 同步 & 双模式动效**：
  - 通过 WinRT SMTC `LastUpdatedTime`（UTC）精确校准进度，内置默认 `+200ms` 提前补偿及 `±50ms` 单曲/全局微调。
  - 支持 **Apple Music 流体动效（AMLL 逐字渐变 + 弹簧滚动 + 景深模糊）** 与 **正常平稳切换（无跳动、零模糊、低 GPU 负载）** 一键切换。
- **切歌自动识别 & 四级多源管线**：
  - 切歌瞬间由 SMTC 并发检索 **网易云音乐 / QQ 音乐 / AMLL TTML DB / LRCLIB**，无需打开 Apple Music 歌词面板即可自动展示原文与中文翻译。
  - 后台 `FileSystemWatcher` 监听 Apple Music `AC\INetCache`，打开官方歌词后静默热升级为官方 TTML 并保留已合并的中文翻译。
  - 缺失罗马音的日语曲目由离线 **Kuroshiro + Kuromoji** 自动生成标准 Hepburn 罗马音。

## 全局快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Ctrl + Alt + L` | 锁定 / 解锁鼠标穿透 |
| `Ctrl + Alt + ←` / `→` | 切换左侧 / 右侧停靠 |
| `Ctrl + Alt + B` | 循环切换 5 种背景材质 |
| `Ctrl + Alt + H` | 显示 / 隐藏歌词窗口 |

## 构建与运行

前置依赖：Windows 11（内置 WebView2）、.NET 10 SDK、Node.js 20+。

```powershell
# 1. 安装前端依赖（首次）
cd frontend
npm install --legacy-peer-deps

# 2. 一键构建前后端并启动
cd ..
powershell -ExecutionPolicy Bypass -File .\scripts\build-and-run.ps1
```
