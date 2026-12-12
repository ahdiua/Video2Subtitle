using System.Text.Json;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Projects;

internal static class ProjectModelMigration
{
    // 缺少模型字段的旧清单只迁移可重建的 Done 指纹。其余输入或产物变化仍由阶段正常处理。
    internal static async Task RebindVerifiedStagesAsync(Project p, ProjectOptions? old, ProjectPaths paths, AppSettings settings, CancellationToken ct)
    {
        var filled = p.Options;
        bool Done(StageName stage) => p.Stages.GetValueOrDefault(stage)?.Status == StageStatus.Done;
        var timing = filled.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        if (old?.RecordedStt == null && Done(StageName.Transcribe) && p.Stages.GetValueOrDefault(StageName.Vad)?.InputHash is { } vadHash)
        {
            HashSet<string> models = [new SttRoute().Model, filled.Stt.Model];
            await ReadLogAsync(paths.SttLog, row => { if (Text(row, "model") is { } model) models.Add(model); }, ct);
            string Hash(string model) => ProjectTranscription.SttInputs(p, settings, vadHash, new(), filled.Stt with { Model = model }).Hash;
            var state = p.Stages[StageName.Transcribe];
            if (models.Any(m => Hash(m) == state.InputHash))
                p.Stages[StageName.Transcribe] = state with { InputHash = Hash(filled.Stt.Model) };
        }
        bool split = old?.RecordedSplit == null && Done(StageName.Segment);
        bool analyze = old?.RecordedAnalyze == null && Done(StageName.Analyze) && p.PendingBibleHash == null;
        bool translate = old?.RecordedTranslate == null && Done(StageName.Translate);
        if (!split && !analyze && !translate) return;

        HashSet<LlmRoute> routes = [LlmRoute.SplitDefault, LlmRoute.AnalysisDefault, LlmRoute.OpenRouterSplit,
            LlmRoute.OpenRouterAnalysis, filled.Split, filled.Analyze, filled.Translate];
        await ReadLogAsync(paths.Llm, row =>
        {
            if (Enum.TryParse<LlmProvider>(Text(row, "provider"), true, out var provider) && Text(row, "model") is { } model)
            {
                Enum.TryParse<ServiceTier>(Text(row, "requestedServiceTier"), true, out var tier);
                routes.Add(new(provider, model, Text(row, "thinkingLevel"), ServiceTier: tier));
            }
        }, ct);
        // 缺少路由的旧清单不能把另一端点的已完成结果认领到当前兼容端点。
        IEnumerable<LlmRoute> Candidates(LlmRoute target) => routes.Where(r => r == target ||
            r.Provider != LlmProvider.OpenAiCompatible && target.Provider != LlmProvider.OpenAiCompatible);
        if (split && File.Exists(paths.Tokens) && File.Exists(paths.Vad))
        {
            var tokens = await AtomicJson.ReadAsync(paths.Tokens, V2sJsonContext.Default.TokenArray, ct);
            var vad = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
            if (vad.IsComplete())
            {
                var inputs = ProjectSegmentation.Inputs(tokens, vad, timing, LlmSplitter.LoadPrompt(SplitFormat.Ids),
                    filled.Split, SplitFormat.Ids, ProjectSegmentation.Groups(tokens, timing), p.Media);
                var state = p.Stages[StageName.Segment];
                foreach (var route in Candidates(filled.Split))
                {
                    var previous = inputs with { Model = inputs.Model! with { Route = route } };
                    if (!ProjectSegmentation.IsCurrent(state, paths, ProjectSegmentation.InputHash(previous), previous, filled.Preset, timing)) continue;
                    p.Stages[StageName.Segment] = state with { InputHash = ProjectSegmentation.InputHash(inputs) };
                    break;
                }
            }
        }
        if ((!analyze && !translate) || !File.Exists(paths.Bible) || !File.Exists(paths.Cues)) return;
        var cues = await AtomicJson.ReadAsync(paths.Cues, V2sJsonContext.Default.CueArray, ct);
        var bible = await AtomicJson.ReadAsync(paths.Bible, V2sJsonContext.Default.FilmBible, ct);
        if (analyze)
        {
            foreach (var route in Candidates(filled.Analyze))
            {
                string prior = ProjectAnalysis.Inputs(filled.TargetLanguage, cues, route).Hash;
                if (!ProjectAnalysis.InspectExisting(p, bible, ref prior, out _)) continue;
                var current = ProjectAnalysis.Inputs(filled.TargetLanguage, cues, filled.Analyze).Hash;
                ProjectAnalysis.InspectExisting(p, bible, ref current, out _);
                p.Stages[StageName.Analyze] = p.Stages[StageName.Analyze] with { InputHash = current };
                break;
            }
        }
        if (translate)
        {
            foreach (var (_, receipt) in await ProjectTranslation.ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), ct))
                routes.Add(receipt.Route);
            foreach (var route in Candidates(filled.Translate))
            {
                if (!await ProjectTranslation.IsCompleteAsync(p, paths, cues, bible, route, timing, false, ct)) continue;
                p.Stages[StageName.Translate] = p.Stages[StageName.Translate] with
                { TranslationInputHash = ProjectTranslation.CompletionHash(p, cues, bible, filled.Translate, timing) };
                break;
            }
        }
    }

    private static string? Text(JsonElement row, string name) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static async Task ReadLogAsync(string path, Action<JsonElement> collect, CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            try { using var doc = JsonDocument.Parse(line); collect(doc.RootElement); }
            catch (JsonException) { /* 日志只是候选来源，能否复用最终由完整输入哈希决定。 */ }
        }
    }
}
