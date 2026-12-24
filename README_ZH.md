<p align="center">
  <img src="Assets/app_icon.png" width="96" alt="AudioCpp Desktop Icon"/>
</p>

<h1 align="center">AudioCpp-Desktop</h1>

<p align="center">
  基于原生 Windows WPF (.NET 8) 的 <a href="https://github.com/0xShug0/audio.cpp">audio.cpp</a> 本地多模型语音合成与识别桌面控制台
</p>

<p align="center">
  <a href="README.md">English</a> | <strong>简体中文</strong> | <a href="CHANGELOG.md">更新记录</a>
</p>

---

## 核心特性

- **一键启停与系统托盘**
  - 图形化切换 CUDA 显卡加速 / CPU 兼容模式，自定义监听端口，并**分别设置 TTS 与 ASR 最大常驻模型数量**（0=不限制；超限时自动卸载同类型最旧的已加载模型）以及**空闲卸载时间**（空闲指定分钟数后由后端自动释放显存）；关闭窗口可最小化到系统托盘后台运行，退出时自动终止服务进程。
  - **单实例运行**：同一时间只允许启动一个 AudioCpp Desktop 实例；重复启动时会自动弹出提示并唤醒/激活已有窗口（包括从系统托盘恢复），不会产生重复进程。
- **标准 OpenAI 兼容 API**
  - 提供 `/v1/audio/speech`、`/v1/audio/voices`、`/v1/audio/transcriptions` 接口，自动识别局域网 IP 并支持一键复制地址与模型 ID——可直接接入 **Open WebUI**、**SillyTavern**、**开源阅读（Legado）**、**CloneTTS** 等任意 OpenAI TTS 客户端。
- **双源 GGUF 模型可视化下载管理**
  - 下载列表根据当前选择的下载源决定，不会自动切换源：
    - **ModelScope 国内镜像**：显示镜像实际可读取的模型（`ziansoft/audiocpp-tts-gguf` 上的 8 个内置模型 + `HereIsMark/audio.cpp-gguf` 镜像已同步的 154 个上游包，共 162 个可用模型）。
    - **HuggingFace 国内加速镜像（hf-mirror.com）**：显示完整 **audio.cpp 上游 TTS / ASR 目录**（内嵌 v0.9.9 快照，106 个 TTS/语音克隆/ASR 模型家族 / 361 个 GGUF 模型包，已过滤音乐生成、音源分离、VAD、说话人分离、声纹等非语音合成/识别模型），下载全部走 hf-mirror.com。
    - **HuggingFace 官方源**：同样显示完整目录，直连 huggingface.co。
  - 模型列表按 **内置推荐**、**TTS 模型** 与 **ASR 模型** 分为三个标签栏，各自独立排序和展示下载进度；内置推荐的 8 个精选模型单独展示，TTS/ASR 栏只显示上游下载目录中的模型；顶部搜索、语言分类与下载源筛选同时作用于三个栏。
  - TTS 栏新增「参考类型」列与筛选，按上游能力分为：**跨语种克隆、参考音频克隆、内置音色、声音设计、无参考音色**（多能力模型以 ` / ` 组合显示，如「跨语种克隆 / 内置音色」）。
  - 新增模型与内置列表格式保持一致：大小列显示模型真实体积（MB / GB），特点说明在中文界面显示中文说明；新增「语言支持」列（中文/英语/双语/多语言/自动识别等，悬停可查看完整语言列表）与语言分类筛选（全部语言、支持中文、支持英文、多语言 3+、仅其他语言、自动识别），同时支持按名称/家族搜索与「仅显示默认版本」筛选。在线目录后台刷新并缓存 24 小时，离线时自动回退内嵌快照。
  - 支持多文件模型包（GGUF + embeddings/tokenizer 等 sidecar）按上游布局安装，自动适配各模型的自定义 HuggingFace 仓库；HuggingFace 源下载失败或 ModelScope 未收录的模型不会自动切换源。
  - **自动模型适配**：放入模型目录的任意 audio.cpp 可加载 GGUF（单文件或每个模型一个子目录的模型包）都会从内嵌 `audiocpp.model_spec.*` 元数据自动识别家族、任务、运行模式与可用请求选项，上游新增模型无需更新桌面端即可使用。
  - 支持 **魔搭 ModelScope 国内镜像**（`ziansoft/audiocpp-tts-gguf`，免梯直连）与 **HuggingFace 官方源** 断点续传下载，下载完成自动校验 `GGUF` 文件头。
  - 支持自定义模型目录与音色目录，跨盘共享大文件无需重复拷贝。
- **参考音色库与内置 ASR 自动听写**
  - 表格化管理 `voice-library/` 中的 `.wav` 参考音频和 `prompt_text`，支持在线试听；导入 `.mp3`/`.m4a`/`.flac` 时若本机有 `ffmpeg` 会自动转码为 24 kHz 单声道 `.wav`。
  - 支持调用本地 `Fun-ASR-Nano` 或 `Qwen3-ASR` 一键自动识别参考音频文本并保存。
- **外置 JSON 多语言包**
  - 自带 `locales/zh.json` 与 `locales/en.json`（内置嵌入兜底 + 外部覆盖）。将任意新语言包 `locales/<code>.json` 放入程序同级 `locales/` 目录即可自动加载并实时切换。

## 下载使用

前往 [GitHub Releases](https://github.com/sipeter/AudioCpp-Desktop/releases) 页面下载：

- **`AudioCpp-Desktop-AllInOne-v0.1.0-win-x64-cuda12.7z`**（约 579 MB，推荐）：开箱即用一键整合包，内置 `AudioCpp-Desktop.exe`、`locales/`、`audio.cpp v0.9.9` 以及精简 CUDA 12 / CPU 运行库（无需安装 Python、.NET 运行库或 CUDA Toolkit；重新打包整合包时请从 [audio.cpp v0.9.9 发布页](https://github.com/0xShug0/audio.cpp/releases/tag/v0.9.9) 获取对应二进制）。
- **`AudioCpp-Desktop-v0.1.0-win-x64.zip`**（约 63 MB）：仅包含零依赖桌面控制台 EXE 与语言包（适合已有 `audio.cpp` 运行程序的用户）。

### 使用环境变量指定 audio.cpp 运行目录（可选）

如果发布包不包含 `audio.cpp`，除了在界面点击「选择目录...」外，也可以在启动前设置环境变量自动加载用户自备的 `audiocpp_server.exe`：

- `AUDIOCPP_SERVER_PATH`：`audiocpp_server.exe` 的完整路径，或其所在目录（优先级最高）。
- `AUDIOCPP_ROOT` / `AUDIOCPP_HOME`：`audio.cpp` 运行根目录，支持 `<root>\bin\audiocpp_server.exe` 或 `<root>\audiocpp_server.exe` 两种布局。
- 优先级：`AUDIOCPP_SERVER_PATH` > `AUDIOCPP_ROOT` > `AUDIOCPP_HOME` > 界面保存目录 / 自动探测。

PowerShell 示例：

```powershell
$env:AUDIOCPP_ROOT = "D:\audio.cpp"
.\AudioCpp-Desktop.exe
```

## 本地编译

需要安装 Windows [.NET 8 SDK](https://dotnet.microsoft.com/) 或更高版本（.NET 8/9/10/11 SDK 均可编译 `net8.0-windows` 目标）：

```powershell
# 开发编译
dotnet build -c Release

# 发布零依赖单文件 EXE（目标电脑无需安装 .NET 桌面运行库）
dotnet publish -c Release -r win-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish-dist
```

## 贡献多语言翻译

复制 `locales/en.json` 为 `locales/<语言代码>.json`（例如 `locales/ja.json`），修改 `_lang_name` 及对应词条后放入程序旁的 `locales/` 目录即可生效，欢迎提交 PR！

## 致谢与开源协议

- **AudioCpp-Desktop** 源码采用 **Apache License 2.0** 开源协议（详见 [LICENSE](LICENSE)）。
- 上游推理引擎：[0xShug0/audio.cpp](https://github.com/0xShug0/audio.cpp)（Apache-2.0）。
- 模型权重：[audio-cpp/audio.cpp-gguf](https://huggingface.co/audio-cpp/audio.cpp-gguf) / [ziansoft/audiocpp-tts-gguf](https://www.modelscope.cn/models/ziansoft/audiocpp-tts-gguf)（各模型分别遵循各自上游开源许可）。
