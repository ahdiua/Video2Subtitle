# 开发指南

## 环境

- Windows 10 或 11。只改核心和命令行时，也可以在 Linux 上构建和测试，见下文（macOS 理论上也行，没验证过）。
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)。`global.json` 选择已安装的最新 11.0 正式版 SDK，最低为 11.0.100。App、命令行和测试均使用 .NET 11。
- PATH 里有 `ffmpeg` 和 `ffprobe`。部分测试会用 ffmpeg 合成音频。
- PATH 里有 `pwsh`（PowerShell 7）。打包脚本和部分进程测试要用它。
- 可选：Visual Studio，装「WinUI 应用程序开发」工作负载，用来调试 XAML。命令行构建不需要它。

## 构建和测试

```powershell
dotnet build Video2Subtitle.slnx -c Debug -p:Platform=x64
dotnet test Video2Subtitle.slnx -p:Platform=x64
```

- App 的调试版在 `src/Video2Subtitle.App/bin/unpackaged/Debug/net11.0-windows10.0.26100.0/win-x64/`。这是 unpackaged、自包含的程序，不需要安装 MSIX。
- 单独发布 App 用 `dotnet publish src/Video2Subtitle.App -c Release -p:Platform=x64`，发布配置在 `src/Video2Subtitle.App/Properties/PublishProfiles/`。
- 项目使用中央包管理（`Directory.Packages.props`），所有包的版本都固定写死。
- App 引用了微软的 WinUI 分析器（`Microsoft.Windows.SDK.BuildTools.WinUIAnalyzer`），构建时会报 `WUIxxxx` 警告，提交前保持 0 警告。绑定的是不会变的数据（只读属性、record、不会被替换的集合）时，显式写 `Mode=OneTime`。

**在 Linux 和 macOS 上**
- App 只能在 Windows 上构建。核心和命令行能在 Linux 上构建（macOS 未验证），只跑测试项目：

  ```sh
  dotnet test tests/Video2Subtitle.Core.Tests
  ```

- 只在 Windows 上成立的测试（DPAPI、DirectWrite 字体、内嵌播放器、Windows 路径写法等）会自动跳过。
- 核心里和平台有关的地方：
  - 断句的日文分词调系统 ICU：Windows 用 `System32\icu.dll`，macOS 用 `libicucore`，Linux 用发行版的 `libicuuc.so.<版本>`（导出名带版本后缀）。
  - 导出 ASS 时查本机字体：Windows 用 DirectWrite，Linux 用 `fc-list`。
  - 项目锁和 `llm.jsonl` 的并发写入：Unix 上 .NET 的 `FileShare` 只是 flock 模拟，`FileMode.Append` 也不是原子追加，统一走 `Serialization/FileLock`。

**打包发布**
- Windows：`.\scripts\Build-Release.ps1 -Version 1.2.3` 在 `artifacts/` 里生成三个文件：
  - 7z 便携版；
  - Inno Setup 安装器；
  - `SHA256SUMS.txt`。
- 这个脚本会把 App 和 `v2s` 命令行以自包含方式发布到同一个目录，并删掉运行时用不到的 `.lib`。
- 需要 [7-Zip](https://www.7-zip.org/) 和 [Inno Setup 6](https://jrsoftware.org/isinfo.php)，可以用 `winget install JRSoftware.InnoSetup --scope user` 安装。
- 安装器脚本是 `installer/Video2Subtitle.iss`：
  - 安装时可选「为所有用户」或「仅为我」。
  - `AppId` 决定升级和卸载认的是哪个程序，发布后不要再改。
  - 简体中文界面文字来自 Inno Setup 的非官方翻译，放在 `installer/Languages/`。
- Linux 和 macOS 版只有命令行：`./scripts/Build-Cli.ps1 -Runtime linux-x64 -Version 1.2.3` 在 `artifacts/` 里生成 `v2s-<版本>-<运行时>.tar.gz`。
  - 运行时可选 `linux-x64`、`linux-arm64`、`osx-arm64`。ONNX Runtime 没有 Intel Mac 的原生库，所以没有 `osx-x64`。
  - 要在 Linux 或 macOS 上运行：在 Windows 上打的 tar 包里 `v2s` 没有可执行权限；macOS 版的启动器只有在 macOS 上发布才会签名，否则 Apple 芯片拒绝运行。
  - 这几个运行时发布时会裁剪（`Video2Subtitle.Cli.csproj`，`TrimMode=partial`）：只裁声明了可裁剪的程序集（主要是 .NET 运行时本身），本项目和其余第三方库原样保留，压缩包约小一半。Vertex 认证用的 Google.Apis 和 Newtonsoft.Json 靠反射，另外显式保留。Windows 版命令行和 App 发布在同一目录、共用运行时，不裁剪。
  - 裁剪后 `System.Text.Json` 不能再走反射，序列化一律用源生成的 `V2sJsonContext`。Core 和命令行开了裁剪分析器，`src/Trimming.globalconfig` 把它报的问题（`IL2026` 等）设成错误，平时构建就会失败。
  - 测试项目跑的是未裁剪的代码，所以打好的包要另外检查：`./scripts/Test-CliPackage.ps1 -Package <解压出的目录> -Version 1.2.3`。它在临时 HOME 里跑帮助、读手写设置、`probe`、费用上限为 0 的 `run`（抽音和 VAD），再用现生成的假服务账号和本机假令牌服务核对 Vertex 的凭据读取和 JWT 签名。不发付费请求，需要 ffmpeg。
- **macOS 自己编译**：核心按 macOS 做了适配（系统 ICU 用 `libicucore`，文件锁按 macOS 的错误码），但没有在 Mac 上验证过，Releases 里也不提供。在 Apple 芯片的 Mac 上：
  1. 装 [.NET 11 SDK](https://dotnet.microsoft.com/download)、PowerShell 和 ffmpeg，例如 `brew install powershell ffmpeg`。
  2. 先跑一遍测试：`dotnet test tests/Video2Subtitle.Core.Tests`。
  3. 打包：`pwsh ./scripts/Build-Cli.ps1 -Runtime osx-arm64`，解压 `artifacts/` 里的 tar.gz 使用；或者不打包，直接 `dotnet publish src/Video2Subtitle.Cli -c Release -r osx-arm64 --self-contained -o <目录>`。
  4. 遇到问题欢迎提 issue。
- 推送 `v1.2.3` 格式的标签时，`.github/workflows/release.yml` 会：
  - 在 Windows 上跑全部测试，打 7z 便携版和安装器；
  - 同时在 x64 和 arm64 的 Linux 机器上各跑一遍核心和命令行的测试，打本架构的命令行包，并用 `Test-CliPackage.ps1` 检查；
  - 全部成功后，统一计算 `SHA256SUMS.txt` 并发布 Release。版本号带 `-` 的会标成预发布。
  - Release 说明由 `scripts/New-ReleaseNotes.ps1` 生成：先列出上一个 `v*` 标签以来的提交（标题含「修复」「修正」的归为问题修复，以「文档」「README」开头的归为文档，其余归为更新内容），末尾是对比链接；再接 `.github/release-notes.md` 里的中英文下载表格，`{version}`、`{tag}`、`{repo}` 会换成实际值。发布前可以在本地对已有标签预览，例如 `./scripts/New-ReleaseNotes.ps1 -Tag v0.7.2`。提交标题就是变更列表，写清楚改了什么。改了发布的文件或平台，记得同步改模板。
- 在 Actions 页面手动运行这个工作流，只打包并上传各平台的构建产物（保留 3 天），不创建 Release。无论选分支还是标签，都按输入的版本号构建；只有推送标签才会发布。
- 目前没有代码签名。

**付费的实测**
- 需要调用真实 API 的测试标记为 `[Trait("Category", "Live")]`，默认跳过。
- 设置 `V2S_LIVE=1`，并准备好对应的凭据，这些测试才会运行。它们会产生费用。
- 凭据都从环境变量读取：`OR_API`、`GEMINI_API_KEY`，以及指向服务账号 JSON 的 `GOOGLE_APPLICATION_CREDENTIALS`。

## 解决方案结构

```text
src/
  Video2Subtitle.Core/      业务逻辑，不依赖 UI（net11.0）
  Video2Subtitle.Cli/       命令行 v2s（net11.0）
  Video2Subtitle.App/       WinUI 3 桌面应用（Windows App SDK）
tests/
  Video2Subtitle.Core.Tests/  xUnit 测试，含真实 API 响应夹具
scripts/dev/                界面自查用的 PowerShell 脚本
```

App 和 CLI 都只是外壳，流水线、编辑、导出等逻辑都在 Core 里，所以两边的行为一致。

## 流水线

`PipelineRunner` 依次执行七个阶段。

| 阶段 | 主要代码 | 产物 |
|---|---|---|
| Extract 抽音 | `Media/AudioExtractor` | `audio.flac`（16 kHz 单声道） |
| Vad 人声检测 | `Audio/SileroVad` | `vad.json` |
| Transcribe 转写 | `Audio/ChunkPlanner`、`Asr/OpenRouterTranscriber`、`Asr/ChunkMerger` | `stt/`、`tokens.json` |
| Segment 断句 | `Segmentation/*` | `cues.json` |
| Analyze 全片分析 | `Translation/FilmAnalyzer` | `bible.json` |
| Translate 翻译 | `Translation/Translator` | `cues.json`（填入译文） |
| Export 导出 | `Export/AssWriter`、`Export/SrtWriter` | 视频旁的 `.ass` / `.srt` |

**续跑与缓存**
- 每个阶段在 `project.json` 里记录输入指纹（哈希）。指纹没变就跳过这个阶段。
- STT 每块的响应、翻译的每一批都单独缓存。中断后只补做没完成的部分。
- 同一个项目同时只允许一次运行，由 `.pipeline.lock` 保证。

**转写**
- 在静音处把音频切成约 5 分钟的块，两侧各多送 2 秒音频，并行请求。剩余部分不超过目标加 1 分钟（目标的五分之一，最多 1 分钟）时整段作为最后一块；否则切点至少给最后留出这么长，避免几秒的碎块。
- 一块连同两侧余量都没有 VAD 人声时不请求，按空结果合并，并在 `stt.jsonl` 记一行「无人声」。全片都没有人声时不信任 VAD，照常发送。
- 整块没有人声时，MAI-Transcribe 返回空 `text` 且省略 `words`，解析按空词表处理；`text` 不为空却没有词时仍视为格式错误。
- 合并时，每个词只归属于它起点所在的块，所以交界处不会重复或遗漏。
- 中文、日文的识别结果里，每个字的结束时间往往固定为起点加 80 ms，并不可信。检测到这种情况时，结束时间记为未知，之后由断句阶段结合人声区间推断。

**断句**
1. `PreSplitter`：在长停顿、说话人变化、句末标点加停顿处强制切开。
2. `LlmSplitter`：让大模型在每组台词里插入断点。返回结果去掉断点后必须与原文逐字相同，否则这一组改用规则。
3. `DpSplitter`：用动态规划在候选切点里选代价最小的切法，保证长度和时长的硬上限。
4. `TimingPolisher`：规整起止时间，包括提前量、最短和最长显示、最小间隔，以及间隔很小时延长到下一条之前。

**翻译**
- 先由 `FilmAnalyzer` 通读全片，生成概要、角色和术语。
- `Translator` 把全片分成 4 段并发翻译，段内每批 25 条串行。
- 每批都带上前 6 条的原文和已译中文、后 4 条原文作为只读上下文。
- 输出用 JSON Schema 约束，逐条按 id 对应。id 不全、重复或为空时重试，最后单独补译缺的条目。

## 代码约定

- **时间**：内部统一用整数毫秒（`long`），只在导出时量化。
- **异步**：异步方法全链路传 `CancellationToken`，放在最后一个参数。
- **外部进程**：ffmpeg、mpv 等外部进程统一走 `ProcessRunner`。参数用 `ArgumentList` 传，stdout 和 stderr 异步读完，取消时结束整个进程树。
- **JSON**：用 System.Text.Json 源生成（`V2sJsonContext`）。项目文件用 `AtomicJson` 原子写入。
- **HTTP**：`HttpClient` 复用。Vertex、AI Studio、OpenRouter 和 OpenAI 兼容端点都直接用 HTTP 调用，不依赖各家的 SDK；服务账号认证用 Google.Apis.Auth。OpenRouter 和兼容端点共用 `Llm/ChatCompletionsClient` 的请求体和用量解析。
  - **代理**：App 和联网的 CLI 命令启动时调用 `NetworkProxy.Install`，把它设为 `HttpClient.DefaultProxy`。它每次请求时读取当前设置，所以新建的 handler 要保持 `UseProxy = true`、`Proxy = null`，不要自带代理。
  - SocketsHttpHandler 会吞掉 `IWebProxy` 抛出的异常并改为直连，所以 `NetworkProxy` 从不抛异常；配置无效时返回一个不支持的代理协议，让请求失败。
  - 测试里不要修改全局的 `DefaultProxy`，直接把 `NetworkProxy` 传给 handler，用环回 `TcpListener` 检查 SOCKS5 握手和 HTTP CONNECT。
- **密钥**：
  - 只从环境变量、设置里的 `env:` 引用或 DPAPI 密文读取。
  - 不要写进代码、日志、测试夹具或提交内容。
  - 日志中的请求和错误信息由 `Diagnostics/HttpDiagnostics` 脱敏。
- **文案**：标识符用英文，注释用中文、保持简洁。
- **界面文字**：显示到界面上的文字都有中英两份资源。
  - App：`src/Video2Subtitle.App/Strings/zh-CN/Resources.resw` 和 `en-US/Resources.resw`。XAML 用 `x:Uid`，C# 用 `AppText.Get`、`AppText.Format`。
  - Core：`Localization/Messages.resx`（中文）和 `Messages.en.resx`，代码里用强类型的 `Messages.Xxx`。
  - 新增文字两份都要加。`LocalizationTests` 会核对键和占位符是否一致，并扫描 XAML 和 App 代码里有没有写死的中文。
  - 程序逻辑不要比较显示文字，用枚举或错误类型。
  - 发给模型的提示词和字幕内容不翻译。
  - 命令行固定中文。
- **测试**：Core 的每个功能都要有 xUnit 测试。保存真实 API 响应作夹具前，确认里面没有密钥。
- **仓库**：代码、文档和夹具里不要写本机路径，也不要放大段影视台词。

## App 的结构

- **MVVM**：使用 CommunityToolkit.Mvvm。四个页面（项目、校对、术语、设置）的 ViewModel 都是单例，页面切换时状态保留。
- **服务**：Core 的 `Workspace/ProjectSession` 和 `PipelineHost` 管理当前项目和正在进行的运行；`Editing/EditorStore` 和 `EditorAutosave` 负责字幕的读写和自动保存。
- **播放器**：
  - `Players/` 里有两种实现，都实现 `IPreviewPlayer`：
    - `EmbeddedMpvPlayer`：通过 `LibMpv` 加载 libmpv，在专用线程里驱动，画面渲染到 App 窗口的 Win32 子窗口里（`Services/VideoSurface`、`Controls/VideoHost`）。
    - `MpvController`：启动外部的 mpv 或 mpv.net，通过命名管道 IPC 控制。
  - 预览字幕由 `PreviewSubtitles` 用导出时的同一套参数渲染。
- **弹层与视频**：内嵌视频是一个原生子窗口，会盖住 XAML 内容。因此提示框和弹层如果与画面重叠，`VideoHost` 会暂时隐藏画面。靠近画面的控件，要把提示框放在远离画面的一侧。

## 订阅 CLI 检查

`./scripts/dev/Measure-TranslationCli.ps1` 默认只验证自编样本、配置和用量统计。显式指定 `-Live -Case codex-base,codex-system` 或 `-Live -Case agy-base,agy-finish` 才会发送真实请求，消耗账号额度。每组只发一批，结果保存在本地 `artifacts/translation-cli/`。比较时同时检查 `native`、`checks.ids`、术语和纠错，进程退出成功不代表译文可用。

非 Windows 发布包检查使用临时模拟程序，覆盖 Codex 的双向 stdio 模型目录、严格 JSON 输出和 agy 的翻译 agent，不调用真实模型。

## 界面自查脚本

`scripts/dev/` 里的脚本用来在不碰鼠标键盘的情况下检查界面：

| 脚本 | 作用 |
|---|---|
| `Shoot-App.ps1` | 构建并按指定主题、界面语言、样例数据、页面启动 App，可在截图前执行操作（`-Steps`），截图后关闭 |
| `Capture-Window.ps1` | 用 PrintWindow 截取指定进程的窗口，窗口被遮挡也能截到 |
| `Invoke-AppUi.ps1` | 通过 UI Automation 列出、点击控件，填写文本，选择表格行 |
| `Invoke-AppButton.ps1` | 按名字点击按钮 |
| `Test-EditorReviewDisplay.ps1` | Windows 上先构建 Debug x64，再运行此脚本。在临时目录中使用 App 的运行时和资源检查时间码、分析模型、仅原文筛选、F8、Codex 路由及思考强度切换，无需打开窗口 |
| `Build-AppIcon.ps1` | 生成应用图标 |

App 启动时会读取这些开发用的环境变量：

| 变量 | 作用 |
|---|---|
| `V2S_DEMO` | `sample` 载入内置样例数据，不读写任何项目；`empty` 显示空状态；`batch` 在设置页预选批量翻译 |
| `V2S_OPEN` | 启动后直接打开这个视频 |
| `V2S_PAGE` | 初始页面：`editor`、`bible` 或 `settings` |
| `V2S_THEME` | `Light` 或 `Dark` |
| `V2S_LANG` | 界面语言：`zh-CN` 或 `en-US`，优先于设置 |
| `V2S_SECTION` | 设置页初始滚动到第几个分区 |

用真实项目做实测时，建议把 `LOCALAPPDATA` 指向一个临时目录，并复制一份项目过去，避免改动正在用的数据。注意：从副本导出时，字幕仍会写到原视频旁边。
