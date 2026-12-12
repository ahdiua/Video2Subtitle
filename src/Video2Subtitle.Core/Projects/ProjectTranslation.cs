using System.Globalization;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Projects;

public sealed record TranslationResult(Cue[] Cues, TranslationBatchResult[] Batches, bool Skipped);

public sealed class TranslationIncompleteException(int unfinished, TranslationBatchResult[] completed, bool evaluation, Exception? cause)
    : Exception(evaluation ? UiCulture.Format(Messages.UnfinishedEvaluationBatches, unfinished) : UiCulture.Format(Messages.UnfinishedBatchesRunAgainToResumeTranslation, unfinished), cause)
{
    public int UnfinishedBatches { get; } = unfinished;
    public TranslationBatchResult[] CompletedBatches { get; } = completed;
}

public sealed partial class ProjectTranslation(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Action<int, int>? BatchProgress { get; init; }
    internal bool? AnalyzeWebSearch { get; init; }
    internal static string RenderPrompt(string template, string language, FilmBible bible, int limit, bool normalize) =>
        template.Replace("{language}", language).Replace("{limit}", limit.ToString(CultureInfo.InvariantCulture))
            .Replace("{bible}", JsonSerializer.Serialize(bible, V2sJsonContext.Readable.FilmBible)) +
            (normalize ? "\n句中停顿用空格，省略句末句号，保留？！…以及引号内作为内容的标点。" : "");

    internal static TranslationInputs Inputs(Cue[] cues, LlmRoute route, string system, SegmentationOptions options, bool normalize)
    {
        var source = cues.Select(c =>
        {
            bool edited = Translator.HasEditedTranslation(c);
            return new TranslationCueInput(c.Id, c.Source, c.StartMs, c.EndMs, edited,
                edited ? c.Translation : null, edited ? c.SourceFix : null);
        }).ToArray();
        return new TranslationInputs(source, route, TranslationText.Hash(system), options.TranslationLimit,
            options.CpsWarningThreshold, normalize, 3);
    }

    public Task<TranslationResult> RunAsync(string video, bool force = false, bool evaluation = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        Action<string>? progress = null, CancellationToken ct = default, IProgress<PipelineProgress>? logProgress = null) =>
        RunOnlineAsync(video, settings.TranslationMode == TranslationMode.FullContext, force, evaluation,
            routeOverride, budget, correlationPrefix, progress, ct, logProgress);

    public async Task<TranslationResult> RunOnlineAsync(string video, bool fullContext, bool force = false, bool evaluation = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        Action<string>? progress = null, CancellationToken ct = default, IProgress<PipelineProgress>? logProgress = null)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        if (!evaluation && await ProjectOverview.HasBatchAsync(paths, project, ct))
            throw new InvalidOperationException(Messages.CollectOrCancelTheExistingBatchJobFirst);
        var route = ProjectRoutes.Request(settings, StageName.Translate, routeOverride);
        var cues = await store.ReadCuesAsync(project, ct);
        if (cues.Select(c => c.Id).Distinct().Count() != cues.Length)
            throw new InvalidDataException(Messages.TheSubtitlesContainDuplicateIDs);
        var original = evaluation ? null : cues.ToDictionary(c => c.Id, c => c with { });
        if (evaluation)
        {
            // 各候选从同一份原文起步，正式译文（含人工修改）不能泄露给评测模型。
            foreach (var cue in cues)
            {
                cue.Translation = null;
                cue.SourceFix = null;
                cue.Flags &= ~(CueFlags.Edited | CueFlags.NeedsReview | CueFlags.IncompleteTranslation);
            }
        }
        var options = project.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        if (options.TranslationLimit <= 0 || !double.IsFinite(options.CpsWarningThreshold) || options.CpsWarningThreshold <= 0)
            throw new ArgumentException(Messages.TranslationLengthAndReadingSpeedLimitsMustBe);
        correlationPrefix ??= Guid.NewGuid().ToString("N");
        var logPaths = evaluation ? paths.Evaluation : paths;
        var llm = client ?? new LlmRouter(settings, logPaths);
        await using var callLog = LlmProgress.Start(settings, logProgress, logPaths.Llm, LlmPurpose.Translate, correlationPrefix);
        // 评测使用固定 bible。缺失时只在内存里分析，预算与翻译共享。
        void CheckRoute()
        {
            route.ValidateServiceTier();
            settings.OpenAiCompatible.CheckRoute(route, budget?.IsLimited == true);
        }
        var analysis = new ProjectAnalysis(store, settings, llm)
            { BeforeGeneration = CheckRoute, LogProgress = logProgress, WebSearch = AnalyzeWebSearch };
        FilmBible bible = evaluation && File.Exists(paths.Bible) ? await store.ReadBibleAsync(project, ct) :
            (await analysis.RunLockedAsync(project, paths, cues, false, evaluation,
                null, budget, correlationPrefix, progress, null, ct)).Bible;
        bool chinese = ChineseTextReview.IsChinese(project.Options.TargetLanguage);
        if (chinese && progress != null && ChineseTextReview.BibleFields(bible) is { Length: > 0 } fields)
            progress(UiCulture.Format(Messages.CheckTheVideoReferenceForUnexpectedCharacters, string.Join(Messages.ListSeparator, fields)));
        bool normalize = options.NormalizeChinesePunctuation && chinese;
        string template = TranslationText.Prompt(project.Options.Preset == Preset.Anime ? "anime" : "lecture");
        string Render(string prompt) => RenderPrompt(prompt, project.Options.TargetLanguage, bible, options.TranslationLimit, normalize);
        string system = Render(template);
        var inputs = Inputs(cues, route, system, options, normalize);
        string hash = TranslationText.Hash(inputs, TranslationJson.Default.TranslationInputs);
        if (!evaluation && !force && await MatchesInputsAsync(project, paths, cues, bible, project.Options.Translate, options, false, ct))
        {
            if (!cues.Any(IsMissing)) return new(cues, [], true);
            CheckRoute();
            var fill = await FillMissingAsync(project, cues, bible, route, budget, correlationPrefix, progress, callLog, ct);
            return new(fill.Cues, fill.Batches, false);
        }
        CheckRoute();
        if (force && !evaluation)
        {
            project.TranslationCacheGeneration = Guid.NewGuid();
            project.EditorCacheFallback = null;
        }
        TranslationBatchCache? cache = null;
        if (!evaluation)
        {
            string DirectoryFor(string key)
            {
                string path = Path.Combine(paths.DirectoryPath, "translate", key, project.TranslationCacheGeneration.ToString("N"));
                return fullContext ? Path.Combine(path, "full-context") : path;
            }
            // 1e.1 的空值提示用旧目录键查找，批次仍须匹配实际内容。
            string old = template.Replace("没有识别错误时 src_fix 为 null。", "其余只返回 id 和 zh，或将 src_fix 设为 null。");
            var previous = new[] { "\n", "\r\n" }.Select(eol => inputs with
                { Version = 2, PromptHash = TranslationText.Hash(Render(old.ReplaceLineEndings(eol))) })
                .Select(v => DirectoryFor(TranslationText.Hash(v, TranslationJson.Default.TranslationInputs))).Where(Directory.Exists).ToArray();
            string[] SourcesFor(string key) => project.EditorCacheFallback is { } fallback && fallback.DestinationHash == key
                ? fallback.SourceHashes : [];
            if (!force && project.Stages.GetValueOrDefault(StageName.Translate) is
                { Status: not StageStatus.Done, InputHash: { Length: 64 } prior } &&
                prior != hash && prior.All(char.IsAsciiHexDigit))
            {
                // 和 Running 一起保存来源，换模型后再次中断也能找回尚未迁入新目录的批次。
                project.EditorCacheFallback = new(hash, [.. SourcesFor(hash).Prepend(prior).Concat(SourcesFor(prior)).Distinct()]);
            }
            var fallback = SourcesFor(hash).Where(s => s.Length == 64 && s.All(char.IsAsciiHexDigit)).Select(DirectoryFor).ToArray();
            cache = new(DirectoryFor(hash), previous, fallback);
        }
        async Task<TranslationResult> Generate(CancellationToken token)
        {
            int segments = Math.Min(fullContext ? 1 : Translator.SegmentCount, cues.Length);
            int batchSize = fullContext ? FullContextPrompt.BatchSizeFor(cues.Length) : Translator.BatchSize;
            int Boundary(int i) => (int)((long)i * cues.Length / segments);
            int total = Enumerable.Range(0, segments).Sum(i => (Boundary(i + 1) - Boundary(i) - 1) / batchSize + 1);
            int finished = 0;
            var translator = new Translator(callLog?.Observe(llm) ?? llm, route,
                fullContext ? system + FullContextPrompt.Instructions : system, options, normalize, budget, chinese)
            {
                FullContext = fullContext ? new(cues) : null,
                BatchCompleted = () => BatchProgress?.Invoke(Interlocked.Increment(ref finished), total)
            };
            var results = new TranslationSegmentResult[segments];
            await Parallel.ForEachAsync(Enumerable.Range(0, segments), new ParallelOptions
            {
                CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(settings.LlmMaxConcurrency, 1, Translator.SegmentCount)
            }, async (i, segmentToken) =>
            {
                int start = Boundary(i);
                int end = Boundary(i + 1);
                results[i] = await translator.TranslateSegmentAsync(cues, start, end, cache, force, correlationPrefix, segmentToken);
            });
            token.ThrowIfCancellationRequested();
            var batches = results.SelectMany(s => s.Batches).ToArray();
            int unfinished = results.Sum(s => s.Unfinished);
            if (unfinished > 0)
                throw new TranslationIncompleteException(unfinished, batches, evaluation, results.First(s => s.Failure != null).Failure);
            if (!evaluation)
            {
                var generated = cues.ToDictionary(c => c.Id);
                cues = await store.WriteCuesAsync(project, cues, latest => latest.Select(saved =>
                {
                    var cue = !original!.TryGetValue(saved.Id, out var initial) || Translator.HasEditedTranslation(saved) && saved != initial
                        ? saved : generated[saved.Id];
                    if (chinese && Translator.HasEditedTranslation(cue) && ChineseTextReview.Suspicious(cue.Translation, cue.Source))
                        cue.Flags |= CueFlags.NeedsReview;
                    return cue;
                }).ToArray(), token);
                project.UsedBible = new(bible, hash);
                project.PendingBibleTranslation = null;
                if (batches.Any(b => !b.Cached && b.Count > 0))
                    project.LastFullTranslation = new(correlationPrefix + "/translate/", []);
            }
            return new(cues, batches, false);
        }
        return evaluation ? await Generate(ct) : await store.RunStageAsync(project, StageName.Translate, hash, Generate, ct, route);
    }
}
