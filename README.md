# TrayText

English | [简体中文](README.zh-CN.md)

**TrayText** is a lightweight, native Windows desktop application built with **WPF + .NET 10** for **multilingual translation, writing polish, summarization, and any custom prompt-driven AI text processing** across all languages supported by your LLM.

Unlike Electron or WebView2-based tools, TrayText runs as a single native Windows process with **zero browser/WebView2 child processes**, minimal idle CPU usage (0%), and automatic memory compaction when minimized to the system tray (~7 MB working set while parked in the tray).

---

## Features

- **Any Language, Prompt-Driven Workflow**: Not limited to English or Chinese—translate between any languages (Japanese, German, French, Spanish, Korean, etc.), polish writing, rewrite tone, or extract action items simply by defining your own prompts. Ships with four ready-to-use defaults (**Translate ZH ↔ EN**, **Polish English**, **Translate to Chinese**, and **Summarize**).
- **Customizable Actions, Diff View & Insert-Back**: Add, edit, reorder, enable/disable, or reset text actions in Settings. Prompts default to System Prompt mode and support an optional `{{text}}` placeholder. Compare revisions with **Diff View**, chain results with **Use as Input**, copy in one click, or **Insert Back** directly into the previously focused window.
- **Native Text-to-Speech (TTS)**: Read output text aloud using the built-in Windows `SAPI.SpVoice` engine with automatic Chinese/English voice selection and instant stop—zero extra dependencies.
- **Image Text Recognition (Dedicated OCR API & Vision OCR)**: Upload local images (`PNG / JPG / WebP / BMP / GIF`), drag & drop, or paste screenshots directly from the clipboard (**Paste Image** or `Ctrl+V`). Configure a **dedicated OCR provider** in Settings with built-in **Mistral AI** (native `/v1/ocr` for `mistral-ocr-*` or Pixtral vision), **OpenRouter** (vision-model prioritized), **Custom OpenAI-Compatible**, or **Same as current AI model**. When a dedicated OCR API is enabled, running any translation/summarization action on an image automatically extracts text first and hands it off to your main model. Images are processed safely on a background thread with resolution guards and are never written to history files.
- **Dual-Channel Meeting Recording & Post-Meeting AI Transcription (STT)**: Click **Record** in the top toolbar (or from the tray menu) to capture both your microphone (Left channel) and Windows system audio loopback (Right channel, with automatic active playback device switching) into a **single `.m4a` file** via native Windows WASAPI & Media Foundation—with live Mic/System level meters, **Mute Mic**, seamless **Pause / Resume**, and one-click **Audio Export** (Balanced Mono `.m4a`, Split Stereo `.m4a`, or Lossless `.wav`). Also supports dragging & dropping local audio files (`.m4a / .mp3 / .wav / .ogg / .webm / .flac / .aac`). Built-in dedicated **STT API** support for **Deepgram** (multichannel + speaker diarization), **Mistral AI** (Voxtral), **xAI** (Grok Voice STT), **OpenRouter**, and **Custom OpenAI-Compatible** endpoints, with automatic chunking for long meetings and two-step AI workflows (Transcribe → Summarize/Translate in one click).
- **Ultra-Low Resource Footprint**: Pure native WPF (software-rendered to avoid loading heavy Direct3D GPU driver stacks) with zero WebView2 processes and only lightweight MIT-licensed `NAudio.Wasapi` for native Windows audio capture. Hiding to the system tray compacts the managed heap and trims the OS working set.
- **Any OpenAI-Compatible API & Multi-Profile Switching**:
  - Works out of the box with any OpenAI Chat Completions compatible provider (OpenAI, DeepSeek, OpenRouter, Ollama, LM Studio, or self-hosted gateways), with guided first-run setup, cached `/models` discovery, and reasoning-model support (`reasoning_content` / `<think>` blocks stay collapsed and are excluded when copying).
  - Manage multiple API profiles in Settings with inline renaming, and switch profiles, cached models, or **Disable Thinking** (for faster translations on supported models) directly from the main window's top status badge.
- **Independent App-Scoped Proxy**: Supports **Direct** (ignores Windows system proxy), **System Proxy**, or **Custom Proxy** (`HTTP`, `HTTPS`, `SOCKS5` with optional authentication and local address bypass). Never modifies Windows system proxy settings.
- **System Tray / Taskbar Residency & Global Hotkey**:
  - Hide to system tray or stay on taskbar (configurable).
  - Global hotkey activation (`Ctrl+Alt+T` by default, customizable via key recorder) with optional auto-fill from clipboard.
  - Always-on-top pin toggle, single-instance guard, and optional per-user Windows auto-start (no admin rights required).
- **Modern Windows 11 Fluent UI, Color Themes & Font Presets**: Native Fluent styling with Light / Dark / Follow Windows System theme (synchronized with the native DWM title bar), **6 accent color themes** (Amber, Azure, Emerald, Violet, Rose, Slate), and four instant font size presets (**Small / Normal / Large / XL**).
- **Recent Operation History (`Ctrl+H`)**: Collapsible right-side history drawer with real-time search, one-click restore, and quick copy/delete. Keeps up to `N` recent operations (configurable `0–20`, `0` disables history) with choice of **DPAPI-encrypted local persistence** or **session-only memory**.
- **Inline One-Click Update & Restart (with UAC Elevation Fallback)**: Optional silent daily update check plus manual check from Settings or the tray menu. Updates download inline with a progress bar matching your current build (Lite EXE or Standalone ZIP), verify `SHA256SUMS.txt`, replace the running executable in place, and restart automatically. If installed in a write-protected directory (such as `C:\traytext` or `Program Files`), TrayText stages the update in your user directory and completes the swap via UAC elevation with automatic rollback on failure.
- **Bilingual UI**: Switch between **English** and **简体中文** live from Settings without restarting.
- **Local-First Privacy**: API keys, proxy passwords, and optional recent history (`history.dat`) are encrypted locally using Windows DPAPI (`CurrentUser`) under `%LOCALAPPDATA%\TrayText\`, with zero plaintext history on disk and one-click clear or session-only mode.

---

## Download & Quick Start

Download the latest release from [GitHub Releases](https://github.com/wwyywzh/TrayText/releases):

| Package | Size | Who Should Use It |
|---|---:|---|
| `TrayText-v*-win-x64-lite.exe` | ~360 KB | Recommended if [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) is already installed |
| `TrayText-v*-win-x64-standalone.zip` | ~68 MB | Standalone package — extract and run on any Windows 10/11 x64 PC without installing .NET |

### First-Time Setup

1. Launch `TrayText.exe`.
2. In the setup dialog, enter your OpenAI-compatible **Base URL** (e.g. `https://api.openai.com/v1` or `http://127.0.0.1:11434/v1`), **API Key** (optional for local models), and click **Test & Fetch Models** (or type a model name manually).
3. Click **Save & Start**. Press `Ctrl+Enter` to run the default action or `Ctrl+Alt+T` anytime to summon the window from the tray.

---

## Build & Test from Source

Requirements: Windows 10/11 x64 and [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
# Build all projects
dotnet build TrayText.sln -c Release

# Run automated unit & integration tests
dotnet run --project tests/TrayText.Tests/TrayText.Tests.csproj -c Release --no-build
```

Publish binaries locally:

```powershell
# Lite single-file EXE (requires .NET 10 Desktop Runtime)
dotnet publish src/TrayText/TrayText.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish/win-x64

# Standalone single-file EXE (self-contained, no runtime needed)
dotnet publish src/TrayText/TrayText.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish/win-x64-standalone
```

---

## License

This project is licensed under the [MIT License](LICENSE).
