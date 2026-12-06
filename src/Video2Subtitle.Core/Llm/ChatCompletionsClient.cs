using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal abstract class ChatCompletionsClient(AppSettings settings, LlmCallLog log, HttpClient? http)
    : LlmHttpClient(settings, log, http)
{
    protected virtual ChatParameters Parameters(LlmRoute route) => new();
    protected abstract void AddProviderParameters(JsonObject body, string? effort);
    protected virtual decimal? ReportedCost(JsonNode? usage) => null;

    protected override LlmPayload Payload(LlmRequest request, LlmSchema schema)
    {
        var options = Parameters(request.Route);
        var format = schema.ToOpenRouter(request.Purpose.ToString().ToLowerInvariant());
        string system = request.System;
        if (options.Format != StructuredOutputMode.JsonSchema)
            system += "\n请仅返回符合以下 JSON Schema 的 JSON：\n" + format["json_schema"]!["schema"]!.ToJsonString();
        var body = new JsonObject
        {
            ["model"] = request.Route.Model,
            [options.CompletionTokens ? "max_completion_tokens" : "max_tokens"] = request.MaxOutputTokens,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = request.User })
        };
        if (options.Format == StructuredOutputMode.JsonSchema) body["response_format"] = format;
        if (options.Format == StructuredOutputMode.JsonObject) body["response_format"] = new JsonObject { ["type"] = "json_object" };
        if (!options.OmitTemperature) body["temperature"] = request.Route.Temperature ?? .3;
        string? effort = request.Route.ThinkingLevel?.ToLowerInvariant();
        AddProviderParameters(body, options.OmitEffort ? null : effort);
        List<string> adjustments = [];
        if (options.OmitTemperature) adjustments.Add("temperature");
        if (options.OmitEffort && effort != null) adjustments.Add("reasoning_effort");
        if (options.CompletionTokens) adjustments.Add("max_tokens → max_completion_tokens");
        return new(body, options.Format, adjustments.ToArray());
    }

    protected override LlmCompletion Parse(JsonObject body)
    {
        var choice = (body["choices"] as JsonArray)?.FirstOrDefault();
        var usage = body["usage"];
        long thoughts = (long?)usage?["completion_tokens_details"]?["reasoning_tokens"] ?? 0;
        long completion = (long?)usage?["completion_tokens"] ?? 0;
        long cached = (long?)usage?["prompt_tokens_details"]?["cached_tokens"] ?? (long?)usage?["prompt_cache_hit_tokens"] ?? 0;
        string content = (string?)choice?["message"]?["content"] ?? "";
        return new(content, (string?)body["model"], (string?)choice?["finish_reason"],
            usage == null ? null : new((long?)usage["prompt_tokens"] ?? 0, Math.Max(0, completion - thoughts), thoughts, cached),
            ReportedCost(usage), PromptBlocked: choice?["message"]?["refusal"] != null);
    }

    // 只取一个完整 JSON 值，尊重 JSON 字符串里的括号、围栏和 <think> 字面文本。
    protected override string JsonText(string content, LlmSchema schema)
    {
        ReadOnlySpan<byte> remaining = Encoding.UTF8.GetBytes(content);
        while (remaining.Length > 0)
        {
            if (remaining.StartsWith("<think>"u8))
            {
                int close = remaining.IndexOf("</think>"u8);
                if (close < 0) return "";
                remaining = remaining[(close + 8)..];
                continue;
            }
            var first = (char)remaining[0];
            bool candidate = schema.Type switch
            {
                "object" => first == '{', "array" => first == '[', "string" => first == '"',
                "integer" or "number" => char.IsAsciiDigit(first) || first == '-', "boolean" => first is 't' or 'f', _ => false
            };
            if (candidate)
            {
                var reader = new Utf8JsonReader(remaining);
                try
                {
                    using var value = JsonDocument.ParseValue(ref reader);
                    return value.RootElement.GetRawText();
                }
                catch (JsonException) { return Encoding.UTF8.GetString(remaining); }
            }
            remaining = remaining[1..];
        }
        return content;
    }
}

internal sealed record ChatParameters(StructuredOutputMode Format = StructuredOutputMode.JsonSchema,
    bool OmitTemperature = false, bool OmitEffort = false, bool CompletionTokens = false);
