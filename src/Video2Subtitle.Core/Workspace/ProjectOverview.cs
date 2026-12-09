using System.Text.Json;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Workspace;

public sealed record StageOverview(StageName Stage, WorkspaceStageState State, DateTimeOffset? Updated, string? Error);
public sealed record RecentProject(string Title, string Summary, string When, string VideoPath, bool Missing);
public sealed record ProjectOverview(Project? Project, StageOverview[] Stages, SpeechInterval[] Speech, byte[] Density,
    int DensityFrameMs, SpeechInterval[] Transcribed, SpeechInterval[] Translated, int CueCount, decimal KnownCost, bool HasPendingBatch = false)
{
    public bool IsNew => Project == null;
    // 保留相接的人声区间的分界，供校对吸附。Speech 是整片概览使用的并集。
    public SpeechInterval[] VadSpeech { get; internal init; } = [];

    public StageName[] CompletedModelDifferences(AppSettings settings)
    {
        if (Project?.Options is not { } recorded) return [];
        return Stages.Where(s => s.State == WorkspaceStageState.Done && s.Stage switch
        {
            StageName.Transcribe => recorded.Stt != settings.Stt,
            var stage when ProjectRoutes.IsLlmStage(stage) =>
                ProjectRoutes.ForStage(recorded, s.Stage) != ProjectRoutes.Request(settings, s.Stage),
            _ => false
        }).Select(s => s.Stage).ToArray();
    }

    public static bool BatchPending(Project project) =>
        project.Stages.GetValueOrDefault(StageName.Translate) is { Status: StageStatus.Running, InputHash: { } hash }
        && hash.StartsWith("batch-write-", StringComparison.Ordinal);

    public static async Task<ProjectOverview> ReadAsync(ProjectPaths paths, RunPlan? plan, bool proofreadSourceOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Project? p = File.Exists(paths.Manifest) ? await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct) : null;
        if (p?.PendingEdit != null) await Editing.EditorStore.RecoverAsync(p, paths, ct);
        if (p?.PendingBibleEdit != null) await Editing.BibleStore.RecoverAsync(p, paths, ct);
        bool hasBatch = p != null && await HasBatchAsync(paths, p, ct);
        var applicable = plan?.Applicable ?? StageApplicability.ForManifest(p, hasBatch, proofreadSourceOnly);
        var stages = applicable.Select(s =>
        {
            var item = p?.Stages.GetValueOrDefault(s);
            var state = item?.Status switch
            {
                StageStatus.Done when plan?.Stages.Contains(s) == true => WorkspaceStageState.Stale,
                StageStatus.Done => WorkspaceStageState.Done, StageStatus.Failed => WorkspaceStageState.Failed,
                StageStatus.Running => WorkspaceStageState.Stopped, _ => WorkspaceStageState.Pending
            };
            return new StageOverview(s, state, item?.UpdatedUtc, item?.Error);
        }).ToArray();
        if (p == null) return new(null, stages, [], [], 32, [], [], 0, 0);

        var vad = await ReadArtifact(paths.Vad, SttJsonContext.Default.VadResult, ct);
        var tokens = await ReadArtifact(paths.Tokens, V2sJsonContext.Default.TokenArray, ct) ?? [];
        var cues = await ReadArtifact(paths.Cues, V2sJsonContext.Default.CueArray, ct) ?? [];
        var (cost, _) = await LlmCostBudget.ReadCostsAsync(paths.Llm, null, false, ct);
        var (sttCost, _) = await LlmCostBudget.ReadCostsAsync(paths.SttLog, null, false, ct);
        cost += sttCost;

        long offset = p.Media.AudioOffsetMs;
        long Clip(long t) => Math.Clamp(t, 0, p.Media.DurationMs);
        var transcribed = tokens.Select((t, i) =>
        {
            long end = t.EndMs ?? (i + 1 < tokens.Length ? tokens[i + 1].StartMs : t.StartMs + 1);
            return new SpeechInterval(Clip(t.StartMs + offset), Clip(end + offset));
        });
        var speech = vad?.Speech.Select(s => new SpeechInterval(Clip(s.StartMs + offset), Clip(s.EndMs + offset)))
            .Where(s => s.EndMs > s.StartMs).ToArray() ?? [];
        int frame = vad?.FrameMs is > 0 ? vad.FrameMs : 32;
        byte[] density = vad?.Probabilities ?? [];
        if (offset != 0 && density.Length > 0)
        {
            int shift = (int)Math.Clamp(offset / frame, -density.Length, p.Media.DurationMs / frame);
            density = shift < 0 ? density[-shift..] : [.. new byte[shift], .. density];
        }
        return new(p, stages, Merge(speech), density, frame, Merge(transcribed),
            Merge(cues.Where(c => !string.IsNullOrWhiteSpace(c.Translation)).Select(c => new SpeechInterval(c.StartMs, c.EndMs))),
            cues.Length, cost, hasBatch) { VadSpeech = speech };
    }

    internal static async Task<bool> HasBatchAsync(ProjectPaths paths, Project project, CancellationToken ct)
    {
        if (BatchPending(project)) return true;
        return (await ReadBatchCollectionAsync(paths, project, ct)).Waiting;
    }

    internal static async Task<(bool Waiting, LlmRoute? ReceiptRoute)> ReadBatchCollectionAsync(
        ProjectPaths paths, Project project, CancellationToken ct)
    {
        var runs = await ProjectTranslation.ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), ct);
        return BatchCollection(project, runs.Where(r => ProjectTranslation.IsOutstanding(r.Run)).ToArray());
    }

    internal static (bool Waiting, LlmRoute? ReceiptRoute) BatchCollection(Project project,
        (string Path, TranslationBatchRun Run)[] outstanding) =>
        (BatchPending(project) || outstanding.Any(r => r.Run.Rounds.Count > 0),
            outstanding is [var receipt] ? receipt.Run.Route : null);

    private static async Task<T?> ReadArtifact<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken ct) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return await AtomicJson.ReadAsync(path, type, ct); }
        catch (JsonException) { return null; } // 中断或旧项目的损坏缓存交给对应阶段重建。
    }

    private static SpeechInterval[] Merge(IEnumerable<SpeechInterval> ranges)
    {
        List<SpeechInterval> result = [];
        foreach (var r in ranges.Where(r => r.EndMs > r.StartMs).OrderBy(r => r.StartMs))
            if (result.Count == 0 || result[^1].EndMs < r.StartMs) result.Add(r);
            else if (r.EndMs > result[^1].EndMs) result[^1] = result[^1] with { EndMs = r.EndMs };
        return result.ToArray();
    }

    /// <summary>记下界面打开项目的时间，让最近项目按打开排序。写不进去只影响排序，不报错。</summary>
    public static async Task MarkOpenedAsync(ProjectPaths paths, CancellationToken ct)
    {
        try { await File.WriteAllTextAsync(paths.LastOpened, DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static async Task<RecentProject[]> RecentAsync(string root, bool proofreadSourceOnly, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return [];
        // 最近 = 清单最后修改与最后一次打开中较晚的那个
        static DateTime Touched(FileInfo manifest)
        {
            var opened = new FileInfo(Path.Combine(manifest.DirectoryName!, ProjectPaths.LastOpenedFile));
            return opened.Exists && opened.LastWriteTimeUtc > manifest.LastWriteTimeUtc ? opened.LastWriteTimeUtc : manifest.LastWriteTimeUtc;
        }
        var manifests = Directory.EnumerateDirectories(root).Select(d => new FileInfo(Path.Combine(d, ProjectPaths.ProjectFile)))
            .Where(f => f.Exists).Select(f => (Manifest: f, Touched: Touched(f))).OrderByDescending(f => f.Touched).ToArray();
        List<RecentProject> result = [];
        foreach (var (manifest, touched) in manifests)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var p = await AtomicJson.ReadAsync(manifest.FullName, V2sJsonContext.Default.Project, ct);
                var paths = new ProjectPaths(manifest.DirectoryName!);
                if (p.PendingEdit != null) await Editing.EditorStore.RecoverAsync(p, paths, ct);
                if (p.PendingBibleEdit != null) await Editing.BibleStore.RecoverAsync(p, paths, ct);
                bool hasBatch = await HasBatchAsync(paths, p, ct);
                var applicable = StageApplicability.ForManifest(p, hasBatch, proofreadSourceOnly);
                var first = applicable.Where(s => p.Stages.GetValueOrDefault(s)?.Status != StageStatus.Done).Cast<StageName?>().FirstOrDefault();
                string summary;
                if (hasBatch) summary = Messages.WaitingForCloudBatchResults;
                else if (first == null)
                {
                    var cues = await ReadArtifact(paths.Cues, V2sJsonContext.Default.CueArray, ct);
                    summary = UiCulture.Format(Messages.CompleteCues, cues?.Length ?? 0);
                }
                else summary = first == StageName.Extract && p.Stages.Values.All(s => s.Status == StageStatus.Pending)
                    ? Messages.NewProject : UiCulture.Format(Messages.StoppedAt, WorkspaceProgress.Name(first.Value));
                bool missing = !File.Exists(p.VideoPath);
                result.Add(new(Path.GetFileNameWithoutExtension(p.VideoPath), missing ? UiCulture.Format(Messages.MissingRecentVideo, summary) : summary,
                    touched.ToLocalTime().ToString(Messages.RecentDateFormat, System.Globalization.CultureInfo.CurrentUICulture), p.VideoPath, missing));
                if (result.Count == 8) break;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return result.ToArray();
    }
}
