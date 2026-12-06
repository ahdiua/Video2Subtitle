using System.CommandLine;
using System.Globalization;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;

internal static class LlmCommand
{
    internal static Command Create(SettingsStore? store = null, ILlmClient? client = null)
    {
        var route = new Option<string>("--route") { DefaultValueFactory = _ => "translate",
            Description = "translate、analyze、split 或 provider:model[:level[:tier]]" };
        var provider = new Option<string?>("--provider");
        provider.AcceptOnlyFromAmong("vertex", "openrouter", "aistudio");
        var model = new Option<string?>("--model");
        var thinking = new Option<string?>("--thinking");
        var location = new Option<string?>("--location") { Description = "固定本次 Vertex 请求的区域，关闭本次换区" };
        var ping = new Command("ping", "用三句固定日语检查结构化输出、延迟和费用") { route, provider, model, thinking, location };
        ping.SetAction(async (args, ct) =>
        {
            try
            {
                var settings = await (store ?? new SettingsStore()).LoadAsync(ct);
                var selected = args.GetValue(route) switch
                {
                    "translate" => settings.Translate, "analyze" => settings.Analyze, "split" => settings.Split,
                    var value => LlmRoute.Parse(value!)
                };
                if (args.GetValue(provider) is { } p)
                {
                    var target = Enum.Parse<LlmProvider>(p, ignoreCase: true);
                    string id = selected.Model;
                    if (target == LlmProvider.OpenRouter && id.StartsWith("gemini-", StringComparison.Ordinal)) id = "google/" + id;
                    if (target != LlmProvider.OpenRouter && id.StartsWith("google/gemini-", StringComparison.Ordinal)) id = id[7..];
                    selected = selected with { Provider = target, Model = id };
                }
                selected = selected with { Model = args.GetValue(model) ?? selected.Model,
                    ThinkingLevel = args.GetValue(thinking) ?? selected.ThinkingLevel };
                if (args.GetValue(location) is { } region)
                {
                    if (selected.Provider != LlmProvider.Vertex) throw new ArgumentException("--location 仅适用于 Vertex");
                    settings = settings with { Vertex = settings.Vertex with { Location = region, FallbackLocations = [] } };
                }
                var request = new LlmRequest(selected, "请把三句日语台词译成简洁自然的简体中文字幕。保留编号。没有识别错误时 src_fix 为 null。",
                    "1. おはよう。\n2. ちょっと待って。\n3. また明日。", 8192, LlmPurpose.Ping);
                var result = await (client ?? new LlmRouter(settings)).GenerateJsonAsync(request, LlmSchema.TranslationItems, PingJson.Default.PingOutput, ct);
                var items = result.Value.Items.OrderBy(item => item.Id).ToArray();
                if (!items.Select(item => item.Id).SequenceEqual([1, 2, 3]) || items.Any(item => string.IsNullOrWhiteSpace(item.Zh)))
                    throw new InvalidDataException("ping 响应缺少三句有效译文或编号不符");
                var output = args.InvocationConfiguration.Output;
                foreach (var item in items)
                    output.WriteLine($"{item.Id}. {item.Zh}" + (item.SourceFix == null ? "" : $"（原文修正 {item.SourceFix}）"));
                var usage = result.Usage;
                string cost = result.Cost?.ToString("$0.##########", CultureInfo.InvariantCulture) ?? "未知";
                output.WriteLine($"模型 {result.Model}，版本 {result.ModelVersion ?? "未知"}，耗时 {result.Latency.TotalSeconds:F2} 秒");
                if (selected.Provider == LlmProvider.AiStudio)
                    output.WriteLine($"请求档位 {selected.ServiceTier}，实际档位 {result.ActualServiceTier ?? "响应头未提供"}");
                output.WriteLine($"区域 {result.Location ?? "—"}，尝试 {result.Attempts} 次，退避 {result.RetryWait.TotalSeconds:F3} 秒");
                output.WriteLine($"输入 {usage.Input}，输出 {usage.Output}，思考 {usage.Thoughts}，缓存 {usage.Cached}，费用 {cost}");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                args.InvocationConfiguration.Error.WriteLine(ex.Message);
                return 1;
            }
        });
        return new Command("llm", "LLM 客户端诊断") { ping };
    }
}

internal sealed record PingItem(int Id, string Zh, [property: JsonPropertyName("src_fix")] string? SourceFix);
internal sealed record PingOutput(PingItem[] Items);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PingOutput))]
internal partial class PingJson : JsonSerializerContext;
