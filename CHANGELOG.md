# 功能更新 / Changes

[简体中文介绍](README_ZH.md) · [English overview](README.md)

## 未发布 (Unreleased)

- 后端引擎同步到 `audio.cpp v0.9.9`，启动前自动探测运行目录中的 `audiocpp_server.exe --version` 并在「关于」与日志中显示，版本过旧时给出提示。
- 模型自动适配：直接读取 GGUF 内嵌的 `audiocpp.model_spec.family` / `audiocpp.model_spec.json`（以及 `model_spec.json`、`config.json` 侧车信息），自动识别后端可加载的任意模型家族、任务类型（`tts`/`clon`/`asr`/`vdes`/`gen` 等）、运行模式与可用请求选项，无需逐个硬编码适配。
- 模型扫描支持 `models/` 下的单文件 GGUF 与「每个模型一个子目录」的模型包布局（自动选择 `model.gguf` 或目录内唯一的 `*.gguf`），并自动生成唯一模型 ID、过滤旧版本后端不识别的 `default_request_options`。
- 扩展旧版无内嵌 spec 的 GGUF 文件名回退识别规则（Qwen3 CustomVoice/VoiceDesign、Ming 3.0 TTS、Kokoro、PocketTTS、IndexTTS、Chatterbox、Piper、多个 ASR 家族等）。
- 模型管理与下载页接入 `audio.cpp` 上游模型目录（内嵌 v0.9.9 快照，仅保留 106 个 TTS / 语音克隆 / ASR 模型家族、361 个 GGUF 包，过滤音乐生成/音源分离/VAD/说话人分离/声纹/音色转换等非 TTS/ASR 模型；支持后台自动刷新在线目录并本地缓存 24 小时，离线时回退内嵌快照），新增搜索框与「仅显示默认版本」筛选、目录版本状态显示。
- 下载列表改为根据当前下载源决定且不再自动切换：ModelScope 镜像接入 `HereIsMark/audio.cpp-gguf` 国内镜像，显示镜像实际可读取的模型（8 个内置 + 154 个镜像包，共 162 个可用模型）；新增 **HuggingFace 国内加速镜像（hf-mirror.com）** 下载源，显示完整 TTS/ASR 目录并走国内加速下载；HuggingFace 官方源保持完整目录。选择 ModelScope 时未收录模型不会自动回退其它源。
- 新增模型与内置列表格式统一：大小列使用真实模型体积（MB / GB，快照与在线刷新时通过模型仓库接口获取并缓存）；特点说明在中文界面显示中文说明（106 个 TTS/ASR 家族全部翻译）。
- 本地模型自动识别同样只保留 TTS / 语音克隆 / 语音设计 / ASR 任务模型，其它后端可加载模型（音乐、分离、VAD 等）不再注册到服务和界面列表。
- 支持多文件模型包下载（GGUF + embeddings/tokenizer 等 sidecar 按上游目录布局落盘），支持各模型自定义 HuggingFace 仓库与修订版本，下载进度按文件汇总；ModelScope 未收录的模型自动使用 HuggingFace 源。
- 修复多 GGUF 组件包（如 XTTS v2 的 GPT 主模型 + vocoder）被拆成多个模型/侧车文件误识别的问题：安装完成后写入包清单，并优先按主 GGUF 注册模型，忽略 vocoder/mmproj 等侧车 GGUF；修复连续双击下载按钮会立刻把刚启动的下载取消的问题。
- 新增 TTS / ASR 分开控制的常驻模型数量设置与空闲卸载：分别配置 TTS、ASR 最大常驻数量（0=不限制），超过上限时桌面端后台自动调用后端卸载接口释放同类型最旧模型；配置 `idle_unload_ms` 在服务空闲指定分钟后自动卸载全部已加载模型（默认 5 分钟，0=不卸载）。
- 模型管理页新增语言支持类型分类：目录快照与在线刷新补齐每个模型家族的 `languages` 信息，表格新增「语言支持」列（中文/英语/双语/多语言/自动识别，悬停显示完整语言列表），并新增语言分类筛选（全部语言、支持中文、支持英文、多语言 3+、仅其他语言、自动识别）。
- 模型管理页将 TTS 模型与 ASR 模型拆分为两个独立标签栏，各自维护排序与下载状态；搜索、语言分类、默认版本与下载源筛选同时作用于两个栏；同时修复大小列按字符串排序的问题，改为按真实字节数数值排序。
- 内置的 8 个精选模型拆分为独立的「内置推荐」标签栏，TTS 与 ASR 栏只显示上游下载目录中的模型，避免重复展示；三个栏均支持独立排序和共用筛选条件。
- 新增单实例运行保护：通过命名互斥量（Mutex）与命名事件确保同一时间只运行一个 AudioCpp Desktop 实例；重复启动时不再创建新窗口，而是弹出明确提示并唤醒/激活已有主窗口（支持从系统托盘恢复），同时在日志中记录重复启动事件。
- 支持通过环境变量加载用户自备的 `audiocpp_server.exe`：新增 `AUDIOCPP_SERVER_PATH`（exe 路径或所在目录）、`AUDIOCPP_ROOT` / `AUDIOCPP_HOME`（运行根目录），优先级高于界面选择与自动探测；同时兼容 `<root>\bin\audiocpp_server.exe` 与 `<root>\audiocpp_server.exe` 两种目录布局。
- TTS 模型栏新增参考类型分类：目录与在线刷新补齐 `speaker_reference`、`built_in_voices`、`voice_design` 能力标记，表格新增「参考类型」列并新增筛选（跨语种克隆、参考音频克隆、内置音色、声音设计、无参考音色）；支持多能力的模型组合显示（如「跨语种克隆 / 内置音色」）。

- Updated the backend engine to `audio.cpp v0.9.9`: detects the runtime `audiocpp_server.exe --version`, shows it in About/logs, and warns when it is older than the tested release.
- Automatic model adaptation: reads embedded GGUF `audiocpp.model_spec.family` / `audiocpp.model_spec.json` (plus `model_spec.json` / `config.json` sidecars) to detect any backend-loadable model family, task (`tts`/`clon`/`asr`/`vdes`/`gen`, ...), run mode, and declared request options without per-model hardcoding.
- Model scanning now supports both flat GGUF files and one-subdirectory-per-package layouts under `models/`, generates unique model IDs, and only adds `default_request_options` accepted by the model spec.
- Expanded filename fallback recognition for legacy GGUFs without embedded specs.
- The Models & Download page now loads the upstream `audio.cpp` catalog (embedded v0.9.9 snapshot limited to 106 TTS / voice-cloning / ASR families with 361 GGUF packages; music generation, source separation, VAD, diarization, speaker embedding, voice conversion and other non-TTS/ASR models are filtered out; background refresh with 24-hour local cache and offline snapshot fallback), with search, a "Default packages only" filter, and catalog version/status display.
- The download list now follows the selected source and never auto-switches: the ModelScope mirror integrates the `HereIsMark/audio.cpp-gguf` domestic mirror and shows the models it can actually serve (8 built-in + 154 mirrored packages, 162 available); a new **HuggingFace China Accelerator (hf-mirror.com)** source shows the complete TTS/ASR catalog with domestic downloads; HuggingFace Official keeps the full catalog. ModelScope-unavailable models are not silently downloaded from other sources.
- Added entries match the built-in formatting: the Size column shows real model size in MB / GB (fetched from repository metadata during snapshot/refresh), and descriptions are shown in Chinese in the Chinese UI (all 106 TTS/ASR families translated).
- Local model auto-detection also keeps only TTS / voice-cloning / voice-design / ASR models; other backend-loadable families are no longer registered with the server or shown in the UI.
- Multi-file package downloads (GGUF plus embeddings/tokenizer/sidecar files installed in the upstream layout) with custom HuggingFace repos and revisions, per-file progress aggregation, and automatic HuggingFace fallback for packages not mirrored on ModelScope.
- Fixed multi-GGUF component packages (such as XTTS v2's GPT model plus vocoder) being split into multiple models or mis-registering sidecar GGUFs: installs now write a package manifest and register only the primary GGUF, ignoring vocoder/mmproj-style sidecar GGUFs; fixed rapid double-clicks on the download button cancelling a just-started download.
- Added separate TTS / ASR loaded-model limits and idle unload: configure independent max loaded counts for TTS and ASR (0 = unlimited); when a type exceeds its limit, a background controller calls the backend unload API to release the oldest loaded model of that type; `idle_unload_ms` releases all loaded models after the configured idle minutes (default 5, 0 = disabled).
- Added language support classification to the Models page: the catalog snapshot and online refresh now include each family's `languages` metadata, the table adds a Languages column (Chinese / English / bilingual / multilingual / auto, with full list tooltip), and a language category filter (all, Chinese supported, English supported, multilingual 3+, other languages only, auto detect).
- Split the Models page into separate TTS Models and ASR Models tabs with independent sorting and download status; search, language category, default-package and download-source filters apply to both tabs; also fixed the Size column to sort numerically by real byte size instead of label text.
- Moved the 8 built-in curated models into their own Recommended tab; TTS and ASR tabs now show only upstream catalog models to avoid duplication, with independent sorting and shared filters across all three tabs.
- Added single-instance protection using a named mutex and named activation event: launching a second instance no longer creates a duplicate window, shows a clear notice, and activates/restores the existing main window (including when minimized to tray), with a log entry for the duplicate launch attempt.
- Added environment-variable based `audiocpp_server.exe` discovery: `AUDIOCPP_SERVER_PATH` (exe path or its folder) and `AUDIOCPP_ROOT` / `AUDIOCPP_HOME` (runtime root directory), taking priority over the saved UI folder and auto-detection; supports both `<root>\bin\audiocpp_server.exe` and `<root>\audiocpp_server.exe` layouts.
- Added reference type classification to the TTS tab: catalog snapshot and online refresh now include `speaker_reference`, `built_in_voices` and `voice_design` capability flags, the TTS table adds a Reference Type column and filter (Cross-lingual clone, Reference-audio clone, Built-in voices, Voice design, No reference voice), and multi-capability models are shown combined (e.g. "Cross-lingual clone / Built-in voices").

## 0.1.1

- 修复 `Qwen3-ASR 0.6B` 被误识别为 `qwen3-clone` 导致 ASR 列表不显示及服务启动报 `duplicate server model id` 错误的问题，并增加模型 ID 去重保护。
- 优化参考音色 ASR 语音识别流程：主服务未启动时自动在后台拉起仅加载当前 ASR 模型的临时实例，识别完成后自动关闭并释放显存。

- Fixed an issue where `Qwen3-ASR 0.6B` was misidentified as `qwen3-clone`, causing it to be missing from the ASR list and triggering `duplicate server model id` on startup, with duplicate model ID protection added.
- Improved reference voice ASR transcription: when the main server is stopped, a temporary background instance loading only the selected ASR model is launched automatically and closed immediately after transcription to free VRAM.

## 0.1.0

- 首个公开发布版本，提供基于原生 Windows WPF (.NET 8) 的 `audio.cpp` 本地多模型语音合成与识别桌面控制台。
- 支持一键启停、系统托盘、OpenAI 兼容 API、双源 GGUF 模型下载管理、参考音色库与外置 JSON 多语言包。

- Initial public release of the native Windows WPF (.NET 8) desktop console for `audio.cpp` local multi-model TTS and ASR.
- Includes one-click server control, system tray support, OpenAI-compatible APIs, dual-source GGUF model downloads, voice library management, and external JSON localization.
