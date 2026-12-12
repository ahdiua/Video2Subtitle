# 服务、密钥与费用

Video2Subtitle 本身不做识别和翻译，这两件事交给云端服务：

- **语音识别**：通过 OpenRouter 调用 `microsoft/mai-transcribe-2.5`。
- **大模型**：负责断句、全片分析和翻译三件事。可以用 OpenRouter、任意 OpenAI 兼容端点（DeepSeek、硅基流动、本地 Ollama 等）、Gemini AI Studio 或 Vertex AI，也可以借用本机的 Antigravity CLI、Claude Code 或 Codex CLI 用账号额度，三个用途各选各的。

所有设置都在 App 的设置页，保存在 `%LOCALAPPDATA%\Video2Subtitle\settings.json`。Linux 和 macOS 上只有命令行，设置文件的位置和手动修改方法见[命令行](cli.md)「在 Linux 和 macOS 上」。

## 密钥怎么保存

密钥输入框接受两种写法：

- **`env:变量名`**：从环境变量读取，例如 `env:OR_API`。设置文件里只记录变量名。
- **直接粘贴密钥**：点「加密保存」后，用当前 Windows 账户的 DPAPI 加密，设置文件里存的是 `dpapi:` 开头的密文。密文只有同一台电脑上的同一个账户能解开。Linux 和 macOS 没有 DPAPI，只能用 `env:` 写法。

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
3. 在静音处切成约 5 分钟的块，同时发 3 个请求。最后剩下不到 1 分钟时并入前一块，不单独请求。
4. 整块都没有人声的（例如片尾只剩音乐）不发请求，按没有台词处理。全片都没检测到人声时照常全部发送。
5. 每块的原始响应都缓存在项目目录里，重跑时不会重复付费。

## 大模型

设置页的「大模型」区有三个用途，各自可以选服务商、模型和思考强度：

| 用途 | 做什么 | 新安装的默认 |
|---|---|---|
| 翻译 | 逐批翻译字幕 | OpenRouter · `google/gemini-4-argon` · MEDIUM |
| 全片分析 | 通读全片，生成剧情概要、角色和术语表 | OpenRouter · `google/gemini-4-argon` · MEDIUM |
| 断句 | 在预切好的台词里插入断点 | OpenRouter · `google/gemini-3.5-flash-lite` · MINIMAL |

只出原文时的「校对原文」用翻译这一行的服务商、模型和思考强度。

### 全片分析联网查证

全片分析会把视频文件名连同上两级文件夹名发给模型，帮它认出是哪部作品；盘符和用户目录不会发出去。设置里的「分析时联网查证译名」（默认打开）还会让模型上网查人名和术语的通行译名，以及语音识别可能听错的专有名词。实测下来，冷门角色的全名、被听错的人名基本都能查对。

| 服务商 | 怎么搜 | 费用 |
|---|---|---|
| Vertex、AI Studio | Google 搜索 | 搜索按次计费：每月 5000 次免费，之后每 1000 次 $14。程序按 $0.014/次 估算，不扣免费额度。一部片通常搜 5–12 次 |
| OpenRouter | `openrouter:web_search`，每次请求最多 8 次 | 服务端返回的费用已含搜索费 |
| Antigravity | agy 自带的搜索 | 订阅额度；处理的 token 是不搜时的 3–5 倍 |
| Claude Code | claude 自带的 WebSearch 工具 | 订阅额度 |
| Codex | 仅全片分析允许 Codex 自带的实时网页搜索 | ChatGPT 账号额度或 credits |
| OpenAI 兼容端点 | 不支持，照常分析 | — |

查证只在生成全片参考时做一次，翻译和校对不联网。开关和片名都不影响已完成的分析：之前分析过的项目不会因此重跑，想用新方式重做就在项目页对「全片分析」选「从这里重跑」，或在术语页「重新分析全片」。

新安装只要一个 OpenRouter 密钥就能跑通全流程。从旧版本升级时，设置文件里没写的路由按旧默认补齐（Vertex · `gemini-4-argon` / `gemini-3.5-flash-lite`），已经在用的配置不会变。

断句只需要插竖线，用最便宜的模型就够了。翻译和分析的质量直接取决于模型，建议用较强的模型。

**思考强度**：翻译选 MEDIUM 就够了。公开研究显示，直接翻译时加大思考量的收益有限且不稳定。`gemini-4-argon` 在 MEDIUM 下翻译批次几乎不思考，基本没有额外开销。`gemini-4-hydrogen`、`gemini-4-neon` 不发送强度时默认最高档，思考 token 可达正文输出的数倍，建议手动选 MEDIUM，额度紧张时可选 LOW。

项目会记下每一步结果是用哪个模型做的。之后在设置里换了模型：

- **已经做完的步骤不作废**，也不会自动重跑。
- 还没做完的步骤、补译缺失的行、校对页的局部重译和术语改译，都改用设置里的新模型。
- 翻译做到一半（例如遇到 429）时换模型，已经译好的部分直接沿用，只为剩下的部分付费。
- 想把已完成的结果整体换成新模型，在项目页阶段列表里对那一步选「从这里重跑」。确认框会先列出要重新付费的阶段。
- 云端批量任务还没收回时，翻译暂时沿用原来的模型，收回或取消后再换。

### OpenRouter

最省事的选择：一个密钥同时管识别和大模型。

- 服务商选 OpenRouter。
- 模型填 OpenRouter 上的完整名称，例如 `google/gemini-4-argon`、`google/gemini-3.5-flash-lite`。带变体后缀的（如 `deepseek/deepseek-r1:free`）照原样填。
- 用的是和语音识别同一个 OpenRouter 密钥。
- 思考强度按 `reasoning.effort` 发送。请求要求上游支持全部参数，所以个别模型可能报找不到可用的上游；这时把这一行的思考强度改成「不发送」，或换个模型。

### OpenAI 兼容端点

能用任何提供 `/chat/completions` 接口的服务，包括本地的 Ollama 和 LM Studio。目前只能配置一个端点，三个用途可以分别选这个端点上的不同模型。

1. 在「OpenAI 兼容端点」填 BaseUrl，或点下面的常用地址：

   | 服务 | BaseUrl |
   |---|---|
   | OpenAI | `https://api.openai.com/v1` |
   | DeepSeek | `https://api.deepseek.com` |
   | 硅基流动 | `https://api.siliconflow.cn/v1` |
   | 阿里云百炼（北京） | `https://dashscope.aliyuncs.com/compatible-mode/v1` |
   | Moonshot | `https://api.moonshot.cn/v1` |
   | Ollama | `http://localhost:11434/v1` |
   | LM Studio | `http://localhost:1234/v1` |

   粘贴完整的 `…/chat/completions` 地址也可以，会自动去掉末尾。地址不能带查询参数（`?…`），密钥请填在密钥栏。百炼的其他地域或专属域名请手填，并用对应地域的密钥。
2. 密钥按端点分别保存：换到另一个端点时，密钥栏是空的，不会把上一家的密钥发给下一家；切回原来的端点，之前的密钥还在。可以粘贴后加密保存，也可以点「使用 env:OPENAI_API_KEY」读环境变量。本地服务不需要密钥，留空即可。远程地址用明文 `http://` 又带了密钥时，设置页会给出警告。
3. 在「大模型」表里把某一行的服务商改成「OpenAI 兼容」，填模型 ID。点「获取模型列表」会请求一次 `GET /models` 取候选（不产生费用）；端点不提供列表时直接手填。Ollama 带标签的模型名（如 `qwen3:14b`）照原样填。
4. 填单价（见下文「兼容端点的单价」）。

**思考强度**：按 `reasoning_effort` 发送。端点明确拒绝这个参数时会自动省略，并在 `llm.jsonl` 里记一条警告。模型不支持思考时，选「不发送」。

**输出格式**：默认「自动」，依次尝试 JSON Schema、JSON 对象、仅提示词。只有端点明确拒绝参数（HTTP 400 或 422）时才降一级；网络错误、限流和模型答错不会触发降级。也可以固定为其中一种。

**超时与并发**：单次请求默认等 600 秒，同时最多发 1 个请求。本地模型建议从并发 1 起步。

**限制**：兼容端点不支持批量翻译，档位只有 Standard。

**换端点**：项目会记下处理时用的端点地址（不含密钥），只用来核对已有结果。换了端点以后，已有结果照常可用，之后的新请求发往新端点。翻译做到一半时换端点，已译的部分不会沿用（单批缓存带端点指纹），会在新端点上重译。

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

### Antigravity（订阅额度）

用自己 Google AI 订阅里的 Antigravity 额度，不按次付费。每次请求在本机启动一次官方的 Antigravity CLI（`agy`）的无头模式，不需要密钥。

- 先安装 agy，在终端运行一次 `agy` 完成登录。agy 默认装在 `%LOCALAPPDATA%\agy\bin`；不在默认位置时，在卡片里填 `agy.exe` 的路径。
- 服务商选 Antigravity，模型填 `agy models` 列出的名字，例如 `gemini-4-hydrogen`。思考强度可选 LOW、MEDIUM、HIGH、XHIGH、MAX，或者不发送。
- 卡片里的「检查」会读取登录状态和剩余额度（每周、每 5 小时两档），不消耗额度。
- agy 1.5.29 及以上版本翻译时默认启用精简 [agent](https://antigravity.google/docs/cli/commands/agents/)，只保留交付结构化结果的 `finish` 工具。模型仍收到同一份翻译指令、全片参考和字幕。每批在临时目录生成配置，用完清理。断句、分析和独立校对沿用原有模式。
- 在 12 句自编日语字幕的小样里，`gemini-4-hydrogen-low` 的平均输入从约 16,736 降到 8,360 token。实际降幅取决于每批字幕和全片参考的长度。
- 旧版支持 `--settings` 时用原模式，不支持时请更新 CLI。新版如遇精简 agent 无法返回结构化结果，可在「设置 → 大模型 → Antigravity」关闭「精简翻译 agent」后续跑，也可将 `settings.json` 中的 `antigravity.useTranslationAgent` 改为 `false`。程序不会因缺少结构化结果自动切换到原模式重发同一批。
- **会话**：agy 会为每次请求保存一条约 0.5 MB 的会话记录（含发出去的整集台词），默认用完即删，连同 `~/.gemini/antigravity-cli/brain/` 下对应的目录一起删；可以在卡片里关掉。
- **网络**：agy 跟随设置页「网络」里当前生效的代理。选「跟随系统」时，agy 沿用环境变量里的代理；选 HTTP 或 SOCKS5 时，代理地址会传给 agy；选「不使用代理」时直连。
- **超时与并发**：单次请求默认等 900 秒。额度按账号计算，所以不管用了几个模型或强度，整个程序同时最多发 2 个 agy 请求。被限流、额度用尽或网络出错时会退避重试，最多 3 次；仍失败就停在当前批，重新运行会接着翻。
- 使用原模式实测，一集动画（约 500 条，`gemini-4-hydrogen`，MEDIUM，实时翻译）共 20 次请求、约 4 分钟，用掉每周额度约 1.8%、5 小时额度约 8%。实际消耗随套餐和模型变化，可以在卡片里点「检查」查看。
- **没装 agy 时**：Video2Subtitle 不负责安装 agy。设置页没检测到 agy 时，服务商列表里的 Antigravity 显示「（未检测到）」且不能选；装好后重新进入设置页即可。命令行或之前已经选了 Antigravity 的，会在发出任何付费请求（包括语音识别）之前报错。
- **费用**：账目里记为 $0。「每次运行费用上限」不拦截 Antigravity 请求，`--max-cost 0` 也照常发送。
- **条款**：Antigravity 附加服务条款（2026 年 12 月修订）允许以无头模式运行未修改的 agy，或者从别的程序把它当作工具调用。Video2Subtitle 只启动官方 agy，不读取它的登录凭据。
- **限制**：不支持批量翻译；档位只有 Standard。

### Claude Code（订阅额度）

用自己的 Claude 订阅（Pro、Max 等）额度，不按次付费。每次请求在本机启动一次官方 Claude Code（`claude`）的无头模式（`claude -p`），不需要密钥。

- 先用官方安装脚本安装 Claude Code，在终端运行 `claude`，用 `/login` 登录 Claude 订阅账号。官方安装脚本装在 `~/.local/bin`；不在 PATH 里也不在这个位置时，在卡片里填 `claude` 程序的路径。Windows 上用 npm 安装的 Claude Code 只有 `claude.cmd` 等脚本，经 `cmd.exe` 转发会改坏参数，不支持。
- 服务商选 Claude Code，模型填别名 `sonnet`、`opus`、`haiku`、`fable`，或完整的模型 ID（如 `claude-opus-5-5`）。命令行 `v2s llm models --provider claudecode` 能列出可用的名字，不消耗额度。思考强度可选 LOW、MEDIUM、HIGH、XHIGH、MAX，或者不发送（用 Claude Code 的默认值）。
- **断句用 sonnet LOW，不要用 haiku**：Claude Code 无法关闭思考，haiku 在断句上思考量很大，LOW 时同一组台词也要想 1 万多 token，常常超出断句的输出上限而失败（失败的组改用规则断句），反而更慢、更费额度。sonnet LOW 每次约 10 秒、输出约 1 千 token。
- 卡片里的「检查」读取登录方式和订阅档，不消耗额度。本次运行发过请求以后，还会显示最近一次请求时 5 小时和 7 天额度的占用比例和重置时间；处理时的运行日志每次请求也会显示。
- **只用订阅额度**：每次运行前先查一次登录方式，不是 Claude 订阅登录（例如 Console 账号、API key、Bedrock 或 Vertex）就直接报错，不会悄悄按量计费。为此不会把 `ANTHROPIC_*` 环境变量传给 claude（无头模式下 `ANTHROPIC_API_KEY` 总是优先于订阅登录）。用 `claude setup-token` 生成、放在 `CLAUDE_CODE_OAUTH_TOKEN` 里的订阅令牌可以用。运行中如果发现 claude 实际按 API key 计费（例如中途换了登录），会在调用模型之前结束这次请求并报错，重新检查登录。
- **额度和你平时用 Claude Code 写代码是同一份**。整集翻译会明显占用 5 小时额度，额度用完时那一批直接报错并写明重置时间，重新运行会接着翻；不会在程序里干等几个小时。
- **开销小、有缓存**：整段系统提示换成翻译提示，只开放交结果用的 `StructuredOutput` 工具，每次请求的固定开销约 1 千 token。Claude 的提示缓存跨请求有效：同一集后面的批次，系统提示（含全片参考）按缓存读取。
- **不受你的 Claude Code 配置影响**：不加载用户和项目设置（`--setting-sources ""`），所以你的钩子、插件、MCP 服务器和全局 `CLAUDE.md` 都不会进入翻译请求；工作目录是空的临时目录；不保存会话（`--no-session-persistence`），没有要清理的东西。
- **网络**：跟随设置页「网络」里当前生效的代理。选 HTTP 时代理地址通过 `HTTPS_PROXY` 传给 claude；选「不使用代理」时直连。**Claude Code 不支持 SOCKS5 代理**，这时会直接报错，请改用 HTTP 代理。
- **超时与并发**：单次请求默认等 900 秒，整个程序同时最多发 2 个 claude 请求。被限流时会退避重试，最多 3 次；额度用完不重试。
- **实测**：10 分钟的访谈纪录片，断句 sonnet LOW、分析和翻译 sonnet MEDIUM（Pro 订阅）：断句 7 次、分析 1 次（联网搜索 1 次）、翻译 12 次，全部一次成功，三个阶段共约 2 分钟，5 小时额度约用掉 4%。
- **没装 claude 时**：Video2Subtitle 不负责安装 Claude Code。设置页没检测到可用的 claude（npm 版的脚本不算）时，服务商列表里的 Claude Code 显示「（未检测到）」且不能选；装好后重新进入设置页即可。命令行或之前已经选了 Claude Code 的，会在发出任何付费请求（包括语音识别）之前报错。
- **费用**：账目里记为 $0。「每次运行费用上限」不拦截 Claude Code 请求，`--max-cost 0` 也照常发送。
- **条款**：Claude Code 的[法律与合规说明](https://code.claude.com/docs/en/legal-and-compliance)不允许第三方程序提供 Claude 账号登录、经手登录凭据，或者替用户转发订阅额度；同时写明不妨碍用户用自己的订阅登录未修改的 Claude Code。Video2Subtitle 不附带 claude，只启动你自己安装并登录的官方程序，不读取登录凭据。订阅额度按个人的日常使用设计，Anthropic 保留不经通知限制用量的权利，大量处理前请自行斟酌。
- **限制**：不支持批量翻译；档位只有 Standard。

### Codex（ChatGPT 账号额度）

在本机安装官方 Codex CLI，运行 `codex login` 选择 ChatGPT 登录。用 `codex login status` 确认登录方式。程序只启动本机 CLI，不接收登录凭据。每次请求前检查登录状态，API key 登录和无法识别的登录方式都会停止请求。

```powershell
v2s llm models --provider codex
v2s llm ping --route codex:gpt-6.2-astra:LOW
v2s translate movie.mkv --route codex:gpt-6.2-astra:LOW --realtime
```

列模型只读取 [Codex App Server](https://developers.openai.com/codex/app-server/) 的模型目录和额度。后两条命令会消耗额度。把示例模型换成账号支持的模型，思考强度可省略。翻译前若需要生成全片参考，仍会使用分析路由。要避免调用其他大模型服务，请分别设置翻译、分析、断句三个路由。语音识别仍使用 OpenRouter。

在「设置 → 大模型」的翻译、全片分析或断句行选择 Codex。下方的 Codex 卡片会列出正在使用它的用途。点「检查」刷新登录状态、模型和额度，再从对应行的「列表」选择模型，或直接填写模型名。思考强度随模型更新。可在卡片里调整程序路径、超时和并发。未检测到 CLI 时，安装后再进入设置页即可。

也可以直接在已有 `settings.json` 中合并以下字段，保留其余设置。

```json
{
  "translate": { "provider": "Codex", "model": "gpt-6.2-astra", "thinkingLevel": "LOW" },
  "codex": { "codexPath": null, "timeoutSeconds": 900, "maxConcurrency": 1, "maxAttempts": 2, "retryWaitBudgetSeconds": 60 }
}
```

- `codexPath` 可直接指向可执行文件。留空自动查找 PATH、Windows 用户安装目录及 `~/.local/bin`。Windows 请使用 `codex.exe`，不支持脚本转发。
- 使用 [codex exec](https://developers.openai.com/codex/noninteractive/) 临时会话，按当前任务替换内置编程指令，传递严格 JSON Schema，在只读沙箱中关闭命令行、插件和常用工具。字幕经 stdin 发送。每个请求独立运行，默认并发 1。短期限流可以退避，明确的额度耗尽、认证失败和中断不会自动重发。
- 支持实时翻译、全片上下文、重译和校对。云端批量任务仍只支持 Vertex。切换服务不会自动重做已经完成的阶段。
- **费用上限不拦截 Codex**。账目以订阅请求记 $0，仍可能消耗购买的 credits。额度窗口由账号返回，`llm ping` 会在可用时显示占用和重置时间。详见 [OpenAI 用量说明](https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan)。

## 翻译方式

设置页「翻译方式」决定整片翻译怎么跑：实时（默认）、批量或全片上下文。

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

**全片上下文**
- 全片一条链按顺序翻译，每批 40～80 条。每次请求都带上整集原文和前面已经定下的译文，再加上本批要翻的句子。
- 前文只追加不改动，前缀逐次变长：服务商命中前缀缓存时，重复部分按缓存价计费。Gemini 的隐式缓存不保证命中，实际命中量见 `llm.jsonl` 的 `usage.cached`，CLI 结束时也会汇总。
- 适合人名、称呼、自造词多的片子，bible 之外的专名也更容易前后统一。
- **代价**：只能串行，比实时慢；请求长得多，缓存命中少时费用比实时高。实测一集动画（约 500 条，Vertex `global`，gemini-3.8-flash）：实时 20 次请求、输入 7 万 token、约 1 分钟、$0.16；全片上下文 13 次请求、输入 27 万 token（缓存命中 14%）、约 3 分钟、$0.28。
- 支持 Vertex、AI Studio（含 Flex）、OpenRouter 和 OpenAI 兼容端点。本地模型要确认上下文窗口放得下整集原文、已定译文和本批输出。

三种方式完成的翻译互相认可，切换方式只影响之后的翻译，已有译文不会作废。想用新方式重译已完成的项目，用命令行 `v2s translate <视频> --full-context --force`（人工译文保留）。

## 费用

**怎么看花了多少**
- 项目页的「累计费用」是这个视频到目前为止的已知费用，包括语音识别和大模型。
- 每次大模型调用都记在项目目录的 `llm.jsonl` 里，包括模型、用量、费用和实际档位。
- 处理过程中，项目页的「运行日志」和命令行都会逐次显示每个请求的用量、费用和耗时，以及限流退避和换区。每个阶段结束前还有一行汇总。Antigravity、Claude Code 和 Codex 的请求显示「订阅额度」，账目里仍记 $0；Claude Code 还会显示 5 小时和 7 天额度已用的比例。
- 写不进 `llm.jsonl`（例如项目目录变成只读）时，日志里会提示一条，但已经完成的请求结果照常使用和缓存，不会因此重新付费。

**怎么控制**
- **每次运行费用上限**：只算大模型。每次请求前先按预计用量预留额度；超出上限时停在当前阶段，下次可以接着跑。设置里填 0 表示不限。Antigravity、Claude Code 和 Codex 走账号额度，不受此上限限制，包括 `--max-cost 0`。Codex 还可能消耗购买的 credits。
- **缓存**：已经付过费的识别结果和翻译批次都会缓存。中断后续跑、或者改了与之无关的设置，都不会重复请求。
- **重跑前提示**：改了模型或参数后重新处理时，会先列出哪些阶段要重新付费，确认后才开始。
- **只重译选中的**：校对时只重译选中的几条，按项目的翻译模型计费。

**单价从哪来**
- Gemini（Vertex、AI Studio）：内置单价，写在 `src/Video2Subtitle.Core/Settings/LlmPricing.cs`。
- OpenRouter：优先用服务端返回的实际费用，没有时按内置单价估算。用自己的上游密钥（BYOK）时，服务端把 OpenRouter 的手续费和上游模型费用分开返回，程序会把两者相加。
- OpenAI 兼容端点：没有内置单价，见下一节。
- Antigravity、Claude Code 和 Codex 记为 $0，账号额度和 credits 以服务商显示为准。

### 兼容端点的单价

在「大模型」表里选了「OpenAI 兼容」的行，下面会出现三个单价框，单位是**美元 / 百万 token**：

- **输入、输出**：必填才能算费用。
- **缓存命中**：可以留空，留空时按输入价算。
- **本地模型**：都填 0。
- **留空**：费用显示「未知」。设了费用上限时，缺单价的模型不能开始，会在发送请求前提示。

单价按「端点 + 模型」分别保存。换到另一个端点时，即使模型同名，也要重新填；切回原来的端点，之前填的单价还在。同一端点的同一模型用在多个用途时共用一份单价。

端点的响应里没有用量（usage）时，这次调用的费用记为未知；设了上限时按预留的额度计入已用。

**实际扣费以服务商账单为准。**
