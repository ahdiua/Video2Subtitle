using System.Security.Cryptography;
using System.Text;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Projects;

public sealed record ExtractionResult(Project Project, ProjectPaths Paths, bool Skipped, long AudioSize);

/// <summary>同一项目的抽音、缓存判断和阶段更新共享一把文件锁。</summary>
public sealed class ProjectExtraction(ProjectStore store, AudioExtractor extractor)
{
    public async Task<ExtractionResult> ExtractAsync(string videoPath, int? audioIndex, bool force,
        IProgress<double>? progress, CancellationToken ct)
    {
        var source = ProjectStore.SourceFile(videoPath);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        return await ExtractLockedAsync(source, project, paths, audioIndex, force, progress, ct);
    }

    internal async Task<ExtractionResult> ExtractLockedAsync(FileInfo source, Project project, ProjectPaths paths,
        int? audioIndex, bool force, IProgress<double>? progress, CancellationToken ct)
    {
        var index = audioIndex ?? project.Options.AudioIndex;
        var track = project.Media.AudioTracks.FirstOrDefault(t => t.AudioIndex == index)
            ?? throw new ArgumentException(UiCulture.Format(Messages.AudioTrackNotFound, index));
        var audio = new FileInfo(paths.Audio);
        var hash = InputHash(project, index);
        if (!force && IsCurrent(project, audio, hash))
            return new(project, paths, true, audio.Length);

        project.Options = project.Options with { AudioIndex = index };
        project.Media = project.Media with { AudioOffsetMs = track.AudioOffsetMs };
        project.ResetStages();
        project.Stages[StageName.Extract] = new(StageStatus.Running, DateTimeOffset.UtcNow, hash);
        await store.SaveLockedAsync(project, ct);
        try
        {
            await extractor.ExtractAsync(project.VideoPath, index, project.Media, paths.Audio, progress, ct);
            source.Refresh();
            if (!source.Exists || source.Length != project.VideoSize || source.LastWriteTimeUtc != project.VideoMtimeUtc)
                throw new IOException(Messages.TheVideoChangedDuringAudioExtractionReopenThe);
            audio.Refresh();
            project.Stages[StageName.Extract] = new(StageStatus.Done, DateTimeOffset.UtcNow, hash);
            await store.SaveLockedAsync(project, ct);
            return new(project, paths, false, audio.Length);
        }
        catch (Exception ex)
        {
            bool cancelled = ex is OperationCanceledException;
            project.Stages[StageName.Extract] = new(cancelled ? StageStatus.Pending : StageStatus.Failed,
                DateTimeOffset.UtcNow, hash, cancelled ? null : ex.Message);
            // 取消后仍需提交最终状态，以便下次续跑。
            await store.SaveLockedAsync(project, CancellationToken.None);
            throw;
        }
    }

    // 补静音仅作用于新抽音，保留原指纹以免已有项目重跑 VAD 和付费转写。
    internal static string InputHash(Project project, int index)
    {
        var identity = FormattableString.Invariant(
            $"{project.VideoSize}/{project.VideoMtimeUtc.UtcTicks}/0:a:{index}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static bool IsCurrent(Project project, FileInfo audio, string hash) =>
        project.Stages.GetValueOrDefault(StageName.Extract) is { Status: StageStatus.Done } state &&
        state.InputHash == hash && audio.Exists && audio.Length > 0;

    // 清单会先写入新轨号、偏移和 Running，FLAC 在成功后才替换。
    internal static bool SameCompletedAudio(Project loaded, Project? current) =>
        current != null && current.Id == loaded.Id && current.Options.AudioIndex == loaded.Options.AudioIndex &&
        current.Media.AudioOffsetMs == loaded.Media.AudioOffsetMs && current.Media.DurationMs == loaded.Media.DurationMs &&
        current.Media.AudioTracks.Any(t => t.AudioIndex == current.Options.AudioIndex && t.AudioOffsetMs == current.Media.AudioOffsetMs) &&
        current.Stages.GetValueOrDefault(StageName.Extract) is { Status: StageStatus.Done } state &&
        state == loaded.Stages.GetValueOrDefault(StageName.Extract) && state.InputHash == InputHash(current, current.Options.AudioIndex);
}
