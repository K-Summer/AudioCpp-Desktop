# 功能更新 / Changes

[简体中文介绍](README_ZH.md) · [English overview](README.md)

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
