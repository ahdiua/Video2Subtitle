using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Models;

public enum StageName { Extract, Vad, Transcribe, Segment, Analyze, Translate, Proofread, Export }
public enum StageStatus { Pending, Running, Done, Failed }
public enum Preset { Anime, Lecture }

public sealed record StageState(StageStatus Status, DateTimeOffset UpdatedUtc, string? InputHash = null, string? Error = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TranslationInputHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EditorFinalized { get; init; }
}
public sealed record BibleReference(FilmBible Bible, string TranslationHash);
public sealed record TranslationLedger(string? Prefix, string[] Jobs);
public sealed record AnalysisStamp(DateTimeOffset Time, string Model);
public sealed record BibleEditCommit(string FileHash, StageState Analysis);
public sealed record BibleTranslationRun(string InputHash, Guid RunId);
public sealed record EditorCommit(string FileHash, StageState? Analysis, StageState? Translation, int[] ChangedIds, string CuesHash)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BibleReference? UsedBible { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FinishedBibleRun { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedBibleFileHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TranslationLedger? FullLedger { get; init; }
}
public sealed record EditorCacheFallback(string DestinationHash, string[] SourceHashes);
public sealed record ForcedRunCheckpoint(string OptionsHash, StageName NextStage, bool Started = false,
    StageState? Before = null, string? TranslatedCuesHash = null);

public sealed record ProjectOptions
{
    public Preset Preset { get; init; } = Preset.Anime;
    public string SourceLanguage { get; init; } = "auto";
    public string TargetLanguage { get; init; } = "zh-Hans";
    public int AudioIndex { get; init; }
    public SubtitleLayout? Layout { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; init; }
    public Export.SubtitleFormat? ExportFormat { get; init; }
    public SttRoute Stt { get; init; } = new();
    public LlmRoute Translate { get; init; } = LlmRoute.AnalysisDefault;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LlmRoute? Proofread { get; init; }
    public LlmRoute Analyze { get; init; } = LlmRoute.AnalysisDefault;
    public LlmRoute Split { get; init; } = LlmRoute.SplitDefault;
}

public sealed class Project
{
    public required string Id { get; init; }
    public required string VideoPath { get; init; }
    public long VideoSize { get; set; }
    public DateTimeOffset VideoMtimeUtc { get; set; }
    public MediaInfo Media { get; set; } = new();
    public ProjectOptions Options { get; set; } = new();
    public string? GeneratedBibleHash { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BibleReference? UsedBible { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TranslationLedger? LastFullTranslation { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AnalysisStamp? LastAnalysis { get; set; }
    public string? PendingBibleHash { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BibleEditCommit? PendingBibleEdit { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BibleTranslationRun? PendingBibleTranslation { get; set; }
    public Guid TranslationCacheGeneration { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid ProofreadCacheGeneration { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EditorCacheFallback? EditorCacheFallback { get; set; }
    public string[]? ExportContentHashes { get; set; }
    public Dictionary<string, string> ExportedFileHashes { get; set; } = [];
    public ForcedRunCheckpoint? ForcedRun { get; set; }
    public int[] EditorChangedIds { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EditorCommit? PendingEdit { get; set; }
    // 兼容 1f 留下的 batch 等待点。
    public StageName? PendingPipelineBatchFrom { get; set; }
    public Dictionary<StageName, StageState> Stages { get; init; } = [];

    public void ResetStages()
    {
        EditorCacheFallback = null;
        UsedBible = null;
        LastFullTranslation = null;
        LastAnalysis = null;
        PendingBibleEdit = null;
        PendingBibleTranslation = null;
        PendingEdit = null;
        PendingPipelineBatchFrom = null;
        ExportContentHashes = null;
        var pending = new StageState(StageStatus.Pending, DateTimeOffset.UtcNow);
        foreach (var stage in Enum.GetValues<StageName>())
            Stages[stage] = pending;
    }

    internal void InvalidateAfter(StageName completed)
    {
        foreach (var stage in Enum.GetValues<StageName>().Where(stage => stage > completed))
            Stages[stage] = new(StageStatus.Pending, DateTimeOffset.UtcNow);
    }
}
