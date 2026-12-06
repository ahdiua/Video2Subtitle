using Video2Subtitle.Core.Llm;

namespace Video2Subtitle.Core.Settings;

public sealed record LlmPricing(decimal Input, decimal Output, decimal? CachedInput = null, decimal RegionalMultiplier = 1m,
    decimal BatchMultiplier = .5m)
{
    public decimal Estimate(LlmUsage usage, bool regional = false) =>
        ((usage.Input - usage.Cached) * Input + usage.Cached * (CachedInput ?? Input)
            + ((decimal)usage.Output + usage.Thoughts) * Output)
        * (regional ? RegionalMultiplier : 1m) / 1_000_000m;

    public decimal EstimateBatch(LlmUsage usage, bool regional = false) =>
        (((usage.Input - usage.Cached) * Input + ((decimal)usage.Output + usage.Thoughts) * Output) * BatchMultiplier
            + usage.Cached * (CachedInput ?? Input)) * (regional ? RegionalMultiplier : 1m) / 1_000_000m;

    // Vertex 标准在线文本价格（美元/百万 token），2026-12-06：https://cloud.google.com/model-garden/pricing
    // OpenRouter 同日公开目录：https://openrouter.ai/api/v1/models
    internal static Dictionary<string, LlmPricing> Defaults() => new()
    {
        ["gemini-4-argon"] = new(4m, 20m, .20m, 1.1m),
        ["gemini-4-hydrogen"] = new(1.5m, 7.5m, .075m, 1.1m),
        ["gemini-3.5-flash"] = new(1.5m, 9m, .15m, 1.1m),
        ["gemini-3.5-flash-lite"] = new(.30m, 2.5m, .03m, 1.1m),
        ["google/gemini-4-argon"] = new(4m, 20m, .20m),
        ["google/gemini-4-hydrogen"] = new(1.5m, 7.5m, .075m),
        ["google/gemini-3.5-flash"] = new(1.5m, 9m, .15m),
        ["google/gemini-3.5-flash-lite"] = new(.30m, 2.5m, .03m)
    };
}
