using Video2Subtitle.Core.Llm;

namespace Video2Subtitle.Core.Settings;

public sealed record LlmPricing(decimal Input, decimal Output, decimal? CachedInput = null, decimal RegionalMultiplier = 1m,
    decimal BatchMultiplier = .5m, decimal FlexMultiplier = .5m, decimal PriorityMultiplier = 2m)
{
    // Gemini 3 起 Google Search Grounding 按每 1000 次搜索 $14 计费（每月 5000 次免费额度不扣，偏保守）。
    internal const decimal GeminiWebSearchCostPerQuery = 0.014m;
    internal const int MaxWebSearchUses = 8;
    internal const decimal WebSearchBudgetReserve = MaxWebSearchUses * GeminiWebSearchCostPerQuery;

    public decimal Estimate(LlmUsage usage, bool regional = false, ServiceTier tier = ServiceTier.Standard) =>
        ((usage.Input - usage.Cached) * Input + usage.Cached * (CachedInput ?? Input)
            + ((decimal)usage.Output + usage.Thoughts) * Output)
        * (regional ? RegionalMultiplier : 1m) * TierMultiplier(tier) / 1_000_000m;

    internal decimal TierMultiplier(ServiceTier tier) => tier switch
    {
        ServiceTier.Standard => 1m,
        ServiceTier.Flex when FlexMultiplier > 0 => FlexMultiplier,
        ServiceTier.Priority when PriorityMultiplier > 0 => PriorityMultiplier,
        _ => throw new ArgumentException(Messages.ServiceTierPriceMultipliersMustBePositive)
    };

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
