# 第三方组件

Video2Subtitle 以 [GPL-3.0](LICENSE) 发布。下面列出随程序分发或改编使用的第三方组件及其许可证。

## 随程序分发

| 组件 | 用途 | 许可证 |
|---|---|---|
| [Silero VAD](https://github.com/snakers4/silero-vad) 模型（`silero_vad.onnx`） | 语音活动检测 | MIT，全文见 `src/Video2Subtitle.Core/Assets/silero_vad.LICENSE.txt` |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime)（Microsoft.ML.OnnxRuntime） | 运行 VAD 模型 | MIT |
| [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) | WinUI 3 界面 | MIT |
| [.NET](https://github.com/dotnet/runtime) 运行时 | 自包含发布时随程序分发 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM 基础设施 | MIT |
| [Microsoft.Extensions.DependencyInjection](https://github.com/dotnet/runtime) | 依赖注入 | MIT |
| [System.CommandLine](https://github.com/dotnet/command-line-api) | 命令行解析 | MIT |
| [Google.Apis.Auth](https://github.com/googleapis/google-api-dotnet-client) | Vertex AI 服务账号认证 | Apache-2.0 |

## 改编自其他项目

| 内容 | 来源 | 许可证 |
|---|---|---|
| ASS 字幕样式预设（`src/Video2Subtitle.Core/Export/Presets/`） | [VideoCaptioner](https://github.com/WEIFENG2333/VideoCaptioner) | GPL-3.0 |
| 安装器的简体中文界面文字（`installer/Languages/ChineseSimplified.isl`） | [Inno Setup](https://jrsoftware.org/isinfo.php) 非官方翻译，维护者 Zhenghan Yang（[项目](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)） | Inno Setup License |

安装器由 [Inno Setup](https://jrsoftware.org/isinfo.php) 生成，安装和卸载程序本身含有 Inno Setup 的代码（Inno Setup License）。

## 运行时调用、不随程序分发

下面这些程序由用户自行安装，Video2Subtitle 只在运行时调用它们：

| 程序 | 用途 | 许可证 |
|---|---|---|
| [FFmpeg](https://ffmpeg.org/) | 读取视频信息、抽取音频 | LGPL-2.1+ 或 GPL-2.0+，取决于构建方式 |
| [mpv](https://mpv.io/) / libmpv | 预览播放 | GPL-2.0+ 或 LGPL-2.1+，取决于构建方式 |
| [mpv.net](https://github.com/mpvnet-player/mpv.net) | 预览播放，提供 libmpv | GPL-2.0 |

测试项目另外使用了 xUnit（Apache-2.0）和 Microsoft.NET.Test.Sdk（MIT），它们不随程序分发。
