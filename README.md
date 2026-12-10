<div align="center">

<img src="src/Video2Subtitle.App/Assets/AppIcon.png" width="96" alt="">

# Video2Subtitle

把生肉视频做成双语字幕的 Windows 桌面应用

云端语音识别 → 智能断句 → 大模型翻译 → 逐条校对 → 导出 ASS / SRT

简体中文 | [English](README.en.md)

<br>

<img src="docs/images/editor.png" alt="校对页：上方是全片和局部波形时间轴，左边是字幕表格，右边是内嵌播放器和当前字幕的详情">

<sub>校对页，一集动画的实际处理结果。上方波形可以拖动字幕起止，右侧播放器实时显示双语字幕。红点标出待处理的条目，选中的这条是翻译时模型发现的识别错误：「櫻井」应为「差ぐらい」。</sub>

</div>

<br>

主要用来给日语动画电影做中文字幕，也能处理英语和中文讲座。

- **识别**：用 MAI-Transcribe-2.5，每个词都带时间戳。
- **翻译**：先通读全片，整理出角色和术语，再动手翻译。
- **校对**：在校对页里一边看画面一边改。

*A Windows (WinUI 3) app that turns raw video into bilingual subtitles: cloud speech recognition with word-level timestamps, LLM-assisted line splitting, context-aware translation into Chinese, an editor with an embedded mpv player, and ASS/SRT export. The interface is available in Chinese and English. The command-line tool `v2s` also runs on Linux and macOS.*

## 功能

- **时间轴准**
  - 通过 OpenRouter 调用 MAI-Transcribe-2.5，拿到每个词的起止时间。
  - 长视频在静音处切成约 5 分钟的块，并行识别。
  - 块与块的交界处不重复、不遗漏。
- **断句像字幕组**
  - 先按停顿和句末标点预切。
  - 再让大模型插入断点：只插断点、不改一个字，程序逐字核对。
  - 最后用规则兜住长度和时长。
  - 起止时间按语音边界、最短和最长显示时间、最小间隔自动规整。
- **翻译懂上下文**
  - 先通读全片，生成剧情概要、角色译名和术语表。这些都可以在术语页修改。
  - 再按顺序分批翻译，每批都带上已经译好的前文。
  - 人名、称呼和口吻前后一致。
- **校对省事**
  - 在表格里直接改原文、译文和时间。
  - 在波形上直接拖动字幕的起止时间，会自动吸附到词边界、人声起止和相邻字幕。
  - 合并、拆分、删除都能撤销。
  - 过长、读速太快、疑似识别错误的条目会被标出来，按 F8 逐个跳转。
  - 不满意的几条可以单独重译，还能附一句说明。
- **边看边改**
  - 装了 [mpv.net](https://github.com/mpvnet-player/mpv.net)，校对页里就能直接播放。
  - 点一条字幕就跳到对应位置；改完字幕，画面马上刷新。
  - 也可以开外部 mpv 窗口全屏看。
- **模型自己选**
  - 断句、全片分析、翻译三个用途各选各的服务商和模型。
  - 支持 OpenRouter、Gemini AI Studio、Vertex AI，以及任意 OpenAI 兼容端点：DeepSeek、硅基流动、百炼、Moonshot，或者本地的 Ollama、LM Studio。
- **省钱，可续跑**
  - 每一步都有缓存，中断后从断点继续；改了设置只重跑受影响的部分。
  - 支持 Gemini 的 Flex 档位和 Vertex 批量翻译，都是半价。
  - 可以给每次运行设费用上限，界面上随时能看到已经花了多少。
- **中英文界面**：默认跟随系统语言，也可以在设置里切换。界面语言不影响字幕的源语言和目标语言。
- **代理**：默认跟随系统代理，也可以在设置里指定 HTTP 或 SOCKS5 代理（由代理解析域名）。
- **命令行**：`v2s` 和界面共用同一套核心，适合批量处理和排查问题。另有 Linux 和 macOS 版。

| 项目页 | 术语页 |
|---|---|
| ![项目页](docs/images/project.png) | ![术语页](docs/images/bible.png) |

## 需要准备

| 项目 | 说明 |
|---|---|
| 系统 | App：Windows 10 1809 或更新版本，x64。命令行 `v2s` 另有 Linux（x64、arm64）和 macOS（Apple 芯片）版 |
| ffmpeg | 需要 `ffmpeg` 和 `ffprobe`，放进 PATH，或者在设置里指定路径 |
| OpenRouter 密钥 | 语音识别必须用它 |
| 大模型 | 默认用 OpenRouter，和识别共用一个密钥。也可以换成任意 OpenAI 兼容端点、Gemini AI Studio 或 Vertex AI |
| mpv.net（可选，仅 Windows） | 内嵌预览要用它自带的 `libmpv-2.dll`。不装也行：可以用外部 mpv 窗口预览，或者不预览 |
| 字体（可选） | 界面推荐装 [MiSans](https://hyperos.mi.com/font/) 和 [Noto Sans JP](https://fonts.google.com/noto/specimen/Noto+Sans+JP)（日文原文用），选静态版，不要文件名带 `VF`、`VariableFont` 的可变字体。没装时用 Windows 自带的微软雅黑和 Yu Gothic。导出字幕的推荐字体见[使用指南](docs/usage.md)「字幕样式」 |

各项服务怎么配置、大概花多少钱，见[服务、密钥与费用](docs/services.md)。

## 安装

从 Releases 页面下载以下任意一种：

- **安装器** `Video2Subtitle-<版本>-win-x64-setup.exe`：可以选「为所有用户安装」（需要管理员权限，装到 Program Files），或「仅为我安装」（不需要管理员权限）。
- **便携版** `Video2Subtitle-<版本>-win-x64.7z`：解压后运行 `Video2Subtitle.App.exe`。Windows 11 可以直接解压，Windows 10 需要 [7-Zip](https://www.7-zip.org/)。

说明：
- 两者都是自包含版本，不用另装 .NET。命令行 `v2s.exe` 在同一个目录里。
- 程序没有代码签名，第一次运行时 Windows 可能提示「Windows 已保护你的电脑」。点「更多信息」→「仍要运行」即可。
- 设置和项目数据存放在 `%LOCALAPPDATA%\Video2Subtitle`，卸载时不会删除。

**Linux 和 macOS（只有命令行）**：下载 `v2s-<版本>-linux-x64.tar.gz`、`v2s-<版本>-linux-arm64.tar.gz` 或 `v2s-<版本>-osx-arm64.tar.gz`，解压后运行其中的 `v2s`：

```sh
tar -xzf v2s-<版本>-linux-x64.tar.gz
./v2s-<版本>-linux-x64/v2s doctor
```

- 同样是自包含版本，不用另装 .NET。想在任意目录直接用 `v2s`，把解压出的目录加进 PATH，或者在 PATH 里的目录建一个指向它的符号链接。
- Linux 需要系统的 ICU 库（`libicu`），大多数发行版默认就有。
- macOS 只支持 Apple 芯片，不支持 Intel 芯片的 Mac。程序没有经过苹果公证，用浏览器下载时，第一次运行可能提示无法验证开发者。先执行 `xattr -dr com.apple.quarantine v2s-<版本>-osx-arm64` 再运行。
- 没有图形界面。默认设置下只要设好环境变量 `OR_API`、装好 ffmpeg 就能用；换模型、设置文件的位置等见[命令行](docs/cli.md)。

想自己构建，见[开发指南](docs/development.md)。

## 快速上手

1. **设置 OpenRouter 密钥**，两种方式任选：
   - 在系统环境变量里加 `OR_API`；
   - 打开「设置 → 语音识别」粘贴密钥。密钥用当前 Windows 账户加密后保存。
2. **选择大模型（可跳过）**：默认全部走 OpenRouter，翻译和分析用 `google/gemini-4-argon`，断句用便宜的 `google/gemini-3.5-flash-lite`。想换成别的服务，到「设置 → 大模型」里给每个用途分别选，比如翻译用 DeepSeek，断句用本地 Ollama。
3. **开始处理**：把视频拖进项目页，确认音轨、语言和场景，点「开始处理」。
4. **校对并导出**：处理完以后到校对页逐条检查，然后导出。字幕默认和视频同名，放在视频旁边，播放器会自动加载。

各页面的完整说明见[使用指南](docs/usage.md)。

## 文档

- [使用指南](docs/usage.md)：各页面的功能、快捷键、导出选项和预览播放器
- [服务、密钥与费用](docs/services.md)：语音识别和大模型的配置、批量和 Flex、费用控制
- [命令行](docs/cli.md)：`v2s` 的各个子命令
- [开发指南](docs/development.md)：构建、测试、代码结构和流水线设计

## 致谢

- [VideoCaptioner](https://github.com/WEIFENG2333/VideoCaptioner)（GPL-3.0）：本项目的前身思路来源，ASS 字幕样式预设取自这个项目。
- [Silero VAD](https://github.com/snakers4/silero-vad)（MIT）：语音活动检测模型。
- [mpv](https://mpv.io/) 和 [mpv.net](https://github.com/mpvnet-player/mpv.net)：预览播放。
- 第三方组件的许可证见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 许可证

[GPL-3.0](LICENSE)
