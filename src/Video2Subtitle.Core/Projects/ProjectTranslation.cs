using System.Globalization;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Projects;

public sealed record TranslationResult(Cue[] Cues, TranslationBatchResult[] Batches, bool Skipped);

public sealed class ProjectTranslation(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    public async Task<TranslationResult> RunAsync(string video, bool force = false, bool evaluation = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await ProjectStore.ReadSegmentedAsync(file, paths, ct);
        var cues = await store.ReadCuesAsync(project, ct);
        if (cues.Select(c => c.Id).Distinct().Count() != cues.Length)
            throw new InvalidDataException("字幕包含重复 id。");
        var original = evaluation ? null : cues.ToDictionary(c => c.Id, c => c with { });
        if (evaluation)
        {
            // 各候选从同一份原文起步，正式译文（含人工修改）不能泄露给评测模型。
            foreach (var cue in cues)
            {
                cue.Translation = null;
                cue.SourceFix = null;
                cue.Flags &= ~(CueFlags.Edited | CueFlags.NeedsReview);
            }
        }
        var options = project.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        if (options.TranslationLimit <= 0 || !double.IsFinite(options.CpsWarningThreshold) || options.CpsWarningThreshold <= 0)
            throw new ArgumentException("译文字数上限和读速阈值必须为正数。");
        correlationPrefix ??= Guid.NewGuid().ToString("N");
        var llm = client ?? new LlmRouter(settings, evaluation ? paths.Evaluation : paths);
        // 评测使用固定 bible。缺失时只在内存里分析，预算与翻译共享。
        FilmBible bible = evaluation && File.Exists(paths.Bible) ? await store.ReadBibleAsync(project, ct) :
            (await new ProjectAnalysis(store, settings, llm).RunLockedAsync(project, paths, cues, false, evaluation,
                null, budget, correlationPrefix, progress, ct)).Bible;
        var route = routeOverride ?? settings.Translate;
        bool normalize = options.NormalizeChinesePunctuation && project.Options.TargetLanguage.Split('-')[0]
            .Equals("zh", StringComparison.OrdinalIgnoreCase);
        string system = TranslationText.Prompt(project.Options.Preset == Preset.Anime ? "anime" : "lecture")
            .Replace("{language}", project.Options.TargetLanguage)
            .Replace("{limit}", options.TranslationLimit.ToString(CultureInfo.InvariantCulture))
            .Replace("{bible}", JsonSerializer.Serialize(bible, V2sJsonContext.Readable.FilmBible));
        if (normalize) system += "\n句中停顿用空格，省略句末句号，保留？！…以及引号内作为内容的标点。";
        var source = cues.Select(c =>
        {
            bool edited = Translator.HasEditedTranslation(c);
            return new TranslationCueInput(c.Id, c.Source, c.StartMs, c.EndMs, edited,
                edited ? c.Translation : null, edited ? c.SourceFix : null);
        }).ToArray();
        var inputs = new TranslationInputs(source, route, TranslationText.Hash(system), options.TranslationLimit,
            options.CpsWarningThreshold, normalize, 2);
        string hash = TranslationText.Hash(inputs, TranslationJson.Default.TranslationInputs);
        if (!evaluation && !force && project.Stages.GetValueOrDefault(StageName.Translate) is { Status: StageStatus.Done } state &&
            state.InputHash == hash && cues.All(c => Translator.HasEditedTranslation(c) || !string.IsNullOrWhiteSpace(c.Translation)))
            return new(cues, [], true);
        if (force && !evaluation) project.TranslationCacheGeneration = Guid.NewGuid();
        string? cache = evaluation ? null : Path.Combine(paths.DirectoryPath, "translate", hash, project.TranslationCacheGeneration.ToString("N"));
        async Task<TranslationResult> Generate(CancellationToken token)
        {
            var translator = new Translator(llm, route, system, options, normalize, budget);
            int segments = Math.Min(Translator.SegmentCount, cues.Length);
            var batches = new TranslationBatchResult[segments][];
            await Parallel.ForEachAsync(Enumerable.Range(0, segments), new ParallelOptions
            {
                CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(settings.LlmMaxConcurrency, 1, Translator.SegmentCount)
            }, async (i, segmentToken) =>
            {
                int start = (int)((long)i * cues.Length / segments);
                int end = (int)((long)(i + 1) * cues.Length / segments);
                batches[i] = await translator.TranslateSegmentAsync(cues, start, end, cache, force, correlationPrefix, segmentToken);
            });
            if (!evaluation)
            {
                var generated = cues.ToDictionary(c => c.Id);
                cues = await store.WriteCuesAsync(project, cues, latest => latest.Select(saved =>
                    !original!.TryGetValue(saved.Id, out var initial) || Translator.HasEditedTranslation(saved) && saved != initial
                        ? saved : generated[saved.Id]).ToArray(), token);
            }
            return new(cues, batches.SelectMany(b => b).ToArray(), false);
        }
        return evaluation ? await Generate(ct) : await store.RunStageAsync(project, StageName.Translate, hash, Generate, ct);
    }
}
