# 命令行 `v2s`

`v2s` 和 App 共用同一套核心代码、设置文件和项目目录。用命令行处理过的视频，在 App 里打开会接着用同一个项目，反过来也一样。

## 运行

```powershell
dotnet run --project src/Video2Subtitle.Cli -- <命令> [参数]
```

也可以先构建，再直接运行 `src/Video2Subtitle.Cli/bin/Debug/net10.0/v2s.exe`。

每个命令都可以加 `--help` 查看完整参数。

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
| `--from-stage <阶段>` | 从这一阶段起强制重跑：`extract`、`vad`、`transcribe`、`segment`、`analyze`、`translate`、`export` |
| `--realtime` / `--batch` / `--full-context` | 翻译方式，三选一，不写时按设置 |
| `--no-wait` | 批量翻译提交后立即返回，下次运行时再收取结果 |
| `--max-cost <美元>` | 本次运行的大模型费用上限，见下文「费用上限」 |
| `--use-settings-models` | 把设置里的模型应用到这个项目并保存（项目默认沿用第一次处理时的模型） |
| `--layout` | `translation-above`、`source-above`、`translation-only` 或 `source-only` |
| `--style` | `ass-anime` 或 `ass-default` |
| `--format ass\|srt\|both` | 字幕格式，默认 `ass` |
| `--out <路径>` | 字幕文件或目录，默认写在视频旁边 |
| `--overwrite` | 允许覆盖不是本项目导出的字幕文件 |
| `--projects-root <目录>` | 本次命令使用的项目根目录 |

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
| `v2s analyze <视频>` | 全片分析，生成概要、角色和术语。`--force` 会覆盖人工编辑 |
| `v2s translate <视频>` | 翻译。`--force` 重译机器译文，人工译文保留；`--route` 临时指定模型；`--realtime`、`--batch`、`--full-context` 指定翻译方式。结束时汇总本次翻译的请求数、输入、缓存命中、输出和费用 |
| `v2s retranslate <视频> --ids 12,15-18 [--hint 说明]` | 只重译指定的字幕，id 来自 `cues.json` |

### 费用上限

`split`、`analyze`、`translate`、`retranslate`、`run` 和 `eval split` 都支持 `--max-cost`，只限制大模型的费用，不含语音识别。

- 不写：用设置里的「每次运行费用上限」。设置为 0 时不限。
- `--max-cost 5`：本次最多花 5 美元。
- `--max-cost 0`：本次不发送任何新的付费请求，包括语音识别；单价填 0 的本地模型也不例外。已经缓存的结果照常使用。可以用来确认一条命令不会花钱。
- **例外：Antigravity（agy）不受费用上限限制**，包括 `--max-cost 0`。它用的是订阅额度，账目记为 $0，所以路由选了 agy 时，加 `--max-cost 0` 仍会真的发请求，消耗每周额度和 5 小时额度。想做不消耗任何额度的试跑，先把相关路由换成别的服务商。

### 指定模型

`--route` 和 `llm ping --route` 可以写设置里的用途名 `translate`、`analyze`、`split`，也可以直接写路由：

| 服务商 | 写法 | 例子 |
|---|---|---|
| AI Studio、Vertex | `provider:模型[:思考强度[:档位]]` | `aistudio:gemini-4-argon:MEDIUM:flex`、`vertex:gemini-3.5-flash-lite:MINIMAL` |
| OpenRouter | `openrouter:模型[#思考强度]` | `openrouter:google/gemini-4-argon#medium`、`openrouter:deepseek/deepseek-r1:free` |
| OpenAI 兼容端点 | `openai:模型[#思考强度]` | `openai:deepseek-chat`、`openai:qwen3:14b#low` |
| Antigravity（agy） | `antigravity:模型[:思考强度]` | `antigravity:gemini-4-hydrogen:MEDIUM` |

OpenRouter 和兼容端点的模型名可以带冒号（OpenRouter 的 `:free` 变体、Ollama 的标签），所以思考强度用 `#` 隔开。不写 `#` 时不发送思考强度。兼容端点的地址、密钥和单价都取自设置。档位只有 AI Studio 能选：Standard、Flex 或 Priority。Antigravity 的思考强度是 LOW、MEDIUM、HIGH、XHIGH 或 MAX，不写时用 agy 的默认值。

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
- `llm models`：列出设置里 OpenAI 兼容端点提供的模型，每行一个，只请求一次 `GET /models`，不产生费用。端点不提供列表时会提示手填；密钥或权限有问题时退出码为 1。`llm models --provider antigravity` 改为列出 `agy models` 的结果。
- 用 Antigravity 路由时，`llm ping` 消耗的是订阅额度，还会显示会话是否已删除，以及每周和 5 小时额度的剩余比例。
- `doctor` 也会显示兼容端点的配置状态，但只检查本地设置，不联网。

`v2s eval split <视频> --ref <参考字幕.ass>` 用一份人工字幕作参考，比较不同断句模型和规则基线的效果。
