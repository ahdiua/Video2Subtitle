# 服务、密钥与费用

Video2Subtitle 本身不做识别和翻译，这两件事交给云端服务：

- **语音识别**：通过 OpenRouter 调用 `microsoft/mai-transcribe-2.5`。
- **大模型**：负责断句、全片分析和翻译三件事。可以用 OpenRouter、Gemini AI Studio 或 Vertex AI。

所有设置都在 App 的设置页，保存在 `%LOCALAPPDATA%\Video2Subtitle\settings.json`。

## 密钥怎么保存

密钥输入框接受两种写法：

- **`env:变量名`**：从环境变量读取，例如 `env:OR_API`。设置文件里只记录变量名。
- **直接粘贴密钥**：点「加密保存」后，用当前 Windows 账户的 DPAPI 加密，设置文件里存的是 `dpapi:` 开头的密文。密文只有同一台电脑上的同一个账户能解开。

明文密钥不会写进设置文件或日志。界面和日志里出现的请求信息都会先脱敏。

「测试连接」只检查密钥和服务账号能不能用，不发生成请求，也不产生费用。

## 语音识别（OpenRouter）

| 设置 | 默认值 |
|---|---|
| OpenRouter 密钥 | `env:OR_API` |
| 识别模型 | `microsoft/mai-transcribe-2.5` |

识别模型必须支持词级时间戳（`verbose_json` 加 `timestamp_granularities: ["word"]`）。

识别流程：

1. 音频先转成 16 kHz 单声道 FLAC。
2. 用 Silero VAD 找出说话的区间。
3. 在静音处切成约 5 分钟的块，同时发 3 个请求。
4. 每块的原始响应都缓存在项目目录里，重跑时不会重复付费。

## 大模型

设置页的「大模型」区有三个用途，各自可以选服务商、模型和思考强度：

| 用途 | 做什么 | 默认 |
|---|---|---|
| 翻译 | 逐批翻译字幕 | Vertex · `gemini-4-argon` · MEDIUM |
| 全片分析 | 通读全片，生成剧情概要、角色和术语表 | Vertex · `gemini-4-argon` · MEDIUM |
| 断句 | 在预切好的台词里插入断点 | Vertex · `gemini-3.5-flash-lite` · MINIMAL |

断句只需要插竖线，用最便宜的模型就够了。翻译和分析的质量直接取决于模型，建议用较强的模型。

### OpenRouter

最省事的选择：一个密钥同时管识别和大模型。

- 服务商选 OpenRouter。
- 模型填 OpenRouter 上的完整名称，例如 `google/gemini-4-argon`、`google/gemini-3.5-flash-lite`。
- 用的是和语音识别同一个 OpenRouter 密钥。

### Gemini AI Studio

- 密钥默认读 `env:GEMINI_API_KEY`，在 [Google AI Studio](https://aistudio.google.com/) 申请。
- 模型填 Gemini 的模型名，例如 `gemini-4-argon`。
- 只有 AI Studio 提供「档位」选项：
  - **Standard**：普通价格。
  - **Flex**：半价，但每次请求可能要排队 1～15 分钟。Flex 请求失败时只会按设置的次数和等待时间重试，**不会自动改用标准价**。
  - **Priority**：更快，价格高 75%～100%。

### Vertex AI

需要一个 Google Cloud 服务账号：

- 「Vertex 服务账号」填服务账号 JSON 文件的路径。留空时读环境变量 `GOOGLE_APPLICATION_CREDENTIALS`。
- 「项目 ID」默认取服务账号文件里的 `project_id`。
- 「区域」默认 `global`。遇到配额用尽（429）时，会自动换到 `eu` 重试。
- 服务账号需要能调用 Gemini 模型，例如 Vertex AI User 角色。

## 翻译方式：实时还是批量

设置页「翻译方式」决定整片翻译怎么跑。

**实时（默认）**
- 全片分 4 段同时翻译，段内每批 25 条，按顺序逐批进行。
- 每批都带上前 6 条的原文和已译中文，以及后 4 条原文，所以人名、称呼和语气前后连贯。
- 高峰期可能被限流，会自动退避重试。

**批量（半价，只支持 Vertex）**
- 全片一次性提交到 Vertex 后台，价格是实时的一半，不受限流影响。
- 完成时间不固定。实测一集动画（约 500 条）大约 8 分钟，排队长的时候可能要几个小时。
- **代价**：各批同时翻译，只能参考前文的原文，看不到已经译好的中文。批次交界处（约每 25 句）的人名和称呼可能前后不一致，导出前建议检查一遍。
- 需要一个 Cloud Storage 存储桶，用来临时存放输入和结果，收集完会自动删除。在「批量存储桶」里填 `gs://桶名/前缀`。
- 服务账号需要的权限：
  - 项目上：`aiplatform.batchPredictionJobs.create`、`get`、`cancel`。找回丢失的任务时还要 `list`。
  - 存储桶上：`storage.objects.create`、`get`、`list`、`delete`，例如桶级的 Storage Object Admin。
  - Vertex AI 服务代理（`service-<项目编号>@gcp-sa-aiplatform.iam.gserviceaccount.com`）也要能读写这个桶。
- 提交后可以关掉 App，云端任务会继续。下次再点「开始处理」时收取结果。

用 AI Studio 时选不了批量，可以改用 Flex 档位，同样是半价。

## 费用

**怎么看花了多少**
- 项目页的「累计费用」是这个视频到目前为止的已知费用，包括语音识别和大模型。
- 每次大模型调用都记在项目目录的 `llm.jsonl` 里，包括模型、用量、费用和实际档位。

**怎么控制**
- **每次运行费用上限**：只算大模型。每次请求前先按预计用量预留额度；超出上限时停在当前阶段，下次可以接着跑。填 0 表示不限。
- **缓存**：已经付过费的识别结果和翻译批次都会缓存。中断后续跑、或者改了与之无关的设置，都不会重复请求。
- **重跑前提示**：改了模型或参数后重新处理时，会先列出哪些阶段要重新付费，确认后才开始。
- **只重译选中的**：校对时只重译选中的几条，按项目的翻译模型计费。

大模型的单价写在 `src/Video2Subtitle.Core/Settings/LlmPricing.cs`，用来预估费用和预留额度。

**实际扣费以服务商账单为准。**
