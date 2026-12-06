using System.Security.Cryptography;
using System.Text;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Projects;

public sealed class ProjectStore(AppSettings settings, MediaProbe probe)
{
    public static string DirectoryName(string videoPath, long size)
    {
        var fullPath = Path.GetFullPath(videoPath);
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var name = new StringBuilder();
        foreach (var rune in stem.EnumerateRunes())
        {
            if (rune.Value < 32 || "<>:\"/\\|?*".Contains(rune.ToString(), StringComparison.Ordinal))
                continue;
            if (name.Length + rune.Utf16SequenceLength > 40)
                break;
            name.Append(rune);
        }
        var identity = FormattableString.Invariant($"{fullPath.ToLowerInvariant()}\n{size}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"{name.ToString().TrimEnd(' ', '.')}-{Convert.ToHexStringLower(hash.AsSpan(0, 4))}";
    }

    public ProjectPaths GetPaths(string videoPath, long size) =>
        new(Path.Combine(settings.ProjectsRoot, DirectoryName(videoPath, size)));

    public ProjectPaths GetPaths(Project project) => GetPaths(project.VideoPath, project.VideoSize);

    public async Task<Project> OpenOrCreateAsync(string videoPath, CancellationToken ct)
    {
        var file = SourceFile(videoPath);
        var paths = GetPaths(file.FullName, file.Length);
        using var lease = Lock(paths);
        return await OpenAsync(file, paths, ct);
    }

    internal static FileInfo SourceFile(string path)
    {
        var source = new FileInfo(path);
        if (!source.Exists)
            throw new FileNotFoundException("找不到视频文件", source.FullName);
        return source;
    }

    internal static FileStream Lock(ProjectPaths paths, string lockName = ".project.lock")
    {
        Directory.CreateDirectory(paths.DirectoryPath);
        try
        {
            return new FileStream(Path.Combine(paths.DirectoryPath, lockName),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("此项目正在被其他任务使用", ex);
        }
    }

    internal static async Task<FileStream> LockAsync(ProjectPaths paths, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return Lock(paths); }
            catch (IOException ex) when (ex.InnerException is IOException io && (io.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    internal async Task<Project> OpenAsync(FileInfo source, ProjectPaths paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Project project;
        if (File.Exists(paths.Manifest))
        {
            project = await ReadManifestAsync(paths, source.FullName, true, ct);
            if (source.Length == project.VideoSize && source.LastWriteTimeUtc == project.VideoMtimeUtc)
                return project;
        }
        else
        {
            project = new Project
            {
                Id = Guid.NewGuid().ToString("N"), VideoPath = source.FullName,
                Options = new() { Stt = settings.Stt, Translate = settings.Translate, Analyze = settings.Analyze, Split = settings.Split }
            };
        }
        project.VideoSize = source.Length;
        project.VideoMtimeUtc = source.LastWriteTimeUtc;
        project.ResetStages();
        project.Media = await probe.ProbeAsync(source.FullName, ct);
        var selected = project.Media.AudioTracks.ElementAtOrDefault(project.Options.AudioIndex);
        if (selected is null)
            project.Options = project.Options with { AudioIndex = 0 };
        else
            project.Media = project.Media with { AudioOffsetMs = selected.AudioOffsetMs };
        await SaveLockedAsync(project, ct);
        return project;
    }

    public async Task SaveAsync(Project project, CancellationToken ct)
    {
        using var lease = Lock(GetPaths(project));
        await SaveLockedAsync(project, ct);
    }

    internal Task SaveLockedAsync(Project project, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Manifest, project, V2sJsonContext.Readable.Project, ct);

    internal async Task<Project> ReadManifestAsync(ProjectPaths paths, string video, bool saveMigration, CancellationToken ct)
    {
        var project = await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct);
        if (!string.Equals(video, project.VideoPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("目录中的项目属于其他视频");
        await Editing.EditorStore.RecoverAsync(project, paths, ct);
        await Editing.BibleStore.RecoverAsync(project, paths, ct);
        var original = project.Options;
        var options = original ?? new ProjectOptions();
        var filled = options with
        {
            Stt = original?.Stt ?? settings.Stt, Split = original?.Split ?? settings.Split,
            Analyze = original?.Analyze ?? settings.Analyze, Translate = original?.Translate ?? settings.Translate
        };
        if (filled != original)
        {
            project.Options = filled;
            try { await ProjectModelMigration.RebindVerifiedStagesAsync(project, original, paths, settings, ct); }
            catch (System.Text.Json.JsonException) { /* 损坏的缓存留给阶段检查，不据此认领旧结果。 */ }
            if (saveMigration) await AtomicJson.WriteAsync(paths.Manifest, project, V2sJsonContext.Readable.Project, ct);
        }
        return project;
    }

    public async Task<Project> ReadSegmentedAsync(string video, CancellationToken ct)
    {
        var file = SourceFile(video);
        var paths = GetPaths(file.FullName, file.Length);
        if (!File.Exists(paths.Manifest)) throw new InvalidOperationException("请先为当前视频完成断句。");
        using var lease = Lock(paths);
        return await ReadSegmentedAsync(file, paths, ct);
    }

    internal async Task<Project> ReadSegmentedAsync(FileInfo video, ProjectPaths paths, CancellationToken ct)
    {
        if (File.Exists(paths.Manifest))
        {
            var project = await ReadManifestAsync(paths, video.FullName, true, ct);
            if (string.Equals(video.FullName, project.VideoPath, StringComparison.OrdinalIgnoreCase) &&
                video.Length == project.VideoSize && video.LastWriteTimeUtc == project.VideoMtimeUtc &&
                project.Stages.GetValueOrDefault(StageName.Segment)?.Status == StageStatus.Done)
                return project;
        }
        throw new InvalidOperationException("请先为当前视频完成断句。");
    }

    internal async Task<T> RunStageAsync<T>(Project project, StageName stage, string inputHash,
        Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        project.InvalidateAfter(stage);
        project.Stages[stage] = new(StageStatus.Running, DateTimeOffset.UtcNow, inputHash);
        await SaveLockedAsync(project, ct);
        try
        {
            T result = await run(ct);
            project.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow, inputHash);
            await SaveLockedAsync(project, CancellationToken.None);
            return result;
        }
        catch (Exception ex)
        {
            bool canceled = ex is OperationCanceledException;
            project.Stages[stage] = new(canceled ? StageStatus.Pending : StageStatus.Failed, DateTimeOffset.UtcNow,
                inputHash, canceled ? null : ex is TranslationIncompleteException ? ex.Message : ex.GetType().Name);
            await SaveLockedAsync(project, CancellationToken.None);
            throw;
        }
    }

    public Task<Cue[]> ReadCuesAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Cues, V2sJsonContext.Default.CueArray, ct);
    public Task WriteCuesAsync(Project project, Cue[] cues, CancellationToken ct) =>
        WriteCuesAsync(project, cues, null, ct);

    // 编辑器可在模型运行时保存。只在读回最新字幕、合并和原子替换时串行化写入。
    internal Task<Cue[]> WriteCuesAsync(Project project, Cue[] cues, Func<Cue[], Cue[]>? merge, CancellationToken ct) =>
        WriteCuesAsync(project, cues, merge, false, ct);

    internal async Task<Cue[]> WriteCuesAsync(Project project, Cue[] cues, Func<Cue[], Cue[]>? merge, bool backup, CancellationToken ct)
    {
        var paths = GetPaths(project);
        Directory.CreateDirectory(paths.DirectoryPath);
        using var lease = await LockCueFileAsync(paths, ct);
        if (merge != null) cues = merge(File.Exists(paths.Cues) ? await ReadCuesAsync(project, ct) : []);
        if (backup && File.Exists(paths.Cues))
        {
            string name = $"cues-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json";
            File.Copy(paths.Cues, Path.Combine(paths.DirectoryPath, name));
            foreach (string old in Directory.GetFiles(paths.DirectoryPath, "cues-backup-*.json").OrderDescending(StringComparer.Ordinal).Skip(5))
                File.Delete(old);
        }
        await AtomicJson.WriteAsync(paths.Cues, cues, V2sJsonContext.Readable.CueArray, ct);
        return cues;
    }

    internal static async Task<FileStream> LockCueFileAsync(ProjectPaths paths, CancellationToken ct)
    {
        string path = Path.Combine(paths.DirectoryPath, ".cues.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { await Task.Delay(20, ct); }
        }
    }

    public Task<Token[]> ReadTokensAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Tokens, V2sJsonContext.Default.TokenArray, ct);
    public Task WriteTokensAsync(Project project, Token[] tokens, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Tokens, tokens, V2sJsonContext.Readable.TokenArray, ct);
    public Task<FilmBible> ReadBibleAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Bible, V2sJsonContext.Default.FilmBible, ct);
    public Task WriteBibleAsync(Project project, FilmBible bible, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Bible, bible, V2sJsonContext.Readable.FilmBible, ct);
}
