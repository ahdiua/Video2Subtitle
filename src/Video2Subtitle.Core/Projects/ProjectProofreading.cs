using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Projects;

public sealed record ProofreadResult(Cue[] Cues, int Batches, int Fixes, int Discarded, bool Skipped);

public sealed class ProjectProofreading(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Action<int, int>? BatchProgress { get; init; }
    internal bool? AnalyzeWebSearch { get; init; }
    internal Func<string> LoadPrompt { get; init; } = () => TranslationText.Prompt("proofread");

    internal static string InputHash(string template, LlmRoute route, string segmentHash, string sourceLanguage) =>
        TranslationText.Hash(new ProofreadInputs(TranslationText.Hash(template.ReplaceLineEndings("\n")),
            route, segmentHash, sourceLanguage, 1), TranslationJson.Default.ProofreadInputs);

    internal static bool IsCurrent(Project project, string segmentHash, string? template = null) =>
        project.Stages.GetValueOrDefault(StageName.Proofread) is { Status: StageStatus.Done, InputHash: { } saved } &&
        saved == InputHash(template ?? TranslationText.Prompt("proofread"),
            ProjectRoutes.ForStage(project.Options, StageName.Proofread), segmentHash, project.Options.SourceLanguage);

    public async Task<ProofreadResult> RunAsync(string video, bool force = false, LlmRoute? routeOverride = null,
        LlmCostBudget? budget = null, string? correlationPrefix = null, Action<string>? progress = null,
        CancellationToken ct = default, IProgress<PipelineProgress>? logProgress = null)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        if (await ProjectOverview.HasBatchAsync(paths, project, ct))
            throw new InvalidOperationException(Messages.CollectOrCancelTheExistingBatchJobFirst);
        var cues = await store.ReadCuesAsync(project, ct);
        if (cues.Select(c => c.Id).Distinct().Count() != cues.Length)
            throw new InvalidDataException(Messages.TheSubtitlesContainDuplicateIDs);

        string template = LoadPrompt().ReplaceLineEndings("\n");
        string segmentHash = project.Stages.GetValueOrDefault(StageName.Segment)?.InputHash ?? "";
        if (!force && IsCurrent(project, segmentHash, template))
            return new(cues, 0, 0, 0, Skipped: true);

        var route = ProjectRoutes.Request(settings, StageName.Proofread, routeOverride);
        void CheckRoute()
        {
            route.ValidateServiceTier();
            settings.OpenAiCompatible.CheckRoute(route, budget?.IsLimited == true);
        }

        correlationPrefix ??= Guid.NewGuid().ToString("N");
        var llm = client ?? new LlmRouter(settings, paths);
        var analysis = new ProjectAnalysis(store, settings, llm)
            { BeforeGeneration = CheckRoute, LogProgress = logProgress, WebSearch = AnalyzeWebSearch };
        var bible = (await analysis.RunLockedAsync(project, paths, cues, false, false, null, budget,
            correlationPrefix, progress, null, ct)).Bible;

        CheckRoute();
        string hash = InputHash(template, route, segmentHash, project.Options.SourceLanguage);
        if (force) project.ProofreadCacheGeneration = Guid.NewGuid();
        string system = SourceProofreader.RenderPrompt(template, bible);
        string cacheDir = Path.Combine(paths.DirectoryPath, "proofread", hash, project.ProofreadCacheGeneration.ToString("N"));
        var requestedSources = cues.ToDictionary(c => c.Id, c => c.Source);

        return await store.RunStageAsync(project, StageName.Proofread, hash, async token =>
        {
            int[] offsets = Enumerable.Range(0, (cues.Length + SourceProofreader.BatchSize - 1) / SourceProofreader.BatchSize)
                .Select(i => i * SourceProofreader.BatchSize).ToArray();
            var batchResults = new (CachedProofreadFix[] Fixes, int Discarded)[offsets.Length];
            int finished = 0;

            await using (var callLog = LlmProgress.Start(settings, logProgress, paths.Llm, LlmPurpose.Proofread, correlationPrefix))
            {
                var proofreader = new SourceProofreader(callLog?.Observe(llm) ?? llm, route, system, budget);
                await Parallel.ForEachAsync(Enumerable.Range(0, offsets.Length), new ParallelOptions
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = Math.Clamp(settings.LlmMaxConcurrency, 1, 4)
                }, async (index, batchToken) =>
                {
                    int offset = offsets[index];
                    var input = SourceProofreader.BuildBatch(cues, offset);
                    string user = SourceProofreader.RenderUser(input);
                    string reqHash = SourceProofreader.RequestHash(route, system, user);
                    string cacheFile = Path.Combine(cacheDir, $"{offset:D6}.json");
                    (CachedProofreadFix[] Fixes, int Discarded)? resolved = null;
                    if (!force && File.Exists(cacheFile))
                    {
                        try
                        {
                            var saved = await AtomicJson.ReadAsync(cacheFile, TranslationText.Json.CachedProofreadBatch, batchToken);
                            if (SourceProofreader.IsValidCache(saved, reqHash, input.Items))
                                resolved = (saved.Fixes, saved.Discarded);
                        }
                        catch (JsonException) { /* 损坏的批次缓存重新请求。 */ }
                    }
                    if (resolved == null)
                    {
                        var fetched = await proofreader.ProofreadBatchAsync(input, user, $"{correlationPrefix}/proofread/{offset}", batchToken);
                        await AtomicJson.WriteAsync(cacheFile, new CachedProofreadBatch(reqHash, fetched.Fixes, fetched.Discarded),
                            TranslationText.Json.CachedProofreadBatch, CancellationToken.None);
                        resolved = fetched;
                    }
                    batchResults[index] = resolved.Value;
                    BatchProgress?.Invoke(Interlocked.Increment(ref finished), offsets.Length);
                });
            }

            token.ThrowIfCancellationRequested();
            var fixesById = batchResults.SelectMany(b => b.Fixes).ToDictionary(f => f.Id, f => f.SourceFix);
            int discarded = batchResults.Sum(b => b.Discarded);
            cues = await store.WriteCuesAsync(project, cues, latest => SourceProofreader.Merge(latest, requestedSources, fixesById), token);
            string summary = UiCulture.Format(Messages.ProofreadSummary, fixesById.Count, discarded);
            if (logProgress != null)
                logProgress.Report(new(StageName.Proofread, PipelineEvent.Log, 0, 0, 0, summary));
            else
                progress?.Invoke(summary);
            return new ProofreadResult(cues, offsets.Length, fixesById.Count, discarded, Skipped: false);
        }, ct, route);
    }
}
