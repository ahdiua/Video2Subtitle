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

    internal static FileStream Lock(ProjectPaths paths)
    {
        Directory.CreateDirectory(paths.DirectoryPath);
        try
        {
            return new FileStream(Path.Combine(paths.DirectoryPath, ".project.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("此项目正在被其他任务使用", ex);
        }
    }

    internal async Task<Project> OpenAsync(FileInfo source, ProjectPaths paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Project project;
        if (File.Exists(paths.Manifest))
        {
            project = await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct);
            if (!string.Equals(source.FullName, project.VideoPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("目录中的项目属于其他视频");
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
        AtomicJson.WriteAsync(GetPaths(project).Manifest, project, V2sJsonContext.Default.Project, ct);

    public Task<Cue[]> ReadCuesAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Cues, V2sJsonContext.Default.CueArray, ct);
    public Task WriteCuesAsync(Project project, Cue[] cues, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Cues, cues, V2sJsonContext.Default.CueArray, ct);
    public Task<Token[]> ReadTokensAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Tokens, V2sJsonContext.Default.TokenArray, ct);
    public Task WriteTokensAsync(Project project, Token[] tokens, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Tokens, tokens, V2sJsonContext.Default.TokenArray, ct);
    public Task<FilmBible> ReadBibleAsync(Project project, CancellationToken ct) =>
        AtomicJson.ReadAsync(GetPaths(project).Bible, V2sJsonContext.Default.FilmBible, ct);
    public Task WriteBibleAsync(Project project, FilmBible bible, CancellationToken ct) =>
        AtomicJson.WriteAsync(GetPaths(project).Bible, bible, V2sJsonContext.Default.FilmBible, ct);
}
