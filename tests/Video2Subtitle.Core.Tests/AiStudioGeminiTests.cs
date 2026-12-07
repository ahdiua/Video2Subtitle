using System.CommandLine;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class LlmClientTests
{
    private readonly string studioEnvironment = "V2S_TEST_AI_" + Guid.NewGuid().ToString("N");

    private AppSettings StudioSettings()
    {
        Environment.SetEnvironmentVariable(studioEnvironment, key);
        return new() { AiStudio = new() { ApiKey = new("env:" + studioEnvironment) } };
    }

    private static LlmRequest StudioRequest(ServiceTier tier) => Request with
    {
        Route = Request.Route with { Provider = LlmProvider.AiStudio, ServiceTier = tier }
    };

    [Fact]
    public async Task PingPrintsObservedTierAndLatencyForExplicitAiStudioRoute()
    {
        var settings = StudioSettings() with { Proxy = new(ProxyMode.Socks5, "127.0.0.1:7890") };
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(settings, Ct);
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            Assert.Equal("priority", (string?)JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!["service_tier"]);
            var response = JsonNode.Parse(Success)!;
            response["candidates"]![0]!["content"]!["parts"] = new JsonArray(new JsonObject
            {
                ["text"] = """{"items":[{"id":1,"zh":"早"},{"id":2,"zh":"等一下"},{"id":3,"zh":"明天见"}]}"""
            });
            var reply = Reply(response.ToJsonString());
            reply.Headers.Add("x-gemini-service-tier", "standard");
            return reply;
        }));
        var cli = new RootCommand { LlmCommand.Create(store, new LlmRouter(settings, Paths, http)) };
        using var output = new StringWriter();
        var args = cli.Parse("llm ping --route aistudio:gemini-4-argon:MEDIUM:priority");
        Assert.Equal(0, await args.InvokeAsync(new() { Output = output, Error = output }, Ct));
        Assert.Contains("请求档位 Priority，实际档位 standard", output.ToString());
        Assert.Contains("代理：SOCKS5 127.0.0.1:7890", output.ToString());
        Assert.Contains("耗时", output.ToString());
        Assert.DoesNotContain(key, output.ToString());
    }

    [Theory]
    [InlineData(ServiceTier.Standard, null)]
    [InlineData(ServiceTier.Flex, "flex")]
    [InlineData(ServiceTier.Priority, "standard")]
    public async Task AiStudioSendsGeminiPayloadAndReportsObservedTier(ServiceTier tier, string? actual)
    {
        var settings = StudioSettings();
        settings = settings with { AiStudio = settings.AiStudio with { FlexTimeoutSeconds = 720 } };
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            Assert.Equal(HttpMethod.Post, msg.Method);
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-argon:generateContent", msg.RequestUri!.AbsoluteUri);
            Assert.DoesNotContain(key, msg.RequestUri.AbsoluteUri);
            Assert.Equal(key, Assert.Single(msg.Headers.GetValues("x-goog-api-key")));
            Assert.Null(msg.Headers.Authorization);
            Assert.Equal(tier == ServiceTier.Flex, msg.Headers.Contains("X-Server-Timeout"));
            if (tier == ServiceTier.Flex) Assert.Equal("720", Assert.Single(msg.Headers.GetValues("X-Server-Timeout")));
            var payload = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (tier != ServiceTier.Standard)
            {
                Assert.Equal(tier.ToString().ToLowerInvariant(), (string?)payload["service_tier"]);
                payload.Remove("service_tier");
            }
            Assert.True(JsonNode.DeepEquals(GeminiClient.RenderRequest(Request, LlmSchema.TranslationItems), payload));
            var response = Reply();
            if (actual != null) response.Headers.Add("x-gemini-service-tier", actual);
            return response;
        }));
        var request = StudioRequest(tier);
        var client = new AiStudioGeminiClient(settings, new(false, Paths), http);
        Assert.Equal(TimeSpan.FromSeconds(tier == ServiceTier.Flex ? 750 : 300), client.RequestTimeout(request.Route));
        var result = await Generate(new LlmRouter(settings, Paths, http), request);
        Assert.Empty(result.Value.GetProperty("items").EnumerateArray());
        Assert.Equal(new(125, 25, 0, 5), result.Usage);
        Assert.Equal(.000981m * (tier == ServiceTier.Flex ? .5m : 1), result.Cost);
        Assert.Null(result.Location);
        Assert.Equal(actual, result.ActualServiceTier);
        var line = JsonNode.Parse(await File.ReadAllTextAsync(Paths.Llm, Ct))!;
        Assert.Equal(tier.ToString().ToLowerInvariant(), (string?)line["requestedServiceTier"]);
        Assert.Equal(actual, (string?)line["actualServiceTier"]);
        Assert.Null(line["location"]);
        Assert.Null(line["nextLocation"]);
    }

    [Fact]
    public async Task AiStudioRespectsRetryInfoAndRetryAfterAcrossCapacityFailures()
    {
        int attempt = 0;
        var waits = new List<TimeSpan>();
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("flex", (string?)body["service_tier"]);
            var response = ++attempt switch
            {
                1 => Reply("system at capacity", 503),
                2 => Reply("""{"error":{"details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"2.125s"}]}}""", 429),
                _ => Reply()
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            return response;
        }));
        var client = new AiStudioGeminiClient(StudioSettings(), new(false, Paths), http)
        {
            Delay = (delay, _) => { waits.Add(delay); return Task.CompletedTask; }
        };
        var result = await Generate(client, StudioRequest(ServiceTier.Flex));
        Assert.Equal([TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(2125)], waits);
        Assert.Equal(TimeSpan.FromMilliseconds(6125), result.RetryWait);
        Assert.Equal(3, result.Attempts);
        Assert.Null(result.ActualServiceTier);
        Assert.Equal(.0004905m, result.Cost);
    }

    [Fact]
    public async Task FlexExhaustsAttemptsWithoutEscalatingOrLeakingTheKey()
    {
        var settings = StudioSettings();
        settings = settings with { AiStudio = settings.AiStudio with { MaxAttempts = 2 } };
        var handler = new Handler(async (msg, ct) =>
        {
            Assert.Equal("flex", (string?)JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!["service_tier"]);
            return Reply(new JsonObject { ["x-goog-api-key"] = key, ["error"] = "system at capacity " + key }.ToJsonString(), 503);
        });
        using var http = new HttpClient(handler);
        var client = new AiStudioGeminiClient(settings, new(true, Paths), http) { Delay = (_, _) => Task.CompletedTask };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(client, StudioRequest(ServiceTier.Flex)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(2, handler.Count);
        Assert.DoesNotContain(key, error.ToString());
        await AssertSafeLogs();
        Assert.DoesNotContain(key, HttpDiagnostics.Summary("X-Goog-Api-Key: " + key, ""));
        foreach (var line in await File.ReadAllLinesAsync(Paths.Llm, Ct))
            Assert.Equal("flex", (string?)JsonNode.Parse(line)!["requestedServiceTier"]);
    }

    [Theory]
    [InlineData(ServiceTier.Flex, null, .5)]
    [InlineData(ServiceTier.Priority, "priority", 2)]
    [InlineData(ServiceTier.Priority, null, 2)]
    [InlineData(ServiceTier.Priority, "standard", 1)]
    public async Task AiStudioReservesRequestedTierAndSettlesBilledTier(ServiceTier tier, string? actual, double chargedMultiplier)
    {
        var settings = StudioSettings();
        var request = StudioRequest(tier);
        var price = settings.LlmPricing[request.Route.Model];
        var payload = GeminiClient.RenderRequest(request, LlmSchema.TranslationItems);
        payload["service_tier"] = tier.ToString().ToLowerInvariant();
        var expected = LlmHttpClient.ExpectedUsage(request, payload.ToJsonString(LogJson.Options));
        decimal reservation = price.Estimate(expected) * (tier == ServiceTier.Priority ? 2 : .5m);
        var handler = new Handler((_, _) =>
        {
            var reply = Reply(Success.Replace("\"candidatesTokenCount\":25", "\"candidatesTokenCount\":25,\"thoughtsTokenCount\":11"));
            if (actual != null) reply.Headers.Add("x-gemini-service-tier", actual);
            return Task.FromResult(reply);
        });
        using var http = new HttpClient(handler);
        var router = new LlmRouter(settings, Paths, http);
        await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(router, request with { Budget = new(reservation - .00000001m) }));
        Assert.Equal(0, handler.Count);
        var budget = new LlmCostBudget(reservation);
        var result = await Generate(router, request with { Budget = budget });
        Assert.Equal(1, handler.Count);
        Assert.Equal(11, result.Usage.Thoughts);
        decimal cost = (decimal)chargedMultiplier * price.Estimate(new(125, 25, 11, 5));
        Assert.Equal(cost, result.Cost);
        Assert.Equal(cost, budget.KnownCost);
        Assert.Equal(cost, (decimal?)JsonNode.Parse(await File.ReadAllTextAsync(Paths.Llm, Ct))!["cost"]);
    }

    [Fact]
    public async Task AiStudioRejectsMissingKeyBeforeSending()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("不应发送")));
        var settings = new AppSettings { AiStudio = new() { ApiKey = new("env:" + studioEnvironment) } };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(new LlmRouter(settings, Paths, http), StudioRequest(ServiceTier.Flex)));
        Assert.Contains("环境变量 GEMINI_API_KEY", error.Message);
    }

    [Fact]
    public async Task AiStudioUsesPersistedDpapiKeyOnlyInHeader()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("DPAPI 需要 Windows");
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(new AppSettings { AiStudio = new() { ApiKey = SecretRef.Protect(key) } }, Ct);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(store.FilePath, Ct))!;
        Assert.StartsWith("dpapi:", (string?)json["aiStudio"]!["apiKey"]);
        var settings = await store.LoadAsync(Ct);
        Assert.DoesNotContain(key, settings.ToString());
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            Assert.Equal(key, Assert.Single(msg.Headers.GetValues("x-goog-api-key")));
            Assert.Empty(msg.RequestUri!.Query);
            return Task.FromResult(Reply());
        }));
        await Generate(new LlmRouter(settings, Paths, http), StudioRequest(ServiceTier.Standard));
        await AssertSafeLogs();
    }
}
