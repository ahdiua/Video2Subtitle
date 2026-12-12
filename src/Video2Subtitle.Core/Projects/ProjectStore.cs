using Video2Subtitle.Core.Pipeline;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Projects;

public sealed class ProjectStore(AppSettings settings, MediaProbe probe)
{
    private static bool PlatformIgnoresCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    internal bool IgnorePathCase { get; init; } = PlatformIgnoresCase;
    private StringComparison PathComparison => IgnorePathCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string DirectoryName(string videoPath, long size) => DirectoryName(videoPath, size, PlatformIgnoresCase);

    internal static string DirectoryName(string videoPath, long size, bool ignorePathCase)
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
        var identity = FormattableString.Invariant($"{(ignorePathCase ? fullPath.ToLowerInvariant() : fullPath)}\n{size}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"{name.ToString().TrimEnd(' ', '.')}-{Convert.ToHexStringLower(hash.AsSpan(0, 4))}";
    }

    public ProjectPaths GetPaths(string videoPath, long size)
    {
        string full = Path.GetFullPath(videoPath);
        ProjectPaths Paths(bool ignoreCase) => new(Path.Combine(settings.ProjectsRoot, DirectoryName(full, size, ignoreCase)));
        var current = Paths(IgnorePathCase);
        if (IgnorePathCase) return current;

        if (full == full.ToLowerInvariant())
        {
            // 全小写源的新旧哈希相同，旧目录可能已归大小写不同的另一份源文件所有。
            var separate = new ProjectPaths(current.DirectoryPath + "-case");
            if (File.Exists(separate.Manifest)) return separate;
            string? owner = ManifestOwner(current);
            return owner != null && owner != full && owner.ToLowerInvariant() == full ? separate : current;
        }
        if (File.Exists(current.Manifest)) return current;
        var legacy = Paths(true);
        return legacy.DirectoryPath != current.DirectoryPath && ManifestOwner(legacy) == full ? legacy : current;
    }

    private static string? ManifestOwner(ProjectPaths paths)
    {
        if (!File.Exists(paths.Manifest)) return null;
        try
        {
            using var stream = new FileStream(paths.Manifest, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize(stream, V2sJsonContext.Default.Project)?.VideoPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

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
            throw new FileNotFoundException(Messages.MissingVideoFile, source.FullName);
        return source;
    }

    internal static FileStream Lock(ProjectPaths paths, string lockName = ".project.lock")
    {
        Directory.CreateDirectory(paths.DirectoryPath);
        try
        {
            return FileLock.Open(Path.Combine(paths.DirectoryPath, lockName));
        }
        catch (IOException ex) when (FileLock.IsContention(ex))
        {
            throw new IOException(Messages.AnotherTaskIsUsingThisProject, ex).WithFailure(PipelineFailure.ProjectBusy);
        }
    }

    internal static async Task<FileStream> LockAsync(ProjectPaths paths, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return Lock(paths); }
            catch (IOException ex) when (ex.InnerException is IOException io && FileLock.IsContention(io))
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
                Options = new() { Stt = settings.Stt, Translate = settings.Translate, Analyze = settings.Analyze, Split = settings.Split,
                    Style = settings.NewProjectStyle ?? settings.StylePreset }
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
        if (!string.Equals(video, project.VideoPath, PathComparison))
            throw new IOException(Messages.TheProjectInThisFolderBelongsToAnother);
        await Editing.EditorStore.RecoverAsync(project, paths, ct);
        await Editing.BibleStore.RecoverAsync(project, paths, ct);
        var original = project.Options;
        var options = original ?? new ProjectOptions();
        var filled = options with
        {
            Stt = original?.RecordedStt ?? settings.Stt, Split = original?.RecordedSplit ?? settings.Split,
            Analyze = original?.RecordedAnalyze ?? settings.Analyze, Translate = original?.RecordedTranslate ?? settings.Translate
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
        if (!File.Exists(paths.Manifest)) throw new InvalidOperationException(Messages.RunSegmentationForTheCurrentVideoFirst);
        using var lease = Lock(paths);
        return await ReadSegmentedAsync(file, paths, ct);
    }

    internal async Task<Project> ReadSegmentedAsync(FileInfo video, ProjectPaths paths, CancellationToken ct)
    {
        if (File.Exists(paths.Manifest))
        {
            var project = await ReadManifestAsync(paths, video.FullName, true, ct);
            if (string.Equals(video.FullName, project.VideoPath, PathComparison) &&
                video.Length == project.VideoSize && video.LastWriteTimeUtc == project.VideoMtimeUtc &&
                project.Stages.GetValueOrDefault(StageName.Segment)?.Status == StageStatus.Done)
                return project;
        }
        throw new InvalidOperationException(Messages.RunSegmentationForTheCurrentVideoFirst);
    }

    internal async Task<T> RunStageAsync<T>(Project project, StageName stage, string inputHash,
        Func<CancellationToken, Task<T>> run, CancellationToken ct, LlmRoute? route = null)
    {
        if (route != null) project.Options = ProjectRoutes.Record(project.Options, stage, route);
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
    internal async Task<Cue[]> WriteCuesAsync(Project project, Cue[] cues, Func<Cue[], Cue[]>? merge, CancellationToken ct)
    {
        var paths = GetPaths(project);
        Directory.CreateDirectory(paths.DirectoryPath);
        using var lease = await LockCueFileAsync(paths, ct);
        if (merge != null) cues = merge(File.Exists(paths.Cues) ? await ReadCuesAsync(project, ct) : []);
        await AtomicJson.WriteAsync(paths.Cues, cues, V2sJsonContext.Readable.CueArray, ct);
        return cues;
    }

    internal static async Task<FileStream> LockCueFileAsync(ProjectPaths paths, CancellationToken ct)
    {
        string path = Path.Combine(paths.DirectoryPath, ".cues.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return FileLock.Open(path); }
            catch (IOException ex) when (FileLock.IsContention(ex)) { await Task.Delay(20, ct); }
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
