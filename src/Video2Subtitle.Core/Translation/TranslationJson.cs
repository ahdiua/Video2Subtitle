using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

internal sealed record AnalysisCharacter(string Src, string Zh, string Gender, string Notes);
internal sealed record AnalysisTerm(string Src, string Zh, string Note);
internal sealed record AnalysisAnswer(string Synopsis, string Tone, AnalysisCharacter[] Characters, AnalysisTerm[] Terms);
internal sealed record AnalysisInputs(string Transcript, LlmRoute Route, string PromptHash, int Limit, int Version);
internal sealed record TranslationCueInput(int Id, string Source, long StartMs, long EndMs, bool Edited, string? Translation, string? SourceFix);
internal sealed record TranslationInputs(TranslationCueInput[] Cues, LlmRoute Route, string PromptHash,
    int TranslationLimit, double CpsWarningThreshold, bool NormalizePunctuation, int Version);
internal sealed record BibleRevisionInputs(string Cues, string Bible, string? Used, string Completion, string Instructions, string Feedback, bool All);
internal sealed record SourceLine(int Id, string Src, decimal Dur)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Current { get; init; }
}
internal sealed record TranslatedLine(int Id, string Src, string? Zh);
internal sealed record ConfirmedTranslation(int Id, string Zh);
internal sealed record BatchInput(TranslatedLine[] Previous, SourceLine[] Items, SourceLine[] Following,
    TranslatedLine[] Edited, string? Feedback = null);
internal sealed record TranslationItem(int? Id, string? Zh, [property: JsonPropertyName("src_fix")] string? SourceFix = null);
internal sealed record TranslationAnswer(TranslationItem[]? Items);
internal sealed record SavedLine(int Id, string Translation, string? SourceFix, bool NeedsReview,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsPlaceholder = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool KanaReview = false);
internal sealed record CachedTranslation(string InputHash, SavedLine[] Lines, bool FirstPassValid, int DiscardedSourceFixes = 0);
internal sealed record ProofreadInputs(string PromptHash, LlmRoute Route, string SegmentHash, string SourceLanguage, int Version);
internal sealed record ProofreadLine(int Id, string Src);
internal sealed record ProofreadBatchInput(ProofreadLine[] Previous, ProofreadLine[] Items, ProofreadLine[] Following);
internal sealed record ProofreadRequestKey(LlmRoute Route, string System, string User);
internal sealed record ProofreadFixItem(int? Id, [property: JsonPropertyName("src_fix")] string? SourceFix);
internal sealed record ProofreadAnswer(ProofreadFixItem[]? Fixes);
internal sealed record CachedProofreadFix(int Id, string SourceFix);
internal sealed record CachedProofreadBatch(string RequestHash, CachedProofreadFix[] Fixes, int Discarded);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AnalysisAnswer))]
[JsonSerializable(typeof(AnalysisInputs))]
[JsonSerializable(typeof(TranslationInputs))]
[JsonSerializable(typeof(BibleRevisionInputs))]
[JsonSerializable(typeof(TranslationAnswer))]
[JsonSerializable(typeof(BatchInput))]
[JsonSerializable(typeof(ConfirmedTranslation))]
[JsonSerializable(typeof(CachedTranslation))]
[JsonSerializable(typeof(ProofreadInputs))]
[JsonSerializable(typeof(ProofreadBatchInput))]
[JsonSerializable(typeof(ProofreadRequestKey))]
[JsonSerializable(typeof(ProofreadAnswer))]
[JsonSerializable(typeof(CachedProofreadBatch))]
internal partial class TranslationJson : JsonSerializerContext;

internal static class TranslationText
{
    internal static readonly TranslationJson Json = new(new JsonSerializerOptions(TranslationJson.Default.Options)
        { Encoder = LogJson.Options.Encoder });

    internal static string Prompt(string name)
    {
        using var stream = typeof(TranslationText).Assembly.GetManifestResourceStream($"Video2Subtitle.Core.Translation.Prompts.{name}.txt")
            ?? throw new InvalidDataException(UiCulture.Format(Messages.PromptNotFound, name));
        using var reader = new StreamReader(stream);
        // 提示词进入分析、翻译指纹；检出时的换行（.gitattributes 为 CRLF）不能让同一版本算出不同指纹。
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Hash<T>(T value, JsonTypeInfo<T> type) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, type)));

    internal static void CheckBudget(LlmCostBudget? budget, LlmRoute route)
    {
        if (budget?.Limit == 0 && route.Provider != LlmProvider.Antigravity)
            throw new LlmBudgetException(Messages.TheCostLimitIsZeroModelRequestsAre);
    }
}
