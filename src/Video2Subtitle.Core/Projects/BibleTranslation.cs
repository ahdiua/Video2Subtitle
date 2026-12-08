using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Workspace;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Translation;
using System.Text.Json;

namespace Video2Subtitle.Core.Projects;

public sealed record BibleTranslationResult(int Translated, int SkippedEdited, decimal Cost);

public sealed partial class ProjectTranslation
{
    internal Func<Project, CancellationToken, Task> FinishBibleManifestAsync { get; init; } = store.SaveLockedAsync;
    public Task<BibleTranslationResult> TranslateBibleAsync(BibleDocument reviewed, bool all, IProgress<PipelineProgress>? progress, CancellationToken ct) =>
        TranslateBibleAsync(reviewed, all, null, progress, ct);

    public async Task<BibleTranslationResult> TranslateBibleAsync(BibleDocument reviewed, bool all, string? hint,
        IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var paths = store.GetPaths(reviewed.Project);
        var file = ProjectStore.SourceFile(reviewed.Project.VideoPath);
        using var run = ProjectStore.Lock(paths, ".pipeline.lock");
        BibleDocument initial;
        int[] ids;
        int skipped;
        string feedback, originalFileHash;
        BibleTranslationRun attempt;
        using (ProjectStore.Lock(paths))
        using (await ProjectStore.LockCueFileAsync(paths, ct))
        {
            var p = await store.ReadSegmentedAsync(file, paths, ct);
            initial = await new BibleStore(store, settings).LoadAsync(p, ct);
            originalFileHash = await EditorStore.FileHashAsync(paths.Cues, ct);
            if (p.Id != reviewed.Project.Id || initial.Bible == null || initial.FileHash != reviewed.FileHash ||
                initial.CuesHash != reviewed.CuesHash || p.Options != reviewed.Project.Options ||
                initial.Used?.TranslationHash != reviewed.Used?.TranslationHash || initial.BaselineMatches != reviewed.BaselineMatches)
                throw new EditorConflictException(Messages.TheSubtitlesGlossaryOrProjectOptionsChangedReload);
            if (await ProjectOverview.HasBatchAsync(paths, p, ct)) throw new InvalidOperationException(Messages.CollectOrCancelTheExistingBatchJobFirst);
            if (!all && !initial.BaselineMatches)
                throw new InvalidOperationException(Messages.CouldnTVerifyTheOriginalTranslationInputsSelect);
            var impacted = initial.Impact(initial.Bible).Ids.ToHashSet();
            var candidates = initial.Cues.Where(c => all || impacted.Contains(c.Id)).ToArray();
            ids = candidates.Where(c => !c.Flags.HasFlag(CueFlags.Edited)).Select(c => c.Id).ToArray();
            skipped = candidates.Length - ids.Length;
            feedback = BibleStore.RevisionFeedback(initial.Used?.Bible, initial.Bible, UserFeedback(hint));
            var limits = p.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
            var inputs = new BibleRevisionInputs(initial.CuesHash, initial.FileHash, initial.Used?.TranslationHash,
                CompletionHash(p, initial.Cues, initial.Bible, p.Options.Translate, limits), LocalInstructions, feedback, all);
            string key = TranslationText.Hash(inputs, TranslationJson.Default.BibleRevisionInputs);
            if (p.PendingBibleTranslation is { } pending && pending.InputHash == key) attempt = pending;
            else
            {
                attempt = p.PendingBibleTranslation = new(key, Guid.NewGuid());
                await store.SaveLockedAsync(p, ct);
            }
        }
        var budget = SelectionBudget(null);
        string correlation = attempt.RunId.ToString("N");
        var staging = new TranslationBatchCache(Path.Combine(paths.DirectoryPath, "translate", "bible", correlation), []);
        var result = ids.Length == 0 ? new RetranslationResult(initial.Cues, 0, 0, []) :
            await TranslateIdsAsync(initial.Project, initial.Cues, initial.Bible!, ProjectRoutes.Request(settings, StageName.Translate), ids, feedback,
                budget, correlation, false, progress, staging, ct);
        ct.ThrowIfCancellationRequested();
        using var manifest = ProjectStore.Lock(paths);
        using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
        var current = await store.ReadSegmentedAsync(file, paths, ct);
        var latest = await store.ReadCuesAsync(current, ct);
        var selected = ids.ToHashSet();
        if (current.Id != initial.Project.Id || current.Options != initial.Project.Options || current.PendingBibleTranslation != attempt ||
            current.UsedBible?.TranslationHash != initial.Project.UsedBible?.TranslationHash ||
            await EditorStore.FileHashAsync(paths.Bible, ct) != initial.FileHash || result.Applied != ids.Length ||
            await EditorStore.FileHashAsync(paths.Cues, ct) != originalFileHash || !latest.SequenceEqual(initial.Cues))
            throw new EditorConflictException(Messages.ProjectContentChangedDuringRetranslationGlossaryChangesAre);
        var replacements = result.Cues.Where(c => selected.Contains(c.Id)).ToDictionary(c => c.Id);
        var final = latest.Select(c => replacements.GetValueOrDefault(c.Id, c)).ToArray();
        if (replacements.Values.Any(IsMissing)) throw new InvalidOperationException(Messages.SomeGlossaryRetranslationsAreStillMissing);
        var bible = initial.Bible!;
        string analysis = ProjectAnalysis.Inputs(current.Options.TargetLanguage, final, current.Options.Analyze).Hash;
        bool analyzed = ProjectAnalysis.InspectExisting(current, bible, ref analysis, out bool manual);
        StageState? adoption = null;
        if (!analyzed && manual && current.Stages.GetValueOrDefault(StageName.Analyze) is { Status: StageStatus.Done } prior)
            adoption = prior with { InputHash = analysis };
        var timing = current.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        string hash = CompletionHash(current, final, bible, current.Options.Translate, timing);
        var translated = new StageState(StageStatus.Done, DateTimeOffset.UtcNow, hash) { EditorFinalized = true };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(final, V2sJsonContext.Readable.CueArray);
        var edit = new EditorCommit(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), adoption, translated,
            current.EditorChangedIds.Union(latest.Zip(final).Where(pair => pair.First != pair.Second).Select(pair => pair.First.Id)).Order().ToArray(),
            ProjectExport.CuesHash(final))
        {
            UsedBible = new(bible, hash), FinishedBibleRun = attempt.RunId, ReviewedBibleFileHash = initial.FileHash,
            FullLedger = all && ids.Length > 0 ? new(correlation + "/retranslate/", []) : null
        };
        ct.ThrowIfCancellationRequested();
        // 提交意图一旦落盘，就完成换入和清单收尾；崩溃恢复共用校对保存协议。
        var publisher = new EditorStore(store, settings) { FinishManifestAsync = FinishBibleManifestAsync };
        await publisher.InstallLockedAsync(current, bytes, edit, originalFileHash, null, CancellationToken.None);
        progress?.Report(new(StageName.Translate, PipelineEvent.Ended, ids.Length, ids.Length, budget.KnownCost, UiCulture.Format(Messages.TranslationsSaved, ids.Length)));
        return new(result.Applied, skipped, budget.KnownCost);
    }
}
