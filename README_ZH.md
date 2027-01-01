<!-- markdownlint-disable MD033 MD041 -->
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
<!-- markdownlint-enable MD033 MD041 -->

---

## 核心特性

- **一键启停与系统托盘**
  - 图形化切换 CUDA 显卡加速 / CPU 兼容模式，自定义监听端口，并**分别设置 TTS 与 ASR 最大常驻模型数量**（0=不限制；超限时自动卸载同类型最旧的已加载模型）以及**空闲卸载时间**（空闲指定分钟数后由后端自动释放显存），支持一键切换「跨语种克隆模式（去口音）」适配 `Qwen3-TTS` 与 `CosyVoice 3`；关闭窗口可最小化到系统托盘后台运行，退出时自动终止服务进程。
  - **单实例运行**：同一时间只允许启动一个 AudioCpp Desktop 实例；重复启动时会自动弹出提示并唤醒/激活已有窗口（包括从系统托盘恢复），不会产生重复进程。
- **标准 OpenAI 兼容 API**
  - 提供 `/v1/audio/speech`、`/v1/audio/voices`、`/v1/audio/transcriptions` 接口，自动识别局域网 IPv4/IPv6 地址并支持一键复制地址与模型 ID（IPv6 通过桌面端双栈转发器接入）——可直接接入 **Open WebUI**、**SillyTavern**、**开源阅读（Legado）**、**CloneTTS** 等任意 OpenAI TTS 客户端。`/v1/audio/speech` 支持 `response_format: "mp3"` 直接返回 `audio/mpeg`（与桌面端共用同一转码器），详见下方 MP3 格式支持与接口约定。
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
  - 支持自定义工作目录、模型目录与音色目录（界面可编辑路径或自动扫描发现），跨盘共享大文件无需重复拷贝；工作目录可任意选择，无需放置 audio.cpp。
- **参考音色库与内置 ASR 自动听写**
  - 首次启动时自动在程序所在目录创建 `voice-library/` 目录。表格化管理 `voice-library/` 中的 `.wav` 参考音频和 `prompt_text`，支持在线试听与重命名已添加音色；导入 `.mp3`/`.m4a`/`.flac` 时若本机有 `ffmpeg` 会自动转码为 24 kHz 单声道 `.wav`。快捷试听支持选择 WAV / MP3 输出、在线播放 MP3，并可一键保存最近一次合成结果。
  - 支持调用本地 `Fun-ASR-Nano` 或 `Qwen3-ASR` 一键自动识别参考音频文本并保存。
- **外置 JSON 多语言包**
  - 自带 `locales/zh.json` 与 `locales/en.json`（内置嵌入兜底 + 外部覆盖）。将任意新语言包 `locales/<code>.json` 放入程序同级 `locales/` 目录即可自动加载并实时切换。

## 下载使用

前往 [GitHub Releases](https://github.com/sipeter/AudioCpp-Desktop/releases) 页面下载：

- **`AudioCpp-Desktop-AllInOne-v0.1.4-win-x64-cuda12.7z`**（推荐）：开箱即用一键整合包，内置 `AudioCpp-Desktop.exe`、`locales/`、`audio.cpp v0.9.10-fix` 以及精简 CUDA 12 / CPU 运行库（无需安装 Python、.NET 运行库或 CUDA Toolkit）。
- **`AudioCpp-Desktop-v0.1.4-win-x64.zip`**：仅包含零依赖桌面控制台 EXE 与语言包（适合已有 `audio.cpp` 运行程序的用户）。

### 使用环境变量指定 audio.cpp 运行目录与数据目录（可选）

如果发布包不包含 `audio.cpp`，除了在界面选择任意「工作目录」外，也可以在启动前设置环境变量自动加载用户自备的 `audiocpp_server.exe`：

- `AUDIOCPP_SERVER_PATH`：`audiocpp_server.exe` 的完整路径，或其所在目录（优先级最高）。
- `AUDIOCPP_ROOT` / `AUDIOCPP_HOME`：`audio.cpp` 运行根目录，支持 `<root>\bin\audiocpp_server.exe` 或 `<root>\audiocpp_server.exe` 两种布局。
- 优先级：`AUDIOCPP_SERVER_PATH` > `AUDIOCPP_ROOT` > `AUDIOCPP_HOME` > 界面工作目录 / 程序目录 / 当前目录 > 系统 `PATH`（遍历 PATH 中各目录查找 `audiocpp_server(.exe)` / `audio.cpp server` 可执行文件）。

模型目录与参考音频目录是相互独立、可在界面直接输入或通过「更换目录...」配置的两个路径项，且独立于上述后端运行目录设置：

- `AUDIOCPP_MODELS_DIR`：模型（GGUF）存放目录，优先级最高；否则使用界面保存目录，再否则自动扫描工作目录、程序目录、当前目录、后端目录，未发现时默认使用工作目录下的 `models/`。
- `AUDIOCPP_VOICE_DIR`（别名 `AUDIOCPP_REFERENCE_DIR`）：参考音频（.wav 与 `prompt_text`）目录，优先级最高；否则使用界面保存目录，再否则自动扫描常见音色目录，未发现时默认使用工作目录下的 `voice-library/`。
- 界面顶部「工作目录」可以是任意目录，不要求包含 `audio.cpp` 或 `audiocpp_server.exe`；模型与参考音频管理在后端目录无效时也可独立使用，仅启动服务需要检测到 `audiocpp_server.exe`（来自环境变量、工作目录或程序目录）。
- 模型页与参考音色页均提供「自动扫描」按钮：模型页支持递归发现模型包；参考音色页自动扫描候选音频文件并弹出勾选对话框，用户可选择要复制（或经 `ffmpeg` 转码）添加到程序 `voice-library/` 目录的文件；audio.cpp 后端要求所选参考音频目录根目录下直接包含 `.wav` 文件（仅发现嵌套音频时会在日志中输出配置警告）。
- 桌面端生成的 `server.json` 写入 `%LOCALAPPDATA%\AudioCppDesktop\`，不再写入 `audio.cpp` 运行根目录，因此 `AUDIOCPP_ROOT` 可以安全指向只读或共享的系统安装目录。

PowerShell 示例：

```powershell
$env:AUDIOCPP_ROOT = "D:\audio.cpp"
$env:AUDIOCPP_MODELS_DIR = "E:\models"
$env:AUDIOCPP_VOICE_DIR = "E:\voice-library"
.\AudioCpp-Desktop.exe
```

## MP3 格式支持与接口约定

桌面端与 API 共用 `Services/MediaConverter.cs` 的同一套 ffmpeg 参数与错误语义，`Services/Mp3Inspector.cs` 负责无第三方依赖的 MP3 帧头与 ID3 标签解析，保证两端输出行为一致。当前 `audio.cpp` 核心仅原生输出 WAV，MP3 由桌面端公共端口网关在转发层完成转码，因此客户端无需更换后端程序。

### 功能范围划分

| 能力 | API 端（公共 HTTP 入口） | 桌面端 |
| --- | --- | --- |
| 文件读取 | 不读取本地音频文件；接收 JSON 请求体，参考音频仍按后端契约使用 WAV 或 Base64 WAV | 读取本地 `.mp3` 参考音频，用于导入、自动扫描与转码 |
| 解码 | 不将 MP3 作为语音输入解码（`voice_ref` 不接受 MP3） | 导入或扫描 MP3 时调用 ffmpeg 解码并转码为 24 kHz 单声道 PCM16 WAV |
| 转码 | 非流式 `POST /v1/audio/speech` 且 `response_format="mp3"` 时，将后端返回的 WAV 转为 MP3；WAV 及其他请求原样透传 | 快捷试听可选 WAV / MP3，并统一请求公共 API（与外部客户端走完全相同的网关与转码器）；参考音频导入 MP3 → WAV 共用同一转换器 |
| 播放 | 不涉及播放 | 快捷试听 WAV 使用 `SoundPlayer`，MP3 先经 ffmpeg 解码为内存 WAV 再由 `SoundPlayer`（WinMM）播放，不依赖 WMP10 或 Windows 媒体组件；参考音色库仍以 WAV 预览 |
| 元数据解析 | 编码后校验 MP3 帧头并在日志输出版本、码率、采样率、声道与时长摘要 | 解析 MP3 帧头与 ID3v2 标题/歌手/专辑标签，试听/保存时在日志显示摘要 |
| 输出与保存 | 成功时返回 `audio/mpeg` 字节流，附 `X-Audio-Format: mp3` | 「保存音频」按当前格式将最近一次合成字节原样保存为 `.wav` 或 `.mp3` |

### API 接口约定

- 端点：`POST /v1/audio/speech`，`Content-Type: application/json; charset=utf-8`，需要 `Content-Length`（上限 8 MiB）。
- `response_format` 支持 `"wav"`（默认）与非流式 `"mp3"`（大小写不敏感、忽略首尾空白）；流式 `pcm` / `wav` 请求保持后端原生透传行为。
- 流式请求（`stream: true` 或携带 `stream_format`）不允许 `response_format="mp3"`，返回 400 与 `mp3_streaming_unsupported`。
- MP3 成功响应：`HTTP 200`、`Content-Type: audio/mpeg`、`Content-Length`、`Connection: close`、`X-Audio-Format: mp3`，并保留后端的 CORS 等非冲突响应头。
- 固定编码规格：`MPEG-2 Layer III`、`24 kHz`、单声道、`128 kbps CBR`、`ID3v2.3` 标签（`libmp3lame` 编码）。
- 错误响应统一为 OpenAI 结构：`{"error":{"message":"...","type":"invalid_request_error|server_error","param":null|"response_format","code":"..."}}`：

| HTTP 状态 | `code` | 含义 |
| --- | --- | --- |
| 400 | `invalid_request_body` | 缺少 `Content-Length` 或使用 chunked 请求体 |
| 400 | `mp3_streaming_unsupported` | 流式请求请求 MP3 输出 |
| 408 | `request_timeout` | 读取请求体超时（30 s） |
| 413 | `request_too_large` | 请求体超过 8 MiB |
| 500 | `mp3_encoding_failed` | ffmpeg 转码失败、超时或输出未通过 MP3 格式校验 |
| 502 | `mp3_upstream_error` / `mp3_upstream_invalid_response` | 读取后端响应失败或后端未返回 WAV |
| 504 | `generation_timeout` | 非流式语音生成超过按同模型近期输入 token 与 RTF 预测的超时阈值：网关中止请求，并自动重启服务、重新加载触发超时的模型后执行一次自动测试 |
| 503 | `mp3_encoder_unavailable` | 未找到 `ffmpeg.exe` 或其缺少 `libmp3lame` 编码器 |

后端业务错误（如 `unknown model id`、模型加载失败）会原样透传，不改变其状态码与错误体。桌面端转码异常使用相同的错误类别（`MediaErrorKind`），界面与日志显示本地化错误提示。

### 兼容性与性能要求

- 输出兼容性：MPEG-2 Layer III、24 kHz、单声道、128 kbps CBR、ID3v2.3；标准播放器、浏览器、移动端与常见 OpenAI 客户端均可直接播放或保存。
- 输入解码兼容性（由 ffmpeg `libavcodec` 提供）：MPEG-1 / MPEG-2 / MPEG-2.5 Layer III；采样率 8 / 11.025 / 12 / 16 / 22.05 / 24 / 32 / 44.1 / 48 kHz；码率 8–320 kbps（MPEG-1 32–320 kbps，MPEG-2/2.5 8–160 kbps）；CBR 与 VBR（Xing/Info/VBRI）；单声道/立体声；ID3v1 与 ID3v2.2/2.3/2.4 标签帧；导入统一转码为 24 kHz 单声道 PCM16 WAV。
- 运行依赖：需要 `ffmpeg.exe`（含 `libmp3lame`），查找顺序为程序目录 → 程序目录 `bin/` → 指定运行目录 → 系统 `PATH`。缺少 ffmpeg 时 API 返回 503 错误，WAV 功能与参考音频 WAV 管理仍完全可用；桌面端 MP3 播放同样通过 ffmpeg 解码后由 `SoundPlayer` 播放，不依赖 WMP10、WPF `MediaPlayer` 或 Windows Media Feature Pack，在精简系统上也可正常播放。
- 性能约束：API 每条 MP3 请求通过 `ffmpeg` 标准输入/输出管道转码，不产生持久临时文件；使用并发闸门（`min(CPU 核数, 4)`）限制同时运行的 ffmpeg 进程，超出时排队等待；默认超时 5 分钟。典型数秒语音的转码开销约为几十到数百毫秒，日志 `[MP3]` 会记录 WAV/MP3 字节数、耗时与解析摘要。请求体限制 8 MiB，后端响应体限制 256 MiB 以免占用过多内存。

### 测试与验证方式

1. 编译检查：执行 `dotnet build -c Release`，确认 0 警告 0 错误。
2. API 成功路径：启动服务后在 PowerShell 用 UTF-8 字节发送含中文的 MP3 请求（避免 Windows PowerShell 默认编码导致乱码）：

```powershell
$json = '{"model":"breeze-tts","input":"你好，欢迎使用语音合成服务。","voice":"default","response_format":"mp3"}'
$body = [System.Text.Encoding]::UTF8.GetBytes($json)
$resp = Invoke-WebRequest -Uri "http://127.0.0.1:18080/v1/audio/speech" -Method Post `
  -Body $body -ContentType "application/json; charset=utf-8" -OutFile "$env:TEMP\test.mp3" -PassThru
$resp.StatusCode; $resp.Headers["Content-Type"]
ffprobe -v error -show_entries format=format_name,duration,bit_rate:stream=codec_name,sample_rate,channels "your-output.mp3"
```

期望结果：`200`、`audio/mpeg`、`ffprobe` 显示 `mp3`、`24000 Hz`、单声道、`128000` bit/s，文件头以 `ID3` 开头；日志出现 `[MP3] ... -> audio/mpeg ... MPEG-2 Layer III, 128 kbps, 24000 Hz, mono`。
3. API 错误契约：加 `"stream": true` 与 `"response_format": "mp3"` 应返回 400 与 `mp3_streaming_unsupported`；使用不存在的模型 ID 应透传后端 400 `unknown model id`；临时移走 `ffmpeg.exe` 后请求 MP3 应返回 503 与 `mp3_encoder_unavailable`，而 WAV 请求仍成功。
4. 桌面端：快捷试听切换 WAV / MP3，确认 MP3 可播放、RTF/日志摘要正确、点击「保存音频」后文件可被播放器与 `ffprobe` 正常识别；导入一个 MP3 参考音频，确认 `voice-library/` 生成 24 kHz 单声道 PCM16 `.wav` 且自动扫描勾选对话框可正常使用。
5. 回归检查：WAV 请求 / 桌面端试听、`/v1/models`、流式请求透传、IPv4 与 IPv6 连接在本网关改动后保持原有行为。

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
