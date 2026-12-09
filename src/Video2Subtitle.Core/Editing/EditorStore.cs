using System.Security.Cryptography;
using System.Text.Json;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Editing;

public sealed record EditorDocument(Project Project, Cue[] Cues, Token[] Tokens, string FileHash, ProjectOverview Overview, bool HasBible);
public sealed class EditorConflictException(string? message = null) : IOException(message ?? Messages.AnotherProgramChangedTheSubtitlesAutosaveHasStopped);

public sealed class EditorStore(ProjectStore store, Func<AppSettings> currentSettings)
{
    public EditorStore(ProjectStore store, AppSettings settings) : this(store, () => settings) { }

    private sealed record InstalledEdit(string ProjectId, string BaseHash, string FileHash);
    private InstalledEdit? awaitingManifest;
    internal Func<Project, CancellationToken, Task> FinishManifestAsync { get; init; } = store.SaveLockedAsync;
    public async Task<EditorDocument> LoadAsync(Project project, CancellationToken ct)
    {
        var paths = store.GetPaths(project);
        var overview = await ProjectOverview.ReadAsync(paths, null, currentSettings().ProofreadSourceOnly, ct);
        // 始终用产生概览的磁盘快照。会话中的项目可能还停在上一次抽音。
        project = overview.Project ?? project;
        var tokens = project.Stages.GetValueOrDefault(StageName.Transcribe)?.Status == StageStatus.Done && File.Exists(paths.Tokens)
            ? await store.ReadTokensAsync(project, ct) : [];
        var current = File.Exists(paths.Manifest) ? await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct) : null;
        bool SameStage(StageName stage) => project.Stages.GetValueOrDefault(stage) is { Status: StageStatus.Done, InputHash.Length: > 0 } state &&
            state == current?.Stages.GetValueOrDefault(stage);
        // 重抽先原子重置下游阶段；重新 VAD 也会先使转写失效。跨文件读取前后核对同一次完成记录。
        bool vadCurrent = ProjectExtraction.SameCompletedAudio(project, current) && SameStage(StageName.Vad);
        if (!vadCurrent) overview = overview with { VadSpeech = [], Speech = [], Density = [] };
        if (!vadCurrent || !SameStage(StageName.Transcribe))
        {
            tokens = [];
            overview = overview with { Transcribed = [] };
        }
        bool hasBible = File.Exists(paths.Bible);
        if (!File.Exists(paths.Cues)) return new(project, [], tokens, "", overview, hasBible);
        var (cues, hash) = await ReadSnapshotAsync(paths.Cues, null, ct);
        if (cues.DistinctBy(c => c.Id).Count() != cues.Length) throw new InvalidDataException(Messages.TheSubtitlesContainDuplicateIDs);
        return new(project, cues.OrderBy(c => c.StartMs).ToArray(), tokens, hash, overview, hasBible);
    }

    internal static async Task<(Cue[] Cues, string FileHash)> ReadSnapshotAsync(string path, string? reviewedHash, CancellationToken ct)
    {
        string conflict = Messages.TheSubtitlesWereEditedElsewhereReloadBeforeSelecting;
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, ct); }
        catch (FileNotFoundException) when (reviewedHash != null) { throw new EditorConflictException(conflict); }
        string hash = Hash(bytes);
        if (reviewedHash != null && hash != reviewedHash) throw new EditorConflictException(conflict);
        var cues = JsonSerializer.Deserialize(bytes, V2sJsonContext.Default.CueArray) ?? throw new InvalidDataException(Messages.NoSubtitles);
        return (cues, hash);
    }

    internal static async Task<string> FileHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public async Task<string> SaveAsync(Project loaded, string expectedHash, Cue[] cues, CancellationToken ct)
    {
        var file = ProjectStore.SourceFile(loaded.VideoPath);
        var paths = store.GetPaths(loaded);
        using var projectLock = ProjectStore.Lock(paths);
        using var cueLock = ProjectStore.Lock(paths, ".cues.lock");
        var project = await store.ReadSegmentedAsync(file, paths, ct);
        if (loaded.Id != project.Id || !File.Exists(paths.Cues)) throw new EditorConflictException();
        byte[] bytes = await File.ReadAllBytesAsync(paths.Cues, ct);
        string diskHash = Hash(bytes);
        var installed = awaitingManifest;
        bool retry = installed != null && installed.ProjectId == project.Id && installed.BaseHash == expectedHash;
        if (diskHash != (retry ? installed!.FileHash : expectedHash)) throw new EditorConflictException();
        var before = JsonSerializer.Deserialize(bytes, V2sJsonContext.Default.CueArray)!;
        var next = cues.OrderBy(c => c.StartMs).ToArray();
        if (retry)
        {
            // 读清单时已按字幕摘要恢复阶段，先完成上一次提交，再接续最新草稿。
            await FinishManifestAsync(project, ct);
            if (before.SequenceEqual(next))
            {
                awaitingManifest = null;
                return diskHash;
            }
        }
        return await CommitLockedAsync(project, before, next, diskHash, expectedHash, ct);
    }

    // 持有项目锁、字幕锁。清单先登记待提交摘要，进程中断后按实际字幕内容恢复对应的阶段状态。
    internal async Task<string> CommitLockedAsync(Project p, Cue[] before, Cue[] after, string expectedHash, string? editorBaseHash, CancellationToken ct)
    {
        var paths = store.GetPaths(p);
        var old = before.ToDictionary(c => c.Id);
        var updated = after.ToDictionary(c => c.Id);
        int[] changed = old.Keys.Union(updated.Keys).Where(id => old.GetValueOrDefault(id) != updated.GetValueOrDefault(id)).ToArray();
        var settings = currentSettings();
        var timing = p.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        StageState? analysis = null, translation = null;
        FilmBible? bible = null;
        if (File.Exists(paths.Bible))
        {
            try { bible = await store.ReadBibleAsync(p, ct); }
            catch (JsonException) { /* 参考损坏时只保存字幕，留给预检报告。 */ }
        }
        if (bible != null)
        {
            string Analysis(Cue[] rows) => ProjectAnalysis.Inputs(p.Options.TargetLanguage, rows, p.Options.Analyze).Hash;
            string previous = Analysis(before);
            if (ProjectAnalysis.InspectExisting(p, bible, ref previous, out _))
            {
                string next = Analysis(after);
                ProjectAnalysis.InspectExisting(p, bible, ref next, out _);
                analysis = p.Stages[StageName.Analyze] with { InputHash = next };
            }
            bool verified = false;
            try { verified = await ProjectTranslation.MatchesInputsAsync(p, paths, before, bible, p.Options.Translate, timing, true, ct); }
            catch (Exception ex) when (p.Stages.GetValueOrDefault(StageName.Translate)?.InputHash?.StartsWith("batch-write-", StringComparison.Ordinal) == true &&
                ex is InvalidDataException or JsonException or InvalidOperationException)
            { /* 无法核实旧收据时保留原阶段状态。 */ }
            if (verified)
            {
                string next = ProjectTranslation.CompletionHash(p, after, bible, p.Options.Translate, timing);
                translation = new(StageStatus.Done, DateTimeOffset.UtcNow, next) { EditorFinalized = true };
            }
            else if (p.Stages.GetValueOrDefault(StageName.Translate)?.Status is StageStatus.Failed or StageStatus.Pending)
            {
                string oldHash = ProjectTranslation.CompletionHash(p, before, bible, p.Options.Translate, timing);
                string next = ProjectTranslation.CompletionHash(p, after, bible, p.Options.Translate, timing);
                if (oldHash != next)
                {
                    var sources = p.EditorCacheFallback?.DestinationHash == oldHash ? p.EditorCacheFallback.SourceHashes : [];
                    p.EditorCacheFallback = new(next, sources.Append(oldHash).Distinct().ToArray());
                }
            }
        }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(after, V2sJsonContext.Readable.CueArray);
        var edit = new EditorCommit(Hash(bytes), analysis, translation, p.EditorChangedIds.Union(changed).Order().ToArray(), ProjectExport.CuesHash(after))
        { UsedBible = translation?.InputHash is { } hash ? new(bible!, hash) : null };
        return await InstallLockedAsync(p, bytes, edit, expectedHash, editorBaseHash, ct);
    }

    internal async Task<string> InstallLockedAsync(Project p, byte[] bytes, EditorCommit edit, string expectedHash,
        string? editorBaseHash, CancellationToken ct)
    {
        var paths = store.GetPaths(p);
        var receipt = editorBaseHash == null ? null : new InstalledEdit(p.Id, editorBaseHash, edit.FileHash);
        void VerifyBible()
        {
            if (edit.ReviewedBibleFileHash is not { } expected) return;
            if (!File.Exists(paths.Bible)) throw BibleStore.Conflict();
            using var input = File.OpenRead(paths.Bible);
            if (Convert.ToHexStringLower(SHA256.HashData(input)) != expected) throw BibleStore.Conflict();
        }
        if (edit.FinishedBibleRun.HasValue && expectedHash == edit.FileHash)
        {
            // 字幕逐字节相同，只需原子提交清单。
            if (await FileHashAsync(paths.Cues, ct) != expectedHash) throw new EditorConflictException();
            VerifyBible();
            ApplyCommit(p, edit);
            await FinishManifestAsync(p, ct);
            return edit.FileHash;
        }
        p.PendingEdit = edit;
        await store.SaveLockedAsync(p, ct);
        await AtomicJson.WriteFileAsync(paths.Cues, stream => stream.WriteAsync(bytes, ct).AsTask(), temp =>
        {
            if (!File.Exists(paths.Cues)) throw new EditorConflictException();
            using (var current = new FileStream(paths.Cues, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                if (Convert.ToHexStringLower(SHA256.HashData(current)) != expectedHash) throw new EditorConflictException();
            VerifyBible();
            File.Move(temp, paths.Cues, true);
            // 只有实际完成换入的编辑会话能在重试时认领这个目标摘要。
            awaitingManifest = receipt;
        }, ct);
        ApplyCommit(p, edit);
        try { await FinishManifestAsync(p, CancellationToken.None); }
        catch (Exception ex) when (edit.FinishedBibleRun.HasValue && ex is IOException or UnauthorizedAccessException)
        { /* 术语提交意图及整份字幕已落盘，下次读清单会完成采纳。 */ }
        awaitingManifest = null;
        return edit.FileHash;
    }

    private static void ApplyCommit(Project p, EditorCommit edit)
    {
        if (edit.Analysis != null) p.Stages[StageName.Analyze] = edit.Analysis;
        if (edit.Translation != null) p.Stages[StageName.Translate] = edit.Translation;
        if (edit.UsedBible != null) p.UsedBible = edit.UsedBible;
        if (edit.FinishedBibleRun != null && p.PendingBibleTranslation?.RunId == edit.FinishedBibleRun)
            p.PendingBibleTranslation = null;
        if (edit.FullLedger != null) p.LastFullTranslation = edit.FullLedger;
        p.Stages[StageName.Export] = new(StageStatus.Pending, DateTimeOffset.UtcNow);
        if (edit.Translation != null && p.ForcedRun is { NextStage: StageName.Export } checkpoint)
            p.ForcedRun = checkpoint with { TranslatedCuesHash = edit.CuesHash };
        p.EditorChangedIds = edit.ChangedIds;
        p.PendingEdit = null;
    }

    internal static async Task RecoverAsync(Project project, ProjectPaths paths, CancellationToken ct)
    {
        if (project.PendingEdit is not { } edit) return;
        if (File.Exists(paths.Cues) && await FileHashAsync(paths.Cues, ct) == edit.FileHash) ApplyCommit(project, edit);
        project.PendingEdit = null;
    }
}
