<!-- markdownlint-disable MD033 MD041 -->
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
<!-- markdownlint-enable MD033 MD041 -->

---

## Features

- **One-Click Server Control & System Tray**
  - Switch between CUDA GPU acceleration and CPU mode, configure the listen port, set **separate max loaded model limits for TTS and ASR** (0 = unlimited; when exceeded, the oldest loaded model of that type is unloaded automatically), configure an **idle unload timeout** (the backend releases loaded models after the server stays idle for the configured minutes), and toggle **Cross-Lingual Clone Mode** for `Qwen3-TTS` and `CosyVoice 3`; minimize to system tray and cleanly terminate the server on exit.
  - **Single-instance mode**: only one AudioCpp Desktop instance may run at a time; launching again shows a clear notice and activates/restores the existing window (including restoring from the tray) instead of starting a duplicate process.
- **Standard OpenAI-Compatible API**
  - Exposes `/v1/audio/speech`, `/v1/audio/voices`, and `/v1/audio/transcriptions` with one-click LAN IPv4/IPv6 URL and Model ID copy (IPv6 clients connect through the desktop app's dual-stack forwarder) — works out of the box with **Open WebUI**, **SillyTavern**, **Legado**, **CloneTTS**, and any OpenAI TTS client. `/v1/audio/speech` supports `response_format: "mp3"` and returns `audio/mpeg` using the same converter as the desktop app; see the MP3 section below.
  - Live logs include HTTP request/response tracing for desktop-originated TTS test, ASR transcription and model-unload calls (`[HTTP->]` / `[HTTP<-]` with parameters, status, body/size and elapsed time); the audio.cpp server runs with `--log` (filtering repetitive `runtime.model.contract_spec` TRACE lines) so server-side request summaries and errors are surfaced as well.
- **Visual Dual-Source GGUF Model Manager**
  - The download list follows the selected download source and never switches sources automatically:
    - **ModelScope China Mirror**: shows models actually readable from the mirror (`ziansoft/audiocpp-tts-gguf`'s 8 built-in models + 154 upstream packages mirrored by `HereIsMark/audio.cpp-gguf`, 162 models available).
    - **HuggingFace China Accelerator (hf-mirror.com)**: shows the complete upstream **audio.cpp TTS / ASR catalog** (embedded v0.9.9 snapshot, 106 TTS / voice-cloning / ASR families with 361 GGUF packages; music generation, source separation, VAD, diarization, speaker embedding and other non-TTS/ASR models are filtered out) and downloads through hf-mirror.com.
    - **HuggingFace Official**: the same complete catalog via huggingface.co.
  - The model list is split into three tabs — **Recommended**, **TTS Models** and **ASR Models** — with independent sorting and download progress; the 8 built-in curated models appear only in their own Recommended tab, while TTS/ASR tabs show only models from the upstream catalog; search, language category and download source filters apply to all three tabs.
  - The TTS tab adds a **Reference Type** column and filter based on upstream capabilities: **Cross-lingual clone, Reference-audio clone, Built-in voices, Voice design, No reference voice** (multi-capability models are combined with ` / `, e.g. "Cross-lingual clone / Built-in voices").
  - Added entries keep the same format as the built-in list: the Size column shows real model size in MB / GB and descriptions are localized to Chinese in the Chinese UI; includes a **Languages** column (Chinese / English / bilingual / multilingual / auto, with full language list on hover) and language category filter (all languages, Chinese supported, English supported, multilingual 3+, other languages only, auto detect), plus name/family search and a "Default packages only" filter. The online catalog refreshes in the background and is cached for 24 hours, falling back to the embedded snapshot offline.
  - Multi-file packages (GGUF plus embeddings/tokenizer/sidecar files) install in the upstream layout, honoring custom HuggingFace repos per model; packages unavailable on ModelScope are not silently switched to HuggingFace.
  - **Automatic model adaptation**: any supported TTS / voice-cloning / voice-design / ASR audio.cpp GGUF placed in the models folder (flat file or one subdirectory per package) is discovered from its embedded `audiocpp.model_spec.*` metadata — family, task, run mode and accepted request options — so new upstream models work without a client update.
  - Resumable HTTP downloads from **ModelScope** (`ziansoft/audiocpp-tts-gguf` built-in models and the `HereIsMark/audio.cpp-gguf` mirror), **HuggingFace official** (`audio-cpp/audio.cpp-gguf`) and the **hf-mirror.com China accelerator**, with automatic `GGUF` magic header validation.
  - Supports customizable workspace, model, and reference-audio folders across drives (editable path fields plus auto-scan) without duplicating large files; the workspace can be any directory and does not need audio.cpp.
- **Voice Library & Built-in ASR Auto-Transcribe**
  - Automatically creates `voice-library/` beside the executable on first launch. Manage `.wav` reference voices and edit `prompt_text` in a table, preview audio, rename added voices, auto-convert `.mp3`/`.m4a`/`.flac` to 24 kHz mono `.wav` via `ffmpeg`, and auto-transcribe reference transcripts using local `Fun-ASR-Nano` or `Qwen3-ASR`. Quick Test can output WAV or MP3, play MP3 audio, and save the latest synthesized result.
- **Extensible JSON Language Packs**
  - Ships with `locales/en.json` and `locales/zh.json` (embedded fallback + external override). Drop any new `locales/<code>.json` file next to the executable to add a new language immediately.

## Download

Go to [GitHub Releases](https://github.com/sipeter/AudioCpp-Desktop/releases):

- **`AudioCpp-Desktop-AllInOne-v0.1.4-win-x64-cuda12.7z`** (Recommended): Ready-to-run Windows x64 bundle including `AudioCpp-Desktop.exe`, `locales/`, `audio.cpp v0.9.10-fix`, and minimal CUDA 12 / CPU runtime (no Python, .NET, or CUDA Toolkit installation required).
- **`AudioCpp-Desktop-v0.1.4-win-x64.zip`**: Standalone zero-dependency Windows GUI + `locales/` only (for users who already have `audio.cpp` binaries).

### Loading audio.cpp from Environment Variables (Optional)

When the release does not bundle `audio.cpp`, users can either pick any workspace folder via "Browse..." or set an environment variable before launching so `audiocpp_server.exe` is discovered automatically:

- `AUDIOCPP_SERVER_PATH`: full path to `audiocpp_server.exe`, or its containing folder (highest priority).
- `AUDIOCPP_ROOT` / `AUDIOCPP_HOME`: audio.cpp runtime root directory; supports both `<root>\bin\audiocpp_server.exe` and `<root>\audiocpp_server.exe` layouts.
- Priority: `AUDIOCPP_SERVER_PATH` > `AUDIOCPP_ROOT` > `AUDIOCPP_HOME` > workspace / app folder / current folder > system `PATH` (walks every PATH directory for `audiocpp_server(.exe)` / `audio.cpp server` executable).

Model and reference-audio folders are two independent, editable path items configured in the UI (or via environment variables) and are fully decoupled from the server runtime folder:

- `AUDIOCPP_MODELS_DIR` (alias `AUDIOCPP_MODEL_DIR`): folder for GGUF models (highest priority); otherwise the saved UI folder, otherwise auto-scan of the workspace, app folder, current folder and server folder, falling back to `<workspace>/models/`.
- `AUDIOCPP_VOICE_DIR` (aliases `AUDIOCPP_REFERENCE_DIR` / `AUDIOCPP_VOICES_DIR`): folder for reference `.wav` files and `prompt_text` (highest priority); otherwise the saved UI folder, otherwise auto-scan for voice folders, falling back to `<workspace>/voice-library/`.
- The top-bar Workspace Folder can be any directory and does not need to contain `audio.cpp` or `audiocpp_server.exe`; model and reference-audio management stay usable even without a backend, and only starting the server requires a resolvable `audiocpp_server.exe` (environment variable, workspace, app folder, current folder, or system `PATH`).
- Both Models and Voice Library pages provide an **Auto Scan** button. Model scanning recursively discovers GGUF model packages; Voice Library auto-scan finds candidate audio files and opens a selection dialog so users can choose which files to copy (or transcode via `ffmpeg`) into the program's `voice-library/` folder; the backend expects the selected reference-audio folder to directly contain the `.wav` files (a log warning is emitted when only nested files are found).
- The generated `server.json` is written to `%LOCALAPPDATA%\AudioCppDesktop\` instead of the audio.cpp runtime folder, so `AUDIOCPP_ROOT` may point to a read-only or shared installation.

PowerShell example:

```powershell
$env:AUDIOCPP_ROOT = "D:\audio.cpp"
$env:AUDIOCPP_MODELS_DIR = "E:\models"
$env:AUDIOCPP_VOICE_DIR = "E:\voice-library"
.\AudioCpp-Desktop.exe
```

## MP3 Support & Interface Contract

The desktop app and the API share one converter (`Services/MediaConverter.cs`) and one error taxonomy; `Services/Mp3Inspector.cs` provides dependency-free MP3 frame and ID3 tag parsing so both sides behave identically. The current `audio.cpp` core outputs WAV natively, so the desktop app's public HTTP gateway performs MP3 transcoding in the forwarding layer without replacing the backend.

### Feature Scope

| Capability | API Side (public HTTP gateway) | Desktop Side |
| --- | --- | --- |
| File reading | No local audio file reading; accepts JSON request bodies. Reference audio still follows the backend contract (WAV or Base64 WAV) | Reads local `.mp3` reference audio for import, auto-scan, and transcoding |
| Decoding | Does not decode MP3 as speech input (`voice_ref` does not accept MP3) | Uses ffmpeg to decode imported/scanned MP3 files into 24 kHz mono PCM16 WAV |
| Transcoding | Converts backend WAV to MP3 for non-streaming `POST /v1/audio/speech` with `response_format="mp3"`; passes WAV and other requests through unchanged | Quick Test offers WAV / MP3 and calls the same public API as external clients; voice import MP3 → WAV uses the same converter |
| Playback | Not applicable | Quick Test plays WAV via `SoundPlayer`; MP3 is first decoded by ffmpeg into an in-memory WAV and then played via `SoundPlayer` (WinMM), with no WMP10 / Windows media component dependency; the voice library still previews WAV |
| Metadata parsing | Validates the encoded MP3 frame and logs version, bitrate, sample rate, channels, and duration summary | Parses MP3 frame headers and ID3v2 title/artist/album tags, logging the summary on playback/save |
| Output & saving | Returns `audio/mpeg` bytes with `X-Audio-Format: mp3` | Save Audio writes the latest synthesized bytes unchanged as `.wav` or `.mp3` |

### API Contract

- Endpoint: `POST /v1/audio/speech`, `Content-Type: application/json; charset=utf-8`; `Content-Length` is required (request body limit 8 MiB).
- `response_format` accepts `"wav"` (default) and non-streaming `"mp3"` (case-insensitive, trimmed); streaming `pcm` / `wav` requests retain native backend passthrough behavior.
- Streaming requests (`stream: true` or any `stream_format`) cannot use `response_format="mp3"` and receive HTTP 400 with `mp3_streaming_unsupported`.
- Successful MP3 response: `HTTP 200`, `Content-Type: audio/mpeg`, `Content-Length`, `Connection: close`, `X-Audio-Format: mp3`; non-conflicting backend headers such as CORS are preserved.
- Fixed encoding profile: `MPEG-2 Layer III`, `24 kHz`, mono, `128 kbps CBR`, `ID3v2.3` tags (`libmp3lame`).
- Errors use the unified OpenAI shape `{"error":{"message":"...","type":"invalid_request_error|server_error","param":null|"response_format","code":"..."}}`:

| HTTP Status | `code` | Meaning |
| --- | --- | --- |
| 400 | `invalid_request_body` | Missing `Content-Length` or chunked request body |
| 400 | `mp3_streaming_unsupported` | Streaming request asked for MP3 output |
| 408 | `request_timeout` | Request body read timeout (30 s) |
| 413 | `request_too_large` | Request body exceeds 8 MiB |
| 500 | `mp3_encoding_failed` | ffmpeg failed/timed out or its output did not pass MP3 validation |
| 502 | `mp3_upstream_error` / `mp3_upstream_invalid_response` | Failed to read the backend response or backend did not return WAV |
| 504 | `generation_timeout` | Non-streaming speech generation exceeded the timeout predicted from recent input tokens and RTF for the same model: the gateway aborts the request, automatically restarts the server, reloads the timed-out model and runs an automatic self-test |
| 503 | `mp3_encoder_unavailable` | `ffmpeg.exe` or its `libmp3lame` encoder is unavailable |

Backend business errors (such as `unknown model id` or model load failures) are passed through unchanged, preserving their status code and body. Desktop conversion failures use the same categories (`MediaErrorKind`) and display localized messages in the UI and logs.

### Compatibility & Performance

- Output compatibility: MPEG-2 Layer III, 24 kHz, mono, 128 kbps CBR, ID3v2.3 — playable or savable by standard players, browsers, mobile devices, and common OpenAI clients.
- Input decoding compatibility (via ffmpeg `libavcodec`): MPEG-1 / MPEG-2 / MPEG-2.5 Layer III; sample rates 8 / 11.025 / 12 / 16 / 22.05 / 24 / 32 / 44.1 / 48 kHz; bitrates 8–320 kbps (MPEG-1 32–320 kbps, MPEG-2/2.5 8–160 kbps); CBR and VBR (Xing/Info/VBRI); mono/stereo; ID3v1 and ID3v2.2/2.3/2.4 tag frames; imports are normalized to 24 kHz mono PCM16 WAV.
- Runtime requirements: `ffmpeg.exe` with `libmp3lame`, searched in the app folder → app `bin/` → selected runtime folder → system `PATH`. Without ffmpeg the API returns HTTP 503 and WAV plus WAV-based voice management remain fully functional. Desktop MP3 playback also decodes with ffmpeg and plays through `SoundPlayer`, so it does not depend on WMP10, WPF `MediaPlayer`, or the Windows Media Feature Pack and works on trimmed Windows installations.
- Performance constraints: each API MP3 request transcodes through `ffmpeg` stdin/stdout pipes with no persistent temp files; a concurrency gate (`min(CPU cores, 4)`) limits simultaneous ffmpeg processes and queues excess requests; default timeout is 5 minutes. Typical multi-second speech conversion adds tens to a few hundred milliseconds; `[MP3]` logs record WAV/MP3 byte sizes, elapsed time, and the parsed summary. Request bodies are capped at 8 MiB and upstream responses at 256 MiB.

### Testing & Verification

1. Build check: run `dotnet build -c Release` and confirm 0 warnings / 0 errors.
2. API happy path: start the server and send a Chinese MP3 request from PowerShell using UTF-8 bytes (avoids Windows PowerShell default-encoding issues):

```powershell
$json = '{"model":"breeze-tts","input":"你好，欢迎使用语音合成服务。","voice":"default","response_format":"mp3"}'
$body = [System.Text.Encoding]::UTF8.GetBytes($json)
$resp = Invoke-WebRequest -Uri "http://127.0.0.1:18080/v1/audio/speech" -Method Post `
  -Body $body -ContentType "application/json; charset=utf-8" -OutFile "$env:TEMP\test.mp3" -PassThru
$resp.StatusCode; $resp.Headers["Content-Type"]
ffprobe -v error -show_entries format=format_name,duration,bit_rate:stream=codec_name,sample_rate,channels "your-output.mp3"
```

Expected: `200`, `audio/mpeg`, and `ffprobe` reports `mp3`, `24000 Hz`, mono, `128000` bit/s, with an `ID3` file header; the log shows `[MP3] ... -> audio/mpeg ... MPEG-2 Layer III, 128 kbps, 24000 Hz, mono`.
3. API error contract: add `"stream": true` with `"response_format": "mp3"` → HTTP 400 `mp3_streaming_unsupported`; an unknown model ID → backend 400 `unknown model id` passed through; temporarily remove `ffmpeg.exe` → HTTP 503 `mp3_encoder_unavailable` while WAV requests still succeed.
4. Desktop: switch Quick Test between WAV / MP3, confirm MP3 plays, the RTF/log summary is correct, and Save Audio produces a file recognized by players and `ffprobe`; import an MP3 reference voice and confirm a 24 kHz mono PCM16 `.wav` is created in `voice-library/` and the auto-scan selection dialog still works.
5. Regression: WAV requests / desktop Quick Test, `/v1/models`, passthrough streaming requests, and IPv4/IPv6 connections keep their previous behavior after the gateway change.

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
