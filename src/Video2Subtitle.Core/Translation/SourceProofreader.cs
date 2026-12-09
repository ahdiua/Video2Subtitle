using System.Text.Json;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

internal sealed class SourceProofreader(ILlmClient client, LlmRoute route, string system, LlmCostBudget? budget)
{
    internal const int BatchSize = 100, ContextSize = 10, MaxRetries = 2;

    internal static string RenderPrompt(string template, FilmBible bible) =>
        template.Replace("{bible}", JsonSerializer.Serialize(bible, V2sJsonContext.Readable.FilmBible))
            .ReplaceLineEndings("\n");

    internal static ProofreadBatchInput BuildBatch(Cue[] cues, int offset)
    {
        int end = Math.Min(offset + BatchSize, cues.Length);
        var previous = cues[Math.Max(0, offset - ContextSize)..offset].Select(Line).ToArray();
        var items = cues[offset..end].Select(Line).ToArray();
        var following = cues[end..Math.Min(cues.Length, end + ContextSize)].Select(Line).ToArray();
        return new(previous, items, following);
    }

    internal static string RenderUser(ProofreadBatchInput input) =>
        JsonSerializer.Serialize(input, TranslationText.Json.ProofreadBatchInput);

    internal static string RequestHash(LlmRoute route, string system, string user) =>
        TranslationText.Hash(new ProofreadRequestKey(route, system, user), TranslationText.Json.ProofreadRequestKey);

    internal static (CachedProofreadFix[] Fixes, int Discarded) ValidateFixes(ProofreadLine[] items, ProofreadFixItem[]? raw)
    {
        var itemMap = items.ToDictionary(i => i.Id, i => i.Src);
        HashSet<int> seen = [];
        List<CachedProofreadFix> fixes = [];
        int discarded = 0;
        foreach (var row in raw ?? [])
        {
            if (row == null || row.Id is not int id || !itemMap.TryGetValue(id, out string? source))
            {
                discarded++;
                continue;
            }
            if (!seen.Add(id)) continue;
            string fix = (row.SourceFix ?? "").Trim();
            if (fix.Length == 0 || fix == source.Trim()) continue;
            if (!SourceFixValidator.IsPlausible(source, fix))
            {
                discarded++;
                continue;
            }
            fixes.Add(new(id, fix));
        }
        return (fixes.ToArray(), discarded);
    }

    internal static bool IsValidCache(CachedProofreadBatch? saved, string requestHash, ProofreadLine[] items)
    {
        if (saved == null || saved.RequestHash != requestHash || saved.Fixes == null || saved.Discarded < 0)
            return false;
        var validIds = items.Select(i => i.Id).ToHashSet();
        HashSet<int> seen = [];
        foreach (var fix in saved.Fixes)
        {
            if (fix == null || !validIds.Contains(fix.Id) || !seen.Add(fix.Id) || string.IsNullOrWhiteSpace(fix.SourceFix))
                return false;
        }
        return true;
    }

    internal static Cue[] Merge(Cue[] latest, IReadOnlyDictionary<int, string> requestedSources, IReadOnlyDictionary<int, string> fixesById)
    {
        return latest.Select(saved =>
        {
            if (!requestedSources.TryGetValue(saved.Id, out string? originalSource) || saved.Source != originalSource)
                return saved;
            if (fixesById.TryGetValue(saved.Id, out string? fix))
                return saved with { SourceFix = fix, Flags = saved.Flags | CueFlags.NeedsReview };
            var dismissed = CueEditing.DismissSourceFix(saved);
            return dismissed.SourceFix == null ? dismissed : dismissed with { SourceFix = null };
        }).ToArray();
    }

    internal async Task<(CachedProofreadFix[] Fixes, int Discarded)> ProofreadBatchAsync(ProofreadBatchInput input,
        string user, string correlation, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            TranslationText.CheckBudget(budget, route);
            var request = new LlmRequest(route, system, user, 32768, LlmPurpose.Proofread, correlation) { Budget = budget };
            try
            {
                var response = await client.GenerateJsonAsync(request, LlmSchema.ProofreadFixes,
                    TranslationJson.Default.ProofreadAnswer, ct);
                return ValidateFixes(input.Items, response.Value.Fixes);
            }
            catch (Exception ex) when (attempt < MaxRetries && ex is LlmFormatException or LlmTruncatedException)
            {
            }
        }
    }

    private static ProofreadLine Line(Cue cue) => new(cue.Id, cue.Source);
}
