using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Editing;

namespace Video2Subtitle.Core.Projects;

public sealed record AnalysisResult(FilmBible Bible, Cue[] Cues, bool Skipped, bool ManuallyEdited)
{
    public string[] SuspiciousFields { get; init; } = [];
}

public sealed class ProjectAnalysis(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Action<int, int>? PartProgress { get; init; }
    public IProgress<Pipeline.PipelineProgress>? LogProgress { get; init; }
    public bool? WebSearch { get; init; }
    internal string? UserProfile { get; init; }
    public async Task<AnalysisResult> RunAsync(string video, bool force = false, bool evaluation = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        CancellationToken ct = default)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        var cues = await store.ReadCuesAsync(project, ct);
        var result = await RunLockedAsync(project, paths, cues, force, evaluation, routeOverride, budget,
            correlationPrefix ?? Guid.NewGuid().ToString("N"), null, null, ct);
        return ChineseTextReview.IsChinese(project.Options.TargetLanguage)
            ? result with { SuspiciousFields = ChineseTextReview.BibleFields(result.Bible) } : result;
    }

    // 翻译命令可能先触发付费分析，两个阶段的配置须在首笔支出前确认。
    internal Action? BeforeGeneration { get; init; }

    // 指纹只基于基础提示词、台词分段和路由，不含片名、追加提示与搜索开关，避免改设置或补充提示让已付费分析作废。
    internal static (string Prompt, string[] Parts, string Hash) Inputs(string targetLanguage, Cue[] cues, LlmRoute route)
    {
        string prompt = TranslationText.Prompt("analyze").Replace("{language}", targetLanguage);
        string[] parts = FilmAnalyzer.Parts(cues, FilmAnalyzer.CharacterLimit).ToArray();
        var inputs = new AnalysisInputs(TranslationText.Hash(string.Concat(parts)), route, TranslationText.Hash(prompt),
            FilmAnalyzer.CharacterLimit, 2);
        string hash = TranslationText.Hash(inputs, TranslationJson.Default.AnalysisInputs);
        return (prompt, parts, hash);
    }

    internal async Task<AnalysisResult> RunLockedAsync(Project project, ProjectPaths paths, Cue[] cues, bool force,
        bool evaluation, LlmRoute? routeOverride, LlmCostBudget? budget, string correlationPrefix,
        Action<string>? progress, string? reviewedBibleHash, CancellationToken ct, IProgress<Pipeline.PipelineProgress>? logProgress = null)
    {
        var route = ProjectRoutes.Request(settings, StageName.Analyze, routeOverride);
        var (prompt, parts, hash) = Inputs(project.Options.TargetLanguage, cues, project.Options.Analyze);
        FilmBible? existing = null;
        bool edited = false;
        if (!evaluation && (!force || project.PendingBibleHash != null))
        {
            if (File.Exists(paths.Bible)) existing = await store.ReadBibleAsync(project, ct);
            bool pending = project.PendingBibleHash != null;
            string inspected = hash;
            bool current = InspectExisting(project, existing, ref inspected, out var manual);
            if (pending) await store.SaveLockedAsync(project, ct);
            if (!force)
            {
                hash = inspected;
                edited = manual;
                if (current) return new(existing!, cues, true, edited);
            }
        }
        async Task<AnalysisResult> Generate(CancellationToken token)
        {
            if (edited) return new(existing!, cues, true, true);
            progress?.Invoke(File.Exists(paths.Bible) ? Messages.AnalysisInputsChangedAnalyzingTheVideoAgain : Messages.BibleJsonIsMissingAnalyzingTheVideo);
            var logPaths = evaluation ? paths.Evaluation : paths;
            await using var callLog = LlmProgress.Start(settings, logProgress ?? LogProgress, logPaths.Llm, LlmPurpose.Analyze, correlationPrefix);
            var llm = client ?? new LlmRouter(settings, logPaths);
            string videoLabel = AnalysisContext.VideoLabel(project.VideoPath,
                UserProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            bool webSearch = WebSearch ?? settings.AnalyzeWebSearch;
            var analyzer = new FilmAnalyzer(callLog?.Observe(llm) ?? llm, route, prompt, budget, videoLabel, webSearch)
                { PartProgress = PartProgress };
            if (force && !evaluation && reviewedBibleHash == null)
                reviewedBibleHash = File.Exists(paths.Bible) ? await EditorStore.FileHashAsync(paths.Bible, token) : "";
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
                if (reviewedBibleHash == null) await store.WriteBibleAsync(project, bible, token);
                else
                {
                    var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bible, V2sJsonContext.Readable.FilmBible);
                    try { await BibleStore.WriteReviewedAsync(paths.Bible, bytes, reviewedBibleHash, token); }
                    catch (EditorConflictException) { project.PendingBibleHash = null; throw; }
                }
                project.GeneratedBibleHash = project.PendingBibleHash;
                project.LastAnalysis = new(DateTimeOffset.UtcNow, route.Model);
                project.PendingBibleHash = null;
            }
            return new(bible, cues, false, false);
        }
        if (!edited)
        {
            BeforeGeneration?.Invoke();
            settings.OpenAiCompatible.CheckRoute(route, budget?.IsLimited == true);
            if (route != project.Options.Analyze) (_, _, hash) = Inputs(project.Options.TargetLanguage, cues, route);
        }
        return evaluation ? await Generate(ct) :
            await store.RunStageAsync(project, StageName.Analyze, hash, Generate, ct, edited ? null : route);
    }

    // 待提交的清单在内存中恢复；只有真正的运行才写盘。
    internal static bool InspectExisting(Project project, FilmBible? existing, ref string hash, out bool edited)
    {
        edited = false;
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
        }
        if (existing != null)
        {
            edited = content != project.GeneratedBibleHash;
            if (edited) hash = TranslationText.Hash(hash + content);
            if (project.Stages.GetValueOrDefault(StageName.Analyze) is { Status: StageStatus.Done } state && state.InputHash == hash)
                return true;
        }
        return false;
    }
}
