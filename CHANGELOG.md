# 功能更新 / Changes

[简体中文介绍](README_ZH.md) · [English overview](README.md)

## 0.1.4

- 整合包内置语音推理引擎升级至 `audio.cpp v0.9.10-fix`，运行目录体积显著精简，并同步更新全套模型配置。
- 修复 `IndexTTS 2.5` 在纯数字、小数、日期、百分比等无英文字母文本下误判为英文朗读的问题（默认按中文自然朗读，含英文内容仍保持英文），并支持通过请求中的 `language` 参数手动指定朗读语言。

- Upgraded the bundled inference engine in the AllInOne package to `audio.cpp v0.9.10-fix` with a significantly smaller runtime footprint and updated model definitions.
- Fixed `IndexTTS 2.5` automatic language detection so pure numbers, decimals, dates, and percentages are read in Chinese by default while English/mixed phrases remain English, and honored the top-level `language` request parameter.

## 0.1.3

- 服务运行参数新增「跨语种克隆模式（去口音）」开关：开启后自动为 `Qwen3-TTS` 启用纯声纹向量模式（`x_vector_only_mode=true`，消除跨语种口音串味且免填参考文本）、为 `CosyVoice 3` 切换 `cross_lingual` 模板，同时保持 `IndexTTS 2.5` / `VoxCPM 2` 原生跨语种兼容；服务运行中切换该开关时自动无缝重载配置立即生效，所有 OpenAI TTS 客户端无需修改。
- 新增单实例运行限制与启动前端口占用检测：重复打开程序时自动唤起已有窗口（含托盘恢复）而不再多开进程，彻底避免多实例端口冲突串台。
- 完整整合包内置推理引擎升级至 `audio.cpp v0.9.9`（对齐 Qwen3-TTS Base 克隆精度与重采样、优化 IndexTTS 2.5 尾音处理、提升 CosyVoice 3 / VoxCPM 2 与 ASR 推理性能及 Windows 便携包兼容性）。

- Added a unified "Cross-Lingual Clone Mode" toggle in Server Settings: automatically enables `x_vector_only_mode=true` for `Qwen3-TTS` (eliminating source-language accent bleed and making reference transcripts optional) and `template_name=cross_lingual` for `CosyVoice 3`, while keeping `IndexTTS 2.5` / `VoxCPM 2` native cross-lingual behavior intact; toggling while running automatically reloads the server configuration to take effect immediately.
- Enforced single-instance startup (focusing/restoring the existing window from tray on second launch) and added pre-start TCP port conflict detection to prevent duplicate server instances from colliding.
- Upgraded the bundled inference engine in the AllInOne package to `audio.cpp v0.9.9` (Python-aligned Qwen3-TTS Base cloning and resampling, IndexTTS 2.5 ending fade/trim improvements, CosyVoice 3 / VoxCPM 2 / ASR speedups, and Windows portable runtime fixes).

## 0.1.2

- 修复顶部栏在路径较长或缺失推理引擎提示时，「选择目录...」和「刷新」按钮被挤出可视区的问题，并补充悬停完整路径提示。
- 优化未找到 `bin\audiocpp_server.exe` 时的引导提示，明确指引首次用户下载 AllInOne 整合包或手动指定运行目录。

- Fixed an issue where the "Browse..." and "Refresh" buttons in the header bar could be clipped off-screen when displaying long paths or missing-engine messages, and added a full-text tooltip.
- Clarified the missing `bin\audiocpp_server.exe` prompt to guide first-time users to extract the AllInOne package or select the runtime folder.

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
