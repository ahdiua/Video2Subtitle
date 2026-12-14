using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class SettingsAndModelsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-settings-");
    private static readonly V2sJsonContext Json = V2sJsonContext.Default;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BucketOnlySettingsKeepAllLegacyRoutesAcrossSave()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"vertex":{"batchBucket":"gs://old-bucket"}}""", Ct);
        var old = await store.LoadAsync(Ct);
        Assert.Equal((LlmRoute.AnalysisDefault, LlmRoute.AnalysisDefault, LlmRoute.SplitDefault), (old.Translate, old.Analyze, old.Split));
        await store.SaveAsync(old, Ct);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.FilePath, Ct));
        foreach (string name in new[] { "translate", "analyze", "split" })
            Assert.Equal("Vertex", json.RootElement.GetProperty(name).GetProperty("provider").GetString());
        var loaded = await store.LoadAsync(Ct);
        Assert.Equal((old.Translate, old.Analyze, old.Split, "gs://old-bucket"), (loaded.Translate, loaded.Analyze, loaded.Split, loaded.Vertex.BatchBucket));
    }

    [Fact]
    public async Task ExplicitRoutesAndPartialEndpointSettingsRoundTrip()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """
            {"translate":{"provider":"OpenAiCompatible","model":"qwen3:14b"},"analyze":{"provider":"AiStudio","model":"other"},
             "openAiCompatible":{"baseUrl":"http://localhost:11434/v1/chat/completions///","apiKey":"env:OLD_TEST_KEY","structuredOutput":"JsonObject",
             "pricesByEndpoint":{"http://localhost:11434/v1":{"qwen3:14b":{"input":0,"output":1.2}}}}}
            """, Ct);
        var settings = await store.LoadAsync(Ct);
        Assert.Equal(LlmRoute.SplitDefault, settings.Split);
        Assert.Equal(LlmRoute.Parse("aistudio:other"), settings.Analyze);
        Assert.Equal(LlmRoute.Parse("openai:qwen3:14b") with { Endpoint = "http://localhost:11434/v1" }, settings.Translate);
        var endpoint = settings.OpenAiCompatible;
        Assert.Equal(("http://localhost:11434/v1", StructuredOutputMode.JsonObject, 600, 1),
            (endpoint.BaseUrl, endpoint.StructuredOutput, endpoint.TimeoutSeconds, endpoint.MaxConcurrency));
        Assert.Null(endpoint.CurrentKey.Reference);
        Assert.Equal(new ModelTokenRates(0, 1.2m), endpoint.RatesFor("qwen3:14b"));
        Assert.Contains("Vertex", Assert.Throws<ArgumentException>(() => settings.ResolveTranslationMode(true, false)).Message);
        Assert.Throws<ArgumentException>(() => (settings.Translate with { ServiceTier = ServiceTier.Flex }).ValidateServiceTier());
        await store.SaveAsync(settings with { OpenAiCompatible = endpoint.WithKey(new("env:OPENAI_API_KEY")) }, Ct);
        var loaded = await store.LoadAsync(Ct);
        Assert.Equal("env:OPENAI_API_KEY", loaded.OpenAiCompatible.CurrentKey.Reference);
        Assert.Equal(endpoint.RatesFor("qwen3:14b"), loaded.OpenAiCompatible.RatesFor("qwen3:14b"));
        Assert.Equal(settings.Translate, loaded.Translate);
        Assert.Contains("http", Assert.Throws<ArgumentException>(() => OpenAiEndpointSettings.Normalize("ftp://example.invalid")).Message);
        var invalid = settings with { OpenAiCompatible = endpoint with { BaseUrl = "" } };
        Assert.Contains("BaseUrl", (await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(invalid, Ct))).Message);
    }

    [Theory]
    [InlineData("qwen3:14b", "qwen3:14b", null)]
    [InlineData("gpt-5-mini#low", "gpt-5-mini", "LOW")]
    [InlineData("org:qwen3:14b#hIgH", "org:qwen3:14b", "HIGH")]
    [InlineData("qwen3:flex", "qwen3:flex", null)]
    [InlineData("minimal", "minimal", null)]
    [InlineData("vendor/model:low", "vendor/model:low", null)]
    [InlineData("qwen3:8b#low", "qwen3:8b", "LOW")]
    public void OpenAiCliRoutePreservesModelTags(string text, string model, string? level)
    {
        var route = LlmRoute.Parse("openai:" + text);
        Assert.Equal(new LlmRoute(LlmProvider.OpenAiCompatible, model, level), route);
        Assert.Equal(route, LlmRoute.Parse(route.ToString()));
    }

    [Theory]
    [InlineData("openai:", false)]
    [InlineData("openai:#high", false)]
    [InlineData("openai:model#", false)]
    [InlineData("openai:model#low:flex", false)]
    [InlineData("openai:model#priority", false)]
    [InlineData("openai:model:high", true)]
    public void CompatibleRouteRejectsInvalidEffortOrMissingModel(string text, bool requireLevel) =>
        Assert.Throws<ArgumentException>(() => LlmRoute.Parse(text, requireLevel));

    [Theory]
    [InlineData(double.NaN, false, false)]
    [InlineData(double.PositiveInfinity, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1.5, false, false)]
    [InlineData(1, true, true)]
    [InlineData(64, true, true)]
    [InlineData(65, true, false)]
    [InlineData(86400, true, false)]
    [InlineData(86401, false, false)]
    public void OpenAiNumberBoxesRequireBoundedWholeValues(double value, bool timeout, bool concurrency)
    {
        Assert.Equal(timeout, SettingsLimits.OpenAiTimeoutError(value) == "");
        Assert.Equal(concurrency, SettingsLimits.OpenAiConcurrencyError(value) == "");
    }

    [Fact]
    public void KeyStatusDistinguishesRemoteAndLocalEndpoints()
    {
        string name = "V2S_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Guid.NewGuid().ToString("N"));
        try
        {
            var remote = new OpenAiEndpointSettings { BaseUrl = "http://example.invalid/v1" }.WithKey(new("env:" + name));
            Assert.Contains("明文", SettingsChecks.OpenAiEndpoint(remote));
            var cleared = remote.WithKey(SecretRef.Unconfigured);
            Assert.Empty(cleared.KeysByEndpoint);
            Assert.Contains("还没有设置密钥", SettingsChecks.OpenAiKey(cleared));
            Assert.DoesNotContain("明文", SettingsChecks.OpenAiEndpoint(cleared));
            var local = remote with { BaseUrl = "http://[::1]:8000/v1" };
            Assert.Contains("无密钥访问", SettingsChecks.OpenAiKey(local));
            Assert.DoesNotContain("明文", SettingsChecks.OpenAiEndpoint(local.WithKey(new("env:" + name))));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Theory]
    [InlineData("https://example.invalid/v1?tenant=private-marker")]
    [InlineData("https://example.invalid/v1/chat/completions?")]
    public void EndpointWithQueryIsRejectedWithoutEchoingIt(string url)
    {
        var ex = Assert.Throws<ArgumentException>(() => OpenAiEndpointSettings.Normalize(url));
        Assert.Contains("端点地址不能带查询参数", ex.Message);
        Assert.Contains("密钥栏", ex.Message);
        Assert.DoesNotContain("private-marker", ex.Message);
        Assert.Throws<ArgumentException>(() => new OpenAiEndpointSettings { BaseUrl = url });
    }

    [Fact]
    public async Task ThemeDefaultsToFollowSystemButKeepsSavedChoice()
    {
        Assert.Equal(2, new AppSettings().ThemeIndex);
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        Assert.Equal(2, (await store.LoadAsync(Ct)).ThemeIndex);
        await File.WriteAllTextAsync(store.FilePath, """{"proxy":{}}""", Ct);
        Assert.Equal(2, (await store.LoadAsync(Ct)).ThemeIndex);
        await File.WriteAllTextAsync(store.FilePath, """{"themeIndex":0}""", Ct);
        Assert.Equal(0, (await store.LoadAsync(Ct)).ThemeIndex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyQueryEndpointLoadsInIsolationAndRequiresCorrection(bool selected)
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        var config = selected ? JsonNode.Parse("""
            {"translate":{"provider":"OpenAiCompatible","model":"local"},"themeIndex":2,"vertex":{"batchBucket":"gs://old"}}
            """)!.AsObject() : new JsonObject();
        config["openAiCompatible"] = JsonNode.Parse("""{"baseUrl":"https://example.invalid/v1?tenant=private-marker","apiKey":"env:OLD_TEST_KEY"}""");
        await File.WriteAllTextAsync(store.FilePath, config.ToJsonString(), Ct);
        var settings = await store.LoadAsync(Ct);
        var invalid = settings.OpenAiCompatible;
        Assert.Null(invalid.Identity);
        Assert.Null(invalid.CurrentKey.Reference);
        Assert.Empty(invalid.KeysByEndpoint);
        Assert.DoesNotContain("private-marker", invalid.BaseUrl);
        Assert.Contains("端点地址不能带查询参数", invalid.BaseUrlError);
        Assert.Equal(invalid.BaseUrlError, SettingsChecks.OpenAiEndpoint(invalid));
        var route = selected ? settings.Translate : invalid.Bind(LlmRoute.Parse("openai:local"));
        Assert.Equal(invalid.BaseUrlError, Assert.Throws<ArgumentException>(() => invalid.CheckRoute(route, false)).Message);
        Assert.Throws<ArgumentException>(() => invalid.WithKey(new("env:OPENAI_API_KEY")));
        if (selected)
        {
            Assert.Equal(2, settings.ThemeIndex);
            Assert.Equal("gs://old", settings.Vertex.BatchBucket);
            Assert.Equal(LlmProvider.OpenAiCompatible, settings.Translate.Provider);
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(settings, Ct));
        }
        else
        {
            Assert.Equal(LlmRoute.AnalysisDefault, settings.Translate);
            await store.SaveAsync(settings, Ct);
            Assert.DoesNotContain("private-marker", await File.ReadAllTextAsync(store.FilePath, Ct));
            Assert.Equal(invalid.BaseUrlError, (await store.LoadAsync(Ct)).OpenAiCompatible.BaseUrlError);
        }
        var fixedSettings = settings with { OpenAiCompatible = invalid with { BaseUrl = "https://example.invalid/v1" } };
        await store.SaveAsync(fixedSettings, Ct);
        Assert.Null((await store.LoadAsync(Ct)).OpenAiCompatible.BaseUrlError);
    }

    [Fact]
    public async Task OldSettingsGainAiStudioDefaultsAndRoundTripNonstandardRoute()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"translate":{"provider":"Vertex","model":"gemini-4-argon"},"llmPricing":{"custom":{"input":3,"output":8}}}""", Ct);
        var settings = await store.LoadAsync(Ct);
        var defaults = JsonSerializer.SerializeToElement(settings, Json.AppSettings);
        Assert.Equal("env:GEMINI_API_KEY", defaults.GetProperty("aiStudio").GetProperty("apiKey").GetString());
        Assert.Equal(900, settings.AiStudio.FlexTimeoutSeconds);
        Assert.Equal(ServiceTier.Standard, settings.Translate.ServiceTier);
        Assert.False(defaults.GetProperty("translate").TryGetProperty("serviceTier", out _));
        Assert.Equal((.5m, 2m), (settings.LlmPricing["custom"].FlexMultiplier, settings.LlmPricing["custom"].PriorityMultiplier));
        await File.WriteAllTextAsync(store.FilePath, """{"aiStudio":{"maxAttempts":2}}""", Ct);
        settings = await store.LoadAsync(Ct);
        Assert.Equal((2, 900, 300), (settings.AiStudio.MaxAttempts, settings.AiStudio.FlexTimeoutSeconds, settings.AiStudio.RetryWaitBudgetSeconds));
        var route = LlmRoute.Parse("aistudio:gemini-4-argon:MEDIUM:flex");
        await store.SaveAsync(settings with { Translate = route }, Ct);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(store.FilePath, Ct));
        var configured = saved.RootElement.GetProperty("translate");
        Assert.Equal("AiStudio", configured.GetProperty("provider").GetString());
        Assert.Equal("Flex", configured.GetProperty("serviceTier").GetString());
        Assert.Equal(route, (await store.LoadAsync(Ct)).Translate);
    }

    [Theory]
    [InlineData("vertex:model", LlmProvider.Vertex, null, ServiceTier.Standard)]
    [InlineData("openrouter:google/model#LOW", LlmProvider.OpenRouter, "LOW", ServiceTier.Standard)]
    [InlineData("aistudio:gemini-4-argon:MEDIUM:flex", LlmProvider.AiStudio, "MEDIUM", ServiceTier.Flex)]
    [InlineData("aistudio:gemini-4-argon::flex", LlmProvider.AiStudio, null, ServiceTier.Flex)]
    [InlineData("AiStudio:gemini-4-argon:LOW:PRIORITY", LlmProvider.AiStudio, "LOW", ServiceTier.Priority)]
    public void CliRouteParsesProviderLevelAndTier(string value, LlmProvider provider, string? level, ServiceTier tier)
    {
        var route = LlmRoute.Parse(value);
        Assert.Equal((provider, level, tier), (route.Provider, route.ThinkingLevel, route.ServiceTier));
        Assert.Equal(route, LlmRoute.Parse(route.ToString()));
    }

    [Theory]
    [InlineData("vertex:gemini-4-argon:MEDIUM:flex", "Flex 只在 AI Studio")]
    [InlineData("openrouter:google/model:HIGH:flex", "服务档位只有 AI Studio 能选")]
    [InlineData("vertex:gemini-4-argon:LOW:priority", "Priority 只在 AI Studio")]
    [InlineData("aistudio:model:LOW:fast", "服务档位")]
    public void CliRouteRejectsUnsupportedTier(string route, string message) =>
        Assert.Contains(message, Assert.Throws<ArgumentException>(() => LlmRoute.Parse(route)).Message);

    // OpenRouter 的模型变体带冒号（:free、:nitro），思考强度用 # 隔开
    [Theory]
    [InlineData("openrouter:deepseek/deepseek-r1:free", "deepseek/deepseek-r1:free", null)]
    [InlineData("openrouter:deepseek/deepseek-r1:free#low", "deepseek/deepseek-r1:free", "LOW")]
    [InlineData("OpenRouter:google/gemini-4-argon#MEDIUM", "google/gemini-4-argon", "MEDIUM")]
    [InlineData("openrouter:meta-llama/llama-4:nitro", "meta-llama/llama-4:nitro", null)]
    public void OpenRouterCliRoutePreservesVariantSuffix(string text, string model, string? level)
    {
        var route = LlmRoute.Parse(text);
        Assert.Equal(new LlmRoute(LlmProvider.OpenRouter, model, level), route);
        Assert.Equal(route, LlmRoute.Parse(route.ToString()));
    }

    [Theory]
    [InlineData("openrouter:google/model:LOW", false, "# 隔开")]
    [InlineData("openrouter:google/model:medium", false, "# 隔开")]
    [InlineData("openrouter:google/model:flex", false, "# 隔开")]
    [InlineData("openrouter:google/model#fast", false, "OpenRouter 路由格式")]
    [InlineData("openrouter:google/model#", false, "OpenRouter 路由格式")]
    [InlineData("openrouter:#low", false, "请填写 OpenRouter 模型名")]
    [InlineData("openrouter", false, "请填写 OpenRouter 模型名")]
    [InlineData("openrouter:google/model", true, "OpenRouter 路由格式")]
    public void OpenRouterCliRouteRejectsLegacyOrInvalidEffort(string text, bool requireLevel, string message) =>
        Assert.Contains(message, Assert.Throws<ArgumentException>(() => LlmRoute.Parse(text, requireLevel)).Message);

    [Fact]
    public void AiStudioBatchSelectionExplainsFlexAndRealtimeContext()
    {
        var settings = new AppSettings { TranslationMode = TranslationMode.Batch,
            Translate = LlmRoute.Parse("aistudio:gemini-4-argon:MEDIUM:priority") };
        string hint = Assert.Throws<ArgumentException>(() => settings.ResolveTranslationMode(false, false)).Message;
        Assert.Contains("Vertex", hint);
        Assert.Contains("Flex", hint);
        Assert.Contains("五折", hint);
        Assert.Contains("已译上下文", hint);
        Assert.Equal(TranslationMode.Realtime, settings.ResolveTranslationMode(false, true));
    }

    [Fact]
    public async Task LoadsDefaultsAndIgnoresFutureSettings()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        var settings = await store.LoadAsync(Ct);
        Assert.Equal("env:OR_API", JsonSerializer.SerializeToElement(settings, Json.AppSettings).GetProperty("openRouterKeyRef").GetString());
        Assert.Equal("global", settings.Vertex.Location);
        Assert.Equal(SubtitleLayout.TranslationAbove, settings.Layout);
        Assert.Equal(new LlmRoute(LlmProvider.OpenRouter, "google/gemini-4-argon", "MEDIUM"), settings.Translate);
        Assert.Equal(settings.Translate, settings.Analyze);
        Assert.Equal(new LlmRoute(LlmProvider.OpenRouter, "google/gemini-3.5-flash-lite", "MINIMAL"), settings.Split);
        Assert.Equal("microsoft/mai-transcribe-2.5", settings.Stt.Model);
        Assert.Equal((16, 24, "verbatim"), (settings.Anime.SourceSoftLimit, settings.Anime.SourceHardLimit, settings.Anime.TranscribeStyle));
        Assert.Equal((42, 42, "clean"), (settings.Lecture.SourceSoftLimit, settings.Lecture.SourceHardLimit, settings.Lecture.TranscribeStyle));
        await File.WriteAllTextAsync(store.FilePath, """{"newSetting":{},"location":"eu","apiKeyRef":"env:CUSTOM","projectId":"old","credentialsPath":"fake.json"}""", Ct);
        settings = (await store.LoadAsync(Ct)) with
        {
            FfmpegPath = "ffmpeg-local", Translate = new(LlmProvider.OpenRouter, "other", Temperature: 0.65),
            LlmPricing = new() { ["other"] = new(1.5m, 3m) }, LogLlmBodies = false,
            Layout = SubtitleLayout.SourceOnly, Lecture = settings.Lecture with { CpsWarningThreshold = 12 }
        };
        Assert.Equal(("eu", "old", 8, 180, 4), (settings.Vertex.Location, settings.Vertex.ProjectId,
            settings.Vertex.RateLimitMaxAttempts, settings.Vertex.RetryWaitBudgetSeconds, settings.LlmMaxConcurrency));
        Assert.Equal(new VertexSettings().FallbackLocations, settings.Vertex.FallbackLocations);
        settings = settings with { LlmMaxConcurrency = 2, Vertex = settings.Vertex with { FallbackLocations = ["us"],
            RateLimitMaxAttempts = 5, RetryWaitBudgetSeconds = 95 } };
        Assert.Equal("fake.json", settings.Vertex.ResolveCredentialsPath());
        Assert.StartsWith("env:CUSTOM", settings.OpenRouterKeyRef.ToString());
        await store.SaveAsync(settings, Ct);
        var loaded = await store.LoadAsync(Ct);
        Assert.Equal(JsonSerializer.Serialize(settings, Json.AppSettings), JsonSerializer.Serialize(loaded, Json.AppSettings));
        Assert.Equal(settings.Translate, loaded.Translate);
        Assert.False(loaded.LogLlmBodies);
        Assert.Equal(new LlmPricing(1.5m, 3m), loaded.LlmPricing["other"]);
        Assert.Equal(settings.Lecture, loaded.Lecture);
    }

    [Fact]
    public async Task PreferredFallbackIsOptInForOldAndNewSettings()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        Assert.Equal(0, (await store.LoadAsync(Ct)).Vertex.PreferredFallbackMinutes);
        await File.WriteAllTextAsync(store.FilePath, """{"vertex":{"fallbackLocations":["eu"]}}""", Ct);
        var migrated = await store.LoadAsync(Ct);
        Assert.Equal(0, migrated.Vertex.PreferredFallbackMinutes);
        await store.SaveAsync(migrated with { Vertex = migrated.Vertex with { PreferredFallbackMinutes = 7 } }, Ct);
        Assert.Equal(7, (await store.LoadAsync(Ct)).Vertex.PreferredFallbackMinutes);
    }

    [Fact]
    public async Task TranslationModeMigratesAndPersistsAsString()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, "{}", Ct);
        var old = await store.LoadAsync(Ct);
        Assert.Equal("Realtime", JsonSerializer.SerializeToElement(old, Json.AppSettings).GetProperty("translationMode").GetString());
        await File.WriteAllTextAsync(store.FilePath, """{"translationMode":"Batch"}""", Ct);
        await store.SaveAsync(await store.LoadAsync(Ct), Ct);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(store.FilePath, Ct));
        Assert.Equal("Batch", doc.RootElement.GetProperty("translationMode").GetString());
        await store.SaveAsync(old with { TranslationMode = TranslationMode.FullContext }, Ct);
        Assert.Equal(TranslationMode.FullContext, (await store.LoadAsync(Ct)).TranslationMode);
        using var full = JsonDocument.Parse(await File.ReadAllTextAsync(store.FilePath, Ct));
        Assert.Equal("FullContext", full.RootElement.GetProperty("translationMode").GetString());
    }

    [Fact]
    public void TranslationModeFlagsOverrideSettingsAndRejectConflicts()
    {
        var s = new AppSettings { Translate = LlmRoute.AnalysisDefault };
        Assert.Equal(TranslationMode.Realtime, s.ResolveTranslationMode(false, false));
        Assert.Equal(TranslationMode.Batch, s.ResolveTranslationMode(true, false));
        s = s with { TranslationMode = TranslationMode.Batch };
        Assert.Equal(TranslationMode.Batch, s.ResolveTranslationMode(false, false));
        Assert.Equal(TranslationMode.Realtime, s.ResolveTranslationMode(false, true));
        Assert.Contains("互斥", Assert.Throws<ArgumentException>(() => s.ResolveTranslationMode(true, true)).Message);
        s = s with { Translate = new(LlmProvider.OpenRouter, "test") };
        Assert.Contains("Vertex", Assert.Throws<ArgumentException>(() => s.ResolveTranslationMode(false, false)).Message);
        Assert.Equal(TranslationMode.Batch, s.ResolveTranslationMode(false, false, LlmRoute.AnalysisDefault));
        Assert.Equal(TranslationMode.Realtime, s.ResolveTranslationMode(false, true));
        foreach (var provider in Enum.GetValues<LlmProvider>())
        {
            var route = new LlmRoute(provider, "test", ServiceTier: provider == LlmProvider.AiStudio ? ServiceTier.Flex : ServiceTier.Standard);
            Assert.Equal(TranslationMode.FullContext, s.ResolveTranslationMode(false, false, route, fullContext: true));
        }
    }

    [Theory]
    [InlineData("translate")]
    [InlineData("run")]
    public void CliTranslationModesAreMutuallyExclusive(string name)
    {
        var root = new System.CommandLine.RootCommand { TranslationCommands.Translate(), PipelineCommands.Create(true) };
        foreach (string flag in new[] { "--batch", "--realtime", "--full-context" })
            Assert.Empty(root.Parse($"{name} sample.mkv {flag}").Errors);
        foreach (string flags in new[] { "--batch --realtime", "--batch --full-context", "--full-context --realtime", "--batch --full-context --realtime" })
            Assert.Contains("互斥", Assert.Single(root.Parse($"{name} sample.mkv {flags}").Errors).Message);
    }

    [Fact]
    public async Task LegacyCustomPricingAndVertexSettingsGainBatchDefaults()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"vertex":{"location":"eu"},"llmPricing":{"custom":{"input":2,"output":10}}}""", Ct);
        var old = await store.LoadAsync(Ct);
        Assert.Null(old.Vertex.BatchBucket);
        Assert.Equal(("global", 60), (old.Vertex.BatchLocation, old.Vertex.BatchPollSeconds));
        Assert.Equal(.5m, old.LlmPricing["custom"].BatchMultiplier);
        old.LlmPricing["custom"] = old.LlmPricing["custom"] with { BatchMultiplier = .4m };
        await store.SaveAsync(old with { Vertex = old.Vertex with
            { BatchBucket = "gs://test-bucket/prefix", BatchPollSeconds = 15, BatchLocation = "us-central1" } }, Ct);
        var updated = await store.LoadAsync(Ct);
        Assert.Equal(("gs://test-bucket/prefix", 15, "us-central1"),
            (updated.Vertex.BatchBucket, updated.Vertex.BatchPollSeconds, updated.Vertex.BatchLocation));
        Assert.Equal(.4m, updated.LlmPricing["custom"].BatchMultiplier);
    }

    [Fact]
    public async Task LegacyPresetsInheritShortGroupThresholdAndPunctuationDefaults()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"anime":{"sourceSoftLimit":18},"lecture":{"sourceSoftLimit":45,"llmSplitMinLength":0}}""", Ct);
        var settings = await store.LoadAsync(Ct);
        Assert.Equal(18, settings.Anime.LlmSplitMinLength);
        Assert.Equal(0, settings.Lecture.LlmSplitMinLength);
        Assert.True(settings.Anime.NormalizeChinesePunctuation);
        Assert.False(settings.Lecture.NormalizeChinesePunctuation);
        await store.SaveAsync(settings, Ct);
        var loaded = await store.LoadAsync(Ct);
        Assert.Equal(settings.Anime, loaded.Anime);
        Assert.Equal(settings.Lecture, loaded.Lecture);
    }

    [Fact]
    public async Task SecretsResolveWithoutLeakingIntoLogsOrSettings()
    {
        string name = "V2S_TEST_" + Guid.NewGuid().ToString("N");
        string value = Guid.NewGuid().ToString("N");
        var reference = new SecretRef("env:" + name);
        Assert.Null(reference.Resolve());
        Assert.Equal($"env:{name} (未设置)", reference.ToString());
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            Assert.Equal(value, reference.Resolve());
            Assert.Equal($"env:{name} (已设置)", reference.ToString());
            var literal = new SecretRef(value);
            Assert.Equal(value, literal.Resolve());
            Assert.Equal("字面值 (已设置)", literal.ToString());
            var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            await store.SaveAsync(new AppSettings { OpenRouterKeyRef = reference }, Ct);
            var loaded = await store.LoadAsync(Ct);
            Assert.Equal(value, loaded.OpenRouterKeyRef.Resolve());
            var before = await File.ReadAllTextAsync(store.FilePath, Ct);
            Assert.DoesNotContain(value, before);
            var unsafeSettings = loaded with { OpenRouterKeyRef = literal };
            Assert.DoesNotContain(value, unsafeSettings.ToString());
            await Assert.ThrowsAsync<JsonException>(() => store.SaveAsync(unsafeSettings, Ct));
            Assert.Equal(before, await File.ReadAllTextAsync(store.FilePath, Ct));
            Assert.Single(directory.GetFiles());
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void PersistedModelsRoundTripThroughGeneratedMetadata()
    {
        var project = new Project
        {
            Id = "stable", VideoPath = "sample.mkv", VideoSize = 123, VideoMtimeUtc = DateTimeOffset.UtcNow,
            Media = new() { Width = 1920, Height = 1080, FrameRateNum = 24, FrameRateDen = 1, DurationMs = 7000,
                AudioTracks = [new(2, 1, "aac", 2, 48000, "ja", "主音轨", 70)],
                SubtitleTracks = [new(3, 0, "ass", "zh", "字幕")], AudioOffsetMs = 70 },
            Options = new() { Preset = Preset.Lecture, AudioIndex = 1, Split = new(LlmProvider.OpenRouter, "test") }
        };
        project.ResetStages();
        project.Stages[StageName.Extract] = new(StageStatus.Failed, DateTimeOffset.UtcNow, "abc", "失败");
        RoundTrip(project, Json.Project);
        var cue = new Cue { Id = 7, StartMs = 2, EndMs = 4000, Source = "日文", Translation = "中文", TokenStart = 0,
            TokenEnd = 2, Speaker = "A", Flags = CueFlags.Edited | CueFlags.NeedsReview };
        RoundTrip([cue], Json.CueArray);
        RoundTrip([new("日", 0, 12, "。", "A", true), new("hi", 14)], Json.TokenArray);
        RoundTrip(new("摘要", "幽默", [new("名", "人名", "女", "备注")], [new("词", "术语", "备注")]), Json.FilmBible);
        var encoded = JsonSerializer.Serialize(project, Json.Project);
        Assert.Contains("\"videoSize\": 123", encoded);
        Assert.Contains("\"status\": \"Failed\"", encoded);
        Assert.Contains('\n', encoded);
    }

    private static void RoundTrip<T>(T value, JsonTypeInfo<T> type)
    {
        string json = JsonSerializer.Serialize(value, type);
        var result = JsonSerializer.Deserialize(json, type);
        Assert.Equivalent(value, result, strict: true);
    }

    [Theory]
    [InlineData("あ", true)]
    [InlineData("ｶ", true)]
    [InlineData("𠮷", true)]
    [InlineData("한", true)]
    [InlineData("word", false)]
    public void RecognizesCjk(string text, bool expected) => Assert.Equal(expected, new Token(text, 0).IsCjk);

    public void Dispose() => directory.Delete(true);
}
