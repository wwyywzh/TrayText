# TrayText

[English](README.md) | 简体中文

**TrayText** 是一款轻量级 Windows 原生桌面 AI 文本处理工具（基于 **WPF + .NET 10**），支持**任意语种之间的翻译、润色改写、内容总结以及各类自定义提示词操作**（具体能力完全由提示词与所选大模型决定）。

与 Electron 或 WebView2 类应用不同，TrayText 为纯原生单进程应用，**无任何 WebView2 / Chromium 子进程**、空闲 CPU 占用为 0%，隐藏到系统托盘后会自动压缩内存并将工作集降至约 **7 MB**。

---

## 核心特性

- **不限语种，提示词驱动**：不局限于中英文，可根据需要自由翻译日、德、法、西、韩等任意语种，或执行语气改写、技术摘要、待办提炼等任务。内置 6 个常用默认操作（**智能中英互译**、**英文润色**、**翻译成中文**、**内容总结**、按时间线梳理的**邮件总结**，以及可智能识别说话人姓名的**会议总结**）。
- **自定义操作与 Diff 对比**：在设置中自由新增、编辑、排序、启用/禁用或恢复默认操作；支持 System Prompt 模式与 `{{text}}` 模板占位符。结果区支持 **Diff 原文对比**、一键复制，以及「填入原文」连续处理。
- **原生语音朗读（TTS）**：基于 Windows 内置 `SAPI.SpVoice` 引擎，自动识别中英文并匹配对应音色，支持随时停止，零额外依赖。
- **统一上传/粘贴多媒体 + 图片文字识别（独立 OCR 接口与视觉识别）**：通过原文框顶部的统一**上传**、**粘贴**按钮（以及 `Ctrl+V` 或直接拖拽），即可同时导入文本、图片（`PNG / JPG / WebP / BMP / GIF`）或本地音频文件。支持在设置中为 OCR 单独配置引擎，内置 **RapidOCR 本地离线引擎**（基于 PP-OCRv4/v3 ONNX C++ 引擎，支持一键按需下载到 `Data\ocr\`、零增加主程序体积、空闲 60 秒自动退出释放内存）、**Mistral AI**（使用 `mistral-ocr-*` 时自动调用原生 `/v1/ocr` 接口，亦支持 Pixtral 等视觉模型）、**OpenRouter**（自动置顶视觉模型）、**自定义 OpenAI 兼容接口**，也可选择**与当前 AI 模型相同**。启用独立 OCR 后，对图片直接执行翻译/总结等操作会自动先 OCR 提取文字再交由主模型处理。图片仅在后台线程安全处理，绝不写入历史记录文件。
- **双向会议录音、顶部实时录音条与会后 AI 转写（STT）**：点击主界面顶部工具栏的**录音**按钮（或托盘右键菜单）即可一键同时录制**麦克风（左声道）**与**电脑扬声器/耳机系统声源（右声道，支持蓝牙耳机/扬声器自动防抖热切换）**。录音期间状态条位于画面顶部，不遮挡原文编辑、文字操作与历史抽屉，支持实时双轨电平条、一键静音麦、暂停/继续无缝追加，停止后使用 Windows 原生 Media Foundation 编码为单个 `.m4a`（不依赖 ffmpeg），并支持 **3 种格式单文件导出**（双耳均衡 M4A / 双声道分轨 M4A / 无损 WAV）。本地音频（`.m4a / .mp3 / .wav / .ogg / .webm / .flac / .aac`）也支持通过**上传**、**粘贴**或拖拽加载，并可在附件条上直接进行**播放 / 暂停 / 停止**回放，支持拖动进度条快速定位。内置 **Deepgram**（双声道分人 + 说话人分离）、**Mistral AI**（Voxtral）、**xAI**（Grok Voice STT）、**OpenRouter** 与**自定义 OpenAI 兼容接口**，支持本地双声道分轨、跨声道串音去重、超长会议自动分段、已有转写稿复用（避免重复扣费转写），以及一键「会议总结」（根据对话内容推断真实说话人姓名）。
- **极致轻量化与低内存占用**：纯原生 WPF（软件渲染模式，不加载庞大的 Direct3D GPU 驱动栈），零 WebView2 进程，仅引入轻量 MIT 协议的 `NAudio.Wasapi` 实现原生 Windows 音频采集。隐藏到系统托盘后自动触发托管堆压缩与 OS 工作集裁剪。
- **兼容任意 OpenAI Compatible 服务与多配置档**：
  - 开箱支持 OpenAI、DeepSeek、OpenRouter、Ollama、LM Studio 及各类自建兼容网关，首次启动提供简洁的配置引导，支持缓存 `/models` 模型列表；自动分离思考模型（`reasoning_content` / `<think>`）的推理过程，复制结果时不会混入思考内容。
  - 支持多配置档管理与行内重命名；点击主界面顶部状态徽章即可快速切换配置档、已缓存模型，以及开关**禁止思考**（加速支持关闭思考的模型翻译响应）。
- **独立应用级代理与连通性测试**：支持 **直连**（忽略系统代理）、**跟随系统代理**、**独立代理**（`HTTP` / `HTTPS` / `SOCKS5`，支持账号密码认证与本地地址绕过），并提供**测试代理**按钮实时检测代理端口 TCP 连通性、协议握手与认证状态（含 `HTTP 407` 提示），绝不修改 Windows 系统代理。
- **系统托盘 / 任务栏常驻与全局热键**：
  - 可自由选择关闭/最小化时隐藏到右下角系统托盘，或常驻任务栏。
  - 支持全局呼出热键（默认 `Ctrl+Alt+T`，可在设置中自由录制），支持呼出时自动读取剪贴板内容。
  - 支持窗口置顶、单实例防多开、以及当前用户级开机自启（无需管理员权限）。
- **Windows 11 Fluent 界面、配色主题与联动图标**：原生 Fluent 风格，支持跟随系统 / 浅色 / 深色主题（同步 Windows 11 原生 DWM 标题栏配色），提供 **6 款配色主题**（琥珀金 / 湛蓝 / 翡翠绿 / 丁香紫 / 玫瑰红 / 石墨灰），窗口左上角图标、引导页 Logo 及系统托盘图标均随配色主题实时同步变化，并支持 4 档字号预设（**小 / 正常 / 大 / 特大**）。
- **最近记录与会议录音历史（`Ctrl+H`）**：右侧可折叠抽屉包含**文字历史**与**会议录音**两个页签，支持实时搜索、**一键加星标（★）与快速星标过滤**、一键恢复、录音重命名及快速复制/删除；文字历史**不再限制保存条数**，改为按**最长保存天数**自动清理（可配置 `0–365` 天，默认 `30` 天，`0` 为停止自动记录，支持 **DPAPI 本地加密持久化** 或 **仅本次会话内存留存**），**加星标的记录永久保留、不受保存天数限制**；会议录音则持久保留音频与已转写文稿/总结直至手动删除。
- **内联一键原地升级（支持 UAC 提权）**：支持每日静默检查更新与手动检查；无额外弹窗，直接在主界面或设置页内联显示下载进度条，自动匹配与当前运行版本一致的安装包（Lite EXE / Standalone ZIP）、校验 `SHA256SUMS.txt`、原地替换并自动重启。若程序放在 `C:\traytext` 或 `Program Files` 等受写保护目录，会自动暂存至用户目录并通过 UAC 提权完成替换，失败自动回滚。
- **中英文实时切换**：在设置内一键切换 **简体中文** / **English**，无需重启。
- **隐私安全与便携数据**：API Key、代理密码及可选的最近文字历史（`history.dat`）均采用 Windows DPAPI（CurrentUser）加密保存在 `TrayText.exe` 同级 `Data` 子目录中（首次启用时自动一次性迁移旧版 `%LOCALAPPDATA%\TrayText` 数据，并将旧目录保留为 `TrayText.migrated-backup`；若程序目录不可写则回退到 `%LOCALAPPDATA%\TrayText`），会议录音文件保存在 `Data\recordings\`，文字历史不以明文落盘，支持随时一键清空或切换仅内存模式。**注意：** DPAPI 加密绑定当前 Windows 用户，迁移到其他电脑或 Windows 账号时需重新填写 API Key，加密历史可能无法解密。

---

## 下载与快速开始

前往 [GitHub Releases](https://github.com/wwyywzh/TrayText/releases) 下载：

| 安装包 | 体积 | 适用场景 |
|---|---:|---|
| `TrayText-v*-win-x64-lite.exe` | ~360 KB | 本机已安装 [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 时推荐 |
| `TrayText-v*-win-x64-standalone.zip` | ~68 MB | **独立免环境版**，解压即用，无需安装 .NET 运行时 |

### 首次配置

1. 双击运行 `TrayText.exe`。
2. 在首次引导窗口中填写任意 OpenAI Compatible 服务的 **API Base URL**（例如 `https://api.openai.com/v1` 或 `http://127.0.0.1:11434/v1`）与 **API Key**（本地模型或免鉴权网关可留空），点击**测试并拉取模型**（或手动输入模型名）。
3. 点击**保存并开始使用**。之后按 `Ctrl+Enter` 执行默认操作，随时按 `Ctrl+Alt+T` 从托盘呼出窗口。

---

## 从源码编译与测试

环境要求：Windows 10/11 x64 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
# 编译全部项目
dotnet build TrayText.sln -c Release

# 运行自动化单元测试与集成测试
dotnet run --project tests/TrayText.Tests/TrayText.Tests.csproj -c Release --no-build
```

本地发布单文件版本：

```powershell
# Lite 单文件版（需本机安装 .NET 10 Desktop Runtime）
dotnet publish src/TrayText/TrayText.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish/win-x64

# Standalone 独立单文件版（内置运行时，开箱即用）
dotnet publish src/TrayText/TrayText.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish/win-x64-standalone
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
