using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmLiveTests
{
    [Theory(Timeout = 1_200_000), Trait("Category", "Live")]
    [InlineData(LlmProvider.Vertex, "gemini-3.5-flash-lite", ServiceTier.Standard)]
    [InlineData(LlmProvider.OpenRouter, "google/gemini-3.5-flash-lite", ServiceTier.Standard)]
    [InlineData(LlmProvider.AiStudio, "gemini-3.5-flash-lite", ServiceTier.Standard)]
    [InlineData(LlmProvider.AiStudio, "gemini-3.5-flash-lite", ServiceTier.Flex)]
    public async Task GeneratesStructuredJson(LlmProvider provider, string model, ServiceTier tier)
    {
        if (provider == LlmProvider.Vertex && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")))
            Assert.Skip("未设置 Vertex 凭据环境变量");
        if (provider == LlmProvider.AiStudio && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")))
            Assert.Skip("未设置 GEMINI_API_KEY");
        if (Environment.GetEnvironmentVariable("V2S_LIVE") != "1") Assert.Skip("需要 V2S_LIVE=1 才会调用付费 API");
        if (provider == LlmProvider.OpenRouter && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OR_API")))
            Assert.Skip("未设置 OR_API");
        var ct = TestContext.Current.CancellationToken;
        var client = new LlmRouter(new AppSettings { AiStudio = new() { MaxAttempts = 1 } });
        var request = new LlmRequest(new(provider, model, "MINIMAL", ServiceTier: tier), "把日语翻译成中文，返回指定结构。",
            "1. また明日。", 2048, LlmPurpose.Ping);
        var result = await client.GenerateJsonAsync(request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, ct);
        var item = Assert.Single(result.Value.GetProperty("items").EnumerateArray());
        Assert.Equal(1, item.GetProperty("id").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("zh").GetString()));
        Assert.True(result.Usage.Input > 0);
        Assert.True(result.Usage.Output > 0);
    }
}
