using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Models;

public enum StageName { Extract, Vad, Transcribe, Segment, Analyze, Translate, Proofread, Annotate, Export }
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
    public ProjectOptions() { }

    // .NET 11 会保留缺失 init 属性的初值。记录清单实际提供的路由，供迁移时核对旧指纹。
    [System.Text.Json.Serialization.JsonConstructor]
    internal ProjectOptions(SttRoute? stt, LlmRoute? split, LlmRoute? analyze, LlmRoute? translate)
    {
        RecordedStt = stt;
        RecordedSplit = split;
        RecordedAnalyze = analyze;
        RecordedTranslate = translate;
    }

    internal SttRoute? RecordedStt { get; private init; } = new();
    internal LlmRoute? RecordedTranslate { get; private init; } = LlmRoute.AnalysisDefault;
    internal LlmRoute? RecordedAnalyze { get; private init; } = LlmRoute.AnalysisDefault;
    internal LlmRoute? RecordedSplit { get; private init; } = LlmRoute.SplitDefault;

    public Preset Preset { get; init; } = Preset.Anime;
    public string SourceLanguage { get; init; } = "auto";
    public string TargetLanguage { get; init; } = "zh-Hans";
    public int AudioIndex { get; init; }
    public SubtitleLayout? Layout { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; init; }
    public Export.SubtitleFormat? ExportFormat { get; init; }
    public SttRoute Stt { get => RecordedStt ?? new(); init => RecordedStt = value; }
    public LlmRoute Translate { get => RecordedTranslate ?? LlmRoute.AnalysisDefault; init => RecordedTranslate = value; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LlmRoute? Proofread { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LlmRoute? Annotate { get; init; }
    public LlmRoute Analyze { get => RecordedAnalyze ?? LlmRoute.AnalysisDefault; init => RecordedAnalyze = value; }
    public LlmRoute Split { get => RecordedSplit ?? LlmRoute.SplitDefault; init => RecordedSplit = value; }
    // 译注设置随项目保存，重新打开项目时恢复。旧版项目文件没有这几项（null）。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AnnotationMode? Annotations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? AnnotationsRight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HideAnnotations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? SrtAnnotations { get; init; }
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
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid TranscriptionCacheGeneration { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SegmentationCacheGeneration { get; set; }
    public Guid TranslationCacheGeneration { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid ProofreadCacheGeneration { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid AnnotationCacheGeneration { get; set; }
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
