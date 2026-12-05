namespace Video2Subtitle.Core.Settings;

public enum LlmProvider { Vertex, OpenRouter }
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
    public int SourceSoftLimit { get; init; } = 16;
    public int SourceHardLimit { get; init; } = 24;
    public int TranslationLimit { get; init; } = 20;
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
    public string? FfmpegPath { get; init; }
    public string? FfprobePath { get; init; }
    public string? MpvPath { get; init; }
    public string ProjectsRoot { get; init; } = Path.Combine(SettingsStore.AppDirectory, "projects");
    public SecretRef OpenRouterKeyRef { get; init; } = new("env:OR_API");
    public VertexSettings Vertex { get; init; } = new();
    public Dictionary<string, LlmPricing> LlmPricing { get; init; } = Settings.LlmPricing.Defaults();
    public bool LogLlmBodies { get; init; } = true;
    public LlmRoute Translate { get; init; } = LlmRoute.AnalysisDefault;
    public LlmRoute Analyze { get; init; } = LlmRoute.AnalysisDefault;
    public LlmRoute Split { get; init; } = LlmRoute.SplitDefault;
    public SttRoute Stt { get; init; } = new();
    public SegmentationOptions Anime { get; init; } = new();
    public SegmentationOptions Lecture { get; init; } = new() { SourceSoftLimit = 42, SourceHardLimit = 42, TranscribeStyle = "clean" };
    public SubtitleLayout Layout { get; init; } = SubtitleLayout.TranslationAbove;
    public string StylePreset { get; init; } = "ass-anime";
}

public sealed record VertexSettings
{
    public string? CredentialsPath { get; init; }
    public string? ProjectId { get; init; }
    public string Location { get; init; } = "global";
    public string? ResolveCredentialsPath() => string.IsNullOrWhiteSpace(CredentialsPath)
        ? Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") : CredentialsPath;
}
