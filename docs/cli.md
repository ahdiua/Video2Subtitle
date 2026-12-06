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
| `--batch` / `--realtime` | 翻译方式，不写时按设置 |
| `--no-wait` | 批量翻译提交后立即返回，下次运行时再收取结果 |
| `--max-cost <美元>` | 本次运行的大模型费用上限 |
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
| `v2s translate <视频>` | 翻译。`--force` 重译机器译文，人工译文保留；`--route` 临时指定模型 |
| `v2s retranslate <视频> --ids 12,15-18 [--hint 说明]` | 只重译指定的字幕，id 来自 `cues.json` |

`split`、`analyze`、`translate`、`retranslate` 和 `run` 都支持 `--max-cost`，只限制大模型的费用，不含语音识别。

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
```

用三句固定的日语检查大模型的结构化输出、延迟、费用和实际档位。`--route` 可以是 `translate`、`analyze`、`split`，也可以直接写 `provider:model[:思考强度[:档位]]`，例如 `aistudio:gemini-4-argon:MEDIUM:flex`。

`v2s eval split <视频> --ref <参考字幕.ass>` 用一份人工字幕作参考，比较不同断句模型和规则基线的效果。
