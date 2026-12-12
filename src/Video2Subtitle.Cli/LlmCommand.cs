using System.CommandLine;
using System.Globalization;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

internal static class LlmCommand
{
    private static readonly HttpClient ModelListHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };

    internal static Command Create(SettingsStore? store = null, ILlmClient? client = null, ConnectionTester? tester = null)
    {
        var route = new Option<string>("--route") { DefaultValueFactory = _ => "translate",
            Description = "translate、analyze、split 或 " + LlmRoute.Syntax };
        var provider = new Option<string?>("--provider");
        provider.AcceptOnlyFromAmong("vertex", "openrouter", "aistudio", "openai", "antigravity", "claudecode", "codex");
        var model = new Option<string?>("--model");
        var thinking = new Option<string?>("--thinking");
        var location = new Option<string?>("--location") { Description = "固定本次 Vertex 请求的区域，关闭本次换区" };
        var ping = new Command("ping", "用三句固定日语检查结构化输出、延迟和费用") { route, provider, model, thinking, location };
        ping.SetAction(async (args, ct) =>
        {
            AppSettings? settings = null;
            try
            {
                settings = await (store?.LoadAsync(ct) ?? CliSettings.LoadAsync(ct));
                settings.Proxy.Normalize();
                var selected = args.GetValue(route) switch
                {
                    "translate" => settings.Translate, "analyze" => settings.Analyze, "split" => settings.Split,
                    var value => LlmRoute.Parse(value!)
                };
                if (args.GetValue(provider) is { } p)
                {
                    var target = p == "openai" ? LlmProvider.OpenAiCompatible : Enum.Parse<LlmProvider>(p, ignoreCase: true);
                    string id = selected.Model;
                    if (target == LlmProvider.OpenRouter && id.StartsWith("gemini-", StringComparison.Ordinal)) id = "google/" + id;
                    if (target is LlmProvider.AiStudio or LlmProvider.Vertex && id.StartsWith("google/gemini-", StringComparison.Ordinal)) id = id[7..];
                    selected = target.UsesSubscription() && selected.Provider != target
                        ? new(target, target switch
                        {
                            LlmProvider.Codex => CodexSettings.DefaultModel,
                            LlmProvider.ClaudeCode => ClaudeCodeSettings.DefaultModel,
                            _ => AntigravitySettings.DefaultModel
                        }, target == LlmProvider.Codex ? "LOW" : null)
                        : selected with { Provider = target, Model = id };
                }
                selected = selected with { Model = args.GetValue(model) ?? selected.Model,
                    ThinkingLevel = args.GetValue(thinking) ?? selected.ThinkingLevel };
                if (args.GetValue(location) is { } region)
                {
                    if (selected.Provider != LlmProvider.Vertex) throw new ArgumentException("--location 仅适用于 Vertex");
                    settings = settings with { Vertex = settings.Vertex with { Location = region, FallbackLocations = [] } };
                }
                selected = settings.OpenAiCompatible.Bind(selected.ValidateCliRoute());
                var proxy = HttpClient.DefaultProxy as NetworkProxy ?? new NetworkProxy(settings.Proxy, HttpClient.DefaultProxy);
                string? previousProxy = null;
                void Print(string line) => args.InvocationConfiguration.Output.WriteLine(SettingsChecks.Redact(line, settings, summarize: false));
                void ReportProxy(Uri destination)
                {
                    string status = proxy.Describe(destination);
                    if (status != previousProxy) Print($"代理：{status}");
                    previousProxy = status;
                }
                var request = new LlmRequest(selected, "请把三句日语台词译成简洁自然的简体中文字幕。保留编号。没有识别错误时 src_fix 为 null。",
                    "1. おはよう。\n2. ちょっと待って。\n3. また明日。", 8192, LlmPurpose.Ping)
                    { Budget = LlmCostBudget.FromLimits(null, settings.MaxCostPerRun), ReportEndpoint = ReportProxy };
                var result = await (client ?? new LlmRouter(settings)).GenerateJsonAsync(request, LlmSchema.TranslationItems, PingJson.Default.PingOutput, ct);
                var items = result.Value.Items.OrderBy(item => item.Id).ToArray();
                if (!items.Select(item => item.Id).SequenceEqual([1, 2, 3]) || items.Any(item => string.IsNullOrWhiteSpace(item.Zh)))
                    throw new InvalidDataException("ping 响应缺少三句有效译文或编号不符");
                foreach (var item in items)
                    Print($"{item.Id}. {item.Zh}" + (item.SourceFix == null ? "" : $"（原文修正 {item.SourceFix}）"));
                var usage = result.Usage;
                string cost = result.Cost?.ToString("$0.##########", CultureInfo.InvariantCulture) ?? "未知";
                Print($"路由 {selected}，版本 {result.ModelVersion ?? "未知"}，耗时 {result.Latency.TotalSeconds:F2} 秒");
                if (selected.Provider == LlmProvider.AiStudio)
                    Print($"请求档位 {selected.ServiceTier}，实际档位 {result.ActualServiceTier ?? "响应头未提供"}");
                if (result.StructuredOutput.HasValue)
                    Print($"结构化输出 {result.StructuredOutput}，自动调整参数：{(result.AdjustedParameters.Length == 0 ? "无" : string.Join("、", result.AdjustedParameters))}");
                Print($"区域 {result.Location ?? "—"}，尝试 {result.Attempts} 次，退避 {result.RetryWait.TotalSeconds:F3} 秒");
                Print($"输入 {usage.Input}，输出 {usage.Output}，思考 {usage.Thoughts}，缓存 {usage.Cached}，费用 {cost}");
                if (selected.Provider == LlmProvider.Antigravity)
                {
                    string cleanup = result.ConversationCleanup switch
                    {
                        ConversationCleanup.Deleted => "已删除",
                        ConversationCleanup.Failed => "清理失败",
                        ConversationCleanup.Disabled => "已关闭自动清理",
                        _ => "未返回会话 ID"
                    };
                    Print($"实际模型 {result.Model}，使用订阅额度，会话{cleanup}");
                    Print((await SettingsChecks.AntigravityUsageAsync(settings, ct)).Message);
                }
                if (selected.Provider == LlmProvider.Codex)
                    Print((await SettingsChecks.CodexStatusAsync(settings, ct)).Message);
                if (selected.Provider == LlmProvider.ClaudeCode)
                {
                    Print($"实际模型 {result.Model}，使用 Claude 订阅额度");
                    foreach (var quota in result.Quota ?? []) Print(SettingsChecks.DescribeQuota(quota));
                }
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                args.InvocationConfiguration.Error.WriteLine(settings == null ? "无法读取设置，请检查 settings.json。" :
                    SettingsChecks.Redact(ex.Message, settings, summarize: !PipelineErrors.ShowsFullMessage(PipelineErrors.Classify(ex))));
                return 1;
            }
        });
        var modelsProvider = new Option<string>("--provider") { DefaultValueFactory = _ => "openai" };
        modelsProvider.AcceptOnlyFromAmong("openai", "antigravity", "claudecode", "codex");
        var models = new Command("models", "获取 OpenAI 兼容端点、Antigravity、Claude Code 或 Codex 的模型列表") { modelsProvider };
        models.SetAction(async (args, ct) =>
        {
            var settings = await (store?.LoadAsync(ct) ?? CliSettings.LoadAsync(ct));
            if (args.GetValue(modelsProvider) == "codex")
            {
                var status = await SettingsChecks.CodexStatusAsync(settings, ct);
                if (status.Models.Length == 0)
                {
                    args.InvocationConfiguration.Error.WriteLine(status.Message);
                    return 1;
                }
                foreach (var item in status.Models) args.InvocationConfiguration.Output.WriteLine(item.Id);
                return 0;
            }
            var result = args.GetValue(modelsProvider) switch
            {
                "antigravity" => await SettingsChecks.AntigravityModelsAsync(settings, ct),
                "claudecode" => await SettingsChecks.ClaudeCodeModelsAsync(settings, ct),
                _ => await (tester ?? new ConnectionTester(ModelListHttp)).OpenAiModelsAsync(settings.OpenAiCompatible, ct)
            };
            if (!result.Success || result.Models.Length == 0)
                (result.Success ? args.InvocationConfiguration.Output : args.InvocationConfiguration.Error).WriteLine(result.Message);
            foreach (string id in result.Models) args.InvocationConfiguration.Output.WriteLine(id);
            return result.Success ? 0 : 1;
        });
        return new Command("llm", "LLM 客户端诊断") { ping, models };
    }
}

internal sealed record PingItem(int Id, string Zh, [property: JsonPropertyName("src_fix")] string? SourceFix);
internal sealed record PingOutput(PingItem[] Items);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PingOutput))]
internal partial class PingJson : JsonSerializerContext;
