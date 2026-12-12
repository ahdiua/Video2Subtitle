# 命令行 `v2s`

`v2s` 和 App 共用同一套核心代码、设置文件和项目目录。用命令行处理过的视频，在 App 里打开会接着用同一个项目，反过来也一样。

## 运行

- **Windows**：安装器和便携版里都带 `v2s.exe`，和 App 在同一个目录。
- **Linux**：Releases 里有单独的命令行包 `v2s-<版本>-linux-<架构>.tar.gz`，解压后运行其中的 `v2s`，见 README「安装」。
- **macOS**：暂不提供安装包，需要自己编译，见[开发指南](development.md)「打包发布」。
- **从源码运行**：

  ```powershell
  dotnet run --project src/Video2Subtitle.Cli -- <命令> [参数]
  ```

  也可以先构建，再直接运行 `src/Video2Subtitle.Cli/bin/Debug/net11.0/v2s`（Windows 上是 `v2s.exe`）。

每个命令都可以加 `--help` 查看完整参数。

### 在 Linux 和 macOS 上

- **设置文件**：Linux 在 `~/.local/share/Video2Subtitle/settings.json`（设了 `XDG_DATA_HOME` 时在它下面），macOS 在 `~/Library/Application Support/Video2Subtitle/settings.json`。项目目录默认是同一位置下的 `projects/`。
- **改设置**：没有设置界面。默认设置下，语音识别、断句、全片分析和翻译都走 OpenRouter，只要设好环境变量 `OR_API`、装好 ffmpeg 就能用。要换模型或服务商，手动编辑 `settings.json`。其他项没写时用默认值，但 `translate`、`analyze`、`split` 三个路由要写全：缺少的路由会按早期版本的默认值补成 Vertex。例如把翻译和分析的思考强度调高：

  ```json
  {
    "translate": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "HIGH" },
    "analyze": { "provider": "OpenRouter", "model": "google/gemini-4-argon", "thinkingLevel": "HIGH" },
    "split": { "provider": "OpenRouter", "model": "google/gemini-3.5-flash-lite", "thinkingLevel": "MINIMAL" }
  }
  ```

  各项和 App 设置页一一对应，也可以在 Windows 上用 App 设好，再把 `settings.json` 拷过来。只是临时换一次模型的话，用下面的 `--route` 更方便。
- **密钥**：只能写环境变量引用（`env:变量名`）。App 里「加密保存」的密钥以 `dpapi:` 开头，只有原来那台 Windows 电脑上的同一个账户能解开，拷过来不能用。
- **字体**：导出 ASS 时，Linux 用 fontconfig（`fc-list`）查本机装了哪些字体，从样式的推荐字体里挑第一个装了的。macOS 上没有 fontconfig 时，直接写推荐字体名，由播放器自行替换。
- **断句**用系统的 ICU 做日文分词。找不到 ICU 时会提示，并改用较粗的规则断句。
- 预览播放器只在 Windows App 里有，命令行不需要 mpv。

## 常用命令

### 一条龙：`run`

```powershell
v2s run movie.mkv
v2s run lecture.mp4 --preset lecture --src en --format both
```

从抽音一直跑到导出。已经完成的阶段会按输入指纹跳过，所以中断后重新运行同一条命令，会从没做完的地方继续。

| 参数 | 说明 |
|---|---|
| `--preset anime\|lecture` | 场景预设，默认沿用项目设置 |
| `--src`、`--tgt` | 源语言和目标语言，例如 `ja`、`en`、`zh-Hans` |
| `--from-stage <阶段>` | 从指定阶段起强制重跑，可选 `extract`、`vad`、`transcribe`、`segment`、`analyze`、`translate`、`proofread`、`annotate`、`export`。当前布局或选项未启用的阶段会报错 |
| `--realtime` / `--batch` / `--full-context` | 翻译方式，三选一，不写时按设置 |
| `--no-wait` | 批量翻译提交后立即返回，下次运行时再收取结果 |
| `--max-cost <美元>` | 本次运行的大模型费用上限，见下文「费用上限」 |
| `--use-settings-models` | 已不需要，只为兼容旧脚本保留：模型默认跟随设置，见下文 |
| `--layout` | `translation-above`、`source-above`、`translation-only` 或 `source-only`，默认沿用项目上次的布局，没有时按设置。`source-only` 不翻译，默认先全片分析再校对原文（`proofread` 阶段），见[使用指南](usage.md)「只出原文」 |
| `--proofread` / `--no-proofread` | 只在 `source-only` 时起作用：要不要校对原文，不写时按设置（默认要）。不校对时也不做全片分析 |
| `--web-search` / `--no-web-search` | 全片分析时要不要联网查证人名和术语的译名，不写时按设置（默认要）。见[服务与费用](services.md#全片分析联网查证) |
| `--style` | ASS 样式：`ass-anime`、`ass-default`、`ass-sans`、`ass-serif`、`ass-shadow` 或 `ass-box`，默认沿用项目上次用的样式。各样式的外观见[使用指南](usage.md)「字幕样式」。推荐字体没装时，导出会打印改用了哪个字体 |
| `--format ass\|srt\|both` | 字幕格式，默认 `ass` |
| `--out <路径>` | 字幕文件或目录，默认写在视频旁边 |
| `--overwrite` | 允许覆盖外部字幕或导出后被修改的字幕，原件在同目录备份为 `*.v2s-conflict-*` |
| `--projects-root <目录>` | 本次命令使用的项目根目录 |

**模型跟随设置**：

- 已完成的阶段按当时用的模型核对，设置里换了模型也不会重跑。
- 需要执行的阶段、补译缺失行和 `retranslate`，用设置里（或 `--route` 指定）的模型。
- 要用新模型重做已完成的阶段，加 `--from-stage`。

### 智能译注

```powershell
v2s run movie.mkv --annotations
v2s run movie.mkv --annotations standard --annotations-right --format both
v2s annotate movie.mkv --annotations detailed --force
v2s export movie.mkv --format both --srt-annotations
v2s export movie.mkv --hide-annotations
```

- `run` 默认关闭自动生成。加 `--annotations` 或 `--annotations selected` 开启精选，侧重影响理解的典故、生僻概念和双关。`standard` 增加文化背景和术语，`detailed` 也解释语法、敬语。仅原文布局跳过生成。
- `annotate` 只处理已有译文并更新项目，默认精选。用 `--force` 重新生成，手动编辑和手动删除的译注会保留。之后运行 `export` 更新字幕文件。
- 译注使用独立的实时请求，默认沿用分析模型。可用 `--annotation-model` 指定模型，格式同其他模型参数。请求会发送字幕原文、译文、全片分析参考和已解释概念，可能产生额外费用。`--max-cost` 沿用现有预算规则。建议核对模型给出的知识性解释。
- 生成按 80 条一批，失败可复用匹配的已完成批次。整轮成功才替换自动译注。流水线中模型生成失败会报告并继续导出现有字幕，手动取消或字幕版本冲突会停止。
- ASS 默认显示已保存的译注。自动生成时默认左上角，`--annotations-right` 改到右上角。译注默认跟随所注台词显示，按字数延长，持续 2～6 秒，下一条译注出现时提前结束。SRT 默认省略，加 `--srt-annotations` 后跟随台词显示方括号文本，不单独定位或计时。`--hide-annotations` 隐藏两种格式中的译注，保留项目数据。

### 只导出：`export`

```powershell
v2s export movie.mkv --format srt --layout translation-only
```

用项目里现有的字幕重新导出，不调用任何 API。参数和 `run` 的导出部分相同。

## 分步命令

按流水线的顺序：

| 命令 | 作用 |
|---|---|
| `v2s doctor` | 检查 ffmpeg、ffprobe、mpv 的路径和版本，以及 `OR_API` 是否设置 |
| `v2s probe <视频>` | 查看视频、音轨和字幕轨信息 |
| `v2s extract <视频> [--track N]` | 抽出 16 kHz 单声道 FLAC |
| `v2s transcribe <视频>` | 人声检测加语音识别，生成 `tokens.json`。可用 `--keyterm` 传入术语，`--dump` 打印带时间的转写文本 |
| `v2s split <视频>` | 断句。`--no-llm` 只用规则，`--dump` 打印结果 |
| `v2s analyze <视频>` | 全片分析，生成概要、角色和术语。`--force` 会覆盖人工编辑；`--web-search` / `--no-web-search` 同 `run` |
| `v2s proofread <视频>` | 校对原文：需要时先做全片分析，再找出听错的行，写成原文修正（导出时自动采用）。不看布局和设置开关。项目已翻译过时要加 `--force` 才会重新校对。中途失败（例如网络错误）后，用同一条命令重跑会接着上次的进度，已完成的批次不再请求。也支持 `--max-cost`、`--route`、`--projects-root`。结束时汇总修正数、请求数、用量和费用 |
| `v2s translate <视频>` | 翻译。`--force` 重译机器译文，人工译文保留；`--route` 临时指定模型；`--realtime`、`--batch`、`--full-context` 指定翻译方式。结束时汇总本次翻译的请求数、输入、缓存命中、输出和费用 |
| `v2s retranslate <视频> --ids 12,15-18 [--hint 说明]` | 只重译指定的字幕，id 来自 `cues.json` |

`run`、`split`、`analyze`、`translate`、`retranslate` 每发一次大模型请求，就打印一行：模型和思考强度、输入（其中缓存命中多少）、输出（含思考）、费用、耗时。例如：

```text
gemini-4-hydrogen LOW：输入 33,778（缓存 14,385），输出 1,686（含思考 713），订阅额度，11.0 秒
google/gemini-3.5-flash-lite：输入 754（缓存 0），输出 221（含思考 0），$0.0008，1.5 秒
```

- 遇到限流会打印退避过程，例如 `HTTP 429，12 秒后重试（第 2 次）`。Vertex 换区时注明新区域。
- 请求最终失败时，打印简短原因。完整的错误信息仍在阶段结束的失败提示和 `llm.jsonl` 里。
- 每个阶段结束前，打印一行汇总：请求次数（注明其中的重试和失败）、输入和缓存命中比例、输出、已知费用。没发请求（全部命中缓存）的阶段不打印。
- 批量翻译不逐条打印，每轮收集完打印一行汇总。
- 后端没给出金额、也算不出来时，写「费用未知」；没拿到用量时写「用量未知」；Antigravity、Claude Code 和 Codex 写「订阅额度」，Claude Code 还会附上 5 小时和 7 天额度已用的比例。

### 费用上限

`split`、`analyze`、`translate`、`retranslate`、`run` 和 `eval split` 都支持 `--max-cost`，只限制大模型的费用，不含语音识别。

- 不写：用设置里的「每次运行费用上限」。设置为 0 时不限。
- `--max-cost 5`：本次最多花 5 美元。
- `--max-cost 0`：本次不发送任何新的付费请求，包括语音识别；单价填 0 的本地模型也不例外。已经缓存的结果照常使用。使用下述订阅路由时仍会消耗账号额度。
- **Antigravity、Claude Code 和 Codex 不受费用上限限制**，包括 `--max-cost 0`。账目按订阅记 $0，实际会消耗账号额度，Codex 还可能消耗购买的 credits。想做不消耗额度的试跑，请先把相关路由换成其他服务商。

### 指定模型

`--route` 和 `llm ping --route` 可以写设置里的用途名 `translate`、`analyze`、`split`，也可以直接写路由：

| 服务商 | 写法 | 例子 |
|---|---|---|
| AI Studio、Vertex | `provider:模型[:思考强度[:档位]]` | `aistudio:gemini-4-argon:MEDIUM:flex`、`vertex:gemini-3.5-flash-lite:MINIMAL` |
| OpenRouter | `openrouter:模型[#思考强度]` | `openrouter:google/gemini-4-argon#medium`、`openrouter:deepseek/deepseek-r1:free` |
| OpenAI 兼容端点 | `openai:模型[#思考强度]` | `openai:deepseek-chat`、`openai:qwen3:14b#low` |
| Antigravity（agy） | `antigravity:模型[:思考强度]` | `antigravity:gemini-4-hydrogen:MEDIUM` |
| Claude Code（claude） | `claudecode:模型[:思考强度]` | `claudecode:sonnet:MEDIUM`、`claudecode:claude-opus-5-5:HIGH` |
| Codex | `codex:模型[:思考强度]` | `codex:gpt-6.2-astra:LOW` |

OpenRouter 和兼容端点的模型名可以带冒号（OpenRouter 的 `:free` 变体、Ollama 的标签），所以思考强度用 `#` 隔开。不写 `#` 时不发送思考强度。兼容端点的地址、密钥和单价都取自设置。档位只有 AI Studio 能选：Standard、Flex 或 Priority。Antigravity 和 Claude Code 的思考强度是 LOW、MEDIUM、HIGH、XHIGH 或 MAX，不写时用 agy、claude 自己的默认值。Codex 允许的强度由模型决定，省略时使用 CLI 默认值。

## 批量翻译任务

```powershell
v2s translate movie.mkv --batch --no-wait   # 提交后返回
v2s batch status movie.mkv                  # 查询云端状态
v2s translate movie.mkv --batch             # 收取结果
v2s batch cancel movie.mkv                  # 取消进行中的任务
```

批量任务部分失败时，`--resume-missing` 会保留已完成的结果和已付的费用，只补译缺的条目。

## 诊断

```powershell
v2s llm ping --route translate
v2s llm models
```

- `llm ping`：用三句固定的日语发一次真实请求（会产生少量费用），检查结构化输出、延迟、费用和实际档位。用兼容端点时，还会显示实际用的输出格式和被端点拒绝后省略的参数。
- `llm models`：列出设置里 OpenAI 兼容端点提供的模型，每行一个，只请求一次 `GET /models`，不产生费用。端点不提供列表时会提示手填；密钥或权限有问题时退出码为 1。`llm models --provider antigravity` 改为列出 `agy models` 的结果；`--provider claudecode` 列出本机 Claude Code 可用的模型别名和 ID（向 claude 发初始化请求，不调用模型、不耗额度）。
- 用 Antigravity 路由时，`llm ping` 消耗的是订阅额度，还会显示会话是否已删除，以及每周和 5 小时额度的剩余比例。
- 用 Claude Code 路由时（例如 `v2s llm ping --route claudecode:haiku:LOW`），`llm ping` 同样消耗订阅额度，并显示实际模型，以及 5 小时、7 天额度已用的比例和重置时间。
- `v2s llm models --provider codex` 查询已登录账号可选的模型 ID。`v2s llm ping --route codex:gpt-6.2-astra:LOW` 消耗账号额度并检查三句翻译及可用的额度窗口。用 `v2s translate movie.mkv --route codex:gpt-6.2-astra:LOW` 只替换本次翻译路由，其他用途仍跟随设置。详见 [Codex 配置](services.md#codexchatgpt-账号额度)。
- `doctor` 也会显示兼容端点的配置状态，但只检查本地设置，不联网。

`v2s eval split <视频> --ref <参考字幕.ass>` 用一份人工字幕作参考，比较不同断句模型和规则基线的效果。
