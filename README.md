# TrayText

English | [简体中文](README.zh-CN.md)

**TrayText** is a lightweight, native Windows desktop application built with **WPF + .NET 10** for **multilingual translation, writing polish, summarization, and any custom prompt-driven AI text processing** across all languages supported by your LLM.

Unlike Electron or WebView2-based tools, TrayText runs as a single native Windows process with **zero browser/WebView2 child processes**, minimal idle CPU usage (0%), and automatic memory compaction when minimized to the system tray (~7 MB working set while parked in the tray).

---

## Features

- **Any Language, Prompt-Driven Workflow**: Not limited to English or Chinese—translate between any languages (Japanese, German, French, Spanish, Korean, etc.), polish writing, rewrite tone, or extract action items simply by defining your own prompts. Ships with six ready-to-use defaults (**Smart ZH ↔ EN**, **Polish English**, **Translate to Chinese**, **Summarize**, timeline-ordered **Email Summary**, and speaker-aware **Meeting Summary**).
- **Customizable Actions, Diff View & Chaining**: Add, edit, reorder, enable/disable, or reset text actions in Settings. Prompts default to System Prompt mode and support an optional `{{text}}` placeholder. Compare revisions with **Diff View**, feed results back into the source box with **Use as Input**, or copy in one click.
- **Native Text-to-Speech (TTS)**: Read output text aloud using the built-in Windows `SAPI.SpVoice` engine with automatic Chinese/English voice selection and instant stop—zero extra dependencies.
- **Unified Media Upload & Paste + Image Text Recognition (Dedicated OCR & Vision)**: Use the unified **Upload** / **Paste** buttons (`Ctrl+V` or drag & drop) in the source box to attach images (`PNG / JPG / WebP / BMP / GIF`), local audio files, or clipboard text/screenshots. Configure a **dedicated OCR provider** in Settings with built-in **RapidOCR Local Engine** (offline PP-OCR ONNX C++ engine with one-click on-demand download to `Data\ocr\`, zero impact on binary size, and 60s idle auto-exit), **Mistral AI** (native `/v1/ocr` for `mistral-ocr-*` or Pixtral vision), **OpenRouter** (vision-model prioritized), **Custom OpenAI-Compatible**, or **Same as current AI model**. When a dedicated OCR API is enabled, running any translation/summarization action on an image automatically extracts text first and hands it off to your main model. Images are processed safely on a background thread with resolution guards and are never written to history files.
- **Dual-Channel Meeting Recording, Live Top Banner & AI Transcription (STT)**: Click **Record** in the top toolbar (or from the tray menu) to capture both your microphone (Left channel) and Windows system audio loopback (Right channel, with automatic active playback device switching) into a **single `.m4a` file** via native Windows WASAPI & Media Foundation. While recording, a non-intrusive top status banner keeps the input editor, actions, and history drawer fully usable—with live Mic/System level meters, **Mute Mic**, seamless **Pause / Resume**, and one-click **Audio Export** (Balanced Mono `.m4a`, Split Stereo `.m4a`, or Lossless `.wav`). Also supports loading local audio files (`.m4a / .mp3 / .wav / .ogg / .webm / .flac / .aac`) via **Upload**, **Paste**, or drag & drop, with built-in **Play / Pause / Stop** playback, live progress, and a draggable seek bar right on the attached audio bar. Built-in dedicated **STT API** support for **Deepgram** (multichannel + speaker diarization), **Mistral AI** (Voxtral), **xAI** (Grok Voice STT), **OpenRouter**, and **Custom OpenAI-Compatible** endpoints, featuring local stereo channel splitting, cross-channel bleed suppression, automatic chunking for long meetings, cached transcript reuse (no duplicate STT calls when running multiple summaries), and two-step AI workflows (**Meeting Summary** infers real speaker names from context).
- **Ultra-Low Resource Footprint**: Pure native WPF (software-rendered to avoid loading heavy Direct3D GPU driver stacks) with zero WebView2 processes and only lightweight MIT-licensed `NAudio.Wasapi` for native Windows audio capture. Hiding to the system tray compacts the managed heap and trims the OS working set.
- **Any OpenAI-Compatible API & Multi-Profile Switching**:
  - Works out of the box with any OpenAI Chat Completions compatible provider (OpenAI, DeepSeek, OpenRouter, Ollama, LM Studio, or self-hosted gateways), with guided first-run setup, cached `/models` discovery, and reasoning-model support (`reasoning_content` / `<think>` blocks stay collapsed and are excluded when copying).
  - Manage multiple API profiles in Settings with inline renaming, and switch profiles, cached models, or **Disable Thinking** (for faster translations on supported models) directly from the main window's top status badge.
- **Independent App-Scoped Proxy & Connectivity Test**: Supports **Direct** (ignores Windows system proxy), **System Proxy**, or **Custom Proxy** (`HTTP`, `HTTPS`, `SOCKS5` with optional authentication and local address bypass), plus a built-in **Test Proxy** button in Settings to verify TCP reachability, protocol handshake, and proxy authentication (`HTTP 407` detection). Never modifies Windows system proxy settings.
- **System Tray / Taskbar Residency & Global Hotkey**:
  - Hide to system tray or stay on taskbar (configurable).
  - Global hotkey activation (`Ctrl+Alt+T` by default, customizable via key recorder) with optional auto-fill from clipboard.
  - Always-on-top pin toggle, single-instance guard, and optional per-user Windows auto-start (no admin rights required).
- **Modern Windows 11 Fluent UI, Color Themes & Dynamic App Icon**: Native Fluent styling with Light / Dark / Follow Windows System theme (synchronized with the native DWM title bar), **6 accent color themes** (Amber, Azure, Emerald, Violet, Rose, Slate) whose colors also dynamically tint the window title-bar icon, setup logo, and system tray icon, plus four instant font size presets (**Small / Normal / Large / XL**).
- **Recent Operation & Meeting Recording History (`Ctrl+H`)**: Collapsible right-side history drawer with **Text** and **Recordings** tabs, real-time search, **one-click star (★) & quick star filter**, one-click restore, inline recording rename, and quick copy/delete. Text history has **no entry count cap** and retains entries by configurable **max retention days** (`0–365`, default `30`, `0` stops automatic recording) with **DPAPI-encrypted local persistence** or **session-only memory**; **starred entries are kept forever** regardless of retention days. Persistent meeting recordings remain saved with cached transcripts and summaries until deleted.
- **Inline One-Click Update & Restart (with UAC Elevation Fallback)**: Optional silent daily update check plus manual check from Settings or the tray menu. Updates download inline with a progress bar matching your current build (Lite EXE or Standalone ZIP), verify `SHA256SUMS.txt`, replace the running executable in place, and restart automatically. If installed in a write-protected directory (such as `C:\traytext` or `Program Files`), TrayText stages the update in your user directory and completes the swap via UAC elevation with automatic rollback on failure.
- **Bilingual UI**: Switch between **English** and **简体中文** live from Settings without restarting.
- **Local-First Privacy & Portable Data**: API keys, proxy passwords, and optional recent text history (`history.dat`) are encrypted locally using Windows DPAPI (`CurrentUser`) inside the `Data` subfolder next to `TrayText.exe` (automatically migrating legacy `%LOCALAPPDATA%\TrayText` data once and retaining the old folder as `TrayText.migrated-backup`; falls back to `%LOCALAPPDATA%\TrayText` if the program folder is not writable). Persistent meeting audio is stored under `Data\recordings\`, with zero plaintext text history on disk and one-click clear or session-only mode. **Note:** DPAPI encryption is bound to the current Windows user — moving the folder to another PC or Windows account requires re-entering API keys and encrypted history may not decrypt.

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
