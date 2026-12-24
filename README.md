<p align="center">
  <img src="Assets/app_icon.png" width="96" alt="AudioCpp Desktop Icon"/>
</p>

<h1 align="center">AudioCpp-Desktop</h1>

<p align="center">
  Native Windows WPF (.NET 8) desktop console for <a href="https://github.com/0xShug0/audio.cpp">audio.cpp</a> local multi-model TTS &amp; ASR servers
</p>

<p align="center">
  <strong>English</strong> | <a href="README_ZH.md">简体中文</a> | <a href="CHANGELOG.md">Changelog</a>
</p>

---

## Features

- **One-Click Server Control & System Tray**
  - Switch between CUDA GPU acceleration and CPU mode, configure the listen port, set **separate max loaded model limits for TTS and ASR** (0 = unlimited; when exceeded, the oldest loaded model of that type is unloaded automatically), and configure an **idle unload timeout** (the backend releases loaded models after the server stays idle for the configured minutes); minimize to system tray and cleanly terminate the server on exit.
  - **Single-instance mode**: only one AudioCpp Desktop instance may run at a time; launching again shows a clear notice and activates/restores the existing window (including restoring from the tray) instead of starting a duplicate process.
- **Standard OpenAI-Compatible API**
  - Exposes `/v1/audio/speech`, `/v1/audio/voices`, and `/v1/audio/transcriptions` with one-click LAN URL and Model ID copy — works out of the box with **Open WebUI**, **SillyTavern**, **Legado**, **CloneTTS**, and any OpenAI TTS client.
- **Visual Dual-Source GGUF Model Manager**
  - The download list follows the selected download source and never switches sources automatically:
    - **ModelScope China Mirror**: shows models actually readable from the mirror (`ziansoft/audiocpp-tts-gguf`'s 8 built-in models + 154 upstream packages mirrored by `HereIsMark/audio.cpp-gguf`, 162 models available).
    - **HuggingFace China Accelerator (hf-mirror.com)**: shows the complete upstream **audio.cpp TTS / ASR catalog** (embedded v0.9.9 snapshot, 106 TTS / voice-cloning / ASR families with 361 GGUF packages; music generation, source separation, VAD, diarization, speaker embedding and other non-TTS/ASR models are filtered out) and downloads through hf-mirror.com.
    - **HuggingFace Official**: the same complete catalog via huggingface.co.
  - The model list is split into three tabs — **Recommended**, **TTS Models** and **ASR Models** — with independent sorting and download progress; the 8 built-in curated models appear only in their own Recommended tab, while TTS/ASR tabs show only models from the upstream catalog; search, language category and download source filters apply to all three tabs.
  - The TTS tab adds a **Reference Type** column and filter based on upstream capabilities: **Cross-lingual clone, Reference-audio clone, Built-in voices, Voice design, No reference voice** (multi-capability models are combined with ` / `, e.g. "Cross-lingual clone / Built-in voices").
  - Added entries keep the same format as the built-in list: the Size column shows real model size in MB / GB and descriptions are localized to Chinese in the Chinese UI; includes a **Languages** column (Chinese / English / bilingual / multilingual / auto, with full language list on hover) and language category filter (all languages, Chinese supported, English supported, multilingual 3+, other languages only, auto detect), plus name/family search and a "Default packages only" filter. The online catalog refreshes in the background and is cached for 24 hours, falling back to the embedded snapshot offline.
  - Multi-file packages (GGUF plus embeddings/tokenizer/sidecar files) install in the upstream layout, honoring custom HuggingFace repos per model; packages unavailable on ModelScope are not silently switched to HuggingFace.
  - **Automatic model adaptation**: any audio.cpp-supported GGUF placed in the models folder (flat file or one subdirectory per package) is discovered from its embedded `audiocpp.model_spec.*` metadata — family, task, run mode and accepted request options — so new upstream models work without a client update.
  - Resumable HTTP downloads from **HuggingFace** (`audio-cpp/audio.cpp-gguf`) or **ModelScope China Mirror** (`ziansoft/audiocpp-tts-gguf`) with automatic `GGUF` magic header validation.
  - Supports customizable model folder paths across drives without duplicating large files.
- **Voice Library & Built-in ASR Auto-Transcribe**
  - Manage `.wav` reference voices and edit `prompt_text` in a table, preview audio, auto-convert `.mp3`/`.m4a`/`.flac` to 24 kHz mono `.wav` via `ffmpeg`, and auto-transcribe reference transcripts using local `Fun-ASR-Nano` or `Qwen3-ASR`.
- **Extensible JSON Language Packs**
  - Ships with `locales/en.json` and `locales/zh.json` (embedded fallback + external override). Drop any new `locales/<code>.json` file next to the executable to add a new language immediately.

## Download

Go to [GitHub Releases](https://github.com/sipeter/AudioCpp-Desktop/releases):

- **`AudioCpp-Desktop-AllInOne-v0.1.0-win-x64-cuda12.7z`** (~579 MB, Recommended): Ready-to-run Windows x64 bundle including `AudioCpp-Desktop.exe`, `locales/`, `audio.cpp v0.9.9` binaries (download from the [audio.cpp v0.9.9 release](https://github.com/0xShug0/audio.cpp/releases/tag/v0.9.9) when rebuilding the bundle), and minimal CUDA 12 / CPU runtime (no Python, .NET, or CUDA Toolkit installation required).
- **`AudioCpp-Desktop-v0.1.0-win-x64.zip`** (~63 MB): Standalone zero-dependency Windows GUI + `locales/` only (for users who already have `audio.cpp` binaries).

### Loading audio.cpp from Environment Variables (Optional)

When the release does not bundle `audio.cpp`, users can either pick the runtime folder via "Browse..." or set an environment variable before launching so `audiocpp_server.exe` is discovered automatically:

- `AUDIOCPP_SERVER_PATH`: full path to `audiocpp_server.exe`, or its containing folder (highest priority).
- `AUDIOCPP_ROOT` / `AUDIOCPP_HOME`: audio.cpp runtime root directory; supports both `<root>\bin\audiocpp_server.exe` and `<root>\audiocpp_server.exe` layouts.
- Priority: `AUDIOCPP_SERVER_PATH` > `AUDIOCPP_ROOT` > `AUDIOCPP_HOME` > saved UI folder / auto-detection.

PowerShell example:

```powershell
$env:AUDIOCPP_ROOT = "D:\audio.cpp"
.\AudioCpp-Desktop.exe
```

## Build from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/) or newer (.NET 8/9/10/11 SDK can build the `net8.0-windows` target) on Windows:

```powershell
# Development build
dotnet build -c Release

# Self-contained single-file EXE (zero .NET runtime prerequisite on target PCs)
dotnet publish -c Release -r win-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish-dist
```

## Contributing Translations

Copy `locales/en.json` to `locales/<lang>.json` (e.g., `locales/ja.json`), update `_lang_name` and the string values, and place it in the `locales/` folder next to `AudioCpp-Desktop.exe`. Pull requests are welcome!

## Credits & License

- **AudioCpp-Desktop** source code is licensed under the **Apache License 2.0** (see [LICENSE](LICENSE)).
- Inference engine: [0xShug0/audio.cpp](https://github.com/0xShug0/audio.cpp) (Apache-2.0).
- Model weights: [audio-cpp/audio.cpp-gguf](https://huggingface.co/audio-cpp/audio.cpp-gguf) / [ziansoft/audiocpp-tts-gguf](https://www.modelscope.cn/models/ziansoft/audiocpp-tts-gguf) (each model follows its respective upstream license).
