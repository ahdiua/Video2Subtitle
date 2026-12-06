using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Settings;

public enum LlmProvider { Vertex, OpenRouter }
public enum TranslationMode { Realtime, Batch }
public enum SttProvider { OpenRouter }
public enum SubtitleLayout { TranslationAbove, SourceAbove, TranslationOnly, SourceOnly }

public sealed record LlmRoute(LlmProvider Provider, string Model, string? ThinkingLevel = null, double? Temperature = null)
{
    public static LlmRoute AnalysisDefault { get; } = new(LlmProvider.Vertex, "gemini-4-argon", "MEDIUM");
    public static LlmRoute SplitDefault { get; } = new(LlmProvider.Vertex, "gemini-3.5-flash-lite", "MINIMAL");
}

public sealed record SttRoute(SttProvider Provider = SttProvider.OpenRouter, string Model = "microsoft/mai-transcribe-2.5");

public sealed record SegmentationOptions
{
    public long StartLeadMs { get; init; } = 160;
    public int SourceSoftLimit { get; init; } = 16;
    [JsonPropertyName("llmSplitMinLength")]
    public int? SplitMinLengthOverride { get; init; }
    [JsonIgnore]
    public int LlmSplitMinLength { get => SplitMinLengthOverride ?? SourceSoftLimit; init => SplitMinLengthOverride = value; }
    public int SourceHardLimit { get; init; } = 24;
    public int TranslationLimit { get; init; } = 20;
    public bool NormalizeChinesePunctuation { get; init; } = true;
    public long MinDurationMs { get; init; } = 1000;
    public long MaxDurationMs { get; init; } = 7000;
    public int MinGapFrames { get; init; } = 2;
    public long ChainingThresholdMs { get; init; } = 500;
    public double CpsWarningThreshold { get; init; } = 9;
    public long PreSplitPauseMs { get; init; } = 1000;
    public long SentenceEndPauseMs { get; init; } = 250;
    public string TranscribeStyle { get; init; } = "verbatim";
}

public sealed record AppSettings
{
    public TranslationMode TranslationMode { get; init; } = TranslationMode.Realtime;
    public TranslationMode ResolveTranslationMode(bool batch, bool realtime, LlmRoute? routeOverride = null)
    {
        if (batch && realtime) throw new ArgumentException("--batch 与 --realtime 互斥。");
        var mode = batch ? TranslationMode.Batch : realtime ? TranslationMode.Realtime : TranslationMode;
        if (!Enum.IsDefined(mode)) throw new ArgumentException("translationMode 应为 Realtime 或 Batch。");
        if (mode == TranslationMode.Batch && (routeOverride ?? Translate).Provider != LlmProvider.Vertex)
            throw new ArgumentException("批量翻译需要 Vertex 路由，请修改翻译路由或指定 --realtime。");
        return mode;
    }
    public string? FfmpegPath { get; init; }
    public string? FfprobePath { get; init; }
    public string? MpvPath { get; init; }
    public string ProjectsRoot { get; init; } = Path.Combine(SettingsStore.AppDirectory, "projects");
    public SecretRef OpenRouterKeyRef { get; init; } = new("env:OR_API");
    public VertexSettings Vertex { get; init; } = new();
    public Dictionary<string, LlmPricing> LlmPricing { get; init; } = Settings.LlmPricing.Defaults();
    public bool LogLlmBodies { get; init; } = true;
    public int LlmMaxConcurrency { get; init; } = 4;
    public LlmRoute Translate { get; init; } = LlmRoute.AnalysisDefault;
    public LlmRoute Analyze { get; init; } = LlmRoute.AnalysisDefault;
    public LlmRoute Split { get; init; } = LlmRoute.SplitDefault;
    public SttRoute Stt { get; init; } = new();
    public SegmentationOptions Anime { get; init; } = new();
    public SegmentationOptions Lecture { get; init; } = new() { SourceSoftLimit = 42, SourceHardLimit = 42,
        TranscribeStyle = "clean", NormalizeChinesePunctuation = false };
    public SubtitleLayout Layout { get; init; } = SubtitleLayout.TranslationAbove;
    public string StylePreset { get; init; } = "ass-anime";
}

public sealed record VertexSettings
{
    public string? CredentialsPath { get; init; }
    public string? ProjectId { get; init; }
    public string Location { get; init; } = "global";
    // 2026-12-06 Standard PayGo 实测：两种 Gemini 4 均在 eu 成功，us 均耗尽重试。
    public string[] FallbackLocations { get; init; } = ["eu"];
    public int RateLimitMaxAttempts { get; init; } = 8;
    public int PreferredFallbackMinutes { get; init; } = 0;
    public string? BatchBucket { get; init; }
    public string BatchLocation { get; init; } = "global";
    public int BatchPollSeconds { get; init; } = 60;
    public int RetryWaitBudgetSeconds { get; init; } = 180;
    public string? ResolveCredentialsPath() => string.IsNullOrWhiteSpace(CredentialsPath)
        ? Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") : CredentialsPath;
}
