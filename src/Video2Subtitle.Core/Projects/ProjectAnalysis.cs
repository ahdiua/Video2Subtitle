using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Projects;

public sealed record AnalysisResult(FilmBible Bible, Cue[] Cues, bool Skipped, bool ManuallyEdited)
{
    public string[] SuspiciousFields { get; init; } = [];
}

public sealed class ProjectAnalysis(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Action<int, int>? PartProgress { get; init; }
    public async Task<AnalysisResult> RunAsync(string video, bool force = false, bool evaluation = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        CancellationToken ct = default)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await ProjectStore.ReadSegmentedAsync(file, paths, ct);
        var cues = await store.ReadCuesAsync(project, ct);
        var result = await RunLockedAsync(project, paths, cues, force, evaluation, routeOverride, budget,
            correlationPrefix ?? Guid.NewGuid().ToString("N"), null, ct);
        return ChineseTextReview.IsChinese(project.Options.TargetLanguage)
            ? result with { SuspiciousFields = ChineseTextReview.BibleFields(result.Bible) } : result;
    }

    internal async Task<AnalysisResult> RunLockedAsync(Project project, ProjectPaths paths, Cue[] cues, bool force,
        bool evaluation, LlmRoute? routeOverride, LlmCostBudget? budget, string correlationPrefix,
        Action<string>? progress, CancellationToken ct)
    {
        var route = routeOverride ?? settings.Analyze;
        string prompt = TranslationText.Prompt("analyze").Replace("{language}", project.Options.TargetLanguage);
        string[] parts = FilmAnalyzer.Parts(cues, FilmAnalyzer.CharacterLimit).ToArray();
        var inputs = new AnalysisInputs(TranslationText.Hash(string.Concat(parts)), route, TranslationText.Hash(prompt),
            FilmAnalyzer.CharacterLimit, 2);
        string hash = TranslationText.Hash(inputs, TranslationJson.Default.AnalysisInputs);
        FilmBible? existing = null;
        bool edited = false;
        if (!evaluation && (!force || project.PendingBibleHash != null))
        {
            if (File.Exists(paths.Bible)) existing = await store.ReadBibleAsync(project, ct);
            string? content = existing == null ? null : TranslationText.Hash(existing, V2sJsonContext.Default.FilmBible);
            if (project.PendingBibleHash is { } pending)
            {
                if (content == pending)
                {
                    project.GeneratedBibleHash = pending;
                    if (project.Stages.GetValueOrDefault(StageName.Analyze)?.InputHash == hash)
                        project.Stages[StageName.Analyze] = new(StageStatus.Done, DateTimeOffset.UtcNow, hash);
                }
                project.PendingBibleHash = null;
                await store.SaveLockedAsync(project, ct);
            }
            if (!force && existing != null)
            {
                edited = content != project.GeneratedBibleHash;
                if (edited) hash = TranslationText.Hash(hash + content);
                if (project.Stages.GetValueOrDefault(StageName.Analyze) is { Status: StageStatus.Done } state && state.InputHash == hash)
                    return new(existing, cues, true, edited);
            }
        }
        async Task<AnalysisResult> Generate(CancellationToken token)
        {
            if (edited) return new(existing!, cues, true, true);
            progress?.Invoke(File.Exists(paths.Bible) ? "全片分析输入已更新，正在重新分析。" : "项目缺少 bible.json，正在进行全片分析。");
            var analyzer = new FilmAnalyzer(client ?? new LlmRouter(settings, evaluation ? paths.Evaluation : paths), route, prompt, budget)
                { PartProgress = PartProgress };
            var bible = await analyzer.AnalyzeAsync(parts, correlationPrefix, token);
            if (!evaluation)
            {
                project.PendingBibleHash = TranslationText.Hash(bible, V2sJsonContext.Default.FilmBible);
                await store.SaveLockedAsync(project, token);
                // 外部编辑器也能修改 bible，换入文件前再核对一次。
                if (!force && File.Exists(paths.Bible))
                {
                    var latest = await store.ReadBibleAsync(project, token);
                    if (TranslationText.Hash(latest, V2sJsonContext.Default.FilmBible) != project.GeneratedBibleHash)
                    {
                        project.PendingBibleHash = null;
                        return new(latest, cues, true, true);
                    }
                }
                await store.WriteBibleAsync(project, bible, token);
                project.GeneratedBibleHash = project.PendingBibleHash;
                project.PendingBibleHash = null;
            }
            return new(bible, cues, false, false);
        }
        return evaluation ? await Generate(ct) : await store.RunStageAsync(project, StageName.Analyze, hash, Generate, ct);
    }
}
