using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class SettingsAndModelsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-settings-");
    private static readonly V2sJsonContext Json = V2sJsonContext.Default;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LoadsDefaultsAndIgnoresFutureSettings()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        var settings = await store.LoadAsync(Ct);
        Assert.Equal("env:OR_API", JsonSerializer.SerializeToElement(settings, Json.AppSettings).GetProperty("openRouterKeyRef").GetString());
        Assert.Equal("global", settings.Vertex.Location);
        Assert.Equal(SubtitleLayout.TranslationAbove, settings.Layout);
        Assert.Equal(new LlmRoute(LlmProvider.Vertex, "gemini-4-argon", "MEDIUM"), settings.Translate);
        Assert.Equal(settings.Translate, settings.Analyze);
        Assert.Equal(new LlmRoute(LlmProvider.Vertex, "gemini-3.5-flash-lite", "MINIMAL"), settings.Split);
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
    }

    [Fact]
    public void TranslationModeFlagsOverrideSettingsAndRejectConflicts()
    {
        var s = new AppSettings();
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
