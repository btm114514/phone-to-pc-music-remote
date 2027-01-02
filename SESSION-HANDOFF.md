# 会话交接：手机连接电脑 · 音乐遥控器

> 来源：DeepSeek Harness 会话 `session-49ca13e8-4881-4298-9b95-2c19d2d6d5ac`（2026-12-04 ~ 2026-12-26，31 轮，已完成）
> 用途：在 WorkBuddy 中续接该项目时作为上下文基线，配合项目源码目录一起使用。

## 1. 项目概览

- 目标：在局域网内用手机（Android App / 手机浏览器 / 安卓系统媒体控制中心）控制 Windows 电脑上的音乐播放。
- 主项目目录：`D:\工具\电脑音乐遥控器`（本机已确认存在）
- GitHub 仓库：`https://github.com/btm114514/phone-to-pc-music-remote`（公开，MIT 之类 License 已添加；仓库名由 `music-remote` 改为现名，简介注明由 AI 编写）
- 当前版本：**v1.4.1**（电脑端 exe + 安卓端 APK 1.2.0）

## 2. 技术架构

| 层 | 实现 |
| --- | --- |
| PC 服务端 | Node.js（`server/server.js`、`server/netease.js` 等）+ PowerShell 媒体代理（`agent.ps1`，通过 Windows SMTC / `System.Media.Control` 枚举会话） |
| PC 桌面端 | C# WinForms GUI（`gui/MainForm.cs`、`Program.cs`、`app.manifest`），由 `gui/build.ps1` 打包成单文件 `MusicRemote.exe`；内置 Node.js 运行时与 payload.zip，首次启动自动解压到 `%LOCALAPPDATA%\MusicRemote\runtime\` |
| 手机端 | Android WebView/原生壳 + 网页控制页，支持 MediaSession / 通知栏媒体卡片（安卓灵动岛）、播放模式切换、进度拖动、音量控制 |
| 通信 | 同一 Wi-Fi 局域网 HTTP 接口：`/api/info`、`/api/health`、`/api/status?force=1`、`/api/action` |

## 3. 版本演进与交付物

| 版本 | 主要内容 |
| --- | --- |
| v1.0.0 | 基础遥控；网易云 5 种播放模式（心动/顺序/随机/列表循环/单曲循环） |
| v1.1.0 | 安卓系统媒体控制中心（MediaSession + 通知栏媒体卡片），JS↔原生桥接 |
| v1.2.0 | 通知/媒体卡片权限提示条与「去开启」跳转 |
| v1.3.0 | PC 端改为带 UI 的 EXE，替代黑窗口（托盘、复制地址、单实例、开机自启相关） |
| v1.4.0 | 桌面分发文件夹/zip，方便网盘分发；一键启动网易云调试端口说明 |
| **v1.4.1** | 修复不向 SMTC 注册会话的新版网易云（3.1.46.205697）显示无音乐、无法控制的 bug；重打 exe 与分发 zip |

主要文件位置：
- `D:\工具\电脑音乐遥控器\dist\MusicRemote.exe`（v1.4.1，单文件约 35 MB，SHA-256 `3a33931d93a243adf5fc65e90c346236c2dcebc0d46335a3fda045f29b18f987`）
- `D:\工具\电脑音乐遥控器\android\dist\music-remote-1.2.0.apk`
- `C:\Users\h1660\Desktop\音乐遥控器 v1.4.1.zip`（分发包：电脑端 exe + 安卓端 apk）
- 视频封面（横版 1920×1080 / 竖版 1080×1920）：
  - `D:\工具\电脑音乐遥控器\docs\cover-v1.4.1-1920x1080.png`、`cover-v1.4.1-1080x1920.png`
  - 桌面同名副本：`视频封面-v1.4.1-1920x1080.png`、`视频封面-v1.4.1-1080x1920.png`
  - 已加「安卓端可使用安卓灵动岛 · 通知栏媒体卡片」字样，提交 `bd2972b`
- 图标：`D:\工具\电脑音乐遥控器\docs\icon-1024.png`
- GitHub Release：`https://github.com/btm114514/phone-to-pc-music-remote/releases/tag/v1.4.1`（提交 `1140ad3`）

## 4. v1.4.1 关键修复（根因与实现）

- **根因**：网易云 3.1.46.205697 渲染进程带 `--disable-features=…MediaSessionService…`，不再向 Windows SMTC 注册播放会话；系统 SMTC 本身正常（Edge 可枚举到会话）。因此 `/api/status` 报 `hasSession=false, sessions=[]`，GUI 与手机端显示「无音乐」。
- **回退方案**：
  - `server/netease.js`：通过 CDP 端口 9222 读取网易云页面 DOM——歌名 `[data-testid="tid_minibar_title"] .main-title`、歌手 `.author`、播放状态 `span.cmd-icon-pause` / `span.cmd-icon-play`（含 title/aria-label 兜底）、进度 `[aria-label="播放进度调节"]` / `.slider-default` 的 `mm:ss / mm:ss` 及 `input[type=range]` 兜底；动作改为点击页面按钮与进度条（`.cmd-icon-next` / `.cmd-icon-pre` 等）。
  - `server/server.js`：**仅当 SMTC 完全没有会话**且 CDP 可用时，构造 `sessionId="netease-cdp"`、`appName="网易云音乐"` 的回退会话；`/api/action` 同步回退；CDP 不可用时优雅返回 `NO_SESSION`；SMTC 有会话时行为完全不变。
  - `gui/MainForm.cs`：版本号 1.4.1，GUI 逻辑无需改动（按 `hasSession && title` 显示）。
  - 必须改源码后重新执行 `gui/build.ps1` 生成 exe，不能只补 exe 内嵌 payload.zip。

## 5. 已知约束与注意事项

- PC 端使用网易云 CDP 回退时，需要网易云以 `--remote-debugging-port=9222` 启动（桌面快捷方式「目标」末尾追加该参数可长期生效）。
- 远程分发到新电脑的问题曾定位为该电脑网易云版本不注册 SMTC，而非网络或 exe 缺文件；v1.4.1 已覆盖该场景。
- 改播放模式仅适用于网易云 SMTC 路径，对 `netease-cdp` 回退会话返回 409。
- 安卓灵动岛/通知栏媒体卡片依赖系统通知读取与媒体控制权限（v1.2.0 起有权限引导）。
- 会话原始导出：`D:\dsh-session-session-49ca13e8-4881-4298-9b95-2c19d2d6d5ac.zip`；解压副本在 WorkBuddy 工作区 `session-49ca13e8/`（`session.v4.jsonl` + 85 个媒体文件）。
- 可读版完整存档：`docs/session-archive-49ca13e8.md`（31 轮对话全文 + 工具调用摘要），仅保留在本地，已由 `.gitignore` 排除，不上传公开仓库（内含本机路径、局域网 IP 与内部脚本）。

## 6. 在 WorkBuddy 中续接

1. 新建任务时，将「选择分组 / 工作目录」指向 `D:\工具\电脑音乐遥控器`。
2. 把本文件放在项目根目录，或直接 `@` 引用本文件与 `session.v4.jsonl`。
3. 直接说明要继续做什么，例如「按 SESSION-HANDOFF.md 继续维护 v1.4.2」「检查 v1.4.1 分发包的远程兼容性」。
