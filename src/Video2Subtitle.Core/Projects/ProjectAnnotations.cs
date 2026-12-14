using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Projects;

internal sealed record AnnotationLine(int Id, string Source, string? Translation);
internal sealed record AnnotationInput(AnnotationLine[] Dialogue, int[] Eligible, string[] Explained, string? Focus);
internal sealed record AnnotationItem(int Id, string Concept, string Text);
internal sealed record AnnotationReply(AnnotationItem[] Items);
internal sealed record AnnotationCache(string Hash, AnnotationReply Reply);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AnnotationInput))]
[JsonSerializable(typeof(AnnotationReply))]
[JsonSerializable(typeof(AnnotationCache))]
[JsonSerializable(typeof(LlmRoute))]
internal partial class AnnotationJson : JsonSerializerContext;

public sealed record AnnotationResult(Cue[] Cues, bool Skipped);

public sealed class ProjectAnnotations(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    private const int BatchSize = 80;
    private static readonly AnnotationJson Json = new(new JsonSerializerOptions(AnnotationJson.Default.Options)
        { Encoder = LogJson.Options.Encoder });
    private static readonly LlmSchema Schema = LlmSchema.Object(new LlmProperty("items", LlmSchema.Array(
        LlmSchema.Object(new("id", LlmSchema.Integer()), new("concept", LlmSchema.String()), new("text", LlmSchema.String())))));

    private static AnnotationLine Line(Cue c) => new(c.Id, c.SourceFix ?? c.Source, c.Translation);
    private LlmRoute Route(PipelineOptions options) => settings.OpenAiCompatible.Bind(options.AnnotationRoute ?? settings.Analyze);

    private static string SystemText(Project project, FilmBible? bible, AnnotationMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == AnnotationMode.Off) throw new ArgumentOutOfRangeException(nameof(mode));
        return TranslationText.Prompt("annotate") + $"\nMode: {mode}\nTarget: {project.Options.TargetLanguage}\nReference: " +
            (bible == null ? "" : JsonSerializer.Serialize(bible, V2sJsonContext.Readable.FilmBible));
    }

    private static string Hash(LlmRoute route, string system, string user) =>
        TranslationText.Hash(JsonSerializer.Serialize(route, Json.LlmRoute) + "\n" + TranslationText.Hash(system) + user);

    private string InputHash(Project project, Cue[] cues, FilmBible? bible, PipelineOptions options) =>
        Hash(Route(options), SystemText(project, bible, options.Annotations), options.AnnotationsRight +
            JsonSerializer.Serialize(new AnnotationInput(cues.OrderBy(c => c.StartMs).Select(Line).ToArray(), [], [], null), Json.AnnotationInput));

    internal bool Current(Project project, Cue[] cues, FilmBible? bible, PipelineOptions options) =>
        project.Stages.GetValueOrDefault(StageName.Annotate) is { Status: StageStatus.Done } state &&
        state.InputHash == InputHash(project, cues, bible, options);

    // 旧版项目文件没有保存译注模式：按已完成的译注阶段的输入指纹，反推当时用的模式和位置。
    // 没跑过译注、已记录过模式、或指纹都对不上（比如之后改过字幕或换了模型）时返回 null。
    public async Task<(AnnotationMode Mode, bool Right)?> RecoverOptionsAsync(string video, PipelineOptions options, CancellationToken ct = default)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        if (!File.Exists(paths.Manifest) || !File.Exists(paths.Cues)) return null;
        var project = await store.ReadManifestAsync(paths, file.FullName, false, ct);
        if (project.Options.Annotations != null ||
            project.Stages.GetValueOrDefault(StageName.Annotate)?.Status != StageStatus.Done) return null;
        var cues = await store.ReadCuesAsync(project, ct);
        var bible = File.Exists(paths.Bible) ? await store.ReadBibleAsync(project, ct) : null;
        LlmRoute?[] routes = [options.AnnotationRoute, project.Options.Annotate];
        foreach (var route in routes.Distinct())
            foreach (var mode in new[] { AnnotationMode.Selected, AnnotationMode.Standard, AnnotationMode.Detailed })
                foreach (bool right in new[] { false, true })
                    if (Current(project, cues, bible, options with { AnnotationRoute = route, Annotations = mode, AnnotationsRight = right }))
                        return (mode, right);
        return null;
    }

    public async Task<AnnotationResult> RunAsync(string video, PipelineOptions options, bool force = false,
        CancellationToken ct = default, IProgress<PipelineProgress>? progress = null)
    {
        var file = ProjectStore.SourceFile(video);
        using var pipeline = ProjectStore.Lock(store.GetPaths(file.FullName, file.Length), ".pipeline.lock");
        return await GenerateAsync(video, options, force, LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun),
            Guid.NewGuid().ToString("N"), null, null, progress, ct);
    }

    internal async Task<AnnotationResult> GenerateAsync(string video, PipelineOptions options, bool force,
        LlmCostBudget budget, string correlation, string? expected, Action<int, int>? report,
        IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        if (await ProjectOverview.HasBatchAsync(paths, project, ct))
            throw new InvalidOperationException(Messages.CollectOrCancelTheExistingBatchJobFirst);
        var cues = await store.ReadCuesAsync(project, ct);
        if (expected != null && ProjectExport.CuesHash(cues) != expected) throw new EditorConflictException();
        if (cues.DistinctBy(c => c.Id).Count() != cues.Length) throw new InvalidDataException(Messages.TheSubtitlesContainDuplicateIDs);
        if (!cues.Any(c => !string.IsNullOrWhiteSpace(c.Translation)))
            throw new InvalidOperationException(Messages.AnnotationRequiresTranslation);
        var bible = File.Exists(paths.Bible) ? await store.ReadBibleAsync(project, ct) : null;
        if (!force && Current(project, cues, bible, options)) return new(cues, true);
        var route = Route(options);
        string system = SystemText(project, bible, options.Annotations);
        string hash = InputHash(project, cues, bible, options);
        if (force) project.AnnotationCacheGeneration = Guid.NewGuid();
        return await store.RunStageAsync(project, StageName.Annotate, hash, async token =>
        {
            await using var log = LlmProgress.Start(settings, progress, paths.Llm, LlmPurpose.Annotate, correlation);
            var llm = client ?? new LlmRouter(settings, paths);
            var ordered = cues.OrderBy(c => c.StartMs).ToArray();
            var explained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var generated = new Dictionary<int, SubtitleAnnotation>();
            foreach (var c in ordered)
                if (c.Annotation is { Manual: true, Concept: { } key }) explained.Add(key);
            for (int offset = 0; offset < ordered.Length; offset += BatchSize)
            {
                token.ThrowIfCancellationRequested();
                var ids = ordered.Skip(offset).Take(BatchSize).Where(c => c.Annotation?.Manual != true &&
                    !string.IsNullOrWhiteSpace(c.Translation)).Select(c => c.Id).ToArray();
                if (ids.Length == 0) continue;
                var input = new AnnotationInput(Context(ordered, offset, BatchSize), ids, explained.ToArray(), null);
                string path = Path.Combine(paths.DirectoryPath, "annotations", project.AnnotationCacheGeneration.ToString("N"), $"{offset:D6}.json");
                var items = await FetchAsync(log?.Observe(llm) ?? llm, route, system, input, budget,
                    $"{correlation}/annotate/{offset}", path, token);
                foreach (var item in items.OrderBy(i => Array.IndexOf(ids, i.Id)))
                    if (explained.Add(item.Concept.Trim()))
                        generated[item.Id] = new(item.Text.Trim(), options.AnnotationsRight, Concept: item.Concept.Trim(), Manual: false);
                report?.Invoke(offset / BatchSize + 1, (ordered.Length + BatchSize - 1) / BatchSize);
            }
            // 整轮成功才写入。编辑器在生成期间保存过时保持磁盘原样。
            var result = await store.WriteCuesAsync(project, cues, latest =>
            {
                if (!latest.SequenceEqual(cues)) throw new EditorConflictException();
                return latest.Select(c => c.Annotation?.Manual == true || string.IsNullOrWhiteSpace(c.Translation) ? c :
                    c with { Annotation = generated.GetValueOrDefault(c.Id) }).ToArray();
            }, token);
            return new AnnotationResult(result, false);
        }, ct, route);
    }

    // 单条只返回建议，校对页通过原有撤销和自动保存流程采纳。
    public async Task<SubtitleAnnotation?> SuggestAsync(Project project, Cue[] cues, int id, string? focus,
        PipelineOptions options, CancellationToken ct, LlmCostBudget? budget = null)
    {
        int index = Array.FindIndex(cues, c => c.Id == id);
        if (index < 0) throw new EditorConflictException();
        var paths = store.GetPaths(project);
        var bible = File.Exists(paths.Bible) ? await store.ReadBibleAsync(project, ct) : null;
        var input = new AnnotationInput(Context(cues, index, 1), [id], [], focus);
        var items = await FetchAsync(client ?? new LlmRouter(settings, paths), Route(options),
            SystemText(project, bible, options.Annotations), input, budget ?? LlmCostBudget.FromLimits(options.MaxCost, settings.MaxCostPerRun),
            $"{Guid.NewGuid():N}/annotate/{id}", null, ct);
        return items.FirstOrDefault() is { } item
            ? new(item.Text.Trim(), options.AnnotationsRight, Concept: item.Concept.Trim()) : null;
    }

    private static AnnotationLine[] Context(Cue[] cues, int start, int count) =>
        cues[Math.Max(0, start - 6)..Math.Min(cues.Length, start + count + 4)].Select(Line).ToArray();

    private async Task<AnnotationItem[]> FetchAsync(ILlmClient llm, LlmRoute route, string system, AnnotationInput input,
        LlmCostBudget budget, string correlation, string? path, CancellationToken ct)
    {
        string user = JsonSerializer.Serialize(input, Json.AnnotationInput);
        string hash = Hash(route, system, user);
        bool Valid(AnnotationReply? reply) => reply?.Items is { } items && items.Length <= input.Eligible.Length &&
            items.All(i => i != null && input.Eligible.Contains(i.Id) && !string.IsNullOrWhiteSpace(i.Concept) &&
                i.Concept.Length <= 100 && !string.IsNullOrWhiteSpace(i.Text) && i.Text.Length <= 240) &&
            items.DistinctBy(i => i.Id).Count() == items.Length;
        if (path != null && File.Exists(path))
        {
            try
            {
                var saved = await AtomicJson.ReadAsync(path, Json.AnnotationCache, ct);
                if (saved.Hash == hash && Valid(saved.Reply)) return saved.Reply.Items;
            }
            catch (JsonException) { }
        }
        route.ValidateServiceTier();
        settings.OpenAiCompatible.CheckRoute(route, budget.IsLimited);
        TranslationText.CheckBudget(budget, route);
        var request = new LlmRequest(route, system, user, 16384, LlmPurpose.Annotate, correlation) { Budget = budget };
        var result = await llm.GenerateJsonAsync(request, Schema, Json.AnnotationReply, ct);
        if (!Valid(result.Value)) throw new LlmFormatException(result.RawText);
        if (path != null) await AtomicJson.WriteAsync(path, new AnnotationCache(hash, result.Value), Json.AnnotationCache, CancellationToken.None);
        return result.Value.Items;
    }
}
