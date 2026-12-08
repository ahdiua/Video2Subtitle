using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Projects;

public sealed record RetranslationResult(Cue[] Cues, int Applied, decimal Cost, TranslationBatchResult[] Batches);

public sealed partial class ProjectTranslation
{
    public Task<RetranslationResult> RetranslateAsync(string video, IReadOnlyCollection<int> ids, string? hint,
        decimal? maxCost, IProgress<PipelineProgress>? progress, CancellationToken ct)
        => RetranslateAsync(video, ids, hint, maxCost, progress, null, ct);

    public async Task<RetranslationResult> RetranslateAsync(string video, IReadOnlyCollection<int> ids, string? hint,
        decimal? maxCost, IProgress<PipelineProgress>? progress, string? reviewedHash, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var run = ProjectStore.Lock(paths, ".pipeline.lock");
        Project project;
        Cue[] cues;
        FilmBible bible;
        using (ProjectStore.Lock(paths))
        {
            project = await store.ReadSegmentedAsync(file, paths, ct);
            using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
            cues = reviewedHash == null ? await store.ReadCuesAsync(project, ct) :
                (await EditorStore.ReadSnapshotAsync(paths.Cues, reviewedHash, ct)).Cues;
            if (!File.Exists(paths.Bible)) throw new InvalidOperationException(Messages.AnalyzeTheVideoBeforeRetranslatingSelectedCues);
            bible = await store.ReadBibleAsync(project, ct);
        }
        var budget = SelectionBudget(maxCost);
        try
        {
            return await TranslateIdsAsync(project, cues, bible, ProjectRoutes.Request(settings, StageName.Translate), ids, UserFeedback(hint),
                budget, Guid.NewGuid().ToString("N"), false, progress, null, ct);
        }
        catch (Exception ex)
        {
            string message = ex is OperationCanceledException ? Messages.RetranslationCanceled : UiCulture.Format(Messages.RetranslationFailed, ex.Message);
            progress?.Report(new(StageName.Translate, PipelineEvent.Ended, 0, ids.Count, budget.KnownCost, message,
                ex is OperationCanceledException ? PipelineSignal.Canceled : PipelineSignal.Failed));
            throw;
        }
    }

    private LlmCostBudget SelectionBudget(decimal? maxCost)
    {
        return LlmCostBudget.FromLimits(maxCost, settings.MaxCostPerRun);
    }

    private async Task<RetranslationResult> FillMissingAsync(Project project, Cue[] cues, FilmBible bible, LlmRoute route,
        LlmCostBudget? budget, string correlation, Action<string>? log, LlmProgress? callLog, CancellationToken ct)
    {
        int[] ids = cues.Where(IsMissing).Select(c => c.Id).ToArray();
        log?.Invoke(UiCulture.Format(Messages.MissingCuesToTranslate, ids.Length) + FlexNote(route));
        var result = await TranslateIdsAsync(project, cues, bible, route, ids, null, budget ?? SelectionBudget(null), correlation,
            true, null, null, ct, callLog);
        if (result.Cues.Any(IsMissing)) throw new InvalidOperationException(Messages.TheSubtitlesChangedDuringTranslationAndSomeEntries);
        return result;
    }

    private static string FlexNote(LlmRoute route) => route.ServiceTier == ServiceTier.Flex ? Messages.FlexMayTakeSeveralMinutes : "";
    private const string LocalInstructions = "\ncurrent 是该条现有译文，仅供参考，需要给出新的译文。feedback 是用户或程序对本次重译的要求，必须遵循。previous、following、edited 是只读上下文。";
    private static string? UserFeedback(string? hint) => string.IsNullOrWhiteSpace(hint) ? null :
        $"用户对现有译文不满意，要求：{hint.Trim()}。请按要求给出新的译法。";

    private async Task<RetranslationResult> TranslateIdsAsync(Project project, Cue[] original, FilmBible bible, LlmRoute route,
        IReadOnlyCollection<int> ids, string? hint, LlmCostBudget budget, string correlation, bool projectLocked,
        IProgress<PipelineProgress>? progress, TranslationBatchCache? staging, CancellationToken ct, LlmProgress? parentLog = null)
    {
        route.ValidateServiceTier();
        settings.OpenAiCompatible.CheckRoute(route, budget.IsLimited);
        var selected = ids.ToHashSet();
        var working = original.OrderBy(c => c.StartMs).Select(c => c with { }).ToArray();
        if (selected.Count == 0 || !selected.IsSubsetOf(working.Select(c => c.Id)))
            throw new ArgumentException(Messages.SelectExistingCueIDs);
        var initial = original.ToDictionary(c => c.Id);
        var paths = store.GetPaths(project);
        var options = project.Options;
        var timing = options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        bool chinese = ChineseTextReview.IsChinese(options.TargetLanguage);
        bool normalize = chinese && timing.NormalizeChinesePunctuation;
        string prompt = TranslationText.Prompt(options.Preset == Preset.Anime ? "anime" : "lecture");
        string system = RenderPrompt(prompt, options.TargetLanguage, bible, timing.TranslationLimit, normalize);
        var llm = client ?? new LlmRouter(settings, paths);
        var editor = new EditorStore(store, settings);
        var latest = original;
        List<TranslationBatchResult> batches = [];
        int processed = 0, applied = 0;
        void Report(PipelineEvent kind, string message) => progress?.Report(new(StageName.Translate, kind, processed, selected.Count, budget.KnownCost, message));
        Report(PipelineEvent.Started, UiCulture.Format(Messages.CuesToRetranslate, selected.Count) + FlexNote(route));
        await using (var selectionLog = LlmProgress.Start(settings, progress, paths.Llm, LlmPurpose.Translate, correlation))
        {
            var translator = new Translator((selectionLog ?? parentLog)?.Observe(llm) ?? llm, route,
                system + LocalInstructions, timing, normalize, budget, chinese);
            for (int i = 0; i < working.Length;)
            {
                if (!selected.Contains(working[i].Id)) { i++; continue; }
                int start = i++;
                while (i < working.Length && i - start < Translator.BatchSize && selected.Contains(working[i].Id)) i++;
                batches.Add(await translator.TranslateSelectionAsync(working, start, i, hint, $"{correlation}/retranslate/{start}", staging, ct));
                ct.ThrowIfCancellationRequested();
                applied += staging == null ? await CommitBatchAsync(start, i) : i - start;
                processed += i - start;
                BatchProgress?.Invoke(processed, selected.Count);
                Report(PipelineEvent.Progress, UiCulture.Format(Messages.CuesProcessed, processed, selected.Count));
            }
        }
        if (staging == null) Report(PipelineEvent.Ended, UiCulture.Format(Messages.RetranslatedKeptEditsMadeDuringProcessing, applied, selected.Count - applied));
        return new(staging == null ? latest : working, applied, budget.KnownCost, batches.ToArray());

        async Task<int> CommitBatchAsync(int start, int end)
        {
            using var manifest = projectLocked ? null : await ProjectStore.LockAsync(paths, ct);
            using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
            var current = await store.ReadSegmentedAsync(ProjectStore.SourceFile(project.VideoPath), paths, ct);
            var currentBible = await store.ReadBibleAsync(current, ct);
            if (current.Id != project.Id || current.Options.Translate != options.Translate || current.Options.Preset != options.Preset ||
                current.Options.TargetLanguage != options.TargetLanguage || RenderPrompt(prompt, options.TargetLanguage, currentBible, timing.TranslationLimit, normalize) != system)
                throw new InvalidOperationException(Messages.ProjectOptionsOrTheVideoReferenceChangedDuring);
            string expectedHash = await EditorStore.FileHashAsync(paths.Cues, ct);
            var saved = await store.ReadCuesAsync(current, ct);
            var replacements = working[start..end].ToDictionary(c => c.Id);
            int count = 0, incomplete = 0;
            latest = saved.Select(row =>
            {
                if (!replacements.TryGetValue(row.Id, out var replacement) || initial[row.Id] != row) return row;
                if (replacement.Flags.HasFlag(CueFlags.IncompleteTranslation))
                {
                    incomplete++;
                    return row;
                }
                count++;
                return replacement;
            }).ToArray();
            if (count > 0)
                await editor.CommitLockedAsync(current, saved, latest, expectedHash, null, ct);
            if (incomplete > 0) throw new InvalidOperationException(UiCulture.Format(Messages.IncompleteTranslationsInThisBatchTheOriginalTranslations, incomplete));
            return count;
        }
    }
}
